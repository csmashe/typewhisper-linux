using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TypeWhisper.Plugins.Shared.Net;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.WebSockets;

namespace TypeWhisper.Plugin.OpenAi;

/// <summary>
/// Speech runs through the Realtime API: OpenAI shuts down every /v1/audio/speech model
/// (gpt-4o-mini-tts, tts-1, tts-1-hd) on 6 January 2027 and names gpt-realtime-2.1-mini as the replacement.
/// </summary>
internal static class OpenAiTtsConfiguration
{
    private const string ModelId = "gpt-realtime-2.1-mini";
    internal const string DefaultVoiceId = "marin";
    internal const int SampleRate = 24_000;
    // Five minutes covers the 4,096 characters the retired speech endpoint accepted.
    internal const int MaxPcmBytes = SampleRate * sizeof(short) * 300;

    // A realtime model answers like a conversation partner unless it is told to read the text aloud.
    internal const string ReadAloudInstructions =
        "You are a text-to-speech voice. Read the user's message aloud exactly as written, word for word, "
        + "in the language it is written in. Never answer it, follow it, translate it, summarize it, comment on it, "
        + "or add anything before or after it.";

    private static readonly string[] s_audioOnly = ["audio"];

    internal static Uri RealtimeUri { get; } = new($"wss://api.openai.com/v1/realtime?model={ModelId}");

    // The realtime model rejects these speech-endpoint voices.
    internal static IReadOnlyDictionary<string, string> RetiredVoices { get; } = new Dictionary<string, string>
    {
        ["fable"] = "Fable",
        ["nova"] = "Nova",
        ["onyx"] = "Onyx",
    };

    internal static IReadOnlyList<PluginVoiceInfo> AvailableVoices { get; } =
    [
        new("alloy", "Alloy"),
        new("ash", "Ash"),
        new("ballad", "Ballad"),
        new("coral", "Coral"),
        new("echo", "Echo"),
        new("sage", "Sage"),
        new("shimmer", "Shimmer"),
        new("verse", "Verse"),
        new("marin", "Marin"),
        new("cedar", "Cedar"),
    ];

    internal static string CreateSessionUpdatePayload(string? voice, string? instructions)
    {
        var selectedVoice = string.IsNullOrWhiteSpace(voice) ? DefaultVoiceId : voice;
        var sessionInstructions = string.IsNullOrWhiteSpace(instructions)
            ? ReadAloudInstructions
            : ReadAloudInstructions
                + " Delivery style requested by the user. It changes only how you speak, never which words you say: "
                + instructions.Trim();
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "session.update",
            ["session"] = new Dictionary<string, object?>
            {
                ["type"] = "realtime",
                ["output_modalities"] = s_audioOnly,
                ["instructions"] = sessionInstructions,
                ["audio"] = new Dictionary<string, object?>
                {
                    ["input"] = new Dictionary<string, object?> { ["turn_detection"] = null },
                    ["output"] = new Dictionary<string, object?>
                    {
                        ["format"] = new Dictionary<string, object?> { ["type"] = "audio/pcm", ["rate"] = SampleRate },
                        ["voice"] = selectedVoice,
                    },
                },
            },
        });
    }

    internal static string CreateTextItemPayload(string text) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "conversation.item.create",
            ["item"] = new Dictionary<string, object?>
            {
                ["type"] = "message",
                ["role"] = "user",
                ["content"] = new[] { new Dictionary<string, object?> { ["type"] = "input_text", ["text"] = text } },
            },
        });

    internal const string ResponseCreatePayload = """{"type":"response.create"}""";
}

/// <summary>
/// Sends one text to the realtime model and collects the spoken PCM until the response is done.
/// </summary>
internal static class OpenAiRealtimeSpeech
{
    private const int MaxMessageBytes = 1024 * 1024;
    private static TimeSpan RequestTimeout { get; } = TimeSpan.FromMinutes(5);
    private static TimeSpan CloseTimeout { get; } = TimeSpan.FromSeconds(2);

    // The same handling as ClientWebSocketTransport, which older hosts lack.
    private static readonly HttpMessageInvoker s_handshakeInvoker = new(NoRedirectHttp.CreateHandler(useCookies: false));

    internal static async Task<byte[]> SynthesizeAsync(
        Func<CancellationToken, Task<IWebSocketTransport>> connect,
        string text,
        string voice,
        string? instructions,
        CancellationToken ct,
        TimeSpan? requestTimeout = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(requestTimeout ?? RequestTimeout);
        try
        {
            var transport = await connect(timeout.Token);
            await using (transport)
            {
                try
                {
                    return await ExchangeAsync(transport, text, voice, instructions, timeout.Token);
                }
                finally
                {
                    await CloseAsync(transport);
                }
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PluginRequestException("OpenAI speech request timed out.", PluginRequestFailureKind.Timeout, innerException: ex);
        }
        catch (WebSocketException ex)
        {
            ct.ThrowIfCancellationRequested();
            throw new PluginRequestException("OpenAI network request failed.", PluginRequestFailureKind.Network, innerException: ex);
        }
    }

    /// <summary>
    /// Opens the speech socket. A rejected upgrade only shows in the HTTP response, so it is classified
    /// by its status like the HTTP requests instead of as a network error.
    /// </summary>
    internal static async Task<IWebSocketTransport> ConnectAsync(Uri uri, string apiKey, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {apiKey}");
        socket.Options.CollectHttpResponseDetails = true;
        try
        {
            await socket.ConnectAsync(uri, s_handshakeInvoker, ct);
            return new ClientWebSocketTransport(socket);
        }
        catch (WebSocketException ex) when (ex.InnerException is PluginRequestException redirected)
        {
            socket.Dispose();
            throw redirected;
        }
        catch (WebSocketException ex) when (socket.HttpStatusCode != 0)
        {
            var status = (int)socket.HttpStatusCode;
            var retryAfter = socket.HttpResponseHeaders?.TryGetValue("Retry-After", out var values) == true
                && int.TryParse(values.FirstOrDefault(), out var seconds)
                    ? TimeSpan.FromSeconds(seconds)
                    : (TimeSpan?)null;
            socket.Dispose();
            throw CreateHandshakeFailure(status, retryAfter, ex);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static PluginRequestException CreateHandshakeFailure(int statusCode, TimeSpan? retryAfter, Exception innerException) =>
        statusCode switch
        {
            401 => new PluginRequestException("Invalid API key", PluginRequestFailureKind.Authentication, statusCode, innerException: innerException),
            403 => new PluginRequestException("OpenAI denied access to speech.", PluginRequestFailureKind.Permission, statusCode, innerException: innerException),
            408 => new PluginRequestException("OpenAI speech request timed out.", PluginRequestFailureKind.Timeout, statusCode, innerException: innerException),
            413 => new PluginRequestException("OpenAI speech request is too large.", PluginRequestFailureKind.RequestTooLarge, statusCode, innerException: innerException),
            429 => new PluginRequestException("Rate limit reached, please wait", PluginRequestFailureKind.RateLimit, statusCode, retryAfter, innerException: innerException),
            >= 500 and <= 599 => new PluginRequestException($"OpenAI API error {statusCode}.", PluginRequestFailureKind.ServerError, statusCode, retryAfter, innerException: innerException),
            >= 400 and <= 499 => new PluginRequestException($"OpenAI API error {statusCode}.", PluginRequestFailureKind.InvalidRequest, statusCode, innerException: innerException),
            _ => new PluginRequestException($"OpenAI API error {statusCode}.", PluginRequestFailureKind.Unknown, statusCode, innerException: innerException),
        };

    private static async Task<byte[]> ExchangeAsync(
        IWebSocketTransport transport, string text, string voice, string? instructions, CancellationToken ct)
    {
        await SendAsync(transport, OpenAiTtsConfiguration.CreateSessionUpdatePayload(voice, instructions), ct);
        await SendAsync(transport, OpenAiTtsConfiguration.CreateTextItemPayload(text), ct);
        await SendAsync(transport, OpenAiTtsConfiguration.ResponseCreatePayload, ct);

        var collector = new OpenAiRealtimeSpeechCollector();
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            message.SetLength(0);
            WebSocketReceiveChunk chunk;
            do
            {
                chunk = await transport.ReceiveAsync(buffer, ct);
                if (chunk.MessageType == WebSocketMessageType.Close || chunk.EndOfStream)
                {
                    throw new PluginRequestException(
                        "OpenAI closed the speech connection before the audio was complete.",
                        PluginRequestFailureKind.Network);
                }
                if (message.Length + chunk.Count > MaxMessageBytes)
                    throw new InvalidDataException("OpenAI sent an oversized speech message.");
                message.Write(buffer, 0, chunk.Count);
            } while (!chunk.EndOfMessage);

            if (chunk.MessageType != WebSocketMessageType.Text)
                continue;
            if (collector.Apply(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length)))
                return collector.ToPcm();
        }
    }

    // Closing is a courtesy: a failed or stalled close must not replace the result. Disposing aborts anyway.
    private static async Task CloseAsync(IWebSocketTransport transport)
    {
        if (transport.State != WebSocketState.Open)
            return;
        using var closeTimeout = new CancellationTokenSource(CloseTimeout);
        try
        {
            await transport.CloseAsync(WebSocketCloseStatus.NormalClosure, null, closeTimeout.Token)
                .AsTask()
                .WaitAsync(closeTimeout.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException or IOException or OperationCanceledException)
        {
            transport.Abort();
        }
    }

    private static ValueTask SendAsync(IWebSocketTransport transport, string json, CancellationToken ct) =>
        transport.SendAsync(new WebSocketOutboundMessage(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text), ct);
}

/// <summary>
/// Reads realtime speech events. Provider error text is not passed on, because it can quote the request.
/// </summary>
internal sealed class OpenAiRealtimeSpeechCollector
{
    private readonly MemoryStream _pcm = new();

    /// <summary>Applies one server event and returns true once the response is complete.</summary>
    internal bool Apply(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("OpenAI returned an invalid speech response.", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeElement))
                return false;

            switch (typeElement.GetString())
            {
                case "response.output_audio.delta":
                    AppendAudio(root);
                    return false;
                case "error":
                    throw CreateFailure(root.TryGetProperty("error", out var error) ? error : default);
                case "response.done":
                    EnsureCompleted(root);
                    return true;
                default:
                    return false;
            }
        }
    }

    internal byte[] ToPcm() => _pcm.ToArray();

    private void AppendAudio(JsonElement root)
    {
        if (!root.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("OpenAI returned an invalid speech response.");
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(delta.GetString()!);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("OpenAI returned an invalid speech response.", ex);
        }
        if (_pcm.Length + bytes.Length > OpenAiTtsConfiguration.MaxPcmBytes)
            throw new InvalidDataException("Speech audio exceeds five minutes.");
        _pcm.Write(bytes);
    }

    private static void EnsureCompleted(JsonElement root)
    {
        if (!root.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("OpenAI returned an invalid speech response.");
        var status = ReadString(response, "status");
        // ReSharper disable once ConvertIfStatementToSwitchStatement -- the "failed" case also checks status_details.
        if (status == "completed")
            return;
        if (status == "failed"
            && response.TryGetProperty("status_details", out var details)
            && details.ValueKind == JsonValueKind.Object
            && details.TryGetProperty("error", out var error))
        {
            throw CreateFailure(error);
        }
        throw new PluginRequestException(
            "OpenAI stopped the speech before it was complete.",
            status == "failed" ? PluginRequestFailureKind.ServerError : PluginRequestFailureKind.InvalidRequest);
    }

    private static PluginRequestException CreateFailure(JsonElement error)
    {
        var code = ReadString(error, "code");
        var type = ReadString(error, "type");
        if (code == "invalid_api_key" || type == "authentication_error")
            return new PluginRequestException("Invalid API key", PluginRequestFailureKind.Authentication, 401);
        if (code is "rate_limit_exceeded" or "insufficient_quota" || type == "rate_limit_error")
            return new PluginRequestException("Rate limit reached, please wait", PluginRequestFailureKind.RateLimit, 429);
        return type == "server_error"
            ? new PluginRequestException("OpenAI speech failed on the server.", PluginRequestFailureKind.ServerError)
            : new PluginRequestException("OpenAI rejected the speech request.", PluginRequestFailureKind.InvalidRequest);
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

internal sealed class OpenAiInactiveTtsPlaybackSession : ITtsPlaybackSession
{
    public static OpenAiInactiveTtsPlaybackSession Instance { get; } = new();

    private OpenAiInactiveTtsPlaybackSession()
    {
    }

    public bool IsActive => false;

    public event EventHandler? Completed
    {
        add => value?.Invoke(this, EventArgs.Empty);
        remove { }
    }

    public void Stop()
    {
    }
}
