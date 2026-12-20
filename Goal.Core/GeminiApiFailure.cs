using System.Net;
using System.Text.Json;

namespace Goal.Core;

/// <summary>Converts a bounded Google error response into an actionable, privacy-safe exception.</summary>
public static class GeminiApiFailure
{
    private static readonly HashSet<string> Statuses = new(StringComparer.Ordinal)
    {
        "CANCELLED", "UNKNOWN", "INVALID_ARGUMENT", "DEADLINE_EXCEEDED", "NOT_FOUND",
        "ALREADY_EXISTS", "PERMISSION_DENIED", "RESOURCE_EXHAUSTED", "FAILED_PRECONDITION",
        "ABORTED", "OUT_OF_RANGE", "UNIMPLEMENTED", "INTERNAL", "UNAVAILABLE", "DATA_LOSS", "UNAUTHENTICATED"
    };

    // Display only recognized identifiers. A syntactically valid arbitrary string could still
    // contain private text, so unknown reasons and all provider metadata remain undisplayed.
    private static readonly HashSet<string> Reasons = new(StringComparer.Ordinal)
    {
        "API_KEY_INVALID", "API_KEY_EXPIRED", "API_KEY_NOT_FOUND", "API_KEY_REVOKED",
        "API_KEY_SERVICE_BLOCKED", "API_KEY_HTTP_REFERRER_BLOCKED", "API_KEY_IP_ADDRESS_BLOCKED",
        "API_KEY_ANDROID_APP_BLOCKED", "API_KEY_IOS_APP_BLOCKED", "API_KEY_UNAUTHORIZED",
        "ACCESS_TOKEN_TYPE_UNSUPPORTED", "ACCESS_TOKEN_EXPIRED", "ACCESS_TOKEN_INVALID",
        "ACCESS_TOKEN_SCOPE_INSUFFICIENT", "CREDENTIALS_MISSING", "IAM_PERMISSION_DENIED",
        "SERVICE_DISABLED", "BILLING_DISABLED", "BILLING_NOT_ACTIVE", "CONSUMER_INVALID",
        "CONSUMER_SUSPENDED", "PROJECT_INVALID", "PROJECT_DISABLED", "PROJECT_DELETED",
        "USER_PROJECT_DENIED", "SECURITY_POLICY_VIOLATED", "LOCATION_POLICY_VIOLATED",
        "FREE_TIER_UNAVAILABLE", "REGION_NOT_SUPPORTED", "QUOTA_EXCEEDED", "RATE_LIMIT_EXCEEDED",
        "RESOURCE_EXHAUSTED", "RESPONSE_SCHEMA_TOO_COMPLEX", "INVALID_JSON_SCHEMA",
        "INVALID_REQUEST", "MODEL_NOT_SUPPORTED", "MODEL_NOT_FOUND", "FILE_NOT_FOUND",
        "FILE_NOT_ACTIVE", "FILE_PROCESSING_FAILED", "INVALID_PDF", "PDF_TOO_LARGE", "PDF_EMPTY"
    };

    /// <summary>
    /// The caller bounds its HTTP read to 16 KiB. No response message, body, resource identifier,
    /// or metadata is copied into the exception; raw message phrases select fixed explanations.
    /// </summary>
    public static QuizGenerationException Create(HttpStatusCode status, TimeSpan? retryAfter,
        string stage, string? errorBody)
    {
        var operation = stage switch
        {
            "model access" or "upload start" or "upload bytes" or "file processing"
                or "document analysis" or "question draft" or "review" or "file cleanup" => stage,
            _ => "request"
        };
        var details = Parse(errorBody);
        var code = (int)status;
        var diagnostic = $"HTTP {code}";
        if (details.Status is not null) diagnostic += $"; {details.Status}";
        if (details.Reason is not null) diagnostic += $"; {details.Reason}";
        var message = $"Gemini {operation} failed ({diagnostic}). {Explain(code, operation, details)}";

        // Preserve the transport's existing retry semantics: only HTTP 429 pauses for quota;
        // HTTP 5xx is transient; a body cannot override the actual HTTP status or Retry-After.
        return new QuizGenerationException(message, isQuotaExceeded: code == 429,
            isTransient: code == 429 || code >= 500, retryAfter: code == 429 ? retryAfter : null);
    }

    private static ErrorDetails Parse(string? body)
    {
        if (string.IsNullOrEmpty(body) || body.Length > 16_384) return new(null, null, "");
        try
        {
            using var json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("error", out var error)
                || error.ValueKind != JsonValueKind.Object) return new(null, null, "");
            var status = StringProperty(error, "status");
            if (status is null || !Statuses.Contains(status)) status = null;
            string? reason = null;
            if (error.TryGetProperty("details", out var entries) && entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in entries.EnumerateArray().Take(8))
                {
                    if (item.ValueKind != JsonValueKind.Object
                        || StringProperty(item, "@type") != "type.googleapis.com/google.rpc.ErrorInfo") continue;
                    var candidate = StringProperty(item, "reason");
                    if (candidate is not null && Reasons.Contains(candidate))
                    {
                        reason = candidate;
                        break;
                    }
                }
            }
            return new(status, reason, StringProperty(error, "message") ?? "");
        }
        catch (JsonException)
        {
            return new(null, null, "");
        }
    }

    private static string? StringProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Explain(int code, string stage, ErrorDetails error)
    {
        var text = error.Message;
        var reason = error.Reason;
        if (code == 429)
            return "Your Gemini quota or rate limit has been reached. Wait for the quota to reset, or reduce questions and review passes. The app will not switch models or enable billing.";
        if (code >= 500) return "Gemini is temporarily unavailable. Please try again later.";
        if (code == 413 || reason == "PDF_TOO_LARGE")
            return "The PDF exceeds Google's upload limits. Choose a smaller chapter or section.";

        if (reason == "FILE_NOT_ACTIVE" || Has(text, "not in an active state", "not in active state", "file is not active", "file is still processing"))
            return "Google has not finished processing the uploaded PDF. Wait briefly and try the section again.";
        if (reason is "FILE_NOT_FOUND" || (code == 404 && (stage is "file processing" or "file cleanup" or "upload bytes" || Has(text, "file"))))
            return "The temporary Google PDF is no longer available. Try the section again to upload a fresh copy.";
        if (code == 404 || reason == "MODEL_NOT_FOUND")
            return "The selected model or uploaded PDF is no longer available. Check the model ID and try again.";

        if (reason is "INVALID_PDF" or "PDF_EMPTY" or "FILE_PROCESSING_FAILED"
            || Has(text, "document has no pages", "pdf has no pages", "document is empty", "pdf is empty", "empty pdf", "invalid pdf",
                "invalid document", "failed to read the document", "unable to read the document",
                "password-protected", "password protected", "encrypted pdf", "corrupted pdf"))
            return "Google could not read this PDF, or it contains no usable pages. Choose an unencrypted, readable PDF or re-export the affected section.";

        if (reason == "RESPONSE_SCHEMA_TOO_COMPLEX"
            || (Has(text, "schema") && Has(text, "too complex", "complexity", "too many states", "state space", "state limit", "too deeply nested", "maximum allowed nesting depth")))
            return "Google rejected the complexity of the requested answer format. Update the app to use the simplified response schema.";
        if (reason is "INVALID_JSON_SCHEMA" or "MODEL_NOT_SUPPORTED" or "INVALID_REQUEST"
            || Has(text, "invalid json payload", "unknown name", "cannot find field", "unrecognized field",
                "unsupported field", "unsupported parameter", "unknown parameter", "model does not support",
                "model only supports", "unsupported mime type")
            || (Has(text, "not supported", "unsupported") && Has(text, "schema", "structured output", "pdf", "document", "response_mime", "responsemime", "system_instruction")))
            return "Google rejected a request field or a feature required for PDF quizzes. Check that the selected model supports PDF input and structured JSON output, and use the latest app version.";

        if (reason == "SERVICE_DISABLED" || Has(text, "api has not been used", "service is disabled", "api is disabled"))
            return "The Generative Language API is disabled for this key's Google Cloud project. Enable that API for the project, or use a key from a project where it is enabled.";
        if (reason is "REGION_NOT_SUPPORTED" or "LOCATION_POLICY_VIOLATED" or "FREE_TIER_UNAVAILABLE"
            || Has(text, "user location is not supported", "location is not supported", "region is not supported", "free tier is not available", "free tier is unavailable"))
            return "Google says this project or location is not eligible for the requested Gemini access. Check current regional and free-tier eligibility in AI Studio. The app will not enable billing.";
        if (reason is "BILLING_DISABLED" or "BILLING_NOT_ACTIVE" || Has(text, "billing", "prepay", "credits depleted"))
            return "Google requires a billing or account prerequisite for this project's request. Check the project's free-tier eligibility and account status in AI Studio. The app will not enable billing.";
        if (reason is "API_KEY_SERVICE_BLOCKED" or "API_KEY_HTTP_REFERRER_BLOCKED" or "API_KEY_IP_ADDRESS_BLOCKED"
            or "API_KEY_ANDROID_APP_BLOCKED" or "API_KEY_IOS_APP_BLOCKED")
            return "Google rejected this API key's service, application, or network restrictions. Check the key's restrictions and Gemini API access in its Google Cloud project.";
        if (code is 401 or 403 || reason is "API_KEY_INVALID" or "API_KEY_EXPIRED" or "API_KEY_NOT_FOUND"
            or "API_KEY_REVOKED" or "API_KEY_UNAUTHORIZED" or "ACCESS_TOKEN_TYPE_UNSUPPORTED"
            or "ACCESS_TOKEN_EXPIRED" or "ACCESS_TOKEN_INVALID" or "CREDENTIALS_MISSING"
            || Has(text, "api key not valid", "invalid api key", "api key is invalid", "api key expired", "api key not found", "unauthenticated"))
            return "Google rejected the API key or this project's access. If the key is new, wait one minute and try again; otherwise check the key's status, permissions, and restrictions in AI Studio.";
        if (error.Status == "FAILED_PRECONDITION" || reason is "CONSUMER_INVALID" or "CONSUMER_SUSPENDED"
            or "PROJECT_INVALID" or "PROJECT_DISABLED" or "PROJECT_DELETED" or "USER_PROJECT_DENIED")
            return "Google requires a project or account prerequisite before this request can run. Check the project's access and free-tier eligibility in AI Studio. The app will not enable billing.";
        if (code == 400)
            return "Google rejected the request. Check the selected model's PDF and structured-output support and the PDF's validity. The diagnostic codes above identify the failing operation.";
        return "Google could not complete this request. Check your Gemini project settings and try again.";
    }

    private static bool Has(string text, params string[] phrases) =>
        phrases.Any(phrase => text.Contains(phrase, StringComparison.OrdinalIgnoreCase));

    private sealed record ErrorDetails(string? Status, string? Reason, string Message);
}
