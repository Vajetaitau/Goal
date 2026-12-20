using System.Text;

namespace Goal.Core;

/// <summary>Messages from this exception are deliberately safe to display to the user.</summary>
public sealed class QuizGenerationException(string message, bool isQuotaExceeded = false, bool isTransient = false, TimeSpan? retryAfter = null) : Exception(message)
{
    public bool IsQuotaExceeded { get; } = isQuotaExceeded;
    public bool IsTransient { get; } = isTransient;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>Messages from this exception never contain file contents, keys, or private paths.</summary>
public sealed class QuizStorageException(string message) : Exception(message);

/// <summary>Readable covers, contents pages and other sections with no substantive study facts.</summary>
public sealed class NoStudyMaterialException() : Exception("This section is readable but contains no study material.");

/// <summary>Deterministic shape checks; AI review is still needed for factual correctness.</summary>
public static class QuizValidator
{
    public const long MaxPdfBytes = 50_000_000;
    public const int MaxQuestions = 30;
    public const int MaxSavedQuestions = 10_000;
    public const int MaxSavedDocumentPages = 20_000;

    public static void ValidateOptions(QuizGenerationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.QuestionCount is < 1 or > MaxQuestions)
            throw new QuizGenerationException("Choose between 1 and 30 questions.");
        if (options.ValidationPasses is < 1 or > 3)
            throw new QuizGenerationException("Choose between 1 and 3 AI review passes.");
        if (options.Difficulty is not ("Easy" or "Medium" or "Hard"))
            throw new QuizGenerationException("Choose Easy, Medium, or Hard difficulty.");
        ValidateModel(options.Model);
        if (!IsText(options.Language, 1, 80))
            throw new QuizGenerationException("Enter a language name, or choose Auto.");
    }

    public static void Validate(QuizDocument quiz)
    {
        ArgumentNullException.ThrowIfNull(quiz);
        if (!IsValidId(quiz.Id))
            throw new QuizGenerationException("The quiz has an invalid identifier.");
        if (!IsText(quiz.Title, 1, 250) || !IsText(quiz.SourceFileName, 1, 250)
            || !IsText(quiz.Language, 1, 80))
            throw new QuizGenerationException("The quiz is missing its title, source, or language.");
        ValidateModel(quiz.Model);
        if (quiz.Difficulty is not ("Easy" or "Medium" or "Hard") || quiz.ValidationPasses is < 1 or > 3)
            throw new QuizGenerationException("The quiz has invalid generation settings.");
        if (quiz.DocumentPageCount is < 1 or > MaxSavedDocumentPages)
            throw new QuizGenerationException("The saved source document has an invalid page count.");
        if (quiz.Questions is null || quiz.Questions.Count is < 1 or > MaxSavedQuestions)
            throw new QuizGenerationException("Gemini did not return a usable quiz. Try a clearer PDF or fewer questions.");
        if (quiz.Warnings is null || quiz.Warnings.Count > 20 || quiz.Warnings.Any(x => !IsText(x, 1, 600)))
            throw new QuizGenerationException("The quiz contains invalid review notes.");
        if (quiz.GenerationBatches is null || quiz.GenerationBatches.Count > 20_000
            || quiz.GenerationBatches.Any(b => b is null || b.StartPage < 1 || b.EndPage < b.StartPage || b.EndPage > quiz.DocumentPageCount || b.QuestionCount is < 0 or > MaxQuestions))
            throw new QuizGenerationException("The saved quiz has an invalid source checkpoint.");

        var prompts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var question in quiz.Questions)
        {
            if (question is null || !IsText(question.Prompt, 1, 1500)
                || !IsText(question.Explanation, 1, 3000) || !IsText(question.Evidence, 1, 1200))
                throw new QuizGenerationException("Gemini returned a question without a complete explanation or source evidence. Please try again.");
            if (!prompts.Add(NormalizeForComparison(question.Prompt)))
                throw new QuizGenerationException("Gemini returned duplicate questions. Please try again.");
            if (question.Options is null || question.Options.Count != 4
                || question.Options.Any(x => !IsText(x, 1, 1000))
                || question.Options.Select(NormalizeForComparison).Distinct(StringComparer.Ordinal).Count() != 4
                || question.CorrectAnswerIndex is < 0 or > 3)
                throw new QuizGenerationException("Gemini returned invalid answer choices. Every question needs four distinct answers and one correct answer.");
            if (question.SourcePages is null || question.SourcePages.Count is < 1 or > 20
                || question.SourcePages.Any(p => p < 1 || p > quiz.DocumentPageCount)
                || question.SourcePages.Distinct().Count() != question.SourcePages.Count)
                throw new QuizGenerationException("Gemini returned source pages outside this PDF. Please try again.");
        }
    }

    internal static void ValidateModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model) || model.Length > 100 || !model.StartsWith("gemini-", StringComparison.Ordinal)
            || model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '.' and not '_'))
            throw new QuizGenerationException("Enter a valid Gemini model ID, such as gemini-3.5-flash-lite.");
    }

    internal static bool IsValidId(string? id) => id is { Length: 32 }
        && Guid.TryParseExact(id, "N", out _) && id.All(c => char.IsAsciiHexDigit(c));

    internal static bool IsText(string? value, int minLength, int maxLength) => value is not null
        && value.Trim().Length >= minLength && value.Length <= maxLength
        && !value.Any(c => char.IsControl(c) && c is not '\n' and not '\r' and not '\t');

    internal static string NormalizeForComparison(string text)
    {
        var builder = new StringBuilder();
        var pendingSpace = false;
        foreach (var c in text.Trim().Normalize(NormalizationForm.FormKC))
        {
            if (char.IsWhiteSpace(c)) { pendingSpace = builder.Length > 0; continue; }
            if (pendingSpace) builder.Append(' ');
            pendingSpace = false;
            builder.Append(char.ToUpperInvariant(c));
        }
        // Keep operators, signs, and units: 1 mg, -1 mg, x+y, and x-y are different answers.
        return builder.ToString().TrimEnd('.', '!', '?');
    }
}
