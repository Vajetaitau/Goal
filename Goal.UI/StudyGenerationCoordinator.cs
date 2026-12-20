using System.Text.Json;
using Goal.Core;

namespace Goal.UI;

/// <summary>
/// A process-wide worker with a non-secret, atomic resume plan. Completed question batches
/// are committed by BookStudyService; navigating the UI never cancels this worker.
/// </summary>
public sealed class StudyGenerationCoordinator
{
    private readonly BookStudyService _books;
    private readonly IGenerationLifetime _lifetime;
    private readonly IApiKeyStore _keyStore;
    private readonly string _pendingPath;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _pendingGate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true, MaxDepth = 16 };
    private PendingStudyJob? _pending;
    private CancellationTokenSource? _jobCancellation;
    private CancellationTokenSource? _attemptCancellation;
    private GenerationStopReason? _platformStop;
    private bool _restored;

    public StudyGenerationCoordinator(BookStudyService books, IGenerationLifetime lifetime,
        IApiKeyStore keyStore, string dataDirectory, TimeProvider? clock = null)
    {
        _books = books;
        _lifetime = lifetime;
        _keyStore = keyStore;
        _pendingPath = Path.Combine(dataDirectory, "pending-generation.json");
        _clock = clock ?? TimeProvider.System;
    }

    public event EventHandler? Changed;
    public bool IsRunning { get; private set; }
    public bool IsWaiting { get; private set; }
    public bool HasPendingJob => _pending is not null;
    public string? BookId { get; private set; }
    public string BookTitle { get; private set; } = "";
    public string Message { get; private set; } = "";
    public string? LastError { get; private set; }
    public bool WasPaused { get; private set; }
    public int Step { get; private set; }
    public int TotalSteps { get; private set; }
    public long SavedDataVersion { get; private set; }
    public DateTimeOffset? NextRetryAt => _pending?.NextRetryAt;
    public Task RunningTask { get; private set; } = Task.CompletedTask;

    public Task StartAsync(StudyBook book, IReadOnlyList<string> chapterIds, int target,
        string apiKey, QuizGenerationOptions options)
    {
        if (IsRunning) return RunningTask;
        QuizValidator.ValidateOptions(options);
        if (chapterIds.Count == 0 || target is < 1 or > 1000)
            throw new QuizGenerationException("Choose chapters and a question target before starting.");
        _pending = new PendingStudyJob
        {
            BookId = book.Id,
            ChapterIds = chapterIds.Distinct(StringComparer.Ordinal).ToList(),
            Target = target,
            Options = options with { ExcludedQuestionPrompts = [] },
            CreatedAt = _clock.GetUtcNow()
        };
        BookTitle = book.Title;
        return StartWorker(apiKey);
    }

    public async Task ContinueAsync(string apiKey)
    {
        if (IsRunning || _pending is null) return;
        if (string.IsNullOrWhiteSpace(apiKey)) throw new QuizGenerationException("Save your Gemini API key in Settings before resuming.");
        var books = await _books.ListAsync();
        var book = books.FirstOrDefault(b => b.Id == _pending.BookId)
            ?? throw new QuizStorageException("The book for this saved job is no longer available. Import it again to continue.");
        BookTitle = book.Title;
        _pending = _pending with { ManualPaused = false, NextRetryAt = null, StatusMessage = null };
        _ = StartWorker(apiKey);
    }

    /// <summary>Restores authorization to resume this exact job; credentials are read from the platform vault.</summary>
    public async Task RestorePendingAsync(CancellationToken cancellationToken = default)
    {
        if (_restored || IsRunning) return;
        _restored = true;
        if (!File.Exists(_pendingPath)) return;
        try
        {
            await using var stream = new FileStream(_pendingPath, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, true);
            // A fully selected 5,000-page book can have 5,000 one-page bookmarks.
            if (stream.Length > 512_000) throw new InvalidDataException();
            var pending = await JsonSerializer.DeserializeAsync<PendingStudyJob>(stream, JsonOptions, cancellationToken);
            if (pending is null || !Guid.TryParseExact(pending.BookId, "N", out _) || pending.ChapterIds is null
                || pending.ChapterIds.Count is < 1 or > BookStudyService.MaxPageCount || pending.ChapterIds.Any(id => !Guid.TryParseExact(id, "N", out _))
                || pending.Target is < 1 or > 1000 || pending.Options is null || pending.QuotaRetries is < 0 or > 100_000)
                throw new InvalidDataException();
            QuizValidator.ValidateOptions(pending.Options);
            var books = await _books.ListAsync(cancellationToken);
            var book = books.FirstOrDefault(b => b.Id == pending.BookId);
            if (book is null || pending.ChapterIds.Any(id => !book.Chapters.Any(chapter => chapter.Id == id)))
                throw new InvalidDataException();
            _pending = pending;
            BookId = pending.BookId;
            BookTitle = book.Title;
            if (pending.ManualPaused)
            {
                WasPaused = true;
                Message = "Your study job is paused. Resume when you’re ready.";
                Changed?.Invoke(this, EventArgs.Empty);
                return;
            }
            string? key;
            try { key = await _keyStore.GetAsync(); }
            catch { key = null; }
            if (string.IsNullOrWhiteSpace(key))
            {
                WasPaused = true;
                Message = "A saved study job is waiting for your API key. Add it in Settings, then resume.";
                Changed?.Invoke(this, EventArgs.Empty);
                return;
            }
            _ = StartWorker(key);
        }
        catch (OperationCanceledException) { _restored = false; throw; }
        catch
        {
            LastError = "The previous generation plan could not be restored. Your saved question banks remain available; choose chapters to start a new plan.";
            Message = LastError;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private Task StartWorker(string apiKey)
    {
        if (IsRunning) return RunningTask;
        IsRunning = true;
        IsWaiting = false;
        BookId = _pending!.BookId;
        Message = "Preparing your chapters…";
        LastError = null;
        WasPaused = false;
        Step = 0;
        TotalSteps = 0;
        _jobCancellation = new CancellationTokenSource();
        Changed?.Invoke(this, EventArgs.Empty);
        RunningTask = RunLoopAsync(apiKey, _jobCancellation);
        return RunningTask;
    }

    public void Pause()
    {
        if (!IsRunning) return;
        if (_pending is not null) _pending = _pending with { ManualPaused = true, NextRetryAt = null };
        Message = "Pausing. Completed batches are already saved…";
        try { _jobCancellation?.Cancel(); } catch (ObjectDisposedException) { }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task ForgetAsync(string bookId)
    {
        if (_pending?.BookId != bookId) return;
        if (IsRunning) throw new QuizStorageException("Pause generation before deleting this book.");
        _pending = null;
        await SavePendingAsync();
        WasPaused = false;
        LastError = null;
        Message = "";
        BookId = null;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnPlatformStop(GenerationStopReason reason)
    {
        if (reason == GenerationStopReason.UserRequested) { Pause(); return; }
        _platformStop = reason;
        try { _attemptCancellation?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task RunLoopAsync(string key, CancellationTokenSource jobCancellation)
    {
        var token = jobCancellation.Token;
        try
        {
            await SavePendingAsync();
            while (_pending is not null)
            {
                token.ThrowIfCancellationRequested();
                await WaitUntilReadyAsync(token);
                token.ThrowIfCancellationRequested();
                var list = await _books.ListAsync(token);
                var book = list.FirstOrDefault(b => b.Id == _pending.BookId)
                    ?? throw new QuizStorageException("The source book is no longer available. Reimport it to continue.");
                var beforeCount = book.GeneratedQuestionCount;
                BookTitle = book.Title;
                _platformStop = null;
                _attemptCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                try
                {
                    IsWaiting = false;
                    Message = "Continuing " + book.Title + "…";
                    Changed?.Invoke(this, EventArgs.Empty);
                    try { await _lifetime.StartAsync(OnPlatformStop); }
                    catch (InvalidOperationException exception) { throw new QuizGenerationException(exception.Message); }
                    _attemptCancellation.Token.ThrowIfCancellationRequested();
                    var progress = new Progress<GenerationProgress>(value =>
                    {
                        if (!IsRunning || token.IsCancellationRequested || IsWaiting) return;
                        Message = value.Message;
                        Step = value.Step;
                        TotalSteps = value.TotalSteps;
                        if (value.DataChanged) SavedDataVersion++;
                        Changed?.Invoke(this, EventArgs.Empty);
                    });
                    await _books.GenerateAsync(book, _pending.ChapterIds, _pending.Target, key,
                        _pending.Options, progress, _attemptCancellation.Token);
                    _pending = null;
                    await SavePendingAsync();
                    Message = "All selected sections are processed. Your questions are saved and ready to practice.";
                    break;
                }
                catch (QuizGenerationException exception) when (exception.IsQuotaExceeded)
                {
                    token.ThrowIfCancellationRequested();
                    var fresh = (await _books.ListAsync(token)).FirstOrDefault(b => b.Id == book.Id);
                    var previousRetries = fresh?.GeneratedQuestionCount > beforeCount ? 0 : _pending!.QuotaRetries;
                    var fallback = previousRetries switch { 0 => TimeSpan.FromMinutes(15), 1 => TimeSpan.FromHours(1), _ => TimeSpan.FromHours(6) };
                    var delay = exception.RetryAfter is { } retry && retry > TimeSpan.Zero ? retry : fallback;
                    if (delay < TimeSpan.FromMinutes(1)) delay = TimeSpan.FromMinutes(1);
                    // Wait in short cancellable intervals, even when Google asks for a very long delay.
                    if (delay > TimeSpan.FromDays(365)) delay = TimeSpan.FromDays(365);
                    _pending = _pending! with
                    {
                        NextRetryAt = _clock.GetUtcNow() + delay,
                        QuotaRetries = Math.Min(100_000, previousRetries + 1),
                        StatusMessage = "Gemini’s quota is reached. Completed questions remain ready to practice.",
                        ManualPaused = false
                    };
                    IsWaiting = true;
                    Message = RetryMessage(_pending);
                    await SavePendingAsync();
                    Changed?.Invoke(this, EventArgs.Empty);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && _platformStop is not null)
                {
                    var delay = _platformStop == GenerationStopReason.PlatformLimit ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(1);
                    _pending = _pending! with
                    {
                        NextRetryAt = _clock.GetUtcNow() + delay,
                        StatusMessage = "The operating system paused background work. Goal will continue when the app is visible and ready.",
                        ManualPaused = false
                    };
                    IsWaiting = true;
                    Message = RetryMessage(_pending);
                    await SavePendingAsync();
                    Changed?.Invoke(this, EventArgs.Empty);
                }
                finally
                {
                    try { await _lifetime.StopAsync(); }
                    catch { /* Notification cleanup must not prevent saved work from being resumed. */ }
                    _attemptCancellation?.Dispose();
                    _attemptCancellation = null;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            WasPaused = true;
            Message = "Paused. Resume when you’re ready; completed batches are saved.";
            if (_pending is not null) _pending = _pending with { ManualPaused = true, NextRetryAt = null };
            await SavePendingQuietlyAsync();
        }
        catch (Exception exception)
        {
            WasPaused = true;
            LastError = exception is QuizGenerationException or QuizStorageException
                ? exception.Message
                : "Generation stopped. Check your connection and free storage, then resume. Completed batches are saved.";
            Message = LastError;
            if (_pending is not null) _pending = _pending with { ManualPaused = true, NextRetryAt = null, StatusMessage = LastError };
            await SavePendingQuietlyAsync();
        }
        finally
        {
            IsRunning = false;
            IsWaiting = false;
            _jobCancellation = null;
            jobCancellation.Dispose();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task WaitUntilReadyAsync(CancellationToken token)
    {
        while (_pending is not null)
        {
            token.ThrowIfCancellationRequested();
            var remaining = _pending.NextRetryAt - _clock.GetUtcNow();
            if (remaining is { } delay && delay > TimeSpan.Zero)
            {
                IsWaiting = true;
                Message = RetryMessage(_pending);
                Changed?.Invoke(this, EventArgs.Empty);
                await Task.Delay(delay > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : delay, _clock, token);
                continue;
            }
            if (!_lifetime.IsAppVisible)
            {
                IsWaiting = true;
                Message = "Ready to continue. Open Goal to restart generation; your saved questions remain available.";
                Changed?.Invoke(this, EventArgs.Empty);
                var visible = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void VisibilityChanged(object? sender, EventArgs args) { if (_lifetime.IsAppVisible) visible.TrySetResult(); }
                _lifetime.VisibilityChanged += VisibilityChanged;
                try
                {
                    if (!_lifetime.IsAppVisible) await visible.Task.WaitAsync(token);
                }
                finally { _lifetime.VisibilityChanged -= VisibilityChanged; }
                continue;
            }
            _pending = _pending with { NextRetryAt = null };
            return;
        }
    }

    private static string RetryMessage(PendingStudyJob pending) =>
        (pending.StatusMessage ?? "Waiting to continue.") + " Next retry: "
        + pending.NextRetryAt?.ToLocalTime().ToString("ddd d MMM, HH:mm") + ". Keep Goal open or reopen it to resume.";

    private async Task SavePendingAsync()
    {
        await _pendingGate.WaitAsync();
        string? temporary = null;
        try
        {
            if (_pending is null)
            {
                File.Delete(_pendingPath);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_pendingPath)!);
            temporary = _pendingPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, true))
            {
                await JsonSerializer.SerializeAsync(stream, _pending, JsonOptions);
                await stream.FlushAsync();
            }
            File.Move(temporary, _pendingPath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new QuizStorageException("The resume plan could not be saved. Free some device storage before generating more questions.");
        }
        finally
        {
            if (temporary is not null) try { File.Delete(temporary); } catch { }
            _pendingGate.Release();
        }
    }

    private async Task SavePendingQuietlyAsync()
    {
        try { await SavePendingAsync(); }
        catch { Message += " The resume plan could not be updated; completed question banks remain saved."; }
    }

    private sealed record PendingStudyJob
    {
        public string BookId { get; init; } = "";
        public List<string> ChapterIds { get; init; } = [];
        public int Target { get; init; }
        public QuizGenerationOptions Options { get; init; } = new();
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset? NextRetryAt { get; init; }
        public bool ManualPaused { get; init; }
        public int QuotaRetries { get; init; }
        public string? StatusMessage { get; init; }
    }
}
