using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.WebSockets;

namespace TypeWhisper.Plugin.Reson8;

/// <summary>
/// What a live session asks Reson8 for: a language or comma-separated list, and phrases to bias toward.
/// ModelId and Options are the selection the phrases were chosen for; null uses the current selection.
/// </summary>
internal sealed record Reson8StreamingRequest(
    string? Language,
    IReadOnlyList<string> Phrases,
    string? ModelId = null,
    Reson8QueryOptions? Options = null);

internal sealed class Reson8StreamingSession : IStreamingSession, IStreamingSessionHealth
{
    // 256 ms of audio; Reson8 closes the connection on frames above 64 KiB.
    internal const int MaxFrameBytes = 8192;

    private const int MaxRejectionReasonLength = 300;

    // A followed redirect keeps a custom key header (only Authorization is dropped), so a local
    // server could pass the key on to another computer over plain ws://.
    private static readonly HttpMessageInvoker s_handshakeInvoker = CreateHandshakeInvoker(useProxy: true);
    private static readonly HttpMessageInvoker s_localHandshakeInvoker = CreateHandshakeInvoker(useProxy: false);

    private static HttpMessageInvoker CreateHandshakeInvoker(bool useProxy) =>
        new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = useProxy,
            PooledConnectionLifetime = TimeSpan.Zero,
        });

    private readonly WebSocketSessionPump _pump;

    private Reson8StreamingSession(WebSocketSessionPump pump)
    {
        _pump = pump;
    }

    public Exception? Fault => _pump.Fault;

    public event Action<StreamingTranscriptEvent>? TranscriptReceived
    {
        add => _pump.TranscriptReceived += value;
        remove => _pump.TranscriptReceived -= value;
    }

    public static async Task<Reson8StreamingSession> ConnectAsync(
        string apiKey,
        string baseUrl,
        string authHeader,
        string? modelId,
        string? language,
        IReadOnlyList<string> phrases,
        Reson8QueryOptions? options,
        CancellationToken ct
    )
    {
        var adapter = new Reson8WebSocketAdapter(apiKey, baseUrl, authHeader, modelId, language, phrases, options);
        var connection = await adapter.GetConnectionOptionsAsync(ct);
        Reson8Plugin.EnsureSecureServer(connection.Uri);

        // Connected here, not by the pump: only the socket exposes a refused upgrade's X-Error-Message.
        var ws = new ClientWebSocket();
        try
        {
            foreach (var (name, value) in connection.Headers ?? new Dictionary<string, string>())
                ws.Options.SetRequestHeader(name, value);
            ws.Options.CollectHttpResponseDetails = true;
            var loopback = LoopbackEndpoint.IsLoopback(new UriBuilder(connection.Uri) { Scheme = Uri.UriSchemeHttp }.Uri);
            await ws.ConnectAsync(connection.Uri, loopback ? s_localHandshakeInvoker : s_handshakeInvoker, ct);
        }
        catch (WebSocketException ex) when (RejectionOf((int)ws.HttpStatusCode, ws.HttpResponseHeaders, ex) is { } rejection)
        {
            ws.Dispose();
            throw rejection;
        }
        catch
        {
            ws.Dispose();
            throw;
        }

        return new Reson8StreamingSession(
            await WebSocketSessionPump.StartConnectedAsync(adapter, new ClientWebSocketTransport(ws), ct));
    }

    /// <summary>A refused upgrade with Reson8's status and reason, or null for other connection failures.</summary>
    internal static PluginRequestException? RejectionOf(
        int status,
        IReadOnlyDictionary<string, IEnumerable<string>>? headers,
        Exception exception)
    {
        if (status is < 400 or > 599)
            return null;

        var reason = headers?.FirstOrDefault(h => h.Key.Equals("X-Error-Message", StringComparison.OrdinalIgnoreCase)).Value?
            .FirstOrDefault() is { } value
            ? new string(value.Where(c => !char.IsControl(c)).Take(MaxRejectionReasonLength).ToArray()).Trim()
            : "";
        var kind = status switch
        {
            401 => PluginRequestFailureKind.Authentication,
            402 or 403 => PluginRequestFailureKind.Permission,
            429 => PluginRequestFailureKind.RateLimit,
            >= 500 => PluginRequestFailureKind.ServerError,
            _ => PluginRequestFailureKind.InvalidRequest,
        };
        var message = reason.Length > 0
            ? $"Reson8 refused the live connection ({status}): {reason}"
            : $"Reson8 refused the live connection ({status}).";
        return new PluginRequestException(message, kind, status, innerException: exception);
    }

    internal static async Task<Reson8StreamingSession> CreateConnectedSessionForTests(
        WebSocket ws
    )
    {
        if (ws.State != WebSocketState.Open)
            throw new InvalidOperationException("The test WebSocket must already be open.");

        var pump = await WebSocketSessionPump.StartConnectedAsync(
            new Reson8WebSocketAdapter(
                "",
                "https://api.reson8.dev",
                Reson8Plugin.DefaultAuthHeader,
                null,
                null
            ),
            new ClientWebSocketTransport(ws),
            CancellationToken.None
        );
        return new Reson8StreamingSession(pump);
    }

    public static Uri BuildRealtimeUri(
        string baseUrl,
        string? modelId,
        string? language,
        IReadOnlyList<string>? phrases = null,
        Reson8QueryOptions? options = null
    )
    {
        var normalizedBase = baseUrl.Trim().TrimEnd('/');
        var baseUri = new Uri(normalizedBase);
        var basePath = baseUri.AbsolutePath.TrimEnd('/');
        var builder = new UriBuilder(baseUri)
        {
            // Plaintext stays plaintext so a self-hosted http:// or ws:// base URL reaches the
            // server the user configured; everything else (https, wss, anything unrecognized)
            // takes the secure default.
            Scheme =
                baseUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                || baseUri.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase)
                    ? "ws"
                    : "wss",
            Path = $"{basePath}/v1/speech-to-text/realtime",
        };

        var query = Reson8Plugin.BuildQuery(modelId, language, phrases, options, includeWords: false);
        query.Add("include_interim=true");
        builder.Query = string.Join("&", query);
        return builder.Uri;
    }

    public static IReadOnlyDictionary<string, string> CreateStreamingHeaders(
        string apiKey,
        string authHeader
    ) =>
        new Dictionary<string, string>
        {
            [
                string.IsNullOrWhiteSpace(authHeader)
                    ? Reson8Plugin.DefaultAuthHeader
                    : authHeader.Trim()
            ] = Reson8Plugin.AuthHeaderValue(apiKey, authHeader),
        };

    public Task SendAudioAsync(ReadOnlyMemory<byte> pcm16Audio, CancellationToken ct) =>
        _pump.SendAudioAsync(pcm16Audio, ct);

    public Task FinalizeAsync(CancellationToken ct) => _pump.FinalizeAsync(ct);

    public ValueTask DisposeAsync() => _pump.DisposeAsync();
}

internal sealed class Reson8WebSocketAdapter(
    string apiKey,
    string baseUrl,
    string authHeader,
    string? modelId,
    string? language,
    IReadOnlyList<string>? phrases = null,
    Reson8QueryOptions? options = null
) : IWebSocketSessionAdapter
{
    private readonly Reson8TranscriptCollector _collector = new();

    // Written under the pump's send gate by BeginFinalizeAsync, read on the receive loop by
    // HandleMessage. Volatile so the flush_confirmation match can't observe a stale null and
    // strand FinalizeAsync waiting for a terminal signal that already arrived.
    private volatile string? _flushId;

    public string ProviderName => "Reson8";
    public WebSocketReadinessPolicy Readiness => WebSocketReadinessPolicy.Immediate;
    public WebSocketTerminalPolicy Terminal =>
        WebSocketTerminalPolicy.Require("matching flush_confirmation");
    public WebSocketKeepAlivePolicy? KeepAlive => null;
    public WebSocketClosePolicy ClosePolicy => WebSocketClosePolicy.Default;

    public ValueTask<WebSocketConnectionOptions> GetConnectionOptionsAsync(
        CancellationToken ct
    ) =>
        ValueTask.FromResult(
            new WebSocketConnectionOptions(
                Reson8StreamingSession.BuildRealtimeUri(baseUrl, modelId, language, phrases, options),
                Reson8StreamingSession.CreateStreamingHeaders(apiKey, authHeader)
            )
        );

    public ValueTask<IReadOnlyList<WebSocketOutboundMessage>> OnConnectedAsync(
        CancellationToken ct
    ) =>
        ValueTask.FromResult<IReadOnlyList<WebSocketOutboundMessage>>([]);

    public ValueTask<IReadOnlyList<WebSocketOutboundMessage>> EncodeAudioAsync(
        ReadOnlyMemory<byte> pcm16Audio,
        CancellationToken ct
    )
    {
        // The host may hand over seconds of buffered audio at once.
        var frames = new List<WebSocketOutboundMessage>();
        for (var offset = 0; offset < pcm16Audio.Length; offset += Reson8StreamingSession.MaxFrameBytes)
        {
            var count = Math.Min(Reson8StreamingSession.MaxFrameBytes, pcm16Audio.Length - offset);
            frames.Add(new WebSocketOutboundMessage(pcm16Audio.Slice(offset, count).ToArray(), WebSocketMessageType.Binary));
        }

        return ValueTask.FromResult<IReadOnlyList<WebSocketOutboundMessage>>(frames);
    }

    public ValueTask<WebSocketFinalizePlan> BeginFinalizeAsync(CancellationToken ct)
    {
        _flushId = Guid.NewGuid().ToString();
        var json = JsonSerializer.Serialize(
            new Dictionary<string, string>
            {
                ["type"] = "flush_request",
                ["id"] = _flushId,
            }
        );
        return ValueTask.FromResult(
            new WebSocketFinalizePlan(
                [
                    new WebSocketOutboundMessage(
                        Encoding.UTF8.GetBytes(json),
                        WebSocketMessageType.Text
                    ),
                ]
            )
        );
    }

    public WebSocketInboundResult HandleMessage(
        WebSocketMessageType type,
        ReadOnlyMemory<byte> completePayload
    )
    {
        if (type != WebSocketMessageType.Text)
            return WebSocketInboundResult.Empty;

        var json = Encoding.UTF8.GetString(completePayload.Span);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var eventType =
                root.TryGetProperty("type", out var typeElement)
                && typeElement.ValueKind == JsonValueKind.String
                    ? typeElement.GetString()
                    : null;
            if (
                string.Equals(
                    eventType,
                    "flush_confirmation",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                var responseId =
                    root.TryGetProperty("id", out var idElement)
                    && idElement.ValueKind == JsonValueKind.String
                        ? idElement.GetString()
                        : null;
                return string.Equals(
                    responseId,
                    _flushId,
                    StringComparison.Ordinal
                )
                    ? new WebSocketInboundResult(
                        [],
                        WebSocketSessionSignal.Terminal
                    )
                    : WebSocketInboundResult.Empty;
            }

            var transcript = _collector.ApplyEvent(json);
            return transcript is null
                ? WebSocketInboundResult.Empty
                : new WebSocketInboundResult([transcript]);
        }
        catch (JsonException ex)
        {
            return new WebSocketInboundResult(
                [],
                Fault: new InvalidOperationException(
                    "Reson8 sent malformed JSON.",
                    ex
                )
            );
        }
        catch (InvalidOperationException ex)
        {
            return new WebSocketInboundResult([], Fault: ex);
        }
    }
}

internal sealed class Reson8TranscriptCollector
{
    private readonly List<string> _finals = [];
    private readonly HashSet<string> _finalLanguages = new(StringComparer.OrdinalIgnoreCase);
    private bool _finalWithoutLanguage;
    private string _interim = "";

    public bool IsFlushConfirmed { get; private set; }
    public string FinalText => string.Join(" ", _finals);

    // Reson8 detects the language per utterance, so only a transcript whose finals all
    // report the same one has a language.
    public string? DetectedLanguage =>
        !_finalWithoutLanguage && _finalLanguages.Count == 1 ? _finalLanguages.Single() : null;

    public StreamingTranscriptEvent? ApplyEvent(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var type = GetString(root, "type");
        if (string.IsNullOrWhiteSpace(type))
            return null;

        if (type.Equals("flush_confirmation", StringComparison.OrdinalIgnoreCase))
        {
            IsFlushConfirmed = true;
            return null;
        }

        if (type.Contains("error", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Reson8Plugin.ExtractApiError(json));

        if (!type.Equals("transcript", StringComparison.OrdinalIgnoreCase))
            return null;

        var text = GetString(root, "text")?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var isFinal = GetBool(root, "is_final");
        // Interim results carry an empty language.
        var language = GetString(root, "language")?.Trim();
        if (string.IsNullOrEmpty(language))
            language = null;

        if (isFinal)
        {
            _finals.Add(text);
            _interim = "";
        }
        else
        {
            _interim = text;
        }

        return new StreamingTranscriptEvent(text, isFinal) { DetectedLanguage = language };
    }

    public string ApplyEvent(StreamingTranscriptEvent evt)
    {
        if (evt.IsFinal)
        {
            var trimmed = evt.Text.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed))
            {
                _finals.Add(trimmed);
                if (evt.DetectedLanguage is { } language)
                    _finalLanguages.Add(language);
                else
                    _finalWithoutLanguage = true;
            }

            _interim = "";
        }
        else
        {
            _interim = evt.Text.Trim();
        }

        return CurrentText;
    }

    private string CurrentText
    {
        get
        {
            var parts = _finals.ToList();
            if (!string.IsNullOrWhiteSpace(_interim))
                parts.Add(_interim);
            return string.Join(" ", parts);
        }
    }

    private static bool GetBool(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var element)
        && element.ValueKind == JsonValueKind.True;

    private static string? GetString(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var element)
        && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;
}
