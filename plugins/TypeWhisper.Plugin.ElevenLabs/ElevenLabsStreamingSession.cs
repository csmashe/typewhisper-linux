// ReSharper disable MemberCanBePrivate.Global
// Plugin types are instantiated by the host via reflection and invoked through plugin interfaces
// and JSON settings binding; the analyzer cannot see those consumers, so these .Global inspections misfire.

using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TypeWhisper.Plugins.Shared.Net;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.WebSockets;

namespace TypeWhisper.Plugin.ElevenLabs;

internal sealed class ElevenLabsStreamingSession : IStreamingSession, IStreamingSessionHealth
{
    internal const int MinimumBufferedChunkBytes = 3200; // 100 ms at 32,000 B/s.
    internal const int MaximumChunkBytes = 32000; // 1 s at 32,000 B/s.
    internal const int CommitAfterUncommittedBytes = 640000; // 20 s at 32,000 B/s.
    internal const int QuietBytesForCommit = 6400; // 200 ms at 32,000 B/s.
    internal const int QuietSampleAmplitude = 250; // PCM16 amplitude ceiling for the 200 ms quiet run.
    internal const int MaximumUncommittedBytes = 1024000; // 32 s at 32,000 B/s.

    internal const string UnexplainedError = "The live transcription failed.";

    private readonly WebSocketSessionPump _pump;

    private ElevenLabsStreamingSession(WebSocketSessionPump pump)
    {
        _pump = pump;
    }

    internal static async Task<ElevenLabsStreamingSession> CreateConnectedSessionForTests(
        WebSocket ws,
        string? language = null
    )
    {
        var pump = await WebSocketSessionPump.StartConnectedAsync(
            new ElevenLabsWebSocketAdapter("", "scribe_v2_realtime", language, noVerbatim: true),
            new ClientWebSocketTransport(ws),
            CancellationToken.None
        );
        return new ElevenLabsStreamingSession(pump);
    }

    public Exception? Fault => _pump.Fault;

    public event Action<StreamingTranscriptEvent>? TranscriptReceived
    {
        add => _pump.TranscriptReceived += value;
        remove => _pump.TranscriptReceived -= value;
    }

    internal static async Task<ElevenLabsStreamingSession> ConnectAsync(
        ElevenLabsWebSocketAdapter adapter,
        CancellationToken ct
    )
    {
        var pump = await WebSocketSessionPump.ConnectAsync(adapter, ct);
        return new ElevenLabsStreamingSession(pump);
    }

    public Task SendAudioAsync(ReadOnlyMemory<byte> pcm16Audio, CancellationToken ct) =>
        _pump.SendAudioAsync(pcm16Audio, ct);

    public Task FinalizeAsync(CancellationToken ct) => _pump.FinalizeAsync(ct);

    public ValueTask DisposeAsync() => _pump.DisposeAsync();

    internal static Uri BuildRealtimeUri(
        string realtimeModelId,
        string? language,
        bool noVerbatim,
        bool multilangMode = false
    )
    {
        var query = new List<string>
        {
            $"model_id={Uri.EscapeDataString(realtimeModelId)}",
            "audio_format=pcm_16000",
            "commit_strategy=manual",
            "include_timestamps=true",
            "include_language_detection=true",
            $"no_verbatim={(noVerbatim ? "true" : "false")}",
        };

        if (!string.IsNullOrWhiteSpace(language))
            query.Add($"language_code={Uri.EscapeDataString(language)}");

        // Scribe v2 Realtime rejects it.
        if (multilangMode)
            query.Add("multilang_mode=true");

        return new Uri(
            "wss://api.elevenlabs.io/v1/speech-to-text/realtime?"
                + string.Join("&", query)
        );
    }

    internal static string BuildAudioChunkPayload(byte[] pcm16Audio, bool commit) =>
        JsonSerializer.Serialize(
            new Dictionary<string, object>
            {
                ["message_type"] = "input_audio_chunk",
                ["audio_base_64"] = Convert.ToBase64String(pcm16Audio),
                ["sample_rate"] = 16000,
                ["commit"] = commit,
            }
        );

    internal static bool TryParseTranscriptEvent(
        string json,
        out StreamingTranscriptEvent? transcriptEvent,
        out string? error
    ) =>
        TryParseTranscriptEvent(
            json,
            out transcriptEvent,
            out error,
            out _,
            out _
        );

    internal static bool TryParseTranscriptEvent(
        string json,
        out StreamingTranscriptEvent? transcriptEvent,
        out string? error,
        out bool isCommittedTranscript,
        out string? messageType
    )
    {
        transcriptEvent = null;
        error = null;
        isCommittedTranscript = false;
        messageType = null;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (
                root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("message_type", out var messageTypeElement)
                || messageTypeElement.ValueKind != JsonValueKind.String
            )
            {
                error = "ElevenLabs sent a malformed message without a message_type.";
                return false;
            }

            messageType = messageTypeElement.GetString();
            if (string.IsNullOrWhiteSpace(messageType))
            {
                error = "ElevenLabs sent a malformed message with an empty message_type.";
                return false;
            }

            if (messageType == "session_started")
                return false;

            if (IsErrorMessageType(messageType))
            {
                error = ExtractErrorMessage(root) ?? UnexplainedError;
                return false;
            }

            var detectedLanguage =
                root.TryGetProperty("language_code", out var languageElement)
                && languageElement.ValueKind == JsonValueKind.String
                    ? ElevenLabsLanguageCodes.Canonicalize(languageElement.GetString())
                    : null;

            // ReSharper disable once ConvertIfStatementToSwitchStatement -- the middle
            // arm (IsErrorMessageType) is a predicate call, so only the tail could
            // become a switch; splitting would read worse.
            if (messageType == "partial_transcript")
            {
                if (!TryGetText(root, out var text))
                {
                    error = "ElevenLabs sent a malformed partial transcript.";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(text))
                    return false;

                transcriptEvent = new StreamingTranscriptEvent(text, IsFinal: false)
                {
                    DetectedLanguage = detectedLanguage,
                };
                return true;
            }

            if (
                messageType
                is "committed_transcript"
                    or "committed_transcript_with_timestamps"
            )
            {
                isCommittedTranscript = true;
                if (!TryGetText(root, out var text))
                {
                    error = "ElevenLabs sent a malformed committed transcript.";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(text))
                    return false;

                transcriptEvent = new StreamingTranscriptEvent(text, IsFinal: true)
                {
                    DetectedLanguage = detectedLanguage,
                };
                return true;
            }
        }
        catch (JsonException)
        {
            error = "ElevenLabs sent malformed JSON.";
        }

        return false;
    }

    private static bool IsErrorMessageType(string messageType) =>
        messageType switch
        {
            "auth_error"
            or "quota_exceeded"
            or "transcriber_error"
            or "input_error"
            // An unknown language code, for one; its name has no "error" in it.
            or "invalid_request"
            or "error"
            or "commit_throttled"
            or "unaccepted_terms"
            or "rate_limited"
            or "queue_overflow"
            or "resource_exhausted"
            or "session_time_limit_exceeded"
            or "chunk_size_exceeded"
            or "insufficient_audio_activity"
            or "scribe_auth_error"
            or "scribe_quota_exceeded"
            or "scribe_throttled"
            or "scribe_unaccepted_terms"
            or "scribe_rate_limited"
            or "scribe_queue_overflow"
            or "scribe_resource_exhausted"
            or "scribe_session_time_limit_exceeded"
            or "scribe_input_error"
            or "scribe_chunk_size_exceeded"
            or "scribe_insufficient_audio_activity"
            or "scribe_transcriber_error"
            or "scribe_error" => true,
            _ => messageType.Contains("error", StringComparison.OrdinalIgnoreCase),
        };

    private static bool TryGetText(JsonElement root, out string text)
    {
        text = "";
        if (
            !root.TryGetProperty("text", out var textElement)
            || textElement.ValueKind != JsonValueKind.String
        )
        {
            return false;
        }

        text = textElement.GetString() ?? "";
        return true;
    }

    private static string? ExtractErrorMessage(JsonElement root)
    {
        foreach (var propertyName in new[] { "error", "message", "details" })
        {
            if (ProviderAnswer.Text(root, propertyName) is { } text && !string.IsNullOrWhiteSpace(text))
                return text;
        }

        return null;
    }
}

internal sealed class ElevenLabsWebSocketAdapter(
    string apiKey,
    string realtimeModelId,
    string? language,
    bool noVerbatim,
    bool multilangMode = false
) : IWebSocketSessionAdapter
{
    private static readonly char[] s_openingMarks = "\"'“”„‘’‚«»‹›¿¡".ToCharArray();
    private static readonly char[] s_closingMarks = "\"'“”„‘’‚«»‹›.,;:!?…".ToCharArray();

    private readonly MemoryStream _audioBuffer = new();
    private int _uncommittedBytes;
    private int _quietBytes;
    private int _pendingCommits; // Commits not yet answered by a committed transcript.
    private int _finalCommitPending;
    private string? _lastCommittedText;
    private string? _lastCommittedMessageType;

    // On Auto, the timestamped variant is the final text because only it carries the language;
    // until it arrives, the plain variant is live text and waits here.
    private readonly bool _detectsLanguage = string.IsNullOrWhiteSpace(language);
    private readonly Queue<string> _awaitingLanguage = new();
    private bool _unmatchedText;

    public string ProviderName => "ElevenLabs";
    public WebSocketReadinessPolicy Readiness => WebSocketReadinessPolicy.Immediate;
    public WebSocketTerminalPolicy Terminal =>
        WebSocketTerminalPolicy.Require("the final committed transcript");
    public WebSocketKeepAlivePolicy? KeepAlive => null;
    public WebSocketClosePolicy ClosePolicy => WebSocketClosePolicy.Default;

    public ValueTask<WebSocketConnectionOptions> GetConnectionOptionsAsync(
        CancellationToken ct
    )
    {
        IReadOnlyDictionary<string, string> headers =
            new Dictionary<string, string>
            {
                ["xi-api-key"] = apiKey,
            };
        return ValueTask.FromResult(
            new WebSocketConnectionOptions(
                ElevenLabsStreamingSession.BuildRealtimeUri(
                    realtimeModelId,
                    language,
                    noVerbatim,
                    multilangMode
                ),
                headers
            )
        );
    }

    public ValueTask<IReadOnlyList<WebSocketOutboundMessage>> OnConnectedAsync(
        CancellationToken ct
    ) =>
        ValueTask.FromResult<IReadOnlyList<WebSocketOutboundMessage>>([]);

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

        _audioBuffer.Write(pcm16Audio.Span);
        if (_audioBuffer.Length < ElevenLabsStreamingSession.MinimumBufferedChunkBytes)
        {
            return ValueTask.FromResult<IReadOnlyList<WebSocketOutboundMessage>>(
                []
            );
        }

        var messages = new List<WebSocketOutboundMessage>();
        var bufferedAudio = _audioBuffer.GetBuffer();
        var offset = 0;
        while (_audioBuffer.Length - offset >= ElevenLabsStreamingSession.MinimumBufferedChunkBytes)
        {
            // Whole samples only; an odd trailing byte waits for its other half or the tail.
            var count = Math.Min(
                ElevenLabsStreamingSession.MaximumChunkBytes,
                (int)_audioBuffer.Length - offset
            ) & ~1;
            // Provider VAD split words mid-utterance. Commit at a pause after 20 s;
            // fail before its ~36 s auto-commit so the host retries the whole recording.
            var commit = false;
            var samples = MemoryMarshal.Cast<byte, short>(bufferedAudio.AsSpan(offset, count));
            for (var index = 0; index < samples.Length; index++)
            {
                _quietBytes = Math.Abs((int)samples[index]) <= ElevenLabsStreamingSession.QuietSampleAmplitude
                    ? Math.Min(ElevenLabsStreamingSession.QuietBytesForCommit, _quietBytes + 2)
                    : 0;
                if (_quietBytes < ElevenLabsStreamingSession.QuietBytesForCommit)
                    continue;

                // Cut the message at the pause so detection does not depend on chunk alignment.
                var scanned = (index + 1) * 2;
                if (_uncommittedBytes + scanned < ElevenLabsStreamingSession.CommitAfterUncommittedBytes)
                    continue;

                count = scanned;
                commit = true;
                break;
            }

            _uncommittedBytes += count;
            if (!commit && _uncommittedBytes >= ElevenLabsStreamingSession.MaximumUncommittedBytes)
            {
                throw new IOException(
                    "ElevenLabs live transcription needs a pause after 32 s of continuous speech; retrying with the complete recording."
                );
            }

            messages.Add(CreateAudioMessage(bufferedAudio.AsSpan(offset, count).ToArray(), commit));
            offset += count;
            if (!commit)
                continue;

            Interlocked.Increment(ref _pendingCommits);
            _uncommittedBytes = 0;
            _quietBytes = 0;
        }

        var remaining = (int)_audioBuffer.Length - offset;
        bufferedAudio.AsSpan(offset, remaining).CopyTo(bufferedAudio);
        _audioBuffer.SetLength(remaining);
        _audioBuffer.Position = remaining;
        return ValueTask.FromResult<IReadOnlyList<WebSocketOutboundMessage>>(messages);
    }

    public ValueTask<WebSocketFinalizePlan> BeginFinalizeAsync(CancellationToken ct)
    {
        // Count the tail before flagging finalize so a periodic ack racing in cannot see zero pending.
        Interlocked.Increment(ref _pendingCommits);
        Volatile.Write(ref _finalCommitPending, 1);
        var chunk = _audioBuffer.Length == 0 ? [] : _audioBuffer.ToArray();
        _audioBuffer.SetLength(0);
        _uncommittedBytes = 0;
        _quietBytes = 0;
        return ValueTask.FromResult(
            new WebSocketFinalizePlan(
                [CreateAudioMessage(chunk, commit: true)]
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
        var parsed = ElevenLabsStreamingSession.TryParseTranscriptEvent(
            json,
            out var transcript,
            out var error,
            out var committed,
            out var messageType
        );
        if (!string.IsNullOrWhiteSpace(error))
        {
            var sentence = ProviderAnswer.Clean(error, [apiKey]) ?? ElevenLabsStreamingSession.UnexplainedError;
            return new WebSocketInboundResult(
                [],
                Fault: new InvalidOperationException(
                    $"ElevenLabs streaming provider error: {sentence}"
                )
            );
        }

        IReadOnlyList<StreamingTranscriptEvent> transcripts = [];
        var acknowledgedCommit = false;
        // ReSharper disable once ConvertIfStatementToSwitchStatement -- the arms test different
        // conditions, so a switch would read worse.
        if (committed && _detectsLanguage)
        {
            acknowledgedCommit = messageType == "committed_transcript";
            transcripts = HandleCommittedOnAuto(transcript, acknowledgedCommit);
        }
        else if (committed)
        {
            // Both variants of one commit carry the same text (empty for a silent commit);
            // only the first counts as the acknowledgement and is surfaced.
            var text = transcript?.Text ?? "";
            var duplicateVariant =
                string.Equals(text, _lastCommittedText, StringComparison.Ordinal)
                && !string.Equals(
                    messageType,
                    _lastCommittedMessageType,
                    StringComparison.Ordinal
                );
            if (duplicateVariant)
            {
                _lastCommittedText = null;
                _lastCommittedMessageType = null;
            }
            else
            {
                _lastCommittedText = text;
                _lastCommittedMessageType = messageType;
                acknowledgedCommit = true;
                if (transcript is not null)
                    transcripts = [transcript];
            }
        }
        else if (parsed && transcript is not null)
        {
            transcripts = [transcript];
        }

        // Only the receive loop decrements, so a read-then-decrement cannot go below zero.
        if (acknowledgedCommit && Volatile.Read(ref _pendingCommits) > 0)
            Interlocked.Decrement(ref _pendingCommits);

        // A late ack for a periodic commit must not end the session before the tail is transcribed.
        // Read the flag before the count: finalize writes the count first, so a set flag
        // guarantees the tail is already counted.
        var signals =
            committed
            && Volatile.Read(ref _finalCommitPending) != 0
            && Volatile.Read(ref _pendingCommits) == 0
            && _awaitingLanguage.Count == 0
            && !_unmatchedText
                ? WebSocketSessionSignal.Terminal
                : WebSocketSessionSignal.None;
        return new WebSocketInboundResult(transcripts, signals);
    }

    private IReadOnlyList<StreamingTranscriptEvent> HandleCommittedOnAuto(
        StreamingTranscriptEvent? transcript,
        bool isPlainVariant
    )
    {
        // A silent commit has no language to wait for.
        if (transcript is null)
            return [];

        if (isPlainVariant)
        {
            _awaitingLanguage.Enqueue(transcript.Text);
            return [transcript with { IsFinal = false }];
        }

        // Pairing out of order could lose or repeat a segment. Unmatched text on either side
        // keeps finalize waiting, so the host times out and transcribes the recording.
        if (!_awaitingLanguage.TryPeek(out var oldest) || !HasSameWords(oldest, transcript.Text))
        {
            _unmatchedText = true;
            return [];
        }

        _awaitingLanguage.Dequeue();
        return [transcript];
    }

    // Only case, spacing, quotes and sentence marks may differ: "C++" and "C#" are different segments.
    private static bool HasSameWords(string left, string right) =>
        Words(left).SequenceEqual(Words(right), StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> Words(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.TrimStart(s_openingMarks).TrimEnd(s_closingMarks))
            .Where(word => word.Length > 0);

    private static WebSocketOutboundMessage CreateAudioMessage(
        byte[] audio,
        bool commit
    ) =>
        new(
            Encoding.UTF8.GetBytes(
                ElevenLabsStreamingSession.BuildAudioChunkPayload(audio, commit)
            ),
            WebSocketMessageType.Text
        );
}
