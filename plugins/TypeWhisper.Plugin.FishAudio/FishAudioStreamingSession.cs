using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using TypeWhisper.Plugins.Shared.Net;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.WebSockets;

namespace TypeWhisper.Plugin.FishAudio;

/// <summary>Fish Audio refused a live session's settings (<c>invalid_config</c>) before it started.</summary>
internal sealed class FishAudioConfigRejectedException()
    : InvalidOperationException("Fish Audio rejected the live session's settings (invalid_config).");

/// <summary>Streams a dictation to Fish Audio's Transcribe Stream 2 while it is recorded.</summary>
/// <remarks>https://docs.fish.audio/api-reference/endpoint/websocket/asr-realtime</remarks>
internal sealed class FishAudioStreamingSession : IStreamingSession, IStreamingSessionHealth, IStreamingSessionFinalizeTimeout
{
    // Covers the upgrade, the config and Fish Audio's session_started.
    private static readonly TimeSpan s_startTimeout = TimeSpan.FromSeconds(15);

    // The same handling as ClientWebSocketTransport, which older hosts lack.
    private static readonly HttpMessageInvoker s_handshakeInvoker = new(NoRedirectHttp.CreateHandler(useCookies: false));

    private readonly WebSocketSessionPump _pump;

    private FishAudioStreamingSession(WebSocketSessionPump pump)
    {
        _pump = pump;
    }

    public Exception? Fault => _pump.Fault;

    // session_done follows the last committed turn, 0.2 s after the stop in TypeWhisper's benchmark.
    public TimeSpan FinalizeTimeout => TimeSpan.FromSeconds(10);

    public event Action<StreamingTranscriptEvent>? TranscriptReceived
    {
        add => _pump.TranscriptReceived += value;
        remove => _pump.TranscriptReceived -= value;
    }

    internal static async Task<IStreamingSession> ConnectAsync(string key, FishAudioStreamRequest request, CancellationToken ct)
    {
        var adapter = new FishAudioWebSocketAdapter(key, request);
        var options = await adapter.GetConnectionOptionsAsync(ct);
        var socket = new ClientWebSocket();
        // Keeps the upgrade's status, so a refused key reads as one instead of a network failure.
        socket.Options.CollectHttpResponseDetails = true;
        foreach (var (name, value) in options.Headers ?? new Dictionary<string, string>())
            socket.Options.SetRequestHeader(name, value);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(s_startTimeout);
        try
        {
            try
            {
                await socket.ConnectAsync(options.Uri, s_handshakeInvoker, deadline.Token);
            }
            catch (WebSocketException ex) when (ex.InnerException is PluginRequestException redirected)
            {
                socket.Dispose();
                throw redirected;
            }
            catch (WebSocketException ex) when (!deadline.IsCancellationRequested)
            {
                var status = (int)socket.HttpStatusCode;
                var code = UpgradeErrorCode(socket.HttpResponseHeaders);
                socket.Dispose();
                if (status >= 400)
                    throw FishAudioPlugin.Rejected(status, code, live: true);
                throw new PluginRequestException(
                    "Could not open the Fish Audio live session.", PluginRequestFailureKind.Network, innerException: ex);
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            // The pump owns the socket from here and disposes it if the start fails.
            return await StartAsync(adapter, new ClientWebSocketTransport(socket), deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Fish Audio did not start the live session.");
        }
    }

    /// <summary>The <c>x-fish-error-code</c> of a refused upgrade, such as <c>insufficient_scope</c>, when it is an identifier.</summary>
    internal static string? UpgradeErrorCode(IReadOnlyDictionary<string, IEnumerable<string>>? headers) =>
        headers?.FirstOrDefault(h => h.Key.Equals("x-fish-error-code", StringComparison.OrdinalIgnoreCase)).Value?
            .FirstOrDefault() is { } code && FishAudioWebSocketAdapter.SafeIdentifier().IsMatch(code)
            ? code
            : null;

    internal static async Task<FishAudioStreamingSession> StartAsync(
        FishAudioWebSocketAdapter adapter,
        IWebSocketTransport connectedTransport,
        CancellationToken ct) =>
        new(await WebSocketSessionPump.StartConnectedAsync(adapter, connectedTransport, ct));

    public Task SendAudioAsync(ReadOnlyMemory<byte> pcm16Audio, CancellationToken ct) =>
        _pump.SendAudioAsync(pcm16Audio, ct);

    public Task FinalizeAsync(CancellationToken ct) => _pump.FinalizeAsync(ct);

    // Fish Audio bills the time a session is open, so a cancelled dictation closes it at once.
    public ValueTask DisposeAsync() => _pump.DisposeAsync();
}

/// <summary>
/// Transcribe Stream 2's protocol. Every message is a MessagePack map in a binary frame. The session sends <c>config</c>
/// with manual turn detection (the turn ends when the recording does) and waits for <c>session_started</c> before any
/// audio, so a refused setting fails before the recording streams. Audio goes out as 16 kHz PCM16 in <c>audio</c>
/// messages of 100 ms. <c>draft</c> holds the live text of the open turn, <c>committed</c> the final text of a turn. At
/// the stop the session sends <c>audio_done</c> and waits for <c>session_done</c>.
/// </summary>
/// <remarks>
/// The host joins final events with line breaks, but Chinese and Japanese turns join without spaces. So every update is
/// a preview of the whole transcript, and the whole final text arrives as one final event at <c>session_done</c>. A
/// session that ends any other way fails, and the host transcribes the complete recording instead.
/// </remarks>
internal sealed partial class FishAudioWebSocketAdapter(string apiKey, FishAudioStreamRequest request) : IWebSocketSessionAdapter
{
    private static readonly Uri s_realtimeUri = new("wss://api.fish.audio/v1/asr/realtime");
    internal const int FrameBytes = 3200; // 100 ms, mono PCM16 at 16 kHz.

    private static readonly byte[] s_audioDoneMessage =
        FishAudioMessagePack.Encode(new Dictionary<string, object?> { ["type"] = "audio_done" });

    // Send side only; the pump serializes the send callbacks.
    private readonly MemoryStream _audioBuffer = new();

    // Set by the send side, read by the receive loop.
    private int _audioDoneSent;

    // Receive-loop state only (HandleMessage), so it needs no synchronization.
    private readonly SortedDictionary<long, (string Text, bool Committed)> _turns = [];
    private bool _started;
    private readonly Dictionary<long, string> _turnLanguages = [];
    private string _previewText = "";

    public string ProviderName => "Fish Audio";
    public WebSocketReadinessPolicy Readiness => WebSocketReadinessPolicy.Require("session_started");
    public WebSocketTerminalPolicy Terminal => WebSocketTerminalPolicy.Require("session_done");
    public WebSocketKeepAlivePolicy? KeepAlive => null;
    public WebSocketClosePolicy ClosePolicy => WebSocketClosePolicy.Default;

    public ValueTask<WebSocketConnectionOptions> GetConnectionOptionsAsync(CancellationToken ct) =>
        ValueTask.FromResult(new WebSocketConnectionOptions(
            s_realtimeUri,
            new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer " + apiKey,
                // Without it Fish Audio uses Transcribe Stream 1.
                ["model"] = FishAudioModels.StreamModelId,
            }));

    public ValueTask<IReadOnlyList<WebSocketOutboundMessage>> OnConnectedAsync(CancellationToken ct) =>
        ValueTask.FromResult<IReadOnlyList<WebSocketOutboundMessage>>(
            [new WebSocketOutboundMessage(FishAudioMessagePack.Encode(request.Config()), WebSocketMessageType.Binary)]);

    public ValueTask<IReadOnlyList<WebSocketOutboundMessage>> EncodeAudioAsync(
        ReadOnlyMemory<byte> pcm16Audio,
        CancellationToken ct)
    {
        _audioBuffer.Write(pcm16Audio.Span);
        if (_audioBuffer.Length < FrameBytes)
            return ValueTask.FromResult<IReadOnlyList<WebSocketOutboundMessage>>([]);

        var messages = new List<WebSocketOutboundMessage>();
        var buffered = _audioBuffer.GetBuffer();
        var offset = 0;
        while (_audioBuffer.Length - offset >= FrameBytes)
        {
            messages.Add(AudioFrame(buffered.AsMemory(offset, FrameBytes)));
            offset += FrameBytes;
        }

        var remaining = (int)_audioBuffer.Length - offset;
        buffered.AsSpan(offset, remaining).CopyTo(buffered);
        _audioBuffer.SetLength(remaining);
        _audioBuffer.Position = remaining;
        return ValueTask.FromResult<IReadOnlyList<WebSocketOutboundMessage>>(messages);
    }

    public ValueTask<WebSocketFinalizePlan> BeginFinalizeAsync(CancellationToken ct)
    {
        var messages = new List<WebSocketOutboundMessage>(2);
        // Whole samples only; a trailing odd byte is half a sample.
        var residual = (int)_audioBuffer.Length & ~1;
        if (residual > 0)
            messages.Add(AudioFrame(_audioBuffer.GetBuffer().AsMemory(0, residual)));
        _audioBuffer.SetLength(0);

        // Set first: the receive loop may read session_done before this send returns.
        Volatile.Write(ref _audioDoneSent, 1);
        messages.Add(new WebSocketOutboundMessage(s_audioDoneMessage, WebSocketMessageType.Binary));
        return ValueTask.FromResult(new WebSocketFinalizePlan(messages));
    }

    private static WebSocketOutboundMessage AudioFrame(ReadOnlyMemory<byte> pcm16Audio) =>
        new(FishAudioMessagePack.Encode(new Dictionary<string, object?> { ["type"] = "audio", ["data"] = pcm16Audio }),
            WebSocketMessageType.Binary);

    public WebSocketInboundResult HandleMessage(WebSocketMessageType type, ReadOnlyMemory<byte> completePayload)
    {
        // Fish Audio sends MessagePack in binary frames only.
        if (type != WebSocketMessageType.Binary)
            return WebSocketInboundResult.Empty;

        Dictionary<string, object?> map;
        try
        {
            if (FishAudioMessagePack.Decode(completePayload.Span) is not Dictionary<string, object?> decoded)
                return Fault("Fish Audio returned an unexpected live response.");
            map = decoded;
        }
        catch (InvalidDataException)
        {
            return Fault("Fish Audio returned an invalid live response.");
        }

        switch (String(map, "type"))
        {
            case "session_started":
                // A wrong model header silently falls back to Transcribe Stream 1.
                if (map.GetValueOrDefault("config") is Dictionary<string, object?> config
                    && String(config, "model") is { } model
                    && model != FishAudioModels.StreamModelId)
                {
                    return Fault("Fish Audio started the live session with another model.");
                }

                _started = true;
                return new WebSocketInboundResult([], WebSocketSessionSignal.Ready);
            case "draft":
                if (Integer(map, "turn_index") is { } draftTurn
                    && !(_turns.TryGetValue(draftTurn, out var open) && open.Committed))
                {
                    return Update(draftTurn, String(map, "text"), committed: false);
                }

                return WebSocketInboundResult.Empty;
            case "committed":
                var turn = Integer(map, "turn_index") ?? (_turns.Count == 0 ? 0 : _turns.Keys.Max() + 1);
                if (String(map, "language_code") is { Length: > 0 } language && LanguageCode(language) is { } code)
                    _turnLanguages[turn] = code;
                return Update(turn, String(map, "text"), committed: true);
            case "session_done":
                if (Volatile.Read(ref _audioDoneSent) == 0)
                    return Fault("Fish Audio ended the live session before the dictation ended.");
                var text = CurrentText;
                return new WebSocketInboundResult(
                    text.Length == 0
                        ? []
                        : [new StreamingTranscriptEvent(text, true) { DetectedLanguage = TranscriptLanguage }],
                    WebSocketSessionSignal.Terminal);
            case "error":
                return HandleError(map);
            case null:
                return Fault("Fish Audio returned an unexpected live response.");
            default:
                return WebSocketInboundResult.Empty;
        }
    }

    /// <remarks>
    /// A recoverable error keeps the session; after <c>engine_error</c> a degraded commit follows.
    /// <c>server_restarting</c> asks for a new session, which would miss the speech so far. Fish Audio's message is left
    /// out, so no request content reaches logs.
    /// </remarks>
    private WebSocketInboundResult HandleError(Dictionary<string, object?> map)
    {
        var errorType = String(map, "error_type") is { } value && SafeIdentifier().IsMatch(value) ? value : null;
        if (map.GetValueOrDefault("recoverable") is true && errorType != "server_restarting")
            return WebSocketInboundResult.Empty;
        if (errorType == "invalid_config" && !_started)
            return new WebSocketInboundResult([], Fault: new FishAudioConfigRejectedException());
        return Fault("Fish Audio rejected the live transcription" + (errorType is null ? "." : $" ({errorType})."));
    }

    private WebSocketInboundResult Update(long turn, string? text, bool committed)
    {
        _turns[turn] = ((text ?? "").Trim(), committed);
        var preview = CurrentText;
        // An empty preview is sent too when the text so far is gone, such as after an empty commit.
        if (preview == _previewText)
            return WebSocketInboundResult.Empty;

        _previewText = preview;
        return new WebSocketInboundResult([new StreamingTranscriptEvent(preview, false)]);
    }

    /// <summary>
    /// The language the turns with text agree on, or the pinned hint when none reported one. Turns in different languages
    /// name none, so the host does not take a mixed transcript for one language.
    /// </summary>
    private string? TranscriptLanguage
    {
        get
        {
            var languages = _turns
                .Where(turn => turn.Value.Text.Length > 0)
                .Select(turn => _turnLanguages.GetValueOrDefault(turn.Key))
                .OfType<string>()
                .Distinct()
                .ToList();
            return languages.Count switch
            {
                0 => request.PinnedLanguage,
                1 => languages[0],
                _ => null,
            };
        }
    }

    /// <summary>The final text of every committed turn and the draft of the open one, in turn order.</summary>
    private string CurrentText => JoinedText(_turns.Values.Select(turn => turn.Text));

    /// <summary>Joins turn texts with a space, except between Chinese or Japanese characters, which are written without spaces.</summary>
    internal static string JoinedText(IEnumerable<string> texts)
    {
        var joined = new StringBuilder();
        foreach (var text in texts)
        {
            if (text.Length == 0)
                continue;
            if (joined.Length > 0
                && !(IsWrittenWithoutSpaces(LastCodePoint(joined)) && IsWrittenWithoutSpaces(FirstCodePoint(text))))
            {
                joined.Append(' ');
            }

            joined.Append(text);
        }

        return joined.ToString();
    }

    private static int FirstCodePoint(string text) =>
        char.IsHighSurrogate(text[0]) && text.Length > 1 && char.IsLowSurrogate(text[1])
            ? char.ConvertToUtf32(text[0], text[1])
            : text[0];

    private static int LastCodePoint(StringBuilder text)
    {
        var index = text.Length - 1;
        return char.IsLowSurrogate(text[index]) && index > 0 && char.IsHighSurrogate(text[index - 1])
            ? char.ConvertToUtf32(text[index - 1], text[index])
            : text[index];
    }

    /// <summary>Chinese and Japanese put no spaces between words or after their punctuation. Korean does, so Hangul is not included.</summary>
    private static bool IsWrittenWithoutSpaces(int codePoint) => codePoint is
        >= 0x3000 and <= 0x303F // CJK symbols and punctuation
        or >= 0x3040 and <= 0x30FF // Hiragana and Katakana
        or >= 0x3400 and <= 0x4DBF // CJK extension A
        or >= 0x4E00 and <= 0x9FFF // CJK ideographs
        or >= 0xF900 and <= 0xFAFF // CJK compatibility ideographs
        or >= 0xFF00 and <= 0xFFEF // Halfwidth and fullwidth forms
        or >= 0x20000 and <= 0x323AF; // CJK extensions B to H

    private static WebSocketInboundResult Fault(string message) =>
        new([], Fault: new InvalidOperationException(message));

    private static string? String(Dictionary<string, object?> map, string key) => map.GetValueOrDefault(key) as string;

    private static long? Integer(Dictionary<string, object?> map, string key) => map.GetValueOrDefault(key) switch
    {
        long value => value,
        // ReSharper disable once CompareOfFloatsByEqualityOperator -- exact on purpose: only a whole-number double is a turn index.
        double value when double.IsFinite(value) && value == Math.Floor(value) && Math.Abs(value) < 1e15 => (long)value,
        _ => null,
    };

    /// <summary>The two-letter code of a reported language such as <c>de</c> or <c>pt-BR</c>.</summary>
    private static string? LanguageCode(string language)
    {
        var code = language.Trim().Split('-', '_')[0].ToLowerInvariant();
        return SafeIdentifier().IsMatch(code) ? code : null;
    }

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,64}$")]
    internal static partial Regex SafeIdentifier();
}
