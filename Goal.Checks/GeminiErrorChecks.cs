using System.Net;
using System.Text.Json;
using Goal.Core;

namespace Goal.Checks;

/// <summary>Focused offline checks for provider diagnostics; no HTTP calls or real credentials.</summary>
public static class GeminiErrorChecks
{
    public static Task RunAsync()
    {
        const string privateText = "PRIVATE_PDF_EXCERPT_NEVER_DISPLAY";
        const string syntheticKey = "AQ.synthetic-error-check.not-a-real-key";
        var error = GeminiApiFailure.Create(HttpStatusCode.BadRequest, null, "document analysis",
            Body("INVALID_ARGUMENT", "API_KEY_INVALID", $"API key not valid: {syntheticKey}; {privateText}"));
        Check.True(error.Message.Contains("document analysis", StringComparison.Ordinal));
        Check.True(error.Message.Contains("HTTP 400; INVALID_ARGUMENT; API_KEY_INVALID", StringComparison.Ordinal));
        Check.False(error.Message.Contains(privateText, StringComparison.Ordinal));
        Check.False(error.Message.Contains(syntheticKey, StringComparison.Ordinal));
        Check.False(error.IsQuotaExceeded);
        Check.False(error.IsTransient);

        var schema = GeminiApiFailure.Create(HttpStatusCode.BadRequest, null, "question draft",
            Body("INVALID_ARGUMENT", null, $"Response schema is too complex: {privateText}"));
        Check.True(schema.Message.Contains("simplified response schema", StringComparison.Ordinal));
        Check.False(schema.Message.Contains(privateText, StringComparison.Ordinal));

        foreach (var (message, expected) in new[]
        {
            ("Invalid JSON payload received. Unknown name privateField", "request field"),
            ("The document has no pages", "no usable pages"),
            ("The file is not in an ACTIVE state", "not finished processing"),
            ("Free tier is not available in your country", "regional and free-tier"),
            ("Billing is disabled for this project", "billing or account prerequisite")
        })
        {
            var classified = GeminiApiFailure.Create(HttpStatusCode.BadRequest, null, "review",
                Body("INVALID_ARGUMENT", null, message));
            Check.True(classified.Message.Contains(expected, StringComparison.Ordinal), "Known provider failures select actionable fixed explanations.");
        }

        var quota = GeminiApiFailure.Create(HttpStatusCode.TooManyRequests, TimeSpan.FromDays(2), "upload start",
            Body("RESOURCE_EXHAUSTED", "QUOTA_EXCEEDED", privateText));
        Check.True(quota.IsQuotaExceeded);
        Check.True(quota.IsTransient);
        Check.Equal<TimeSpan?>(TimeSpan.FromDays(2), quota.RetryAfter);
        var unavailable = GeminiApiFailure.Create(HttpStatusCode.ServiceUnavailable, TimeSpan.FromDays(2), "upload bytes", null);
        Check.False(unavailable.IsQuotaExceeded);
        Check.True(unavailable.IsTransient);
        Check.Equal<TimeSpan?>(null, unavailable.RetryAfter);
        var misleadingBody = GeminiApiFailure.Create(HttpStatusCode.BadRequest, TimeSpan.FromDays(2), "review",
            Body("RESOURCE_EXHAUSTED", "QUOTA_EXCEEDED", privateText));
        Check.False(misleadingBody.IsQuotaExceeded);
        Check.False(misleadingBody.IsTransient);
        Check.Equal<TimeSpan?>(null, misleadingBody.RetryAfter);

        foreach (var body in new string?[]
        {
            null, "", "<html>" + privateText, "[]", "{\"error\":null}",
            Body(privateText, privateText, syntheticKey), new string('x', 20_000),
            new string('[', 30) + "0" + new string(']', 30),
            "{\"error\":{\"status\":5,\"message\":{},\"details\":\"private\"}}"
        })
        {
            var safe = GeminiApiFailure.Create(HttpStatusCode.BadRequest, null, privateText, body);
            Check.True(safe.Message.Contains("request failed (HTTP 400", StringComparison.Ordinal));
            Check.False(safe.Message.Contains(privateText, StringComparison.Ordinal));
            Check.False(safe.Message.Contains(syntheticKey, StringComparison.Ordinal));
        }

        var missing = GeminiApiFailure.Create(HttpStatusCode.NotFound, null, "file processing", null);
        Check.True(missing.Message.Contains("upload a fresh copy", StringComparison.Ordinal));
        var forbidden = GeminiApiFailure.Create(HttpStatusCode.Forbidden, null, "model access", null);
        Check.True(forbidden.Message.Contains("API key", StringComparison.Ordinal));
        Check.False(forbidden.IsTransient);
        Console.WriteLine("PASS: Gemini errors expose safe operation/status/reason codes; private text stays hidden; schema/PDF/access causes are actionable; HTTP retry semantics are preserved.");
        return Task.CompletedTask;
    }

    private static string Body(string status, string? reason, string message) => JsonSerializer.Serialize(new
    {
        error = new
        {
            status,
            message,
            details = reason is null ? Array.Empty<object>() : new object[]
            {
                new Dictionary<string, object?>
                {
                    ["@type"] = "type.googleapis.com/google.rpc.ErrorInfo",
                    ["reason"] = reason,
                    ["metadata"] = new { privateContent = "PRIVATE_PDF_EXCERPT_NEVER_DISPLAY" }
                }
            }
        }
    });
}
