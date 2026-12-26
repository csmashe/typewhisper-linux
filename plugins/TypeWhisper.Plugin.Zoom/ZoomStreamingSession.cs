using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.WebSockets;

namespace TypeWhisper.Plugin.Zoom;

/// <summary>Streams a dictation to Zoom Scribe's Live mode while it is recorded.</summary>
internal sealed class ZoomStreamingSession : IStreamingSession, IStreamingSessionHealth, IStreamingSessionFinalizeTimeout
{
    private static readonly TimeSpan s_connectTimeout = TimeSpan.FromSeconds(15);
    private readonly WebSocketSessionPump _pump;

    private ZoomStreamingSession(WebSocketSessionPump pump)
    {
        _pump = pump;
    }

    public Exception? Fault => _pump.Fault;

    // session.closed usually follows the stop by half a second, but the host's 2 s default is too
    // tight for a long dictation's last item; past this the host transcribes the recording instead.
    public TimeSpan FinalizeTimeout => TimeSpan.FromSeconds(10);

    public event Action<StreamingTranscriptEvent>? TranscriptReceived
    {
        add => _pump.TranscriptReceived += value;
        remove => _pump.TranscriptReceived -= value;
    }

    internal static async Task<IStreamingSession> ConnectAsync(string apiKey, ZoomRequest request, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(s_connectTimeout);
        try
        {
            var pump = await WebSocketSessionPump.ConnectAsync(new ZoomWebSocketAdapter(apiKey, request), deadline.Token);
            return new ZoomStreamingSession(pump);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Zoom Scribe did not open the live session in time.");
        }
    }

    public Task SendAudioAsync(ReadOnlyMemory<byte> pcm16Audio, CancellationToken ct) => _pump.SendAudioAsync(pcm16Audio, ct);

    public Task FinalizeAsync(CancellationToken ct) => _pump.FinalizeAsync(ct);

    public ValueTask DisposeAsync() => _pump.DisposeAsync();
}

/// <summary>
///     Scribe's Live protocol: wait for <c>session.created</c>, send one <c>session.update</c> and wait for
///     <c>session.updated</c> before any audio, so a wrong key or a model the account cannot use fails before
///     the dictation streams. Audio goes out as 100 ms binary PCM16 frames. At the stop the adapter sends
///     <c>session.close</c>, and <c>session.closed</c> follows the last <c>transcription.completed</c>.
/// </summary>
/// <remarks>
///     Every update is a preview of the whole transcript, and the whole text is one final event at
///     <c>session.closed</c>: the host joins final events with separators, but Zoom writes Chinese and Japanese
///     without spaces between items. https://developers.zoom.us/docs/ai-services/scribe/live-mode/
/// </remarks>
internal sealed class ZoomWebSocketAdapter(string apiKey, ZoomRequest request, TimeSpan? startTimeout = null)
    : IWebSocketSessionAdapter
{
    private static readonly Uri s_liveUri = new("wss://api.zoom.us/v2/aiservices/scribe/live");

    // 100 ms of mono PCM16 at 16 kHz.
    internal const int FrameBytes = 3200;

    private readonly TimeSpan _startTimeout = startTimeout ?? TimeSpan.FromSeconds(10);
    private readonly TaskCompletionSource _created = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Send side only (serialized by the pump's send gate).
    private readonly MemoryStream _audioBuffer = new();

    // Set by BeginFinalizeAsync, read by HandleMessage on the receive loop.
    private int _closeSent;

    // Receive loop only. Items are kept in the order they started.
    private readonly List<string> _order = [];
    private readonly Dictionary<string, (string Text, bool Completed)> _items = [];
    private string? _detectedLanguage;
    private bool _languagesConflict;
    private string _previewText = "";

    public string ProviderName => "Zoom Scribe";
    public WebSocketReadinessPolicy Readiness => WebSocketReadinessPolicy.Require("session.updated");
    public WebSocketTerminalPolicy Terminal => WebSocketTerminalPolicy.Require("session.closed");
    public WebSocketKeepAlivePolicy? KeepAlive => null;
    public WebSocketClosePolicy ClosePolicy => WebSocketClosePolicy.Default;

    private static byte[] SessionUpdate(ZoomRequest request) =>
        JsonSerializer.SerializeToUtf8Bytes(
            new Dictionary<string, object>
            {
                ["type"] = "session.update",
                ["config"] = request.Config(interimResults: true),
                ["audio"] = new Dictionary<string, object> { ["format"] = "pcm16" },
            }
        );

    public ValueTask<WebSocketConnectionOptions> GetConnectionOptionsAsync(CancellationToken ct) =>
        ValueTask.FromResult(
            new WebSocketConnectionOptions(
                s_liveUri,
                new Dictionary<string, string> { ["Authorization"] = "Bearer " + apiKey },
                ["live-asr"]
            )
        );

    // The receive loop is already running here, so it can complete the wait for session.created.
    public async ValueTask<IReadOnlyList<WebSocketOutboundMessage>> OnConnectedAsync(CancellationToken ct)
    {
        try
        {
            await _created.Task.WaitAsync(_startTimeout, ct);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("Zoom Scribe did not start the live session.");
        }

        return [new WebSocketOutboundMessage(SessionUpdate(request), WebSocketMessageType.Text)];
    }

    public ValueTask<IReadOnlyList<WebSocketOutboundMessage>> EncodeAudioAsync(
        ReadOnlyMemory<byte> pcm16Audio,
        CancellationToken ct
    )
    {
        _audioBuffer.Write(pcm16Audio.Span);
        var messages = new List<WebSocketOutboundMessage>();
        var buffered = _audioBuffer.GetBuffer();
        var offset = 0;
        while (_audioBuffer.Length - offset >= FrameBytes)
        {
            messages.Add(new WebSocketOutboundMessage(buffered.AsSpan(offset, FrameBytes).ToArray(), WebSocketMessageType.Binary));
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
        // Whole samples only.
        var residual = (int)_audioBuffer.Length & ~1;
        if (residual > 0)
            messages.Add(new WebSocketOutboundMessage(_audioBuffer.GetBuffer().AsSpan(0, residual).ToArray(), WebSocketMessageType.Binary));
        _audioBuffer.SetLength(0);

        // Set before the send: session.closed can arrive before the send returns.
        Volatile.Write(ref _closeSent, 1);
        messages.Add(new WebSocketOutboundMessage("""{"type":"session.close"}"""u8.ToArray(), WebSocketMessageType.Text));
        return ValueTask.FromResult(new WebSocketFinalizePlan(messages));
    }

    public WebSocketInboundResult HandleMessage(WebSocketMessageType type, ReadOnlyMemory<byte> completePayload)
    {
        if (type != WebSocketMessageType.Text)
            return WebSocketInboundResult.Empty;

        try
        {
            using var document = JsonDocument.Parse(completePayload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || ZoomPlugin.OptionalString(root, "type") is not { } messageType)
                return Fault("Zoom Scribe sent an unexpected live message.");

            switch (messageType)
            {
                case "session.created":
                    _created.TrySetResult();
                    return WebSocketInboundResult.Empty;
                case "session.updated":
                    return new WebSocketInboundResult([], WebSocketSessionSignal.Ready);
                case "transcription.delta":
                    return ItemId(root) is { } deltaId && !(_items.TryGetValue(deltaId, out var open) && open.Completed)
                        ? Update(deltaId, ZoomPlugin.OptionalString(root, "delta"), completed: false)
                        : WebSocketInboundResult.Empty;
                case "transcription.completed":
                    // An empty transcript is a finished item; a missing one would drop the item's text without a fault.
                    if (ItemId(root) is not { } itemId || ZoomPlugin.OptionalString(root, "transcript") is not { } transcript)
                        return Fault("Zoom Scribe sent an incomplete live transcript.");
                    ReportLanguage(ZoomModels.LanguageCode(ZoomPlugin.OptionalString(root, "language")));
                    return Update(itemId, transcript, completed: true);
                case "session.closed":
                    return Volatile.Read(ref _closeSent) == 0
                        ? Fault("Zoom Scribe closed the live session before the dictation ended.")
                        : Closed();
                case "error":
                    return HandleError(root);
                default:
                    return WebSocketInboundResult.Empty;
            }
        }
        catch (JsonException)
        {
            return Fault("Zoom Scribe sent malformed live JSON.");
        }
    }

    /// <summary>The final text of every finished item and the partial text of the others.</summary>
    internal string CurrentText => ZoomText.Join(_order.Select(id => _items[id].Text));

    // Items that name different languages leave the transcript's language unknown.
    private void ReportLanguage(string? language)
    {
        if (language is null || _languagesConflict || language == _detectedLanguage)
            return;
        _languagesConflict = _detectedLanguage is not null;
        _detectedLanguage = _languagesConflict ? null : language;
    }

    private WebSocketInboundResult Update(string itemId, string? text, bool completed)
    {
        if (!_items.ContainsKey(itemId))
            _order.Add(itemId);
        _items[itemId] = ((text ?? "").Trim(), completed);
        var preview = CurrentText;
        if (preview.Length == 0 || preview == _previewText)
            return WebSocketInboundResult.Empty;
        _previewText = preview;
        return new WebSocketInboundResult([new StreamingTranscriptEvent(preview, false)]);
    }

    private WebSocketInboundResult Closed()
    {
        // session.closed follows the last completed item, so unconfirmed text would be lost.
        if (_items.Values.Any(static item => !item.Completed && item.Text.Length > 0))
            return Fault("Zoom Scribe ended before the final transcript was confirmed.");
        var text = CurrentText;
        IReadOnlyList<StreamingTranscriptEvent> transcripts = text.Length == 0
            ? []
            : [new StreamingTranscriptEvent(text, true) { DetectedLanguage = _languagesConflict ? null : _detectedLanguage ?? request.LanguageCode }];
        return new WebSocketInboundResult(transcripts, WebSocketSessionSignal.Terminal);
    }

    // Only a fatal error ends the session. Zoom's message is left out so no request content reaches logs.
    private WebSocketInboundResult HandleError(JsonElement root)
    {
        var error = root.TryGetProperty("error", out var details) ? details : default;
        if (error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("fatal", out var fatal)
            && fatal.ValueKind == JsonValueKind.False)
            return WebSocketInboundResult.Empty;

        var code = error.ValueKind == JsonValueKind.Object ? ZoomPlugin.Reason(error.GetRawText()) : null;
        return Fault("Zoom Scribe rejected the live transcription request" + (code is null ? "." : $" ({code})."));
    }

    private static string? ItemId(JsonElement root) =>
        ZoomPlugin.OptionalString(root, "item_id") is { Length: > 0 } id ? id : null;

    // Also ends a start still waiting for session.created, which the pump's fault cannot reach.
    private WebSocketInboundResult Fault(string message)
    {
        var exception = new InvalidOperationException(message);
        _created.TrySetException(exception);
        return new WebSocketInboundResult([], Fault: exception);
    }
}

internal static class ZoomText
{
    /// <summary>Joins item texts with a space, except between Chinese or Japanese characters, which Zoom writes without spaces.</summary>
    internal static string Join(IEnumerable<string> texts)
    {
        var joined = new StringBuilder();
        foreach (var text in texts)
        {
            if (text.Length == 0)
                continue;
            if (joined.Length > 0 && !(EndsWithoutSpaces(joined) && StartsWithoutSpaces(text)))
                joined.Append(' ');
            joined.Append(text);
        }

        return joined.ToString();
    }

    private static bool EndsWithoutSpaces(StringBuilder text)
    {
        var last = text.Length - 1;
        return IsWrittenWithoutSpaces(
            char.IsLowSurrogate(text[last]) && last > 0 && char.IsHighSurrogate(text[last - 1])
                ? char.ConvertToUtf32(text[last - 1], text[last])
                : text[last]
        );
    }

    private static bool StartsWithoutSpaces(string text) =>
        IsWrittenWithoutSpaces(
            char.IsHighSurrogate(text[0]) && text.Length > 1 && char.IsLowSurrogate(text[1])
                ? char.ConvertToUtf32(text[0], text[1])
                : text[0]
        );

    // Chinese and Japanese put no spaces between words or after their punctuation. Korean does.
    private static bool IsWrittenWithoutSpaces(int codePoint) =>
        codePoint is >= 0x3000 and <= 0x303F // CJK symbols and punctuation
            or >= 0x3040 and <= 0x30FF // Hiragana and Katakana
            or >= 0x3400 and <= 0x4DBF // CJK extension A
            or >= 0x4E00 and <= 0x9FFF // CJK ideographs
            or >= 0xF900 and <= 0xFAFF // CJK compatibility ideographs
            or >= 0xFF00 and <= 0xFFEF // Halfwidth and fullwidth forms
            or >= 0x20000 and <= 0x323AF; // CJK extensions B to H
}
