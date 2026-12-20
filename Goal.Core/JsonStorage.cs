using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Goal.Core;

internal static class JsonStorage
{
    internal const int MaximumQuizBytes = 64_000_000;
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        MaxDepth = 32,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                type =>
                {
                    // A missing answer index must never silently become answer zero in a saved file.
                    if (type.Type == typeof(QuizQuestion))
                        foreach (var property in type.Properties) property.IsRequired = true;
                }
            }
        }
    };
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    internal static SemaphoreSlim Gate(string path) => Gates.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));

    internal static async Task<T?> ReadAsync<T>(string path, long limit, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, true);
        if (stream.Length > limit) throw new InvalidDataException("Stored data exceeds its size limit.");
        return await JsonSerializer.DeserializeAsync<T>(stream, Options, token).ConfigureAwait(false);
    }

    internal static async Task WriteAsync<T>(string path, T value, CancellationToken token)
    {
        var parent = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(parent);
        var temporary = Path.Combine(parent, ".goal-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, true))
            {
                await JsonSerializer.SerializeAsync(stream, value, Options, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                if (stream.Length > MaximumQuizBytes) throw new InvalidDataException("Stored data exceeds its size limit.");
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal static bool IsSymbolicLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}

public sealed class JsonQuizRepository : IQuizRepository
{
    private readonly string _directory;
    private readonly SemaphoreSlim _gate;
    public int SkippedFileCount { get; private set; }

    public JsonQuizRepository(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _gate = JsonStorage.Gate(_directory);
    }

    public async Task<IReadOnlyList<QuizDocument>> ListAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SkippedFileCount = 0;
            if (!Directory.Exists(_directory)) return [];
            var quizzes = new List<QuizDocument>();
            foreach (var path in Directory.EnumerateFiles(_directory, "*.json", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!QuizValidator.IsValidId(Path.GetFileNameWithoutExtension(path))) continue;
                try
                {
                    if (JsonStorage.IsSymbolicLink(path)) throw new InvalidDataException();
                    var quiz = await JsonStorage.ReadAsync<QuizDocument>(path, JsonStorage.MaximumQuizBytes, cancellationToken).ConfigureAwait(false);
                    if (quiz is null || !string.Equals(quiz.Id, Path.GetFileNameWithoutExtension(path), StringComparison.Ordinal))
                        throw new InvalidDataException();
                    QuizValidator.Validate(quiz);
                    quizzes.Add(quiz);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or QuizGenerationException or NotSupportedException)
                {
                    SkippedFileCount++;
                }
            }
            return quizzes.OrderByDescending(q => q.CreatedAt).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new QuizStorageException("Saved quizzes could not be opened. Check your device storage and try again.");
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(QuizDocument quiz, CancellationToken cancellationToken = default)
    {
        QuizValidator.Validate(quiz);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = Path.Combine(_directory, quiz.Id + ".json");
            if (File.Exists(path) && JsonStorage.IsSymbolicLink(path))
                throw new QuizStorageException("This quiz could not be saved because its storage entry is invalid.");
            await JsonStorage.WriteAsync(path, quiz, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            throw new QuizStorageException("The quiz could not be saved. Free some device storage and try again.");
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!QuizValidator.IsValidId(id)) throw new QuizStorageException("This quiz has an invalid identifier and could not be deleted.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            File.Delete(Path.Combine(_directory, id + ".json"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new QuizStorageException("The quiz could not be deleted. Check your device storage and try again.");
        }
        finally { _gate.Release(); }
    }
}

public sealed class JsonSettingsStore : ISettingsStore
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate;
    public bool RecoveredInvalidSettings { get; private set; }

    public JsonSettingsStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _path = Path.GetFullPath(filePath);
        _gate = JsonStorage.Gate(_path);
    }

    public async Task<QuizGenerationOptions> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RecoveredInvalidSettings = false;
            if (!File.Exists(_path)) return new();
            if (JsonStorage.IsSymbolicLink(_path)) throw new InvalidDataException();
            var result = await JsonStorage.ReadAsync<QuizGenerationOptions>(_path, 8192, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException();
            QuizValidator.ValidateOptions(result);
            return result;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or QuizGenerationException or NotSupportedException)
        {
            RecoveredInvalidSettings = true;
            return new();
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(QuizGenerationOptions settings, CancellationToken cancellationToken = default)
    {
        QuizValidator.ValidateOptions(settings);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(_path) && JsonStorage.IsSymbolicLink(_path))
                throw new QuizStorageException("Settings could not be saved because their storage entry is invalid.");
            await JsonStorage.WriteAsync(_path, settings, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            throw new QuizStorageException("Settings could not be saved. Check your device storage and try again.");
        }
        finally { _gate.Release(); }
    }
}
