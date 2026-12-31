// Non-"unused" inspections kept file-level (they cannot mask a future unused member): the
// 7-param overload is deliberate binary back-compat (test-pinned) so its redundant-looking
// defaults are required, and "Groq" is a provider name.
// ReSharper disable RedundantOverload.Global
// ReSharper disable MethodOverloadWithOptionalParameter
// ReSharper disable CommentTypo
// Public plugin-SDK surface. The per-item `disable once` directives below mark members
// ReSharper/Qodana cannot see used from this project (they are consumed by external plugins/
// the host). Per-item, not file-level, so a genuinely-unused member added later still surfaces.
using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace TypeWhisper.PluginSDK.Helpers;

/// <summary>
///     Static helper for OpenAI-compatible chat completion API calls. Shared by
///     LLM provider plugins so each plugin doesn't reimplement request shaping.
/// </summary>
// ReSharper disable once UnusedType.Global
public static class OpenAiChatHelper
{
    private const string ReasoningOnlyResponseMessage =
        "Chat completion returned only reasoning content and no final answer.";

    private static readonly JsonSerializerOptions s_requestJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    /// <summary>
    ///     Convenience overload that sends a chat completion using the default minimum token cap
    ///     (2048 via <c>max_tokens</c>), no reasoning-effort hint, and temperature 0.1.
    /// </summary>
    /// <returns>The assistant's response content text.</returns>
    /// <remarks>
    ///     Kept as a distinct signature for binary back-compat with plugins compiled
    ///     against it; pinned by the <c>PreservesLegacySevenParameterOverload</c> test.
    ///     (Rider flags it "redundant overload" — a false positive given that guarantee.)
    /// </remarks>
    // ReSharper disable once UnusedMember.Global
    // ReSharper disable once UnusedParameter.Global
    public static Task<string> SendChatCompletionAsync(
        HttpClient httpClient,
        string baseUrl,
        string apiKey,
        string model,
        string systemPrompt,
        string userText,
        CancellationToken ct
    )
    {
        return SendChatCompletionAsync(
            httpClient,
            baseUrl,
            apiKey,
            model,
            systemPrompt,
            userText,
            new OpenAiChatRequestOptions(),
            ct
        );
    }

    /// <summary>
    ///     Sends a chat completion request to an OpenAI-compatible API endpoint.
    /// </summary>
    /// <param name="httpClient">HTTP client to use for the request.</param>
    /// <param name="baseUrl">API base URL (e.g. "https://api.openai.com").</param>
    /// <param name="apiKey">Bearer token for authentication.</param>
    /// <param name="model">Model identifier (e.g. "gpt-4o").</param>
    /// <param name="systemPrompt">System prompt text.</param>
    /// <param name="userText">User message text.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="maxOutputTokens">
    ///     Optional minimum cap on response tokens. Pass <c>null</c> to omit the field
    ///     entirely (some endpoints reject zero/empty values).
    /// </param>
    /// <param name="maxOutputTokenParameter">
    ///     Body field name for the token cap. Defaults to <c>"max_tokens"</c>;
    ///     newer GPT-5 / o-series chat-completion endpoints use
    ///     <c>"max_completion_tokens"</c>.
    /// </param>
    /// <param name="reasoningEffort">
    ///     Optional reasoning effort hint (low/medium/high). Only emitted when
    ///     non-empty.
    /// </param>
    /// <param name="temperature">
    ///     Optional sampling temperature. Pass <c>null</c> to omit the field —
    ///     required for models (e.g. GPT-5 with reasoning_effort set) that
    ///     reject the parameter outright.
    /// </param>
    /// <returns>The assistant's response content text.</returns>
    // ReSharper disable once UnusedMember.Global
    // ReSharper disable once UnusedParameter.Global
    public static async Task<string> SendChatCompletionAsync(
        HttpClient httpClient,
        string baseUrl,
        string apiKey,
        string model,
        string systemPrompt,
        string userText,
        CancellationToken ct,
        int? maxOutputTokens = 2048,
        string maxOutputTokenParameter = "max_tokens",
        string? reasoningEffort = null,
        double? temperature = 0.1
    )
    {
        var options = new OpenAiChatRequestOptions
        {
            MaxOutputTokens = maxOutputTokens,
            MaxOutputTokenParameter = maxOutputTokenParameter,
            ReasoningEffort = reasoningEffort,
            Temperature = temperature,
        };
        return await SendChatCompletionAsync(
            httpClient, baseUrl, apiKey, model, systemPrompt, userText, options, ct);
    }

    /// <summary>Sends a chat completion shaped by <paramref name="options" />.</summary>
    /// <remarks>Retries once with the alternate output-token parameter when HTTP 400 names both
    /// max_tokens and max_completion_tokens and an output cap is configured.</remarks>
    /// <returns>The assistant's response content text, with reasoning blocks removed.</returns>
    public static async Task<string> SendChatCompletionAsync(
        HttpClient httpClient,
        string baseUrl,
        string apiKey,
        string model,
        string systemPrompt,
        string userText,
        OpenAiChatRequestOptions options,
        CancellationToken ct
    )
    {
        using var response = await SendWithOutputTokenRetryAsync(
            httpClient, baseUrl, apiKey, model, systemPrompt, userText, options, false, ct);
        var json = await response.Content.ReadAsStringAsync(ct);
        return ParseChatCompletionResponse(
            json, options.ProviderName ?? "The provider", httpClient, response.RequestMessage!);
    }

    /// <summary>
    ///     Streaming sibling of <see cref="SendChatCompletionAsync(HttpClient, string, string, string, string, string, CancellationToken, int?, string, string?, double?)" />.
    ///     Sends the same body with <c>"stream": true</c> and yields each <c>choices[0].delta.content</c> token
    ///     over SSE. Covers the full OpenAI-compatible cohort (OpenAI, Groq, Cerebras, Fireworks, Gemini, Cohere, OpenRouter).
    /// </summary>
    // ReSharper disable once UnusedMember.Global
    // ReSharper disable once UnusedParameter.Global
    public static async IAsyncEnumerable<string> SendChatCompletionStreamingAsync(
        HttpClient httpClient,
        string baseUrl,
        string apiKey,
        string model,
        string systemPrompt,
        string userText,
        [EnumeratorCancellation]
        CancellationToken ct,
        int? maxOutputTokens = 2048,
        string maxOutputTokenParameter = "max_tokens",
        string? reasoningEffort = null,
        double? temperature = 0.1
    )
    {
        var options = new OpenAiChatRequestOptions
        {
            MaxOutputTokens = maxOutputTokens,
            MaxOutputTokenParameter = maxOutputTokenParameter,
            ReasoningEffort = reasoningEffort,
            Temperature = temperature,
        };
        await foreach (var delta in SendChatCompletionStreamingAsync(
            httpClient, baseUrl, apiKey, model, systemPrompt, userText, options, ct))
            yield return delta;
    }

    /// <summary>Streaming sibling of the options-based overload; reasoning blocks are filtered out of the deltas.</summary>
    /// <remarks>Retries the initial send once with the alternate output-token parameter when HTTP 400
    /// names both max_tokens and max_completion_tokens and an output cap is configured.</remarks>
    public static async IAsyncEnumerable<string> SendChatCompletionStreamingAsync(
        HttpClient httpClient,
        string baseUrl,
        string apiKey,
        string model,
        string systemPrompt,
        string userText,
        OpenAiChatRequestOptions options,
        [EnumeratorCancellation]
        CancellationToken ct
    )
    {
        using var response = await SendWithOutputTokenRetryAsync(
            httpClient, baseUrl, apiKey, model, systemPrompt, userText, options, true, ct);

        await using var stream = await OpenAiApiHelper.ReadBodyWithErrorHandlingAsync(
            () => response.Content.ReadAsStreamAsync(ct), ct);
        using var reader = new StreamReader(stream);

        var filter = new ThinkingBlockStreamFilter();
        var producedVisibleText = false;
        // A caller with an infinite client timeout limits the whole request itself (OpenAI Compatible).
        var limitSilence = httpClient.Timeout != Timeout.InfiniteTimeSpan;
        await foreach (var delta in SseEventDecoder.ReadValidatedAsync(reader, new ChatCompletionSsePolicy(options.ProviderName ?? "The provider", httpClient, response.RequestMessage!), limitSilence, () => producedVisibleText, ct))
        {
            foreach (var visible in filter.Push(delta))
            {
                producedVisibleText = true;
                yield return visible;
            }
        }

        var remaining = filter.Flush();
        if (remaining.Length > 0)
        {
            producedVisibleText = true;
            yield return remaining;
        }

        if (!producedVisibleText && filter.SawThinkBlock)
            throw new InvalidOperationException(ReasoningOnlyResponseMessage);
    }

    private static async Task<HttpResponseMessage> SendWithOutputTokenRetryAsync(
        HttpClient httpClient, string baseUrl, string apiKey, string model,
        string systemPrompt, string userText, OpenAiChatRequestOptions options,
        bool streaming, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var body = JsonSerializer.Serialize(
                BuildRequestBody(model, systemPrompt, userText, options, streaming), s_requestJsonOptions);
            using var request = new HttpRequestMessage(HttpMethod.Post, options.RequestUri ?? new Uri($"{baseUrl}/v1/chat/completions", UriKind.RelativeOrAbsolute));
            if (options.RequestHeaders?.Keys.Any(name => name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) != true)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            if (options.RequestHeaders is not null)
                foreach (var (name, value) in options.RequestHeaders)
                    request.Headers.TryAddWithoutValidation(name, value);
            if (streaming)
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            try
            {
                var response = await OpenAiApiHelper.SendWithErrorHandlingAsync(
                    httpClient, request,
                    streaming ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct);
                // Error messages inside the answer are cleaned with the request's credentials.
                response.RequestMessage = request;
                return response;
            }
            catch (PluginRequestException ex) when (attempt == 0
                && ex.HttpStatusCode == 400
                && options.MaxOutputTokens is not null
                && options.MaxOutputTokenParameter is "max_tokens" or "max_completion_tokens"
                && ex.Message.Contains("max_tokens", StringComparison.OrdinalIgnoreCase)
                && ex.Message.Contains("max_completion_tokens", StringComparison.OrdinalIgnoreCase))
            {
                options = options with
                {
                    MaxOutputTokenParameter = options.MaxOutputTokenParameter == "max_tokens"
                        ? "max_completion_tokens" : "max_tokens",
                };
            }
        }
    }

    /// <summary>
    ///     Extracts string content or concatenated text parts from <c>choices[0].delta.content</c>.
    ///     Returns <c>null</c> for contentless frames or arrays without visible text; ignores reasoning parts.
    ///     Reflection-free via <see cref="JsonDocument" />.
    /// </summary>
    // ReSharper disable once UnusedMember.Global
    // ReSharper disable once UnusedParameter.Global
    internal static string? ParseChatCompletionStreamDelta(string dataPayload)
    {
        using var doc = JsonDocument.Parse(dataPayload);
        return ParseChatCompletionStreamDelta(dataPayload, doc.RootElement);
    }

    /// <summary>
    ///     Extracts string content or typed text parts. Valid contentless frames return <c>null</c>.
    /// </summary>
    private static string? ParseChatCompletionStreamDelta(
        string dataPayload,
        JsonElement root
    )
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
        {
            throw CreateInvalidResponseException(
                dataPayload,
                "'choices' must be a non-empty array"
            );
        }

        var firstChoice = choices[0];
        if (firstChoice.ValueKind != JsonValueKind.Object
            || !firstChoice.TryGetProperty("delta", out var delta)
            || delta.ValueKind != JsonValueKind.Object)
        {
            throw CreateInvalidResponseException(
                dataPayload,
                "'choices[0].delta' must be an object"
            );
        }

        if (!delta.TryGetProperty("content", out var content)
            || content.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (content.ValueKind == JsonValueKind.Array)
        {
            var text = ReadTextParts(content);
            return text.Length > 0 ? text : null;
        }

        if (content.ValueKind != JsonValueKind.String)
        {
            throw CreateInvalidResponseException(
                dataPayload,
                "'choices[0].delta.content' must be a string"
            );
        }

        return content.GetString();
    }

    /// <summary>
    ///     Returns the failure for an error reported inside a successful answer or stream event,
    ///     classified like the same error sent as an HTTP status, otherwise <c>null</c>.
    /// </summary>
    private static PluginRequestException? TryCreateProviderErrorException(
        JsonElement root, string providerName, HttpClient httpClient, HttpRequestMessage request)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        if (!TryGetError(root, out var error)
            && !TryGetError(FirstChoice(root), out error)
            && !(root.TryGetProperty("x_groq", out var groq) && TryGetError(groq, out error)))
        {
            return null;
        }

        var message = error.ValueKind == JsonValueKind.String ? error.GetString() : GetText(error, "message");
        return OpenAiApiHelper.CreateFailure(
            message ?? $"{providerName} reported an error.", GetErrorStatus(error), httpClient, request);
    }

    private static JsonElement FirstChoice(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("choices", out var choices)
        && choices.ValueKind == JsonValueKind.Array
        && choices.GetArrayLength() > 0
            ? choices[0]
            : default;

    private static bool TryGetError(JsonElement owner, out JsonElement error)
    {
        error = default;
        return owner.ValueKind == JsonValueKind.Object
               && owner.TryGetProperty("error", out error)
               && (error.ValueKind == JsonValueKind.Object || GetText(owner, "error") is not null);
    }

    // Codes such as "server_error" have no HTTP equivalent, so they stay unclassified.
    private static int? GetErrorStatus(JsonElement error)
    {
        if (error.ValueKind != JsonValueKind.Object || !error.TryGetProperty("code", out var code))
            return null;

        var status = 0;
        var parsed = code.ValueKind switch
        {
            JsonValueKind.Number => code.TryGetInt32(out status),
            JsonValueKind.String => int.TryParse(code.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out status),
            _ => false,
        };
        return parsed && status is >= 400 and <= 599 ? status : null;
    }

    private sealed class ChatCompletionSsePolicy(
        string providerName, HttpClient httpClient, HttpRequestMessage request) : ISseEventPolicy<string>
    {
        private bool _sawRefusal;
        private bool _sawText;

        public string StreamName => "chat completion stream";
        public string ExpectedTerminal => "[DONE] or a non-empty finish_reason";

        public SsePolicyDecision<string> Evaluate(SseEvent sseEvent)
        {
            if (sseEvent.Data == "[DONE]")
            {
                return IsRefusal
                    ? new SsePolicyDecision<string>(Error: LlmResponseTruncationGuard.Refused(providerName))
                    : new SsePolicyDecision<string>(AcceptTerminal: true, EndStream: true);
            }

            using var doc = JsonDocument.Parse(sseEvent.Data);
            var root = doc.RootElement;
            var choice = FirstChoice(root);
            // finish_reason is only ever null (still streaming) or a non-empty string
            // ("stop", "length", ...); anything else must not mask a truncated stream.
            var finishReason = choice.ValueKind == JsonValueKind.Object
                               && choice.TryGetProperty("finish_reason", out var reason)
                               && reason.ValueKind == JsonValueKind.String
                ? reason.GetString() : null;
            var finished = !string.IsNullOrEmpty(finishReason);
            var failure = TryCreateProviderErrorException(root, providerName, httpClient, request)
                          ?? LlmResponseTruncationGuard.TryCreateChatIncompleteException(finishReason, providerName);
            if (failure is not null)
                return new SsePolicyDecision<string>(Error: failure);
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("error", out var error)
                && error.ValueKind != JsonValueKind.Null)
            {
                return new SsePolicyDecision<string>(Error: CreateInvalidResponseException(
                    sseEvent.Data, "'error' must be an object or a non-blank string"));
            }

            var delta = ParseChatCompletionStreamDelta(sseEvent.Data, root);
            _sawText |= !string.IsNullOrWhiteSpace(delta);
            _sawRefusal |= GetText(choice.GetProperty("delta"), "refusal") is not null;
            if (finished && IsRefusal)
                return new SsePolicyDecision<string>(Error: LlmResponseTruncationGuard.Refused(providerName));

            return new SsePolicyDecision<string>(
                HasDelta: delta is { Length: > 0 },
                Delta: delta,
                AcceptTerminal: finished);
        }

        private bool IsRefusal => _sawRefusal && !_sawText;
    }

    /// <summary>
    ///     Returns string content or concatenated typed text parts from <c>choices[0].message.content</c>,
    ///     stripping think blocks and ignoring reasoning parts. Missing or null content with non-blank
    ///     reasoning fields, or parts without visible text, raise the reasoning-only response error.
    /// </summary>
    // ReSharper disable once UnusedMember.Global
    // ReSharper disable once UnusedParameter.Global
    private static string ParseChatCompletionResponse(
        string json, string providerName, HttpClient httpClient, HttpRequestMessage request)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (TryCreateProviderErrorException(root, providerName, httpClient, request) is { } providerError)
            throw providerError;

        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
        {
            throw CreateInvalidResponseException(
                json,
                "'choices' must be a non-empty array"
            );
        }

        LlmResponseTruncationGuard.ThrowIfOpenAiChatCompletionTruncated(root, providerName);

        var firstChoice = choices[0];
        if (firstChoice.ValueKind != JsonValueKind.Object
            || !firstChoice.TryGetProperty("message", out var message)
            || message.ValueKind != JsonValueKind.Object)
        {
            throw CreateInvalidResponseException(
                json,
                "'choices[0].message' must be an object"
            );
        }

        var hasContent = message.TryGetProperty("content", out var content);
        var rawContent = content.ValueKind switch
        {
            JsonValueKind.Array => ReadTextParts(content),
            JsonValueKind.String => content.GetString() ?? "",
            _ => "",
        };
        if (string.IsNullOrWhiteSpace(rawContent) && GetText(message, "refusal") is not null)
            throw LlmResponseTruncationGuard.Refused(providerName);

        if ((!hasContent || content.ValueKind == JsonValueKind.Null)
            && (GetText(message, "reasoning") ?? GetText(message, "reasoning_content")) is not null)
        {
            throw new InvalidOperationException(ReasoningOnlyResponseMessage);
        }

        if (!hasContent || content.ValueKind is not (JsonValueKind.String or JsonValueKind.Array))
        {
            throw CreateInvalidResponseException(
                json,
                "'choices[0].message.content' must be a string"
            );
        }

        var stripped = ThinkingBlockFilter.Strip(rawContent);
        var hasParts = content.ValueKind == JsonValueKind.Array ? content.GetArrayLength() > 0 : rawContent.Length > 0;
        if (hasParts && string.IsNullOrWhiteSpace(stripped))
            throw new InvalidOperationException(ReasoningOnlyResponseMessage);
        return stripped.Trim();
    }

    private static string ReadTextParts(JsonElement content)
    {
        var text = new StringBuilder();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object
                && part.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String && type.GetString() == "text"
                && part.TryGetProperty("text", out var value)
                && value.ValueKind == JsonValueKind.String)
            {
                text.Append(value.GetString());
            }
        }

        return text.ToString();
    }

    /// <summary>Returns a non-blank string property, otherwise <c>null</c>.</summary>
    private static string? GetText(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.String
        && property.GetString() is { } text
        && !string.IsNullOrWhiteSpace(text)
            ? text
            : null;

    private static InvalidOperationException CreateInvalidResponseException(
        string json,
        string requiredField
    ) => new(
        $"Invalid chat completion response: required field {requiredField}. Body: {GetBodySnippet(json)}");

    private static string GetBodySnippet(string json)
    {
        const int maxLength = 200;
        return json.Length > maxLength ? $"{json[..maxLength]}..." : json;
    }

    private static Dictionary<string, object?> BuildRequestBody(
        string model,
        string systemPrompt,
        string userText,
        OpenAiChatRequestOptions options,
        bool stream
    )
    {
        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = new object[]
            {
                new { role = "system", content = systemPrompt }, new { role = "user", content = userText },
            },
        };

        if (options.Temperature is not null)
        {
            body["temperature"] = options.Temperature.Value;
        }

        if (options.MaxOutputTokens is not null)
        {
            if (body.ContainsKey(options.MaxOutputTokenParameter))
                throw new ArgumentException(
                    $"Output token parameter '{options.MaxOutputTokenParameter}' is reserved.", nameof(options));

            // Preserve the configured floor while allowing long prompts enough output.
            // Reasoning consumes the same output cap, so reserve extra capacity for it.
            var budget = !options.ScaleOutputTokens
                ? options.MaxOutputTokens.Value
                : !string.IsNullOrWhiteSpace(options.ReasoningEffort)
                    ? LlmOutputTokenBudget.CalculateWithReasoningReserve(systemPrompt, userText)
                    : LlmOutputTokenBudget.Calculate(systemPrompt, userText);
            body[options.MaxOutputTokenParameter] = Math.Max(options.MaxOutputTokens.Value, budget);
        }

        if (!string.IsNullOrWhiteSpace(options.ReasoningEffort))
        {
            body["reasoning_effort"] = options.ReasoningEffort;
        }

        if (stream)
        {
            body["stream"] = true;
        }

        if (options.AdditionalBodyFields is not { } fields)
            return body;

        foreach (var (key, value) in fields)
        {
            // Provider-specific additions must not override the fields the helper manages
            // (`stream` is absent from batch bodies but still owned by the helper).
            if (key is "stream" || !body.TryAdd(key, value))
                throw new ArgumentException($"Additional body field '{key}' is reserved.", nameof(options));
        }

        return body;
    }
}
