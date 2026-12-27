using System.Collections.Concurrent;
using System.Net.WebSockets;
using TypeWhisper.Plugin.FishAudio;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.WebSockets;

namespace TypeWhisper.PluginSystem.Tests;

public class FishAudioStreamingSessionTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);
    private static readonly FishAudioStreamRequest s_german = new(["de"], ["TypeWhisper"]);

    [Fact]
    public async Task ConnectionSelectsTranscribeStream2WithTheKey()
    {
        var options = await new FishAudioWebSocketAdapter("fixture-key", s_german).GetConnectionOptionsAsync(CancellationToken.None);

        Assert.Equal("wss://api.fish.audio/v1/asr/realtime", options.Uri.ToString());
        Assert.Equal("Bearer fixture-key", options.Headers!["Authorization"]);
        // Without the header Fish Audio uses Transcribe Stream 1.
        Assert.Equal("transcribe-stream-2", options.Headers["model"]);
    }

    [Fact]
    public async Task SessionSendsTheConfigThenAudioAndReturnsTheCommittedTurns()
    {
        var transport = new ScriptedWebSocketTransport();
        var (session, config) = await StartedAsync(transport);
        await using var owned = session;

        Assert.Equal("config", config["type"]);
        Assert.Equal(Map(("format", "pcm_s16le"), ("sample_rate", 16000L), ("channels", 1L)), config["audio"]);
        Assert.Equal(Map(("mode", "manual")), config["turn_detection"]);
        Assert.Equal(Map(("drafts", true), ("diarize", false), ("tag_audio_events", false)), config["results"]);
        Assert.Equal(new List<object?> { "de" }, config["language_hints"]);
        Assert.Equal(Map(("terms", new List<object?> { "TypeWhisper" })), config["context"]);

        var events = new ConcurrentQueue<StreamingTranscriptEvent>();
        session.TranscriptReceived += events.Enqueue;
        var audio = Enumerable.Range(0, 8000).Select(i => (byte)i).ToArray();
        await session.SendAudioAsync(audio.AsMemory(0, 1000), CancellationToken.None);
        await session.SendAudioAsync(audio.AsMemory(1000), CancellationToken.None);
        var sentAudio = new List<byte[]> { Audio(await transport.NextSentAsync()), Audio(await transport.NextSentAsync()) };

        Server(transport, Map(("type", "speech_start"), ("turn_index", 0L)));
        Server(transport, Map(("type", "draft"), ("turn_index", 0L), ("text", "Hallo")));
        Server(transport, Map(("type", "draft"), ("turn_index", 0L), ("text", "Hallo Welt")), fragmented: true);
        Server(transport, Map(("type", "committed"), ("turn_index", 0L), ("text", " Hallo Welt. "), ("language_code", "de"), ("degraded", false)));
        Server(transport, Map(("type", "draft"), ("turn_index", 0L), ("text", "stale")));
        Server(transport, Map(("type", "draft"), ("turn_index", 1L), ("text", "Wie")));
        Server(transport, Map(("type", "error"), ("error_type", "engine_error"), ("code", 503L), ("message", "private"), ("recoverable", true)));

        var finish = session.FinalizeAsync(CancellationToken.None);
        sentAudio.Add(Audio(await transport.NextSentAsync()));
        Assert.Equal("audio_done", Decode(await transport.NextSentAsync())["type"]);
        Assert.False(finish.IsCompleted);
        Server(transport, Map(("type", "committed"), ("turn_index", 1L), ("text", "Wie geht's?"), ("reason", "audio_done")));
        Server(transport, Map(("type", "session_done"), ("stats", Map(("audio_ms", 250L), ("turns", 2L)))));
        await finish.WaitAsync(s_timeout);

        Assert.Equal(
            ["Hallo", "Hallo Welt", "Hallo Welt.", "Hallo Welt. Wie", "Hallo Welt. Wie geht's?"],
            events.Where(e => !e.IsFinal).Select(e => e.Text));
        // One final event with the whole text, so the host joins nothing.
        var final = Assert.Single(events, e => e.IsFinal);
        Assert.Equal("Hallo Welt. Wie geht's?", final.Text);
        Assert.Equal("de", final.DetectedLanguage);
        Assert.Equal(audio, sentAudio.SelectMany(b => b));
        Assert.All(sentAudio.SkipLast(1), b => Assert.Equal(FishAudioWebSocketAdapter.FrameBytes, b.Length));
    }

    [Fact]
    public async Task WithoutHintsFishAudioDetectsTheLanguageAndTurnsKeepTheirOrder()
    {
        var transport = new ScriptedWebSocketTransport();
        var (session, config) = await StartedAsync(transport, new FishAudioStreamRequest([], []));
        await using var owned = session;
        Assert.False(config.ContainsKey("language_hints"));
        Assert.False(config.ContainsKey("context"));
        var events = new ConcurrentQueue<StreamingTranscriptEvent>();
        session.TranscriptReceived += events.Enqueue;

        var finish = session.FinalizeAsync(CancellationToken.None);
        await transport.NextSentAsync();
        Server(transport, Map(("type", "committed"), ("turn_index", 1L), ("text", "monde."), ("language_code", "fr")));
        Server(transport, Map(("type", "committed"), ("turn_index", 0L), ("text", "Bonjour")));
        // A committed turn without an index follows the last one.
        Server(transport, Map(("type", "committed"), ("text", "Salut.")));
        Server(transport, Map(("type", "session_done")));
        await finish.WaitAsync(s_timeout);

        var final = Assert.Single(events, e => e.IsFinal);
        Assert.Equal("Bonjour monde. Salut.", final.Text);
        Assert.Equal("fr", final.DetectedLanguage);
    }

    [Fact]
    public async Task TurnsInDifferentLanguagesNameNoTranscriptLanguage()
    {
        var transport = new ScriptedWebSocketTransport();
        var (session, _) = await StartedAsync(transport, new FishAudioStreamRequest([], []));
        await using var owned = session;
        var events = new ConcurrentQueue<StreamingTranscriptEvent>();
        session.TranscriptReceived += events.Enqueue;

        var finish = session.FinalizeAsync(CancellationToken.None);
        await transport.NextSentAsync();
        Server(transport, Map(("type", "committed"), ("turn_index", 0L), ("text", "Guten Morgen."), ("language_code", "de")));
        Server(transport, Map(("type", "committed"), ("turn_index", 1L), ("text", "Good morning."), ("language_code", "en")));
        Server(transport, Map(("type", "session_done")));
        await finish.WaitAsync(s_timeout);

        // The host would otherwise skip translating the German turn into English.
        var final = Assert.Single(events, e => e.IsFinal);
        Assert.Equal("Guten Morgen. Good morning.", final.Text);
        Assert.Null(final.DetectedLanguage);
    }

    [Fact]
    public async Task APinnedLanguageIsTheTranscriptsLanguageWhenFishAudioReportsNone()
    {
        var transport = new ScriptedWebSocketTransport();
        var (session, _) = await StartedAsync(transport, new FishAudioStreamRequest(["ja"], []));
        await using var owned = session;
        var events = new ConcurrentQueue<StreamingTranscriptEvent>();
        session.TranscriptReceived += events.Enqueue;

        var finish = session.FinalizeAsync(CancellationToken.None);
        await transport.NextSentAsync();
        Server(transport, Map(("type", "committed"), ("turn_index", 0L), ("text", "今日は")));
        Server(transport, Map(("type", "committed"), ("turn_index", 1L), ("text", "いい天気です。")));
        Server(transport, Map(("type", "session_done")));
        await finish.WaitAsync(s_timeout);

        var final = Assert.Single(events, e => e.IsFinal);
        Assert.Equal("今日はいい天気です。", final.Text);
        Assert.Equal("ja", final.DetectedLanguage);
    }

    [Fact]
    public async Task SilenceFinishesWithoutAFinalEvent()
    {
        var transport = new ScriptedWebSocketTransport();
        var (session, _) = await StartedAsync(transport);
        await using var owned = session;
        var events = new ConcurrentQueue<StreamingTranscriptEvent>();
        session.TranscriptReceived += events.Enqueue;

        var finish = session.FinalizeAsync(CancellationToken.None);
        await transport.NextSentAsync();
        Server(transport, Map(("type", "committed"), ("turn_index", 0L), ("text", "  ")));
        Server(transport, Map(("type", "session_done")));
        await finish.WaitAsync(s_timeout);

        Assert.Empty(events);
    }

    [Fact]
    public async Task AnEmptyCommitClearsTheDraftsPreview()
    {
        var transport = new ScriptedWebSocketTransport();
        var (session, _) = await StartedAsync(transport);
        await using var owned = session;
        var events = new ConcurrentQueue<StreamingTranscriptEvent>();
        session.TranscriptReceived += events.Enqueue;

        var finish = session.FinalizeAsync(CancellationToken.None);
        await transport.NextSentAsync();
        Server(transport, Map(("type", "draft"), ("turn_index", 0L), ("text", "Hm")));
        Server(transport, Map(("type", "committed"), ("turn_index", 0L), ("text", "")));
        Server(transport, Map(("type", "session_done")));
        await finish.WaitAsync(s_timeout);

        // The provider took the draft back, so the preview empties and no final text follows.
        Assert.Equal(["Hm", ""], events.Select(e => e.Text));
        Assert.All(events, e => Assert.False(e.IsFinal));
    }

    [Theory]
    [InlineData("insufficient_scope", "insufficient_scope")]
    [InlineData("not an identifier", null)]
    [InlineData(null, null)]
    public void ARefusedUpgradeKeepsFishAudiosErrorCode(string? header, string? expected)
    {
        IReadOnlyDictionary<string, IEnumerable<string>> headers = header is null
            ? new Dictionary<string, IEnumerable<string>>()
            : new Dictionary<string, IEnumerable<string>> { ["X-Fish-Error-Code"] = [header] };

        var code = FishAudioStreamingSession.UpgradeErrorCode(headers);
        var failure = FishAudioPlugin.Rejected(403, code, live: true);

        Assert.Equal(expected, failure.Data[FishAudioPlugin.ErrorCodeKey]);
        Assert.Equal(PluginRequestFailureKind.Permission, failure.FailureKind);
    }

    [Theory]
    [InlineData("invalid_config", true)]
    [InlineData("unsupported_audio", false)]
    [InlineData("close", false)]
    [InlineData("garbage", false)]
    [InlineData("array", false)]
    [InlineData("untyped", false)]
    [InlineData("other model", false)]
    public async Task FishAudioRefusingTheSettingsFailsTheStart(string response, bool configRejected)
    {
        var transport = new ScriptedWebSocketTransport();
        var start = FishAudioStreamingSession.StartAsync(new FishAudioWebSocketAdapter("key", s_german), transport, CancellationToken.None);
        await transport.NextSentAsync();
        // Text frames are not part of the protocol and are skipped.
        transport.EnqueueText("""{"type":"session_started"}""");
        switch (response)
        {
            case "close":
                transport.EnqueueClose();
                break;
            case "garbage":
                transport.EnqueueBinary(new byte[] { 0xC1 });
                break;
            case "array":
                Server(transport, new List<object?> { "session_started" });
                break;
            case "untyped":
                Server(transport, Map(("session_id", "s")));
                break;
            case "other model":
                Server(transport, Map(("type", "session_started"), ("config", Map(("model", "transcribe-stream-1")))));
                break;
            default:
                Server(transport, Map(
                    ("type", "error"), ("error_type", response), ("code", 400L), ("message", "private key and recording"), ("recoverable", false)));
                break;
        }

        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => start.WaitAsync(s_timeout));
        Assert.Equal(configRejected, ex is FishAudioConfigRejectedException);
        Assert.DoesNotContain("private", ex.ToString());
        if (response == "unsupported_audio")
            Assert.Contains("(unsupported_audio)", ex.Message);
        await transport.Disposed.WaitAsync(s_timeout);
    }

    [Theory]
    [InlineData("close")]
    [InlineData("internal")]
    [InlineData("server_restarting")]
    public async Task ASessionThatEndsBeforeSessionDoneFails(string ending)
    {
        var transport = new ScriptedWebSocketTransport();
        var (session, _) = await StartedAsync(transport);
        await using var owned = session;
        var events = new ConcurrentQueue<StreamingTranscriptEvent>();
        session.TranscriptReceived += events.Enqueue;
        Server(transport, Map(("type", "committed"), ("turn_index", 0L), ("text", "Hallo.")));

        var finish = session.FinalizeAsync(CancellationToken.None);
        await transport.NextSentAsync();
        if (ending == "close")
        {
            transport.EnqueueClose();
        }
        else
        {
            // server_restarting is recoverable by Fish Audio's rules, but a new session would miss the speech so far.
            Server(transport, Map(("type", "error"), ("error_type", ending), ("message", "private"), ("recoverable", ending == "server_restarting")));
        }

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => finish.WaitAsync(s_timeout));
        Assert.DoesNotContain("private", ex.ToString());
        Assert.NotNull(session.Fault);
        // The host then transcribes the complete recording; a preview is not a final text.
        Assert.DoesNotContain(events, e => e.IsFinal);
    }

    [Fact]
    public async Task SessionDoneBeforeTheDictationEndsFails()
    {
        var transport = new ScriptedWebSocketTransport();
        var (session, _) = await StartedAsync(transport);
        await using var owned = session;

        Server(transport, Map(("type", "session_done")));
        await WaitForFaultAsync(session);

        Assert.Contains("before the dictation ended", session.Fault!.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendAudioAsync(new byte[3200], CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.FinalizeAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AHalfSampleAtTheStopIsLeftOut()
    {
        var transport = new ScriptedWebSocketTransport();
        var (session, _) = await StartedAsync(transport);
        await using var owned = session;

        await session.SendAudioAsync(new byte[] { 1, 2, 3 }, CancellationToken.None);
        var finish = session.FinalizeAsync(CancellationToken.None);

        Assert.Equal(new byte[] { 1, 2 }, Audio(await transport.NextSentAsync()));
        Assert.Equal("audio_done", Decode(await transport.NextSentAsync())["type"]);
        Server(transport, Map(("type", "session_done")));
        await finish.WaitAsync(s_timeout);
    }

    [Fact]
    public async Task TheHostWaitsUpToTenSecondsForTheFinalText()
    {
        var transport = new ScriptedWebSocketTransport();
        var (session, _) = await StartedAsync(transport);
        await using var owned = session;

        Assert.Equal(TimeSpan.FromSeconds(10), Assert.IsType<IStreamingSessionFinalizeTimeout>(session, exactMatch: false).FinalizeTimeout);
    }

    [Fact]
    public async Task CancelledSessionClosesItsConnectionWithoutAudioDone()
    {
        var transport = new ScriptedWebSocketTransport();
        var (session, _) = await StartedAsync(transport);

        await session.SendAudioAsync(new byte[6400], CancellationToken.None);
        await transport.NextSentAsync();
        await transport.NextSentAsync();
        await session.DisposeAsync();

        await transport.Disposed.WaitAsync(s_timeout);
        Assert.DoesNotContain(transport.DrainSent(), m => m.MessageType == WebSocketMessageType.Binary && (string?)Decode(m)["type"] == "audio_done");
        await session.DisposeAsync();
    }

    [Theory]
    [InlineData(new[] { "今日は", "いい天気です。" }, "今日はいい天気です。")]
    [InlineData(new[] { "你好。", "再见" }, "你好。再见")]
    [InlineData(new[] { "안녕하세요.", "반갑습니다." }, "안녕하세요. 반갑습니다.")]
    [InlineData(new[] { "Hallo", "", "Welt" }, "Hallo Welt")]
    [InlineData(new[] { "TypeWhisper", "です。" }, "TypeWhisper です。")]
    [InlineData(new[] { "𠀀", "𠀁" }, "𠀀𠀁")]
    public void TurnsJoinWithoutSpacesBetweenChineseOrJapaneseText(string[] turns, string expected) =>
        Assert.Equal(expected, FishAudioWebSocketAdapter.JoinedText(turns));

    private static async Task<(FishAudioStreamingSession Session, Dictionary<string, object?> Config)> StartedAsync(
        ScriptedWebSocketTransport transport,
        FishAudioStreamRequest? request = null)
    {
        var start = FishAudioStreamingSession.StartAsync(
            new FishAudioWebSocketAdapter("key", request ?? s_german), transport, CancellationToken.None);
        var config = Decode(await transport.NextSentAsync());
        Assert.False(start.IsCompleted);
        Server(transport, Map(("type", "session_started"), ("session_id", "s"), ("config", Map(("model", "transcribe-stream-2")))));
        return (await start.WaitAsync(s_timeout), config);
    }

    private static async Task WaitForFaultAsync(FishAudioStreamingSession session)
    {
        var deadline = DateTime.UtcNow + s_timeout;
        while (session.Fault is null && DateTime.UtcNow < deadline)
            await Task.Delay(10);
    }

    /// <summary>A server message as Fish Audio sends it: MessagePack in a binary frame.</summary>
    private static void Server(ScriptedWebSocketTransport transport, object message, bool fragmented = false)
    {
        var bytes = FishAudioMessagePack.Encode(message);
        if (!fragmented)
        {
            transport.EnqueueBinary(bytes);
            return;
        }

        transport.EnqueueBinary(bytes.AsMemory(0, bytes.Length / 2), endOfMessage: false);
        transport.EnqueueBinary(bytes.AsMemory(bytes.Length / 2));
    }

    private static Dictionary<string, object?> Decode(WebSocketOutboundMessage message)
    {
        Assert.Equal(WebSocketMessageType.Binary, message.MessageType);
        return Assert.IsType<Dictionary<string, object?>>(FishAudioMessagePack.Decode(message.Payload.Span));
    }

    private static byte[] Audio(WebSocketOutboundMessage message)
    {
        var map = Decode(message);
        Assert.Equal("audio", map["type"]);
        return Assert.IsType<byte[]>(map["data"]);
    }

    private static Dictionary<string, object?> Map(params (string Key, object? Value)[] entries) =>
        entries.ToDictionary(e => e.Key, e => e.Value);
}
