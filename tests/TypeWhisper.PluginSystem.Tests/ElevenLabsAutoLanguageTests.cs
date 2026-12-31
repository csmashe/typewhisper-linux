using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using Moq;
using TypeWhisper.Linux.Services;
using TypeWhisper.Plugin.ElevenLabs;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.WebSockets;

namespace TypeWhisper.PluginSystem.Tests;

// ElevenLabs answers each commit twice: "P" is committed_transcript without a language,
// "T" is committed_transcript_with_timestamps with one.
public sealed class ElevenLabsAutoLanguageTests
{
    private const int NeverEnds = -1;
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    public static TheoryData<string, int, string[], string[], int> Sequences => new()
    {
        { "P then T", 1, ["P:Hallo", "T:Hallo"], ["Hallo|de"], 1 },
        { "P1 P2 T1 T2", 2, ["P:Eins", "P:Zwei", "T:Eins", "T:Zwei"], ["Eins|de", "Zwei|de"], 3 },
        { "identical segments", 2, ["P:Ja.", "T:Ja.", "P:Ja.", "T:Ja."], ["Ja.|de", "Ja.|de"], 3 },
        { "identical segments, both P first", 2, ["P:Ja.", "P:Ja.", "T:Ja.", "T:Ja."], ["Ja.|de", "Ja.|de"], 3 },
        { "T1 punctuated like P2", 2, ["P:Ja", "P:Ja.", "T:Ja.", "T:Ja."], ["Ja.|de", "Ja.|de"], 3 },
        { "different punctuation", 1, ["P:hallo welt", "T:Hallo, Welt!"], ["Hallo, Welt!|de"], 1 },
        { "added full stop", 1, ["P:one color", "T:one color."], ["one color.|de"], 1 },
        { "empty tail", 2, ["P:Eins", "T:Eins", "P:"], ["Eins|de"], 2 },
        { "empty tail before T", 2, ["P:Eins", "P:", "T:Eins"], ["Eins|de"], 2 },
        { "empty segment answered twice", 2, ["P:", "T:", "P:Zwei", "T:Zwei"], ["Zwei|de"], 3 },

        // Never ends by itself: the host times out and transcribes the whole recording.
        { "T missing at the end", 2, ["P:Eins", "T:Eins", "P:Zwei"], ["Eins|de"], NeverEnds },
        {
            "T missing in the middle", 4,
            ["P:Eins", "T:Eins", "P:Zwei", "P:Drei", "T:Drei", "P:Vier", "T:Vier"], ["Eins|de"], NeverEnds
        },
        { "T missing before an empty tail", 2, ["P:Eins", "P:", "T:"], [], NeverEnds },
        { "T missing, identical segment", 2, ["P:Ja.", "P:Ja.", "T:Ja."], ["Ja.|de"], NeverEnds },
        { "T missing, other symbol", 3, ["P:C++", "P:C#", "T:C#", "P:Drei", "T:Drei"], [], NeverEnds },
        { "T missing, other word boundary", 2, ["P:a part", "P:apart", "T:apart"], [], NeverEnds },
        { "T worded differently", 2, ["P:zwanzig", "T:20", "P:Ja.", "T:Ja."], [], NeverEnds },
        {
            "T worded like the next P", 3,
            ["P:twenty", "P:20", "T:20", "T:20", "P:goodbye", "T:goodbye"], [], NeverEnds
        },
        { "T with text after an empty P", 2, ["P:", "T:Eins", "P:Zwei", "T:Zwei"], ["Zwei|de"], NeverEnds },
        { "T before P", 2, ["T:Eins", "P:Eins", "P:Zwei", "T:Zwei"], [], NeverEnds },
    };

    [Theory]
    [MemberData(nameof(Sequences))]
    public async Task EachSegmentIsFinalOnceOrTheSessionStaysOpen(
        string name, int commits, string[] messages, string[] expectedFinals, int expectedEnd)
    {
        var adapter = CreateAdapter();
        for (var commit = 1; commit < commits; commit++)
            await adapter.EncodeAudioAsync(new byte[ElevenLabsStreamingSession.CommitAfterUncommittedBytes], CancellationToken.None);
        await adapter.BeginFinalizeAsync(CancellationToken.None);

        var finals = new List<string>();
        var end = NeverEnds;
        for (var index = 0; index < messages.Length && end == NeverEnds; index++)
        {
            var result = adapter.HandleMessage(WebSocketMessageType.Text, Message(messages[index]));
            Assert.Null(result.Fault);
            finals.AddRange(result.Transcripts.Where(item => item.IsFinal).Select(item => $"{item.Text}|{item.DetectedLanguage}"));
            if (result.Signals.HasFlag(WebSocketSessionSignal.Terminal))
                end = index;
        }

        Assert.True(expectedFinals.SequenceEqual(finals), $"{name}: {string.Join(", ", finals)}");
        Assert.Equal(expectedEnd, end);
    }

    [Fact]
    public async Task ProviderCommitAnsweredWhileFinalizing_DoesNotCompleteFinalize()
    {
        var adapter = CreateAdapter();
        Handle("P:Earlier");
        await adapter.BeginFinalizeAsync(CancellationToken.None);

        Assert.Equal(WebSocketSessionSignal.None, Handle("T:Earlier"));
        Assert.Equal(WebSocketSessionSignal.None, Handle("P:Goodbye"));
        Assert.Equal(WebSocketSessionSignal.Terminal, Handle("T:Goodbye"));
        return;

        WebSocketSessionSignal Handle(string message) =>
            adapter.HandleMessage(WebSocketMessageType.Text, Message(message)).Signals;
    }

    // Nothing in the messages tells a provider's own commit from the answer to ours.
    [Theory]
    [InlineData(null)]
    [InlineData("de")]
    public async Task ProviderCommitArrivingAfterFinalizeStarted_CountsAsItsAnswer(string? language)
    {
        var adapter = new ElevenLabsWebSocketAdapter("key", "scribe_v2_realtime", language, noVerbatim: true);
        await adapter.BeginFinalizeAsync(CancellationToken.None);

        var plain = adapter.HandleMessage(WebSocketMessageType.Text, Message("P:Earlier"));
        var timestamped = adapter.HandleMessage(WebSocketMessageType.Text, Message("T:Earlier"));

        Assert.Equal(language is null ? WebSocketSessionSignal.None : WebSocketSessionSignal.Terminal, plain.Signals);
        Assert.Equal(WebSocketSessionSignal.Terminal, timestamped.Signals);
    }

    [Fact]
    public async Task Coordinator_ShowsTextAtOnceAndReportsTheLanguageOfALateTimestampedTail()
    {
        var transport = new ScriptedWebSocketTransport();
        await using var pump = await StartAsync(transport);
        var live = new ConcurrentQueue<string>();
        await using var coordinator = CreateCoordinator(pump, live, s_timeout);
        await coordinator.StartAsync(CancellationToken.None).WaitAsync(s_timeout);

        var finalize = coordinator.FinalizeAsync(CancellationToken.None);
        await transport.NextSentAsync();
        transport.EnqueueText("""{"message_type":"committed_transcript","text":"Hallo Welt"}""");
        Assert.True(SpinWait.SpinUntil(() => !live.IsEmpty, s_timeout));
        Assert.Equal(["Hallo Welt"], live);
        Assert.False(coordinator.HasFinalText);
        Assert.False(finalize.IsCompleted);

        transport.EnqueueText(
            """{"message_type":"committed_transcript_with_timestamps","text":"Hallo Welt","language_code":"deu"}"""
        );
        Assert.Equal("Hallo Welt", await finalize.WaitAsync(s_timeout));
        Assert.Equal("de", coordinator.DetectedLanguage);
    }

    [Fact]
    public async Task Coordinator_KeepsShowingSpeechAfterAMissingTimestampedTextAndTimesOutForTheRestFallback()
    {
        var transport = new ScriptedWebSocketTransport();
        await using var pump = await StartAsync(transport);
        var live = new ConcurrentQueue<string>();
        await using var coordinator = CreateCoordinator(pump, live, TimeSpan.FromMilliseconds(200));
        await coordinator.StartAsync(CancellationToken.None).WaitAsync(s_timeout);

        transport.EnqueueText("""{"message_type":"committed_transcript","text":"Eins"}""");
        transport.EnqueueText("""{"message_type":"partial_transcript","text":"Zw"}""");
        transport.EnqueueText("""{"message_type":"committed_transcript","text":"Zwei"}""");
        transport.EnqueueText(
            """{"message_type":"committed_transcript_with_timestamps","text":"Zwei","language_code":"deu"}"""
        );
        transport.EnqueueText("""{"message_type":"partial_transcript","text":"Dr"}""");
        Assert.True(SpinWait.SpinUntil(() => live.Count == 4, s_timeout));
        Assert.Equal(["Eins", "Zw", "Zwei", "Dr"], live);

        var finalize = coordinator.FinalizeAsync(CancellationToken.None);
        await transport.NextSentAsync();
        transport.EnqueueText("""{"message_type":"committed_transcript","text":""}""");

        await Assert.ThrowsAsync<TimeoutException>(() => finalize).WaitAsync(s_timeout);
    }

    private static ElevenLabsWebSocketAdapter CreateAdapter() =>
        new("key", "scribe_v2_realtime", null, noVerbatim: true);

    private static Task<WebSocketSessionPump> StartAsync(ScriptedWebSocketTransport transport) =>
        WebSocketSessionPump.StartConnectedAsync(CreateAdapter(), transport, CancellationToken.None).WaitAsync(s_timeout);

    private static StreamingTranscriptionCoordinator CreateCoordinator(
        WebSocketSessionPump pump, ConcurrentQueue<string> live, TimeSpan finalizeTimeout)
    {
        var role = new Mock<ITranscriptionEngineRole>();
        role.Setup(x => x.StartStreamingAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(pump);
        return new StreamingTranscriptionCoordinator(
            role.Object, LanguageSelection.Automatic, [], 1, (_, text) => live.Enqueue(text), _ => { },
            finalizeSessionTimeout: finalizeTimeout);
    }

    private static byte[] Message(string message)
    {
        var timestamped = message.StartsWith("T:", StringComparison.Ordinal);
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            message_type = timestamped ? "committed_transcript_with_timestamps" : "committed_transcript",
            text = message[2..],
            language_code = timestamped ? "deu" : null,
        });
    }
}
