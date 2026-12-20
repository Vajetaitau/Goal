using Goal.Core;
using Goal.UI;

internal static class SchedulerChecks
{
    private const string Key = "fake-scheduler-key-not-a-real-secret";
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "goal-scheduler-" + Guid.NewGuid().ToString("N"));
        var restoredDirectory = directory + "-restarted";
        Directory.CreateDirectory(directory);
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var provider = new QuotaProvider();
        var lifetime = new VisibleLifetime();
        var keyStore = new SessionApiKeyStore();
        await keyStore.SaveAsync(Key);
        var repository = new JsonQuizRepository(Path.Combine(directory, "quizzes"));
        var books = new BookStudyService(directory, provider, repository);
        var coordinator = new StudyGenerationCoordinator(books, lifetime, keyStore, directory, clock);
        StudyGenerationCoordinator? restored = null;
        try
        {
            var book = await books.ImportAsync(new MemoryStream(BookChecks.CreatePdf(1, false)), "Small book.pdf");
            _ = coordinator.StartAsync(book, book.Chapters.Select(c => c.Id).ToArray(), 1, Key, new() { QuestionCount = 1 });
            await Until(() => coordinator.IsWaiting && coordinator.NextRetryAt.HasValue && lifetime.Stops >= 1);
            Require(coordinator.NextRetryAt == clock.GetUtcNow().AddDays(1), "Honor a full-day Retry-After.");
            var pending = Path.Combine(directory, "pending-generation.json");
            Require(!File.ReadAllText(pending).Contains(Key, StringComparison.Ordinal), "The persisted plan must not contain the API key.");
            Require(coordinator.IsRunning && coordinator.LastError is null, "Quota exhaustion waits rather than ending the job.");

            clock.Advance(TimeSpan.FromDays(1));
            await Until(() => provider.Calls == 2 && coordinator.IsWaiting && lifetime.Stops >= 2);
            Require(coordinator.NextRetryAt == clock.GetUtcNow().AddDays(1), "A second day of quota exhaustion is scheduled again.");
            CopyTree(directory, restoredDirectory); // Simulate process death at this committed checkpoint.
            coordinator.Pause();
            await coordinator.RunningTask.WaitAsync(TimeSpan.FromSeconds(10));

            var restoredRepository = new JsonQuizRepository(Path.Combine(restoredDirectory, "quizzes"));
            var restoredBooks = new BookStudyService(restoredDirectory, provider, restoredRepository);
            var restoredLifetime = new VisibleLifetime { Visible = false };
            restored = new StudyGenerationCoordinator(restoredBooks, restoredLifetime, keyStore, restoredDirectory, clock);
            await restored.RestorePendingAsync();
            await Until(() => restored.IsWaiting);
            Require(provider.Calls == 2, "Restart respects the saved next-day retry time.");
            clock.Advance(TimeSpan.FromDays(1));
            await Until(() => restored.IsWaiting && restored.Message.Contains("Open Goal", StringComparison.Ordinal));
            Require(provider.Calls == 2, "Do not start a fresh platform task while the app is hidden.");
            restoredLifetime.SetVisible(true);
            await restored.RunningTask.WaitAsync(TimeSpan.FromSeconds(15));
            Require(provider.Calls == 3 && !restored.HasPendingJob && !restored.WasPaused, "Reopening resumes and finishes after multiple days.");
            Require((await restoredRepository.ListAsync()).Single().Questions.Count == 1, "A recovered job saves playable questions.");
            Require(!File.Exists(Path.Combine(restoredDirectory, "pending-generation.json")), "A completed job removes its pending plan.");
            Console.WriteLine("PASS: multi-day quota retries, credential-free persistent queue, process restart, foreground gating, completion cleanup.");
        }
        finally
        {
            coordinator.Pause();
            restored?.Pause();
            await coordinator.RunningTask;
            if (restored is not null) await restored.RunningTask;
            Directory.Delete(directory, true);
            if (Directory.Exists(restoredDirectory)) Directory.Delete(restoredDirectory, true);
        }
    }

    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static async Task Until(Func<bool> predicate)
    {
        var end = DateTime.UtcNow.AddSeconds(15);
        while (!predicate())
        {
            if (DateTime.UtcNow > end) throw new TimeoutException("Scheduler did not reach the expected state.");
            await Task.Delay(10);
        }
    }
    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (var child in Directory.GetDirectories(source)) CopyTree(child, Path.Combine(destination, Path.GetFileName(child)));
    }
    private sealed class QuotaProvider : IQuizAiProvider
    {
        public int Calls;
        public Task TestConnectionAsync(string apiKey, string model, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<QuizDocument> GenerateAsync(Stream pdf, string filename, string key, QuizGenerationOptions options,
            IProgress<GenerationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            if (++Calls <= 2) throw new QuizGenerationException("Quota reached", true, retryAfter: TimeSpan.FromDays(1));
            return Task.FromResult(new QuizDocument
            {
                Title = "Recovered quiz", SourceFileName = filename, Model = options.Model, Language = "English", ValidationPasses = 1, DocumentPageCount = 1,
                Questions = [new() { Prompt = "Which answer follows?", Options = ["A", "B", "C", "D"], CorrectAnswerIndex = 0,
                    Explanation = "The source states A.", Evidence = "Source evidence", SourcePages = [1] }]
            });
        }
    }
    private sealed class VisibleLifetime : IGenerationLifetime
    {
        public bool Visible = true;
        public int Starts;
        public int Stops;
        public bool IsAppVisible => Visible;
        public event EventHandler? VisibilityChanged;
        public Task StartAsync(Action<GenerationStopReason> requestStop) { Starts++; return Task.CompletedTask; }
        public Task StopAsync() { Stops++; return Task.CompletedTask; }
        public void SetVisible(bool value) { Visible = value; VisibilityChanged?.Invoke(this, EventArgs.Empty); }
    }
    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() { lock (_gate) return _now; }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                var timer = new ManualTimer(this, callback, state, dueTime, period);
                _timers.Add(timer);
                return timer;
            }
        }
        public void Advance(TimeSpan amount)
        {
            List<ManualTimer> due;
            lock (_gate)
            {
                _now += amount;
                due = _timers.Where(t => !t.Disposed && t.Due <= _now).ToList();
                foreach (var timer in due) timer.Due = DateTimeOffset.MaxValue;
            }
            foreach (var timer in due) timer.Callback(timer.State);
        }
        private sealed class ManualTimer : ITimer
        {
            private readonly ManualClock _clock;
            public readonly TimerCallback Callback;
            public readonly object? State;
            public DateTimeOffset Due;
            public bool Disposed;
            public ManualTimer(ManualClock clock, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            { _clock = clock; Callback = callback; State = state; Change(dueTime, period); }
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_clock._gate) { Due = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : _clock._now + dueTime; return !Disposed; }
            }
            public void Dispose() { lock (_clock._gate) Disposed = true; }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
