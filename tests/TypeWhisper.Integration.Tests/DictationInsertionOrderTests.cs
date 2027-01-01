// ReSharper disable AccessToDisposedClosure -- every hook runs while its dictation is awaited, before the fixture is disposed.
using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core;
using TypeWhisper.Core.Models;
using TypeWhisper.Integration.Tests.TestDoubles;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>Finished dictations that have to wait for an earlier one before they are inserted.</summary>
public sealed class DictationInsertionOrderTests
{
    private static string Waiting => Loc.Instance["Overlay.WaitingForPreviousDictation"];

    [Fact]
    [Trait("Category", "Integration")]
    public Task LaterDictation_WaitsForASlowEarlierOneAndSaysSo() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        var older = await run.StartSlowAsync("older");
        var newer = await run.DictateAsync("newer");
        await run.WaitForStatusAsync(Waiting);
        Assert.Empty(run.Fixture.InsertionPlatform.Typed);
        Assert.Equal("transcribing", run.Fixture.Orchestrator.CurrentStateLabel);

        older.Release.SetResult();
        await BoundedTest.WaitAsync(Task.WhenAll(older.Stop, newer.Stop));

        Assert.Equal(["older ", "newer "], run.Fixture.InsertionPlatform.Typed);
        Assert.Equal(Loc.Instance["Overlay.Inserting"],
            run.Statuses.SkipWhile(status => status != Waiting).First(status => status != Waiting));
        Assert.Single(run.Statuses, Waiting);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task ThreeDictations_AreInsertedInTheOrderTheyWereStarted() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        var oldest = await run.StartSlowAsync("oldest");
        var middle = await run.StartSlowAsync("middle");
        var newest = await run.DictateAsync("newest");
        await run.WaitForStatusAsync(Waiting);
        middle.Release.SetResult();
        await Task.Delay(300);
        Assert.Empty(run.Fixture.InsertionPlatform.Typed);

        oldest.Release.SetResult();
        await BoundedTest.WaitAsync(Task.WhenAll(oldest.Stop, middle.Stop, newest.Stop));

        Assert.Equal(["oldest ", "middle ", "newest "], run.Fixture.InsertionPlatform.Typed);
    });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("fails")]
    [InlineData("cancelled")]
    [InlineData("empty")]
    public Task EarlierDictationThatInsertsNothing_LetsTheLaterOneThrough(string end) => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        var older = end == "empty" ? run.StartBlockedBeforeTranscription() : await run.StartSlowAsync("older");
        var newer = await run.DictateAsync("newer");
        await run.WaitForStatusAsync(Waiting);
        Assert.Empty(run.Fixture.InsertionPlatform.Typed);

        switch (end)
        {
            case "fails":
                older.Release.SetException(run.Fixture.Llm.Failure = new InvalidOperationException("service down"));
                break;
            case "cancelled":
                run.CancelOldest();
                break;
            default:
                run.Fixture.Plugin.EnqueueText("");
                older.Release.SetResult();
                break;
        }
        await BoundedTest.WaitAsync(Task.WhenAll(older.Stop, newer.Stop));

        Assert.Equal(["newer "], run.Fixture.InsertionPlatform.Typed);
        Assert.False(run.Fixture.Orchestrator.HasDictationInFlight);
    });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(16_000, true)] // Cancelled while recording
    [InlineData(320, false)] // Too short
    [InlineData(16_000, false)] // No speech
    public Task EarlierRecordingWhoseStreamWillNotClose_LetsTheLaterOneThrough(int silentSamples, bool cancel) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var run = new DictationRun();
            var fixture = run.Fixture;
            using var stream = new StreamThatWillNotClose();
            fixture.Plugin.SupportsStreaming = true;
            fixture.Plugin.CustomStreamingSession = stream;
            fixture.Settings.Update(current => current with
            {
                LiveTranscriptionEnabled = true, LiveTranscriptionStreamingEnabled = true,
            });
            // A recording only streams on an engine that is already active.
            await fixture.Provider.GetRequiredService<ModelManagerService>()
                .LoadModelAsync(fixture.Settings.Current.SelectedModelId!);
            Assert.True(await fixture.Orchestrator.StartAsync("plain") > 0);
            fixture.Audio.ProcessAudioBufferForTest(new float[silentSamples]);
            await BoundedTest.WaitAsync(stream.Opened.Task);
            var older = cancel ? fixture.Orchestrator.CancelAsync() : fixture.Orchestrator.StopAsync();
            await BoundedTest.WaitAsync(stream.Closing.Task);
            fixture.Settings.Update(current => current with { LiveTranscriptionEnabled = false });

            var newer = await run.DictateAsync("newer");

            await BoundedTest.WaitAsync(newer.Stop);
            Assert.Equal(["newer "], fixture.InsertionPlatform.Typed);
            // Only a cancelled recording still waits for its stream.
            Assert.Equal(!cancel, older.IsCompleted);
            stream.Dispose();
            await BoundedTest.WaitAsync(older);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task Escape_CancelsTheWaitingDictationFirstAndHistoryKeepsItsText() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        var older = await run.StartSlowAsync("older");
        var newer = await run.DictateAsync("newer");
        await run.WaitForStatusAsync(Waiting);

        await BoundedTest.WaitAsync(run.Fixture.Orchestrator.CancelAsync());
        await BoundedTest.WaitAsync(newer.Stop);

        var kept = Assert.Single(run.Fixture.History.Records);
        Assert.Equal("newer", kept.FinalText);
        Assert.Equal(TextInsertionStatus.NoText, kept.InsertionStatus);
        Assert.Null(kept.AudioFileName);
        Assert.False(older.Stop.IsCompleted);

        await BoundedTest.WaitAsync(run.Fixture.Orchestrator.CancelAsync());
        await BoundedTest.WaitAsync(older.Stop);

        Assert.Same(kept, Assert.Single(run.Fixture.History.Records));
        Assert.Empty(run.Fixture.InsertionPlatform.Typed);
        Assert.Empty(Directory.GetFiles(TypeWhisperEnvironment.AudioPath, "dictation-*"));
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelledRecording_ReturnsTheOverlayToTheWaitingMessage() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        var older = await run.StartSlowAsync("older");
        var newer = await run.DictateAsync("newer");
        await run.WaitForStatusAsync(Waiting);
        var messages = new ConcurrentQueue<string>();
        run.Fixture.Orchestrator.StatusMessage += (_, message) => messages.Enqueue(message);
        Assert.True(await run.Fixture.Orchestrator.StartAsync() > 0);

        await BoundedTest.WaitAsync(run.Fixture.Orchestrator.CancelAsync());

        Assert.Equal(Waiting, run.Statuses.Last());
        Assert.Equal([Loc.Instance["Overlay.Canceled"], Waiting], messages.TakeLast(2));
        older.Release.SetResult();
        await BoundedTest.WaitAsync(Task.WhenAll(older.Stop, newer.Stop));
        Assert.Equal(["older ", "newer "], run.Fixture.InsertionPlatform.Typed);
    });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("too short")]
    [InlineData("empty")]
    [InlineData("fails")]
    public Task NewerDictationThatInsertsNothing_GivesTheOverlayBackAfterItsResult(string end) => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        run.Fixture.Settings.Update(settings => settings with { PreviewBubbleAutoHideMilliseconds = 400 });
        var older = await run.StartSlowAsync("older");
        var newer = await run.DictateAsync("newer");
        await run.WaitForStatusAsync(Waiting);
        var messages = new ConcurrentQueue<string>();
        run.Fixture.Orchestrator.StatusMessage += (_, message) => messages.Enqueue(message);

        Assert.True(await run.Fixture.Orchestrator.StartAsync("plain") > 0);
        if (end == "fails")
            run.Fixture.Plugin.EnqueueFailure("engine down");
        else if (end == "empty")
            run.Fixture.Plugin.EnqueueText("");
        run.Fixture.Audio.ProcessAudioBufferForTest(Enumerable.Repeat(0.2f, end == "too short" ? 320 : 16_000).ToArray());
        await BoundedTest.WaitAsync(run.Fixture.Orchestrator.StopAsync());

        var overlay = run.Fixture.Provider.GetRequiredService<OverlayCoordinator>();
        Assert.True(overlay.PresentedState.ShowFeedback);
        Assert.Equal("transcribing", run.Fixture.Orchestrator.CurrentStateLabel);
        Assert.True(SpinWait.SpinUntil(() => messages.LastOrDefault() == Waiting, TimeSpan.FromSeconds(3)));
        Assert.True(overlay.PresentedState is { IsOverlayVisible: true, ShowFeedback: false });
        Assert.Equal(Waiting, overlay.PresentedState.StatusText);

        older.Release.SetResult();
        await BoundedTest.WaitAsync(Task.WhenAll(older.Stop, newer.Stop));
        Assert.Equal(["older ", "newer "], run.Fixture.InsertionPlatform.Typed);
        Assert.Equal("idle", run.Fixture.Orchestrator.CurrentStateLabel);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task WaitingMessage_DoesNotReplaceTheStatusOfANewRecording() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        var messages = new ConcurrentQueue<(string Text, bool Recording)>();
        run.Fixture.Orchestrator.StatusMessage += (_, message) =>
            messages.Enqueue((message, run.Fixture.Orchestrator.IsRecording));
        var older = await run.StartSlowAsync("older");
        var newer = await run.DictateAsync("newer");
        while (run.Fixture.Plugin.TranscriptionCount < 2)
            await Task.Delay(2);
        while (await run.Fixture.Orchestrator.StartAsync("plain") == 0)
            await Task.Delay(2);

        await Task.Delay(900);
        // Before the recording started the message was allowed.
        Assert.DoesNotContain((Waiting, true), messages);

        await BoundedTest.WaitAsync(run.Fixture.Orchestrator.CancelAsync());
        Assert.Equal(Waiting, messages.Last().Text);
        older.Release.SetResult();
        await BoundedTest.WaitAsync(Task.WhenAll(older.Stop, newer.Stop));
    });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("inserted")]
    [InlineData("transcription fails")]
    [InlineData("AI step fails")]
    [InlineData("model is refused")]
    public Task ResultStatus_ComesBeforeTheNextDictationsTurn(string end) => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        var fixture = run.Fixture;
        if (end == "transcription fails")
            fixture.Plugin.EnqueueFailure("engine down");
        else
            fixture.Plugin.EnqueueText("text");
        if (end == "AI step fails")
            fixture.Llm.Failure = new InvalidOperationException("service down");
        var slots = typeof(DictationOrchestrator).GetField("_insertionOrder", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.Orchestrator) as DictationInsertionOrderGate;
        var messages = new ConcurrentQueue<(string Text, bool HeldTheSlot)>();
        fixture.Orchestrator.StatusMessage += (_, message) => messages.Enqueue((message, slots!.HasPending));

        Assert.True(await fixture.Orchestrator.StartAsync(end == "AI step fails" ? "prompt" : "plain") > 0);
        if (end == "model is refused")
        {
            // Before the start it would refuse the recording itself.
            fixture.Plugin.TranscriptionModels = [new PluginModelInfo(RecordingTranscriptionPlugin.ModelId, "Scripted model") { SupportsTranslation = false }];
            fixture.Settings.Update(settings => settings with { TranscriptionTask = "translate" });
        }
        fixture.FeedNonSilentAudio();
        await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());

        Assert.Equal(end == "inserted" ? 1 : 0, fixture.InsertionPlatform.Typed.Count);
        Assert.True(messages.Last().HeldTheSlot, messages.Last().Text);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task WaitingMessage_IsGoneWhileAnActionPluginRuns() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        string? statusWhileRunning = null;
        run.InstallAction(_ =>
        {
            statusWhileRunning = run.Statuses.Last();
            return Task.FromResult(new ActionResult(true));
        });
        var older = await run.StartSlowAsync("older");
        run.Fixture.Llm.EnqueueStream("newer");
        var newer = await run.DictateAsync("newer", "action");
        await run.WaitForStatusAsync(Waiting);

        older.Release.SetResult();
        await BoundedTest.WaitAsync(Task.WhenAll(older.Stop, newer.Stop));

        Assert.Equal(Loc.Instance["Overlay.ProcessingPromptAction"], statusWhileRunning);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task ShortWait_ShowsNoWaitingMessage() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        var older = await run.StartSlowAsync("older");
        var newer = await run.DictateAsync("newer");
        while (run.Fixture.Plugin.TranscriptionCount < 2)
            await Task.Delay(5);
        await Task.Delay(50);

        older.Release.SetResult();
        await BoundedTest.WaitAsync(Task.WhenAll(older.Stop, newer.Stop));

        Assert.Equal(["older ", "newer "], run.Fixture.InsertionPlatform.Typed);
        Assert.DoesNotContain(Waiting, run.Statuses);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task QuitWhileOneWaits_InsertsNothingAndKeepsBothForTheNextStart() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        var older = await run.StartSlowAsync("older");
        var newer = await run.DictateAsync("newer");
        await run.WaitForStatusAsync(Waiting);

        await BoundedTest.WaitAsync(Task.Run(run.Fixture.Orchestrator.Dispose));

        Assert.Empty(run.Fixture.InsertionPlatform.Typed);
        // Each recording and its pending History entry.
        Assert.Equal(4, Directory.GetFiles(TypeWhisperEnvironment.AudioPath, "dictation-*").Length);
        older.Release.SetResult();
        await BoundedTest.WaitAsync(Task.WhenAll(older.Stop, newer.Stop));
    });

    /// <summary>Blocks in the callback that is to stop it.</summary>
    private sealed class StreamThatWillNotClose : IStreamingSession, IDisposable
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Closing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event Action<StreamingTranscriptEvent>? TranscriptReceived { add { } remove { } }

        public Task SendAudioAsync(ReadOnlyMemory<byte> pcm16Audio, CancellationToken ct)
        {
            if (!Opened.Task.IsCompleted)
            {
                ct.Register(() =>
                {
                    Closing.TrySetResult();
                    _release.Task.Wait(TimeSpan.FromSeconds(10));
                });
                Opened.TrySetResult();
            }
            return Task.CompletedTask;
        }

        public Task FinalizeAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Dispose() => _release.TrySetResult();
    }
}
