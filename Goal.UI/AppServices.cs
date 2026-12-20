using Goal.Core;

namespace Goal.UI;

/// <summary>Platform startup supplies the key vault; the shared app owns no platform secrets.</summary>
public static class AppServices
{
    public static string DataDirectory { get; private set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Goal");
    public static IApiKeyStore ApiKeyStore { get; private set; } = new SessionApiKeyStore();
    public static IQuizRepository QuizRepository { get; private set; } = new JsonQuizRepository(Path.Combine(DataDirectory, "quizzes"));
    public static ISettingsStore SettingsStore { get; private set; } = new JsonSettingsStore(Path.Combine(DataDirectory, "settings.json"));
    public static IQuizAiProvider AiProvider { get; private set; } = new GeminiQuizProvider();
    public static IGenerationLifetime GenerationLifetime { get; private set; } = new NoopGenerationLifetime();
    public static BookStudyService Books { get; private set; } = new(DataDirectory, AiProvider, QuizRepository);
    public static StudyGenerationCoordinator Generation { get; private set; } = new(Books, GenerationLifetime, ApiKeyStore, DataDirectory);

    public static void Configure(IApiKeyStore keyStore, string dataDirectory, IGenerationLifetime? generationLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(keyStore);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        DataDirectory = Path.GetFullPath(dataDirectory);
        ApiKeyStore = keyStore;
        QuizRepository = new JsonQuizRepository(Path.Combine(DataDirectory, "quizzes"));
        SettingsStore = new JsonSettingsStore(Path.Combine(DataDirectory, "settings.json"));
        GenerationLifetime = generationLifetime ?? new NoopGenerationLifetime();
        Books = new BookStudyService(DataDirectory, AiProvider, QuizRepository);
        Generation = new StudyGenerationCoordinator(Books, GenerationLifetime, ApiKeyStore, DataDirectory);
    }
}
