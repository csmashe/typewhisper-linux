// Shared between the OpenAI and OpenAI Compatible plugins and exercised by their tests, so the
// analyzer cannot see every caller of these members; MemberCanBePrivate misfires here.
// ReSharper disable MemberCanBePrivate.Global
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;

namespace TypeWhisper.Plugins.Shared.OpenAi;

internal sealed class OpenAiResponsesClient
{
    private readonly HttpClient _httpClient;
    private readonly Uri _endpoint;
    private readonly IReadOnlyDictionary<string, string> _headers;
    private readonly string _providerName;

    public OpenAiResponsesClient(
        HttpClient httpClient,
        Uri endpoint,
        IReadOnlyDictionary<string, string> headers,
        string providerName = "OpenAI")
    {
        _httpClient = httpClient;
        _endpoint = endpoint;
        _headers = headers;
        _providerName = providerName;
    }

    // ReSharper disable once UnusedMember.Global -- used by the OpenAI plugin; this file is linked into both plugins.
    public OpenAiResponsesClient(HttpClient httpClient, string baseUrl, string apiKey)
        : this(httpClient, new Uri(baseUrl.TrimEnd('/') + "/v1/responses"),
            new Dictionary<string, string> { ["Authorization"] = $"Bearer {apiKey}" })
    {
    }

    public async Task<string> ProcessAsync(
        string systemPrompt,
        string userText,
        string model,
        string? reasoningEffort,
        CancellationToken ct,
        double? temperature = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
        foreach (var (name, value) in _headers)
            request.Headers.TryAddWithoutValidation(name, value);
        request.Content = OpenAiJson.CreateJsonContent(
            CreateRequestBody(model, systemPrompt, userText, reasoningEffort, temperature));

        using var response = await OpenAiApiHelper.SendWithErrorHandlingAsync(_httpClient, request, ct);
        var json = await response.Content.ReadAsStringAsync(ct);
        return ParseResponse(json, _providerName, request);
    }

    internal static Dictionary<string, JsonElement> CreateRequestBody(
        string model,
        string systemPrompt,
        string userText,
        string? reasoningEffort,
        double? temperature = null)
    {
        var instructions = string.IsNullOrWhiteSpace(systemPrompt)
            ? "You are a helpful assistant."
            : systemPrompt;

        var body = new Dictionary<string, JsonElement>
        {
            ["model"] = OpenAiJson.Element(model),
            ["max_output_tokens"] = OpenAiJson.Element(!string.IsNullOrWhiteSpace(reasoningEffort)
                ? LlmOutputTokenBudget.CalculateWithReasoningReserve(systemPrompt, userText)
                : LlmOutputTokenBudget.Calculate(systemPrompt, userText)),
            ["instructions"] = OpenAiJson.Element(instructions),
            ["input"] = OpenAiJson.Element(new[]
            {
                new
                {
                    type = "message",
                    role = "user",
                    content = new[]
                    {
                        new { type = "input_text", text = userText },
                    },
                },
            }),
            ["store"] = OpenAiJson.Element(false),
        };

        if (!string.IsNullOrWhiteSpace(reasoningEffort))
            body["reasoning"] = OpenAiJson.Element(new { effort = reasoningEffort });

        if (temperature is not null)
            body["temperature"] = OpenAiJson.Element(temperature.Value);

        return body;
    }

    internal static string ParseResponse(string json, string providerName = "OpenAI", HttpRequestMessage? request = null)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("error", out var error) && error.ValueKind is JsonValueKind.Object or JsonValueKind.String)
        {
            var reason = error.ValueKind == JsonValueKind.String ? error.GetString() : ReadString(error, "message");
            throw Failure("reported an error", reason);
        }
        if (ReadString(root, "status") is "failed" or "cancelled")
            throw Failure("response did not complete", null);
        LlmResponseTruncationGuard.ThrowIfResponsesApiIncomplete(root, providerName);

        var directText = ReadString(root, "output_text")?.Trim();
        var parts = new List<string>();
        foreach (var part in ContentParts(root))
        {
            // A refusal must not be mistaken for empty output or hidden by partial text.
            var type = ReadString(part, "type");
            if (type == "refusal")
                throw Failure("refused the request", ReadString(part, "refusal"));
            if (!string.IsNullOrEmpty(directText) || type is not null and not "output_text" and not "text")
                continue;

            if (!part.TryGetProperty("text", out var text))
                continue;
            if (text.ValueKind == JsonValueKind.Object && text.TryGetProperty("value", out var value))
                text = value;
            if (text.ValueKind == JsonValueKind.String && text.GetString() is { } content)
                parts.Add(content);
        }

        var result = string.IsNullOrEmpty(directText) ? string.Concat(parts).Trim() : directText;
        return result.Length > 0
            ? result
            : throw new PluginRequestException($"Failed to parse {providerName} response text.", PluginRequestFailureKind.EmptyResponse);

        PluginRequestException Failure(string summary, string? reason)
        {
            var message = string.IsNullOrWhiteSpace(reason)
                ? $"{providerName} {summary}."
                : $"{providerName} {summary}: {reason}";
            return new PluginRequestException(
                OpenAiErrorMessage.Summarize(message, request), PluginRequestFailureKind.OutputIncomplete);
        }
    }

    private static IEnumerable<JsonElement> ContentParts(JsonElement root)
    {
        if (!root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var item in output.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("content", out var content)
                || content.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var part in content.EnumerateArray())
                if (part.ValueKind == JsonValueKind.Object)
                    yield return part;
        }
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
