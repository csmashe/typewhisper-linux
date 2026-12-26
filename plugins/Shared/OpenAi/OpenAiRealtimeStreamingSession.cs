// ReSharper disable MemberCanBePrivate.Global
// ReSharper disable UnusedAutoPropertyAccessor.Global

using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.WebSockets;

namespace TypeWhisper.Plugins.Shared.OpenAi;

internal sealed class OpenAiRealtimeStreamingSession : IStreamingSession, IStreamingSessionHealth
{
    internal const string LegacyModelId = "gpt-realtime-whisper";
    internal const string LiveModelId = "gpt-live-transcribe";

    internal static bool IsLiveModel(string modelId, string protocol = "auto") => protocol switch
    {
        "live" => true,
        "whisper" => false,
        _ => !modelId.Equals(LegacyModelId, StringComparison.OrdinalIgnoreCase)
            && !modelId.StartsWith($"{LegacyModelId}-", StringComparison.OrdinalIgnoreCase),
    };

    internal static Uri OpenAiRealtimeEndpoint { get; } =
        new("wss://api.openai.com/v1/realtime?intent=transcription");
    internal const int SourceSampleRate = 16_000;
    internal const int TargetSampleRate = 24_000;

    private readonly WebSocketSessionPump _pump;
    private readonly OpenAiRealtimeWebSocketAdapter _adapter;

    private OpenAiRealtimeStreamingSession(
        WebSocketSessionPump pump,
        OpenAiRealtimeWebSocketAdapter adapter
    )
    {
        _pump = pump;
        _adapter = adapter;
    }

    public Exception? Fault => _pump.Fault;

    public event Action<StreamingTranscriptEvent>? TranscriptReceived
    {
        add => _pump.TranscriptReceived += value;
        remove => _pump.TranscriptReceived -= value;
    }

    public static async Task<OpenAiRealtimeStreamingSession> ConnectAsync(
        Uri endpoint,
        IReadOnlyDictionary<string, string> headers,
        string modelId,
        IReadOnlyList<string> languageHints,
        string? prompt,
        bool useServerVad,
        string realtimeProtocol,
        CancellationToken ct,
        IWebSocketTransportFactory? transportFactory = null,
        IReadOnlyList<string>? keywords = null
    )
    {
        var adapter = new OpenAiRealtimeWebSocketAdapter(
            endpoint,
            headers,
            modelId,
            languageHints,
            prompt,
            useServerVad,
            sendSessionUpdate: true,
            realtimeProtocol,
            keywords
        );
        var pump = await WebSocketSessionPump.ConnectAsync(adapter, ct, transportFactory: transportFactory);
        return new OpenAiRealtimeStreamingSession(pump, adapter);
    }

    // ReSharper disable once UnusedMember.Global -- file-linked into both OpenAI plugins; only the OpenAI plugin and its tests call this
    internal static async Task<OpenAiRealtimeStreamingSession> CreateConnectedSessionForTests(
        WebSocket ws
    )
    {
        if (ws.State != WebSocketState.Open)
            throw new InvalidOperationException("The test WebSocket must already be open.");

        var adapter = new OpenAiRealtimeWebSocketAdapter(
            OpenAiRealtimeEndpoint,
            CreateRealtimeHeaders(""),
            LegacyModelId,
            [],
            null,
            useServerVad: true,
            sendSessionUpdate: false
        );
        var pump = await WebSocketSessionPump.StartConnectedAsync(
            adapter,
            new ClientWebSocketTransport(ws),
            CancellationToken.None
        );
        return new OpenAiRealtimeStreamingSession(pump, adapter);
    }

    // ReSharper disable once UnusedMember.Global -- file-linked into both OpenAI plugins; only the OpenAI plugin and its tests call this
    public static Task<PluginTranscriptionResult> TranscribeWavAsync(
        string apiKey,
        string modelId,
        byte[] wavAudio,
        IReadOnlyList<string> languageHints,
        string? prompt,
        CancellationToken ct,
        IReadOnlyList<string>? keywords = null
    ) =>
        TranscribeWavAsync(
            OpenAiRealtimeEndpoint,
            CreateRealtimeHeaders(apiKey),
            modelId,
            wavAudio,
            languageHints,
            prompt,
            realtimeProtocol: "auto",
            ct,
            keywords: keywords
        );

    public static async Task<PluginTranscriptionResult> TranscribeWavAsync(
        Uri endpoint,
        IReadOnlyDictionary<string, string> headers,
        string modelId,
        byte[] wavAudio,
        IReadOnlyList<string> languageHints,
        string? prompt,
        string realtimeProtocol,
        CancellationToken ct,
        IWebSocketTransportFactory? transportFactory = null,
        IReadOnlyList<string>? keywords = null
    )
    {
        await using var session = await ConnectAsync(
            endpoint,
            headers,
            modelId,
            languageHints,
            prompt,
            useServerVad: false,
            realtimeProtocol,
            ct,
            transportFactory,
            keywords
        );
        var pcm = ExtractPcm16Data(wavAudio);
        const int chunkBytes = SourceSampleRate * sizeof(short) / 5;
        for (var offset = 0; offset < pcm.Length; offset += chunkBytes)
        {
            var length = Math.Min(chunkBytes, pcm.Length - offset);
            await session.SendAudioAsync(pcm.AsMemory(offset, length), ct);
        }

        await session.FinalizeAsync(ct);
        await session.WaitForCompletedTranscriptAsync(
            TimeSpan.FromSeconds(10),
            ct
        );
        return new PluginTranscriptionResult(
            session._adapter.Collector.CurrentText,
            IsLiveModel(modelId, realtimeProtocol) ? null : languageHints.Count > 0 ? languageHints[0] : null,
            0,
            NoSpeechProbability: null
        );
    }

    // ReSharper disable once UnusedMember.Global -- file-linked into both OpenAI plugins; only the OpenAI plugin and its tests call this
    internal static Uri BuildRealtimeUri() => OpenAiRealtimeEndpoint;

    internal static IReadOnlyDictionary<string, string> CreateRealtimeHeaders(
        string apiKey
    ) =>
        new Dictionary<string, string>
        {
            ["Authorization"] = $"Bearer {apiKey}",
        };

    internal static string CreateSessionUpdatePayload(
        string modelId,
        IReadOnlyList<string> languageHints,
        string? prompt,
        bool useServerVad,
        string realtimeProtocol = "auto",
        IReadOnlyList<string>? keywords = null
    )
    {
        var transcription = new Dictionary<string, object?>
        {
            ["model"] = modelId,
        };

        if (IsLiveModel(modelId, realtimeProtocol))
        {
            if (languageHints.Count > 0)
                transcription["languages"] = languageHints;
            if (keywords is { Count: > 0 })
                transcription["keywords"] = keywords;
            transcription["delay"] = "low";
        }
        else if ((languageHints.Count > 0 ? languageHints[0] : null) is { } language)
            transcription["language"] = language;
        if (!string.IsNullOrWhiteSpace(prompt))
            transcription["prompt"] = prompt;

        object? turnDetection =
            useServerVad
                ? new Dictionary<string, object?> { ["type"] = "server_vad" }
                : null;

        var payload = new Dictionary<string, object?>
        {
            ["type"] = "session.update",
            ["session"] = new Dictionary<string, object?>
            {
                ["type"] = "transcription",
                ["audio"] = new Dictionary<string, object?>
                {
                    ["input"] = new Dictionary<string, object?>
                    {
                        ["format"] = new Dictionary<string, object?>
                        {
                            ["type"] = "audio/pcm",
                            ["rate"] = TargetSampleRate,
                        },
                        ["transcription"] = transcription,
                        ["turn_detection"] = turnDetection,
                    },
                },
            },
        };

        return JsonSerializer.Serialize(payload);
    }

    internal static string CreateAudioAppendPayload(
        ReadOnlySpan<byte> pcm16Audio
    )
    {
        var resampled = Resample16KPcmTo24K(pcm16Audio);
        return JsonSerializer.Serialize(
            new Dictionary<string, object?>
            {
                ["type"] = "input_audio_buffer.append",
                ["audio"] = Convert.ToBase64String(resampled),
            }
        );
    }

    public Task SendAudioAsync(ReadOnlyMemory<byte> pcm16Audio, CancellationToken ct) =>
        _pump.SendAudioAsync(pcm16Audio, ct);

    public Task FinalizeAsync(CancellationToken ct) => _pump.FinalizeAsync(ct);

    public ValueTask DisposeAsync() => _pump.DisposeAsync();

    private async Task WaitForCompletedTranscriptAsync(
        TimeSpan timeout,
        CancellationToken ct
    )
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            ct,
            timeoutCts.Token
        );
        while (!linked.Token.IsCancellationRequested)
        {
            if (_adapter.Collector.HasCompletedTranscript)
                return;

            try
            {
                await Task.Delay(50, linked.Token);
            }
            catch (OperationCanceledException)
            {
                // The timeout is a deadline, not a failure: TranscribeWavAsync still returns
                // whatever the collector accumulated. Only the caller's own token throws.
                break;
            }
        }

        ct.ThrowIfCancellationRequested();
    }

    internal static byte[] Resample16KPcmTo24K(
        ReadOnlySpan<byte> pcm16Audio
    )
    {
        var sourceSampleCount = pcm16Audio.Length / sizeof(short);
        if (sourceSampleCount == 0)
            return [];

        var targetSampleCount = Math.Max(
            1,
            (int)Math.Round(
                sourceSampleCount * (double)TargetSampleRate / SourceSampleRate
            )
        );
        var output = new byte[targetSampleCount * sizeof(short)];

        for (var targetIndex = 0; targetIndex < targetSampleCount; targetIndex++)
        {
            var sourcePosition =
                targetIndex * (double)SourceSampleRate / TargetSampleRate;
            var lowerIndex = Math.Min(
                (int)Math.Floor(sourcePosition),
                sourceSampleCount - 1
            );
            var upperIndex = Math.Min(lowerIndex + 1, sourceSampleCount - 1);
            var fraction = sourcePosition - lowerIndex;
            var lower = ReadSample(pcm16Audio, lowerIndex);
            var upper = ReadSample(pcm16Audio, upperIndex);
            var sample = (short)Math.Clamp(
                (int)Math.Round(lower + (upper - lower) * fraction),
                short.MinValue,
                short.MaxValue
            );
            BinaryPrimitives.WriteInt16LittleEndian(
                output.AsSpan(targetIndex * sizeof(short)),
                sample
            );
        }

        return output;
    }

    private static short ReadSample(
        ReadOnlySpan<byte> pcm16Audio,
        int sampleIndex
    ) =>
        BinaryPrimitives.ReadInt16LittleEndian(
            pcm16Audio.Slice(sampleIndex * sizeof(short), sizeof(short))
        );

    internal static byte[] ExtractPcm16Data(byte[] wavAudio)
    {
        if (wavAudio.Length <= 44)
            return [];

        for (var offset = 12; offset + 8 <= wavAudio.Length;)
        {
            var chunkId = Encoding.ASCII.GetString(wavAudio, offset, 4);
            var chunkSize = BinaryPrimitives.ReadInt32LittleEndian(
                wavAudio.AsSpan(offset + 4, 4)
            );
            var dataStart = offset + 8;
            if (chunkSize < 0 || chunkSize > wavAudio.Length - dataStart)
                break;
            if (chunkId == "data")
                return wavAudio[dataStart..(dataStart + chunkSize)];
            offset = dataStart + chunkSize + (chunkSize & 1);
        }

        return wavAudio[44..];
    }
}

internal sealed class OpenAiRealtimeWebSocketAdapter(
    Uri endpoint,
    IReadOnlyDictionary<string, string> headers,
    string modelId,
    IReadOnlyList<string> languageHints,
    string? prompt,
    bool useServerVad,
    bool sendSessionUpdate,
    string realtimeProtocol = "auto",
    IReadOnlyList<string>? keywords = null
) : IWebSocketSessionAdapter
{
    private readonly Lock _audioStateLock = new();
    private long _appendedAudioWatermark;
    private long _committedAudioWatermark;
    private long? _pendingExplicitCommitWatermark;
    private string? _lastCommittedItemId;
    private string? _finalItemId;
    private bool _finalizationStarted;

    internal OpenAiRealtimeTranscriptCollector Collector { get; } = new();

    public string ProviderName => "OpenAI realtime";
    public WebSocketReadinessPolicy Readiness => WebSocketReadinessPolicy.Immediate;
    public WebSocketTerminalPolicy Terminal =>
        WebSocketTerminalPolicy.Require(
            "every committed item's transcription completion"
        );
    public WebSocketKeepAlivePolicy? KeepAlive => null;
    public WebSocketClosePolicy ClosePolicy => WebSocketClosePolicy.Default;

    public ValueTask<WebSocketConnectionOptions> GetConnectionOptionsAsync(
        CancellationToken ct
    ) =>
        ValueTask.FromResult(
            new WebSocketConnectionOptions(
                endpoint,
                headers
            )
        );

    public ValueTask<IReadOnlyList<WebSocketOutboundMessage>> OnConnectedAsync(
        CancellationToken ct
    ) =>
        ValueTask.FromResult<IReadOnlyList<WebSocketOutboundMessage>>(
            sendSessionUpdate
                ? [
                    TextMessage(
                        OpenAiRealtimeStreamingSession.CreateSessionUpdatePayload(
                            modelId,
                            languageHints,
                            prompt,
                            useServerVad,
                            realtimeProtocol,
                            keywords
                        )
                    ),
                ]
                : []
        );

    public ValueTask<IReadOnlyList<WebSocketOutboundMessage>> EncodeAudioAsync(
        ReadOnlyMemory<byte> pcm16Audio,
        CancellationToken ct
    )
    {
        if (pcm16Audio.Length == 0)
        {
            return ValueTask.FromResult<IReadOnlyList<WebSocketOutboundMessage>>(
                []
            );
        }

        lock (_audioStateLock)
        {
            _appendedAudioWatermark += pcm16Audio.Length;
        }

        return ValueTask.FromResult<IReadOnlyList<WebSocketOutboundMessage>>(
            [
                TextMessage(
                    OpenAiRealtimeStreamingSession.CreateAudioAppendPayload(
                        pcm16Audio.Span
                    )
                ),
            ]
        );
    }

    public ValueTask<WebSocketFinalizePlan> BeginFinalizeAsync(CancellationToken ct)
    {
        lock (_audioStateLock)
        {
            _finalizationStarted = true;
            if (_appendedAudioWatermark > _committedAudioWatermark)
            {
                _pendingExplicitCommitWatermark = _appendedAudioWatermark;
                return ValueTask.FromResult(
                    new WebSocketFinalizePlan(
                        [TextMessage("""{"type":"input_audio_buffer.commit"}""")]
                    )
                );
            }

            _finalItemId = _lastCommittedItemId;
            var alreadyTerminal = _finalItemId is null || TranscriptionsSettled();
            return ValueTask.FromResult(
                new WebSocketFinalizePlan([], alreadyTerminal)
            );
        }
    }

    public WebSocketInboundResult HandleMessage(
        WebSocketMessageType type,
        ReadOnlyMemory<byte> completePayload
    )
    {
        if (type != WebSocketMessageType.Text)
            return WebSocketInboundResult.Empty;

        var json = Encoding.UTF8.GetString(completePayload.Span);
        string? eventType;
        string? itemId;
        try
        {
            (eventType, itemId) = GetProtocolEventMetadata(json);
        }
        catch (JsonException ex)
        {
            return new WebSocketInboundResult(
                [],
                Fault: new InvalidOperationException(
                    "OpenAI realtime sent malformed JSON.",
                    ex
                )
            );
        }

        if (string.IsNullOrWhiteSpace(eventType))
        {
            return new WebSocketInboundResult(
                [],
                Fault: new InvalidOperationException(
                    "OpenAI realtime sent a malformed streaming message."
                )
            );
        }

        if (
            eventType
                is "input_audio_buffer.committed"
                    or "conversation.item.input_audio_transcription.completed"
            && string.IsNullOrWhiteSpace(itemId)
        )
        {
            return new WebSocketInboundResult(
                [],
                Fault: new InvalidOperationException(
                    $"OpenAI realtime {eventType} event omitted item_id."
                )
            );
        }

        IReadOnlyList<StreamingTranscriptEvent> transcripts;
        try
        {
            transcripts = Collector.ApplyEvent(json);
        }
        catch (Exception ex)
        {
            return new WebSocketInboundResult([], Fault: ex);
        }

        bool terminal;
        lock (_audioStateLock)
        {
            if (eventType == "input_audio_buffer.committed")
            {
                var boundary =
                    _pendingExplicitCommitWatermark
                    ?? _appendedAudioWatermark;
                _committedAudioWatermark = Math.Max(
                    _committedAudioWatermark,
                    boundary
                );
                var wasExplicit = _pendingExplicitCommitWatermark is not null;
                _pendingExplicitCommitWatermark = null;
                _lastCommittedItemId = itemId;
                if (_finalizationStarted && wasExplicit)
                    _finalItemId = itemId;
            }

            terminal = TranscriptionsSettled();
        }

        if (Collector.Error is { } providerError)
        {
            return new WebSocketInboundResult(
                [],
                Fault: new InvalidOperationException(providerError)
            );
        }

        return new WebSocketInboundResult(
            transcripts,
            terminal
                ? WebSocketSessionSignal.Terminal
                : WebSocketSessionSignal.None
        );
    }

    // Server VAD can leave several committed items in flight, and completions can
    // arrive out of commit order — waiting on only the final item would drop text
    // from an earlier item still transcribing. Callers must hold _audioStateLock.
    private bool TranscriptionsSettled() =>
        _finalizationStarted
        && _finalItemId is not null
        && !Collector.HasPendingCommittedItem;

    private static WebSocketOutboundMessage TextMessage(string json) =>
        new(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text);

    private static (string? Type, string? ItemId) GetProtocolEventMetadata(
        string json
    )
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var type =
            root.TryGetProperty("type", out var typeElement)
            && typeElement.ValueKind == JsonValueKind.String
                ? typeElement.GetString()
                : null;
        var itemId =
            root.TryGetProperty("item_id", out var itemIdElement)
            && itemIdElement.ValueKind == JsonValueKind.String
                ? itemIdElement.GetString()
                : null;
        return (type, itemId);
    }
}

internal sealed class OpenAiRealtimeTranscriptCollector
{
    // Deltas whose event omitted item_id all share one bucket, so their fragments accumulate in
    // arrival order. A fresh id per event would scatter one utterance across unordered buckets.
    private const string UnidentifiedItemId = "\0unidentified";

    private sealed class Item(string id)
    {
        public string Id { get; } = id;
        public string Text { get; set; } = "";
        public bool Committed { get; set; }
        public bool Completed { get; set; }
        public bool Released { get; set; }
    }

    // ApplyEvent runs on the pump's receive loop while the properties are read by the
    // caller thread, so the items need a gate.
    private readonly Lock _gate = new();

    // Spoken order. The server commits speech in that order but may finish transcribing it in
    // another. An item without a committed event stays where it was first seen.
    private readonly List<Item> _items = [];

    public string CurrentText
    {
        get
        {
            lock (_gate)
            {
                return string.Join(" ", _items.Where(HasText).Select(item => item.Text)).Trim();
            }
        }
    }

    public bool HasCompletedTranscript
    {
        get
        {
            lock (_gate)
                return _items.Exists(item => item.Completed);
        }
    }

    public bool HasPendingCommittedItem
    {
        get
        {
            lock (_gate)
                return _items.Exists(IsPendingCommitted);
        }
    }

    public bool IsSessionReady { get; private set; }
    public string? Error { get; private set; }

    public IReadOnlyList<StreamingTranscriptEvent> ApplyEvent(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        if (!root.TryGetProperty("type", out var typeElement))
            return [];

        var type = typeElement.GetString();
        switch (type)
        {
            case "input_audio_buffer.committed":
                lock (_gate)
                    Commit(GetString(root, "item_id") ?? UnidentifiedItemId);
                return [];
            case "conversation.item.input_audio_transcription.delta":
                lock (_gate)
                {
                    var item = GetOpenItem(GetString(root, "item_id") ?? UnidentifiedItemId);
                    item.Text += GetString(root, "delta") ?? "";
                    return Publish(item);
                }
            case "conversation.item.input_audio_transcription.completed":
                lock (_gate)
                {
                    return Complete(
                        GetString(root, "item_id") ?? UnidentifiedItemId,
                        (GetString(root, "transcript") ?? "").Trim()
                    );
                }
            case "session.updated":
            case "transcription_session.updated":
                IsSessionReady = true;
                return [];
            case "conversation.item.input_audio_transcription.failed":
            case "error":
                Error =
                    ExtractErrorMessage(root)
                    ?? "OpenAI realtime transcription failed";
                return [];
            default:
                return [];
        }
    }

    private void Commit(string id)
    {
        var item = _items.FindLast(known => known.Id == id) ?? new Item(id);
        if (item.Committed || item.Released)
            return;

        item.Committed = true;
        _items.Remove(item);
        _items.Add(item);
    }

    private List<StreamingTranscriptEvent> Complete(string id, string transcript)
    {
        // Only the same text is a repeat. A server that reuses item ids sends new speech.
        var completed = _items.FindLast(known => known.Id == id && known.Completed);
        if (completed is not null && (transcript.Length == 0 || transcript == completed.Text))
            return [];

        var item = GetOpenItem(id);
        item.Text = transcript;
        item.Completed = true;
        return Publish(item);
    }

    // Finals leave in spoken order: appended text cannot be moved later, so a committed item
    // still being transcribed holds back the ones after it. Every batch ends with the newest
    // sentence, held or not, so the preview does not stay on an earlier one.
    private List<StreamingTranscriptEvent> Publish(Item changed)
    {
        var transcripts = new List<StreamingTranscriptEvent>();
        foreach (var item in _items.TakeWhile(item => !IsPendingCommitted(item)))
        {
            if (!item.Completed || item.Released)
                continue;
            item.Released = true;
            if (item.Text.Length > 0)
                transcripts.Add(new StreamingTranscriptEvent(item.Text, true));
        }

        var newest = _items.FindLast(item => HasText(item) && !item.Released);
        if (newest is not null
            && (newest == changed || (transcripts.Count > 0 && newest == _items.FindLast(HasText))))
        {
            transcripts.Add(new StreamingTranscriptEvent(newest.Text, false));
        }

        return transcripts;
    }

    private Item GetOpenItem(string id)
    {
        if (_items.FindLast(known => known.Id == id && !known.Completed) is { } open)
            return open;

        var item = new Item(id);
        _items.Add(item);
        return item;
    }

    private static bool HasText(Item item) => !string.IsNullOrWhiteSpace(item.Text);

    private static bool IsPendingCommitted(Item item) => item is { Committed: true, Completed: false };

    private static string? GetString(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var element)
        && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    private static string? ExtractErrorMessage(JsonElement root)
    {
        // ReSharper disable once InvertIf -- inverting would duplicate the
        // GetString(root, "message") fallback on both exits.
        if (root.TryGetProperty("error", out var error))
        {
            // ReSharper disable once ConvertIfStatementToSwitchStatement -- the Object arm
            // falls through to the shared fallback, which a switch could only re-express
            // with a `when` clause and an empty arm.
            if (error.ValueKind == JsonValueKind.Object)
            {
                if (GetString(error, "message") is { } message)
                    return message;
                if (GetString(error, "type") is { } type)
                    return type;
            }

            if (error.ValueKind == JsonValueKind.String)
                return error.GetString();
        }

        return GetString(root, "message");
    }
}
