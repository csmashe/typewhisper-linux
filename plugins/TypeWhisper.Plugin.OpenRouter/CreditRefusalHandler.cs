using System.Net;
using System.Text.Json;

namespace TypeWhisper.Plugin.OpenRouter;

/// <summary>
///     Forwards one request to the plugin's client and notes why a 402 came back. The shared chat
///     helper keeps only the message, and the reason is in the error's metadata.
/// </summary>
internal sealed class CreditRefusalHandler(HttpClient client) : HttpMessageHandler
{
    /// <summary>The key's own spending limit is used up, which no smaller request can fix.</summary>
    public bool KeyLimitReached { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        // A request can be sent only once, and the outer client has already marked this one.
        var forwarded = new HttpRequestMessage(request.Method, request.RequestUri) { Content = request.Content };
        foreach (var (name, values) in request.Headers)
            forwarded.Headers.TryAddWithoutValidation(name, values);

        var response = await client.SendAsync(
            forwarded, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        try
        {
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                KeyLimitReached = IsKeyLimit(await response.Content.ReadAsStringAsync(cancellationToken));
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static bool IsKeyLimit(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("metadata", out var metadata)
                && metadata.ValueKind == JsonValueKind.Object
                && metadata.TryGetProperty("limit_source", out var source)
                && source.ValueKind == JsonValueKind.String
                && source.GetString() == "openrouter_key_limit";
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
