using System.Text.Json;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.Plugin.Claude;

/// <summary>
///     What an Anthropic error says, from an HTTP error body or an <c>error</c> event. Its text could
///     repeat dictated words, so it only helps to recognise the case and must never be shown or logged.
/// </summary>
internal sealed record ClaudeError(string? Type, string? Code, string? Text)
{
    private const string InvalidRequest = "invalid_request_error";

    /// <summary>The account's monthly cap. Unlike a rate limit, it fails until access resumes.</summary>
    public bool IsMonthlyCap => Code == "enforced_spend_limit_reached";

    /// <summary>
    ///     Whether the key belongs to the whole organization (<c>sk-ant-usr-...</c>) instead of a
    ///     workspace. Such a key needs an <c>anthropic-workspace-id</c> header, which TypeWhisper does not send.
    /// </summary>
    public bool IsUnscopedKey => Type == InvalidRequest
        && (TextContains("anthropic-workspace-id") || TextContains("not scoped to a workspace"));

    /// <summary>The HTTP status Anthropic documents for the error, or null for an unknown type.</summary>
    public int? DocumentedStatus => IsMonthlyCap ? 429 : Type switch
    {
        InvalidRequest => 400,
        "authentication_error" => 401,
        "billing_error" => 402,
        "permission_error" => 403,
        "not_found_error" => 404,
        "conflict_error" => 409,
        "request_too_large" => 413,
        "rate_limit_error" => 429,
        "api_error" => 500,
        "timeout_error" => 504,
        "overloaded_error" => 529,
        _ => null,
    };

    public static ClaudeError Parse(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var error = Property(doc.RootElement, "error");
            return new ClaudeError(
                String(error, "type"), String(Property(error, "details"), "error_code"), String(error, "message"));
        }
        catch (JsonException)
        {
            return new ClaudeError(null, null, null);
        }
    }

    /// <summary>The failure kind the app's HTTP helper gives this status.</summary>
    public static PluginRequestFailureKind KindOf(int status) => status switch
    {
        401 => PluginRequestFailureKind.Authentication,
        403 => PluginRequestFailureKind.Permission,
        413 => PluginRequestFailureKind.RequestTooLarge,
        429 => PluginRequestFailureKind.RateLimit,
        >= 500 => PluginRequestFailureKind.ServerError,
        _ => PluginRequestFailureKind.InvalidRequest,
    };

    /// <summary>The key of the text that says what is wrong, or null if only a generic message fits.</summary>
    public string? MessageKey(int httpStatus)
    {
        if (IsMonthlyCap)
            return "Errors.MonthlyCap";

        // Anthropic also uses invalid_request_error for statuses without a type of their own.
        var status = Type == InvalidRequest ? httpStatus : DocumentedStatus ?? httpStatus;
        return status switch
        {
            400 when Type == InvalidRequest && TextContains("credit balance is too low") => "Errors.NoCredit",
            400 when Type == InvalidRequest
                && (TextStartsWith("You have reached your specified API usage limits")
                    || TextStartsWith("You have reached your specified workspace API usage limits"))
                => "Errors.SpendLimit",
            401 => "Settings.ApiKeyRejected",
            402 => "Errors.Billing",
            403 => "Errors.Permission",
            413 => "Errors.TooLong",
            429 => "Errors.RateLimit",
            529 => "Errors.Overloaded",
            >= 500 and <= 599 => "Errors.Server",
            _ => null,
        };
    }

    private bool TextContains(string value) => Text?.Contains(value, StringComparison.OrdinalIgnoreCase) == true;

    private bool TextStartsWith(string value) => Text?.StartsWith(value, StringComparison.OrdinalIgnoreCase) == true;

    private static JsonElement Property(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value) ? value : default;

    private static string? String(JsonElement owner, string name)
    {
        var value = Property(owner, name);
        try
        {
            return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (InvalidOperationException)
        {
            // An unpaired surrogate escape.
            return null;
        }
    }
}
