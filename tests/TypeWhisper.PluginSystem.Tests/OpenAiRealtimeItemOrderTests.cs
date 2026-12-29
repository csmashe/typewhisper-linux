extern alias OpenAi;
using OpenAiRealtimeStreamingSession = OpenAi::TypeWhisper.Plugins.Shared.OpenAi.OpenAiRealtimeStreamingSession;
using OpenAiRealtimeWebSocketAdapter = OpenAi::TypeWhisper.Plugins.Shared.OpenAi.OpenAiRealtimeWebSocketAdapter;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.WebSockets;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class OpenAiRealtimeItemOrderTests
{
    private readonly OpenAiRealtimeWebSocketAdapter _adapter = new(
        OpenAiRealtimeStreamingSession.OpenAiRealtimeEndpoint,
        OpenAiRealtimeStreamingSession.CreateRealtimeHeaders("key"),
        OpenAiRealtimeStreamingSession.LiveModelId,
        [],
        null,
        useServerVad: true,
        sendSessionUpdate: false
    );

    [Fact]
    public void LaterItemCompletedFirst_FinalsFollowCommitOrder()
    {
        Committed("a");
        Committed("b");
        Committed("c");

        Assert.Empty(Finals(Completed("c", "Third.")));
        Assert.Equal(["First."], Finals(Completed("a", "First.")));
        Assert.Equal(["Second.", "Third."], Finals(Completed("b", "Second.")));
        Assert.Equal("First. Second. Third.", _adapter.Collector.CurrentText);
    }

    [Fact]
    public void EarlierItemWithoutSpeech_ReleasesLaterItem()
    {
        Committed("a");
        Committed("b");

        Assert.Empty(Finals(Completed("b", "Second.")));
        Assert.Equal(["Second."], Finals(Completed("a", "")));
    }

    [Fact]
    public void FailedItem_FaultsWithoutReleasingLaterItem()
    {
        Committed("a");
        Committed("b");
        Assert.Empty(Finals(Completed("b", "Second.")));

        var result = Receive(new
        {
            type = "conversation.item.input_audio_transcription.failed",
            item_id = "a",
            error = new { message = "rejected" },
        });

        Assert.Empty(Finals(result));
        Assert.Contains("rejected", result.Fault!.Message);
    }

    [Fact]
    public void NoCommittedEvents_FinalsAreReleasedOnArrival()
    {
        Delta("a", "Fir");

        Assert.Equal(["Second."], Texts(Completed("b", "Second.")));
        Assert.Equal(["First"], Texts(Delta("a", "st")));
        Assert.Equal(["First."], Finals(Completed("a", "First.")));
    }

    [Fact]
    public void CompletionBeforeItsCommittedEvent_StillWaitsForEarlierItem()
    {
        Committed("a");

        Assert.Empty(Finals(Completed("b", "Second.")));
        Assert.Empty(Finals(Committed("b")));
        Assert.Equal(["First.", "Second."], Finals(Completed("a", "First.")));
    }

    [Fact]
    public void HeldItemCommittedLate_TakesItsCommitPosition()
    {
        Committed("a");
        Completed("c", "Third.");
        Committed("b");
        Committed("c");
        Completed("b", "Second.");

        Assert.Equal(["First.", "Second.", "Third."], Finals(Completed("a", "First.")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RepeatedCompletion_IsNotInsertedTwice(bool whileHeld)
    {
        Committed("a");
        Committed("b");
        Completed(whileHeld ? "b" : "a", "Same.");

        Assert.Empty(Finals(Completed(whileHeld ? "b" : "a", "Same.")));
        Assert.Equal(
            whileHeld ? ["Other.", "Same."] : ["Other."],
            Finals(Completed(whileHeld ? "a" : "b", "Other."))
        );
    }

    [Fact]
    public void ReusedItemIdWithNewText_IsNotDropped()
    {
        Committed("same");

        Assert.Equal(["First."], Finals(Completed("same", "First.")));
        Assert.Equal(["Sec"], Texts(Delta("same", "Sec")));
        Assert.Equal(["Second."], Finals(Completed("same", "Second.")));
        Assert.Equal("First. Second.", _adapter.Collector.CurrentText);
    }

    [Fact]
    public void ReusedItemIdWithSameText_IsInsertedAgain()
    {
        Committed("same");
        Assert.Equal(["Yes."], Finals(Completed("same", "Yes.")));

        Delta("same", "Yes.");
        Assert.Equal(["Yes."], Finals(Completed("same", "Yes.")));
        Assert.Empty(Finals(Completed("same", "Yes.")));
        Assert.Equal("Yes. Yes.", _adapter.Collector.CurrentText);
    }

    [Fact]
    public void ReusedItemIdWithoutSpeech_ReleasesLaterItem()
    {
        Committed("same");
        Completed("same", "First.");
        Delta("same", "Um");
        Committed("same");
        Committed("b");

        Assert.Empty(Finals(Completed("b", "Second.")));
        Assert.Equal(["Second."], Finals(Completed("same", "")));
        Assert.False(_adapter.Collector.HasPendingCommittedItem);
    }

    [Fact]
    public void Preview_StaysOnTheNewestSentence()
    {
        Committed("a");
        Assert.Equal(["Fir"], Texts(Delta("a", "Fir")));
        Committed("b");
        Assert.Equal(["First"], Texts(Delta("a", "st")));
        Assert.Equal(["Sec"], Texts(Delta("b", "Sec")));
        Assert.Empty(Texts(Delta("a", " sentence")));

        // The final of the earlier sentence is needed for the result, but must not stay on screen.
        Assert.Equal(["First sentence.", "Sec"], Texts(Completed("a", "First sentence.")));
        Assert.Equal(["Second."], Texts(Completed("b", "Second.")));
    }

    [Fact]
    public void Preview_ShowsAHeldSentence()
    {
        Committed("a");
        Committed("b");

        Assert.Equal(
            [new StreamingTranscriptEvent("Second.", false)],
            Completed("b", "Second.").Transcripts
        );
    }

    [Fact]
    public void CurrentText_KeepsCommitOrderForUnfinishedItems()
    {
        Delta("item_10", "Second.");
        Committed("item_9");
        Committed("item_10");
        Committed("item_11");
        Delta("item_9", "First.");
        Completed("item_11", "Third.");

        Assert.Equal("First. Second. Third.", _adapter.Collector.CurrentText);
    }

    private WebSocketInboundResult Committed(string id) =>
        Receive(new { type = "input_audio_buffer.committed", item_id = id });

    private WebSocketInboundResult Delta(string id, string delta) =>
        Receive(new { type = "conversation.item.input_audio_transcription.delta", item_id = id, delta });

    private WebSocketInboundResult Completed(string id, string transcript) =>
        Receive(new { type = "conversation.item.input_audio_transcription.completed", item_id = id, transcript });

    private WebSocketInboundResult Receive(object message) =>
        _adapter.HandleMessage(
            WebSocketMessageType.Text,
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message))
        );

    private static IEnumerable<string> Finals(WebSocketInboundResult result) =>
        result.Transcripts.Where(transcript => transcript.IsFinal).Select(transcript => transcript.Text);

    private static IEnumerable<string> Texts(WebSocketInboundResult result) =>
        result.Transcripts.Select(transcript => transcript.Text);
}
