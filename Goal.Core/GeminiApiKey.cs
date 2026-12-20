namespace Goal.Core;

/// <summary>
/// Input hygiene for an opaque Google credential, not an authentication check.
/// Both standard keys and authorization keys (including AQ. keys) use the same header.
/// </summary>
public static class GeminiApiKey
{
    // An app storage/header bound, not an assumption about Google's token format.
    // Accepted ASCII characters occupy one byte in all platform stores.
    public const int MaximumLength = 4096;

    public static string Normalize(string? input)
    {
        var key = input?.Trim() ?? "";
        if (key.Length == 0)
            throw new QuizGenerationException("Paste your Gemini API key in Settings, then save it.");
        if (key.Length > MaximumLength)
            throw new QuizGenerationException("The pasted value is too long. Use the Copy button for your API key in Google AI Studio and paste only the key.");
        if (key.Any(char.IsWhiteSpace))
            throw new QuizGenerationException("The pasted key contains spaces or line breaks. Copy the full key with Google AI Studio’s Copy button, then paste it again.");
        if (key.Any(c => c < '!' || c > '~'))
            throw new QuizGenerationException("The pasted key contains an invisible or unsupported character. Copy the full key directly from Google AI Studio and paste it again.");
        return key;
    }
}
