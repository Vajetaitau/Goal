namespace Goal.Core;

public sealed record QuizGenerationOptions
{
    public string Model { get; init; } = "gemini-3.5-flash-lite";
    public int QuestionCount { get; init; } = 10;
    public string Difficulty { get; init; } = "Medium";
    public string Language { get; init; } = "Auto";
    public int ValidationPasses { get; init; } = 1;
    /// <summary>Prior questions from this section; runtime context, never a saved preference.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> ExcludedQuestionPrompts { get; init; } = [];
}

public sealed record GenerationProgress(string Message, int Step, int TotalSteps, bool DataChanged = false);

public sealed record QuizQuestion
{
    public string Prompt { get; init; } = "";
    public List<string> Options { get; init; } = [];
    public int CorrectAnswerIndex { get; init; }
    public string Explanation { get; init; } = "";
    public List<int> SourcePages { get; init; } = [];
    public string Evidence { get; init; } = "";
}

public sealed record QuizDocument
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Title { get; init; } = "";
    public string SourceFileName { get; init; } = "";
    public string Language { get; init; } = "";
    public string Model { get; init; } = "";
    public string Difficulty { get; init; } = "Medium";
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public int ValidationPasses { get; init; }
    public int DocumentPageCount { get; init; }
    public List<string> Warnings { get; init; } = [];
    public List<QuizQuestion> Questions { get; init; } = [];
    /// <summary>Committed with the questions, so a crash cannot advance the source checkpoint without saving its batch.</summary>
    public List<QuizBatchRecord> GenerationBatches { get; init; } = [];
}

public sealed record QuizBatchRecord(int StartPage, int EndPage, int QuestionCount, DateTimeOffset CompletedAt);

public interface IQuizAiProvider
{
    Task TestConnectionAsync(string apiKey, string model, CancellationToken cancellationToken = default);
    Task<QuizDocument> GenerateAsync(Stream pdf, string fileName, string apiKey,
        QuizGenerationOptions options, IProgress<GenerationProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IApiKeyStore
{
    bool CanPersist { get; }
    string StorageDescription { get; }
    Task<string?> GetAsync();
    Task SaveAsync(string apiKey);
    Task ClearAsync();
}

public interface IQuizRepository
{
    Task<IReadOnlyList<QuizDocument>> ListAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(QuizDocument quiz, CancellationToken cancellationToken = default);
    Task DeleteAsync(string id, CancellationToken cancellationToken = default);
}

public interface ISettingsStore
{
    Task<QuizGenerationOptions> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(QuizGenerationOptions settings, CancellationToken cancellationToken = default);
}

public sealed class SessionApiKeyStore : IApiKeyStore
{
    private string? _apiKey;
    public bool CanPersist => false;
    public string StorageDescription => "The API key is kept only for this app session on this platform.";
    public Task<string?> GetAsync() => Task.FromResult(_apiKey);
    public Task SaveAsync(string apiKey) { _apiKey = GeminiApiKey.Normalize(apiKey); return Task.CompletedTask; }
    public Task ClearAsync() { _apiKey = null; return Task.CompletedTask; }
}

/// <summary>Platform support for a generation job explicitly started by the user.</summary>
public interface IGenerationLifetime
{
    bool IsAppVisible { get; }
    event EventHandler? VisibilityChanged;
    Task StartAsync(Action<GenerationStopReason> requestStop);
    Task StopAsync();
}

public enum GenerationStopReason
{
    UserRequested,
    PlatformLimit,
    Interrupted
}

public sealed class NoopGenerationLifetime : IGenerationLifetime
{
    public bool IsAppVisible => true;
    public event EventHandler? VisibilityChanged { add { } remove { } }
    public Task StartAsync(Action<GenerationStopReason> requestStop) => Task.CompletedTask;
    public Task StopAsync() => Task.CompletedTask;
}
