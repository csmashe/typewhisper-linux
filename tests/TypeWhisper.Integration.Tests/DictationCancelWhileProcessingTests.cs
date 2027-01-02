// ReSharper disable AccessToDisposedClosure -- every hook runs while its dictation is awaited, before the fixture is disposed.
// ReSharper disable AccessToModifiedClosure -- the counters are only changed with Interlocked and read after the dictation ended.
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Integration.Tests.TestDoubles;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Ipc;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>Cancelling after the recording has stopped, up to the moment the text is delivered.</summary>
public sealed class DictationCancelWhileProcessingTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelWhileTranscribing_LeavesNothingBehind() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        using var published = new PublishedText(fixture);
        var (entered, _) = EnqueueSlowText(fixture, "too late");
        var (session, stop) = await DictateAsync(fixture);
        await BoundedTest.WaitAsync(entered);
        var escapeWasActive = Hotkey(fixture).IsCancelShortcutEnabled;

        await BoundedTest.WaitAsync(fixture.Orchestrator.CancelAsync());

        Assert.Equal("canceled", (await fixture.WaitForResultAsync(session)).Status);
        await BoundedTest.WaitAsync(stop);
        AssertNothingDelivered(fixture, published);
        Assert.True(escapeWasActive);
        Assert.False(Hotkey(fixture).IsCancelShortcutEnabled);
        Assert.Equal("idle", fixture.Orchestrator.CurrentStateLabel);
        Assert.False(fixture.Orchestrator.HasDictationInFlight);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelDuringPromptAction_LeavesNothingBehind() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        using var published = new PublishedText(fixture);
        AddPromptProfile(fixture);
        var entered = NewSignal();
        fixture.Llm.BeforeDelta = async ct =>
        {
            entered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        };
        fixture.Llm.EnqueueStream("rewritten");
        fixture.Plugin.EnqueueText("hello");
        var (session, stop) = await DictateAsync(fixture, "profile");
        await BoundedTest.WaitAsync(entered.Task);

        await BoundedTest.WaitAsync(fixture.Orchestrator.CancelAsync());

        Assert.Equal("canceled", (await fixture.WaitForResultAsync(session)).Status);
        await BoundedTest.WaitAsync(stop);
        AssertNothingDelivered(fixture, published);
        Assert.Equal("idle", fixture.Orchestrator.CurrentStateLabel);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task EngineThatIgnoresTheCancel_IsNotWaitedForAndItsLateTextIsDropped() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        using var published = new PublishedText(fixture);
        var entered = NewSignal();
        var release = NewSignal();
        fixture.Plugin.EnqueueResult(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return new PluginTranscriptionResult("too late", "en", 1);
        });
        var (session, stop) = await DictateAsync(fixture);
        await BoundedTest.WaitAsync(entered.Task);

        try
        {
            await BoundedTest.WaitAsync(fixture.Orchestrator.CancelAsync());
            Assert.Equal("canceled", (await fixture.WaitForResultAsync(session)).Status);
            await BoundedTest.WaitAsync(stop);
            Assert.False(fixture.Orchestrator.HasDictationInFlight);

            // The next dictation records meanwhile; the engine takes it once it has returned.
            fixture.Plugin.EnqueueText("next");
            var (nextSession, nextStop) = await DictateAsync(fixture);
            Assert.Equal(1, fixture.Plugin.TranscriptionCount);
            release.TrySetResult();

            Assert.Equal("next", (await fixture.WaitForResultAsync(nextSession)).Text);
            await BoundedTest.WaitAsync(nextStop);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(["next "], fixture.InsertionPlatform.Typed);
        Assert.Equal("next", Assert.Single(fixture.History.Records).FinalText);
        Assert.Equal(["next"], published.Completed);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelWithAnotherRecordingRunning_HitsTheRecordingFirstThenTheOlderDictation() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            using var published = new PublishedText(fixture);
            var (entered, _) = EnqueueSlowText(fixture, "older");
            var (older, olderStop) = await DictateAsync(fixture);
            await BoundedTest.WaitAsync(entered);
            var recording = await fixture.Orchestrator.StartAsync();
            fixture.FeedNonSilentAudio();

            await BoundedTest.WaitAsync(fixture.Orchestrator.CancelAsync());

            Assert.Equal("canceled", (await fixture.WaitForResultAsync(recording)).Status);
            Assert.True(fixture.Orchestrator.IsSessionInFlight(older));
            Assert.True(Hotkey(fixture).IsCancelShortcutEnabled);
            // The overlay goes back to the dictation that is still running.
            Assert.Equal("transcribing", fixture.Orchestrator.CurrentStateLabel);

            await BoundedTest.WaitAsync(fixture.Orchestrator.CancelAsync());

            Assert.Equal("canceled", (await fixture.WaitForResultAsync(older)).Status);
            await BoundedTest.WaitAsync(olderStop);
            AssertNothingDelivered(fixture, published);
            Assert.Equal("idle", fixture.Orchestrator.CurrentStateLabel);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelledRecording_LeavesTheOlderDictationToFinishAndShowItsResult() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        var (entered, release) = EnqueueSlowText(fixture, "older");
        var (older, olderStop) = await DictateAsync(fixture);
        await BoundedTest.WaitAsync(entered);
        var recording = await fixture.Orchestrator.StartAsync();
        fixture.FeedNonSilentAudio();
        await BoundedTest.WaitAsync(fixture.Orchestrator.CancelAsync());
        Assert.Equal("canceled", (await fixture.WaitForResultAsync(recording)).Status);

        release.TrySetResult();

        Assert.Equal("older", (await fixture.WaitForResultAsync(older)).Text);
        await BoundedTest.WaitAsync(olderStop);
        Assert.Equal(["older "], fixture.InsertionPlatform.Typed);
        var shown = fixture.Provider.GetRequiredService<OverlayCoordinator>().PresentedState;
        Assert.True(shown is { ShowFeedback: true, IsOverlayVisible: false });
        Assert.Equal("idle", fixture.Orchestrator.CurrentStateLabel);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelWhileWaitingForAnOlderInsertion_PublishesNothingAndCountsNoUsage() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        using var published = new PublishedText(fixture);
        var dictionary = fixture.Provider.GetRequiredService<IDictionaryService>();
        dictionary.AddEntry(new DictionaryEntry
        {
            Id = "rule", EntryType = DictionaryEntryType.Correction, Original = "newer", Replacement = "newest",
        });
        AddPromptProfile(fixture);
        var entered = NewSignal();
        var release = NewSignal();
        fixture.Llm.BeforeDelta = async ct =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
        };
        fixture.Llm.EnqueueStream("older");
        fixture.Plugin.EnqueueText("older");
        var (older, olderStop) = await DictateAsync(fixture, "profile");
        await BoundedTest.WaitAsync(entered.Task);
        fixture.Plugin.EnqueueText("newer");
        var (newer, newerStop) = await DictateAsync(fixture);
        while (fixture.Plugin.TranscriptionCount < 2)
            await Task.Delay(10);
        await Task.Delay(200);

        await BoundedTest.WaitAsync(fixture.Orchestrator.CancelAsync());
        Assert.Equal("canceled", (await fixture.WaitForResultAsync(newer)).Status);
        await BoundedTest.WaitAsync(newerStop);
        release.TrySetResult();

        Assert.Equal("older", (await fixture.WaitForResultAsync(older)).Text);
        await BoundedTest.WaitAsync(olderStop);
        Assert.Equal(["older "], fixture.InsertionPlatform.Typed);
        Assert.Equal(["older"], published.Completed);
        Assert.Equal(0, Assert.Single(dictionary.Entries, entry => entry.Id == "rule").UsageCount);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelOnceInsertionHasStarted_ChangesNothingAndSaysSo() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        using var server = new ControlSocketServer(fixture.Orchestrator, Hotkey(fixture), fixture.Settings);
        server.Start();
        fixture.Plugin.EnqueueText("hello");
        var typing = NewSignal();
        using var typed = new ManualResetEventSlim();
        fixture.InsertionPlatform.OnTyping = _ =>
        {
            typing.TrySetResult();
            typed.Wait(TimeSpan.FromSeconds(5));
        };
        var session = await fixture.Orchestrator.StartAsync();
        fixture.FeedNonSilentAudio();
        var stop = Task.Run(() => fixture.Orchestrator.StopAsync());
        await BoundedTest.WaitAsync(typing.Task);
        var escapeWasActive = Hotkey(fixture).IsCancelShortcutEnabled;

        var reply = await SendAsync("record.cancel");
        typed.Set();
        await BoundedTest.WaitAsync(stop);

        Assert.Equal("{\"v\":1,\"ok\":true,\"state\":\"injecting\",\"prev\":\"injecting\",\"canceled\":\"none\"}", reply);
        Assert.False(escapeWasActive);
        Assert.Equal("ready", (await fixture.WaitForResultAsync(session)).Status);
        Assert.Equal(["hello "], fixture.InsertionPlatform.Typed);
        Assert.Single(fixture.History.Records);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task RecordCancel_SaysWhatItCancelled() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        using var server = new ControlSocketServer(fixture.Orchestrator, Hotkey(fixture), fixture.Settings);
        server.Start();
        var (entered, _) = EnqueueSlowText(fixture, "older");
        var (older, olderStop) = await DictateAsync(fixture);
        await BoundedTest.WaitAsync(entered);
        var recording = await fixture.Orchestrator.StartAsync();
        fixture.FeedNonSilentAudio();

        var first = await SendAsync("record.cancel");
        await fixture.WaitForResultAsync(recording);
        var second = await SendAsync("record.cancel");
        await fixture.WaitForResultAsync(older);
        await BoundedTest.WaitAsync(olderStop);
        var third = await SendAsync("record.cancel");

        Assert.Equal("{\"v\":1,\"ok\":true,\"state\":\"transcribing\",\"prev\":\"recording\",\"canceled\":\"recording\"}", first);
        Assert.Equal("{\"v\":1,\"ok\":true,\"state\":\"idle\",\"prev\":\"transcribing\",\"canceled\":\"processing\"}", second);
        Assert.Equal("{\"v\":1,\"ok\":true,\"state\":\"idle\",\"prev\":\"idle\",\"canceled\":\"none\"}", third);
        Assert.Empty(fixture.InsertionPlatform.Typed);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelWhileACommandTypesItsStream_KeepsWhatIsTypedAndStops() => BoundedTest.RunAsync(async () =>
    {
        // "codex" is typed into directly, so the command streams onto the page.
        await using var fixture = new OrchestratorCompositionFixture(focusedApp: ("codex", "codex"));
        fixture.Settings.Save(fixture.Settings.Current with { CommandModeEnabled = true });
        var secondDelta = NewSignal();
        var release = NewSignal();
        var deltas = 0;
        fixture.Llm.BeforeDelta = async _ =>
        {
            if (++deltas < 2)
                return;
            secondDelta.TrySetResult();
            // Ignores the cancel.
            await release.Task;
        };
        const string typed = "Waves fold the gray shore, ";
        fixture.Llm.EnqueueStream(typed, "salt light drifts through pines, ");
        fixture.Plugin.EnqueueText("TypeWhisper write a haiku about the sea");
        var (session, stop) = await DictateAsync(fixture);
        await BoundedTest.WaitAsync(secondDelta.Task);

        try
        {
            await BoundedTest.WaitAsync(fixture.Orchestrator.CancelAsync());
            Assert.Equal("canceled", (await fixture.WaitForResultAsync(session)).Status);
            await BoundedTest.WaitAsync(stop);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal([typed], fixture.InsertionPlatform.Typed);
        Assert.Empty(fixture.History.Records);
        Assert.False(Hotkey(fixture).IsCancelShortcutEnabled);
        Assert.Equal("idle", fixture.Orchestrator.CurrentStateLabel);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelDuringStartup_WinsOverAStopOfTheSameRecording() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        using var published = new PublishedText(fixture);
        var escapeWasActive = false;
        var tokenWasCancelled = false;
        fixture.SystemAudio.OnPauseMedia = () =>
        {
            escapeWasActive = Hotkey(fixture).IsCancelShortcutEnabled;
            _ = fixture.Orchestrator.RequestCancel(out var target);
            Assert.Equal(DictationCancelTarget.Recording, target);
            // Settled before the startup lets go of the gate, so whichever stop comes next discards.
            tokenWasCancelled = fixture.Orchestrator.RecordingDictation!.Token.IsCancellationRequested;
            _ = fixture.Orchestrator.StopAsync();
        };

        var session = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());

        Assert.True(escapeWasActive);
        Assert.True(tokenWasCancelled);
        Assert.Equal("canceled", (await fixture.WaitForResultAsync(session)).Status);
        Assert.False(fixture.Orchestrator.IsRecording);
        Assert.False(Hotkey(fixture).IsCancelShortcutEnabled);
        AssertNothingDelivered(fixture, published);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task LateStopOfACancelledRecording_LeavesTheNextRecordingAlone() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        var (entered, _) = EnqueueSlowText(fixture, "first");
        await fixture.Orchestrator.StartAsync();
        fixture.FeedNonSilentAudio();
        var first = fixture.Orchestrator.RecordingDictation!;
        var firstStop = fixture.Orchestrator.StopAsync();
        await BoundedTest.WaitAsync(entered);
        var second = await fixture.Orchestrator.StartAsync();

        await fixture.Orchestrator.StopIfCurrentAsync(first);

        Assert.True(fixture.Orchestrator.IsRecording);
        await fixture.Orchestrator.CancelAsync();
        Assert.Equal("canceled", (await fixture.WaitForResultAsync(second)).Status);
        await fixture.Orchestrator.CancelAsync();
        await BoundedTest.WaitAsync(firstStop);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task DeferredStopThatMeetsAnotherStart_StillStopsTheRecording() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        var session = await fixture.Orchestrator.StartAsync();
        fixture.FeedNonSilentAudio();
        var recording = fixture.Orchestrator.RecordingDictation!;
        var gate = Field<DictationToggleGate>(fixture.Orchestrator, "_toggleGate");
        var inFlight = Field<DictationInFlightSessionTracker>(fixture.Orchestrator, "_inFlightTracker");
        Task<int> secondStart;
        Task deferredStop;
        // Holds the second start right after it has taken the gate.
        lock (Field<Lock>(inFlight, "_lock"))
        {
            secondStart = Task.Run(() => fixture.Orchestrator.StartAsync());
            Assert.True(SpinWait.SpinUntil(() => gate.CurrentCount == 0, TimeSpan.FromSeconds(5)));
            deferredStop = fixture.Orchestrator.StopIfCurrentAsync(recording);
        }

        await BoundedTest.WaitAsync(deferredStop);
        Assert.Equal(0, await BoundedTest.WaitAsync(secondStart));

        Assert.False(fixture.Orchestrator.IsRecording);
        Assert.False(fixture.Orchestrator.IsSessionInFlight(session));
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancellingTwoOfThree_LeavesTheOldestToShowItsResult() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        var (entered, release) = EnqueueSlowText(fixture, "oldest", endsByItself: false);
        var (oldest, oldestStop) = await DictateAsync(fixture);
        try
        {
            await BoundedTest.WaitAsync(entered);
            var (middle, middleStop) = await DictateAsync(fixture);
            int newest;
            // Refused until the middle one's stop has let go of the microphone.
            while ((newest = await fixture.Orchestrator.StartAsync()) == 0)
                await Task.Delay(10);

            await BoundedTest.WaitAsync(fixture.Orchestrator.CancelAsync());
            Assert.Equal("canceled", (await fixture.WaitForResultAsync(newest)).Status);
            await BoundedTest.WaitAsync(fixture.Orchestrator.CancelAsync());
            Assert.Equal("canceled", (await fixture.WaitForResultAsync(middle)).Status);
            await BoundedTest.WaitAsync(middleStop);
            Assert.Equal("transcribing", fixture.Orchestrator.CurrentStateLabel);
            release.TrySetResult();

            Assert.Equal("oldest", (await fixture.WaitForResultAsync(oldest)).Text);
            await BoundedTest.WaitAsync(oldestStop);
            var shown = fixture.Provider.GetRequiredService<OverlayCoordinator>().PresentedState;
            Assert.True(shown is { ShowFeedback: true, IsOverlayVisible: false });
            Assert.Equal("idle", fixture.Orchestrator.CurrentStateLabel);
        }
        finally
        {
            // Still running after a failed assertion, it would stop every later test.
            release.TrySetResult();
            await BoundedTest.WaitAsync(oldestStop);
        }
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task PromptProviderThatIgnoresTheCancel_PublishesNoLateResponse() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        var responses = 0;
        using var subscription = fixture.EventBus.Subscribe<LlmResponseTokenEvent>(_ =>
        {
            Interlocked.Increment(ref responses);
            return Task.CompletedTask;
        });
        AddPromptProfile(fixture);
        var entered = NewSignal();
        var release = NewSignal();
        fixture.Llm.BeforeBatchResult = () =>
        {
            entered.TrySetResult();
            return release.Task;
        };
        // An empty stream sends the prompt through the batch fallback.
        fixture.Llm.EnqueueStream();
        fixture.Llm.EnqueueStream("too late");
        fixture.Plugin.EnqueueText("hello");
        var (session, stop) = await DictateAsync(fixture, "profile");
        await BoundedTest.WaitAsync(entered.Task);

        await BoundedTest.WaitAsync(fixture.Orchestrator.CancelAsync());
        Assert.Equal("canceled", (await fixture.WaitForResultAsync(session)).Status);
        await BoundedTest.WaitAsync(stop);
        release.TrySetResult();
        await Task.Delay(300);

        Assert.Equal(0, Volatile.Read(ref responses));
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelWhileACommandChecksItsTarget_InsertsNothing() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture(focusedApp: ("gedit", "Editor"));
        using var published = new PublishedText(fixture);
        fixture.Settings.Save(fixture.Settings.Current with { CommandModeEnabled = true });
        fixture.Llm.EnqueueStream("A poem.");
        fixture.Plugin.EnqueueText("TypeWhisper write a poem");
        var target = DictationCancelTarget.None;
        fixture.ActiveWindow!.OnQuery = () =>
        {
            if (fixture.Llm.BatchCalls + fixture.Llm.StreamCalls > 0 && target == DictationCancelTarget.None)
                _ = fixture.Orchestrator.RequestCancel(out target);
        };

        var (session, stop) = await DictateAsync(fixture);

        Assert.Equal("canceled", (await fixture.WaitForResultAsync(session)).Status);
        await BoundedTest.WaitAsync(stop);
        Assert.Equal(DictationCancelTarget.Processing, target);
        Assert.Equal(1, fixture.Llm.BatchCalls);
        AssertNothingDelivered(fixture, published);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelWhileACommandCopiesTheSelection_IsNotReportedAsNothingHighlighted() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture(focusedApp: ("gedit", "Editor"));
        fixture.Settings.Save(fixture.Settings.Current with { CommandModeEnabled = true });
        fixture.Plugin.EnqueueText("TypeWhisper fix this");
        var target = DictationCancelTarget.None;
        fixture.InsertionPlatform.OnCopy = () =>
        {
            if (target == DictationCancelTarget.None)
                _ = fixture.Orchestrator.RequestCancel(out target);
        };

        var (session, stop) = await DictateAsync(fixture);

        Assert.Equal("canceled", (await fixture.WaitForResultAsync(session)).Status);
        await BoundedTest.WaitAsync(stop);
        Assert.Equal(DictationCancelTarget.Processing, target);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CommandStreamThatWillNotClose_DoesNotHoldUpTheCancel() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture(focusedApp: ("codex", "codex"));
        fixture.Settings.Save(fixture.Settings.Current with { CommandModeEnabled = true });
        var release = NewSignal();
        fixture.Llm.OnStreamDisposed = () => release.Task;
        // Comes while a chunk is being handled, so the stream itself has nothing pending.
        fixture.ActiveWindow!.OnQuery = () =>
        {
            if (fixture.Llm.StreamCalls > 0)
                _ = fixture.Orchestrator.RequestCancel(out _);
        };
        fixture.Llm.EnqueueStream("Waves fold the gray shore, ", "salt light drifts through pines, ");
        fixture.Plugin.EnqueueText("TypeWhisper write a haiku about the sea");
        var (session, stop) = await DictateAsync(fixture);

        try
        {
            Assert.Equal("canceled", (await fixture.WaitForResultAsync(session)).Status);
            await BoundedTest.WaitAsync(stop);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Empty(fixture.InsertionPlatform.Typed);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelWhileAFinishedCommandStreamIsClosing_IsNotHeldUp() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture(focusedApp: ("codex", "codex"));
        fixture.Settings.Save(fixture.Settings.Current with { CommandModeEnabled = true });
        var closing = NewSignal();
        var release = NewSignal();
        fixture.Llm.OnStreamDisposed = () =>
        {
            closing.TrySetResult();
            return release.Task;
        };
        const string typed = "Waves fold the gray shore, ";
        fixture.Llm.EnqueueStream(typed);
        fixture.Plugin.EnqueueText("TypeWhisper write a haiku about the sea");
        var (session, stop) = await DictateAsync(fixture);
        await BoundedTest.WaitAsync(closing.Task);

        try
        {
            await BoundedTest.WaitAsync(fixture.Orchestrator.CancelAsync());
            Assert.Equal("canceled", (await fixture.WaitForResultAsync(session)).Status);
            await BoundedTest.WaitAsync(stop);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal([typed], fixture.InsertionPlatform.Typed);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelJustBeforeACommandStarts_TakesTheOverlayDown() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture(focusedApp: ("codex", "codex"));
        fixture.Settings.Save(fixture.Settings.Current with { CommandModeEnabled = true });
        fixture.Plugin.EnqueueText("TypeWhisper write a haiku about the sea");
        var target = DictationCancelTarget.None;
        // The lock check is the first thing a command does.
        fixture.SessionActivity.OnInputAllowedRead = () =>
        {
            if (fixture.Plugin.TranscriptionCount > 0 && target == DictationCancelTarget.None)
                _ = fixture.Orchestrator.RequestCancel(out target);
        };

        var (session, stop) = await DictateAsync(fixture);

        Assert.Equal("canceled", (await fixture.WaitForResultAsync(session)).Status);
        await BoundedTest.WaitAsync(stop);
        Assert.Equal(DictationCancelTarget.Processing, target);
        Assert.Equal(0, fixture.Llm.StreamCalls);
        Assert.Equal("idle", fixture.Orchestrator.CurrentStateLabel);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelDuringTheStartSound_NeverOpensTheMicrophone() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture(soundFeedbackEnabled: true);
        fixture.CueProcessRunner.BlockNextStartCue();
        var start = fixture.Orchestrator.StartAsync();
        await fixture.CueProcessRunner.WaitForCueAsync();

        _ = fixture.Orchestrator.RequestCancel(out var target);
        fixture.CueProcessRunner.ReleaseCue();

        Assert.Equal(DictationCancelTarget.Recording, target);
        Assert.Equal(0, await BoundedTest.WaitAsync(start));
        Assert.Equal(0, fixture.SystemAudio.PauseCount);
        Assert.False(fixture.RecordingStarted.Task.IsCompleted);
        Assert.False(fixture.Orchestrator.IsRecording);
        Assert.False(Hotkey(fixture).IsCancelShortcutEnabled);
        Assert.Equal("idle", fixture.Orchestrator.CurrentStateLabel);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task EngineThatBlocksInItsCancelCallback_DoesNotHoldUpTheCancel() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        var entered = NewSignal();
        var release = NewSignal();
        fixture.Plugin.EnqueueResult(async ct =>
        {
            // Registers after the host has started to wait, so on a shared token it would run first.
            await Task.Delay(100, CancellationToken.None);
            // ReSharper disable once MethodSupportsCancellation -- the callback ignores the cancel on purpose.
            await using var registration = ct.Register(() => release.Task.Wait());
            entered.TrySetResult();
            await release.Task;
            return new PluginTranscriptionResult("too late", "en", 1);
        });
        var (session, stop) = await DictateAsync(fixture);
        await BoundedTest.WaitAsync(entered.Task);

        try
        {
            await BoundedTest.WaitAsync(fixture.Orchestrator.CancelAsync());
            Assert.Equal("canceled", (await fixture.WaitForResultAsync(session)).Status);
            await BoundedTest.WaitAsync(stop);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Empty(fixture.InsertionPlatform.Typed);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelJustBeforeAPromptDelta_PublishesNoResponse() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        var responses = 0;
        using var subscription = fixture.EventBus.Subscribe<LlmResponseTokenEvent>(_ =>
        {
            Interlocked.Increment(ref responses);
            return Task.CompletedTask;
        });
        AddPromptProfile(fixture);
        // The provider goes on at once, before its own token can follow the cancel.
        fixture.Llm.BeforeDelta = _ =>
        {
            fixture.Orchestrator.RequestCancel(out var _);
            return Task.CompletedTask;
        };
        fixture.Llm.EnqueueStream("too late");
        fixture.Plugin.EnqueueText("hello");

        var (session, stop) = await DictateAsync(fixture, "profile");
        Assert.Equal("canceled", (await fixture.WaitForResultAsync(session)).Status);
        await BoundedTest.WaitAsync(stop);
        await Task.Delay(300);

        Assert.Equal(0, Volatile.Read(ref responses));
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelJustBeforeStreamingIsFinalized_ClosesTheProviderSession() =>
        AssertCancelAfterTheStopClosesTheStreamAsync(fixture => fixture.FeedNonSilentAudio());

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(320)] // Too short
    [InlineData(16_000)] // No speech
    public Task CancelJustBeforeAClipIsDiscarded_ClosesTheProviderSession(int silentSamples) =>
        AssertCancelAfterTheStopClosesTheStreamAsync(fixture =>
            fixture.Audio.ProcessAudioBufferForTest(new float[silentSamples]));

    [Fact]
    [Trait("Category", "Integration")]
    public Task CancelWhileACaptureSubscriberThrows_LeavesNoCapture() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        string? capture = null;
        fixture.Orchestrator.RecordingCaptured += (_, path) =>
        {
            capture = path;
            fixture.Orchestrator.RequestCancel(out var _);
            throw new InvalidOperationException("subscriber");
        };

        var (session, stop) = await DictateAsync(fixture);
        await BoundedTest.WaitAsync(stop);

        Assert.Equal("canceled", (await fixture.WaitForResultAsync(session)).Status);
        Assert.NotNull(capture);
        Assert.False(File.Exists(capture));
    });

    private static Task AssertCancelAfterTheStopClosesTheStreamAsync(
        Action<OrchestratorCompositionFixture> feedAudio) => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        var streaming = new ScriptedStreamingSession("too late");
        fixture.Plugin.SupportsStreaming = true;
        fixture.Plugin.StreamingSession = streaming;
        fixture.Settings.Update(current => current with
        {
            LiveTranscriptionEnabled = true, LiveTranscriptionStreamingEnabled = true,
        });
        // A recording only streams on an engine that is already active.
        await fixture.Provider.GetRequiredService<ModelManagerService>()
            .LoadModelAsync(fixture.Settings.Current.SelectedModelId!);
        var session = await fixture.Orchestrator.StartAsync();
        feedAudio(fixture);
        await BoundedTest.WaitAsync(streaming.FirstAudio.Task);
        var target = DictationCancelTarget.None;
        // The "Processing" overlay comes after the stop has checked for a cancel, right before the finalize.
        fixture.Orchestrator.OverlayStateChanged += (_, state) =>
        {
            if (state.Phase == DictationOverlayPhase.Transcribing && target == DictationCancelTarget.None)
                fixture.Orchestrator.RequestCancel(out target);
        };

        await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());

        Assert.Equal("canceled", (await fixture.WaitForResultAsync(session)).Status);
        Assert.Equal(DictationCancelTarget.Processing, target);
        Assert.True(SpinWait.SpinUntil(() => streaming.Disposed, TimeSpan.FromSeconds(5)));
    });

    private static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static HotkeyService Hotkey(OrchestratorCompositionFixture fixture) =>
        fixture.Provider.GetRequiredService<HotkeyService>();

    private static (Task Entered, TaskCompletionSource Release) EnqueueSlowText(
        OrchestratorCompositionFixture fixture, string text, bool endsByItself = true)
    {
        var entered = NewSignal();
        var release = NewSignal();
        fixture.Plugin.EnqueueResult(async ct =>
        {
            entered.TrySetResult();
            // Ends by itself so a cancel that is not honored shows up as inserted text, not as a hang.
            await Task.WhenAny(release.Task, Task.Delay(endsByItself ? TimeSpan.FromSeconds(2) : Timeout.InfiniteTimeSpan, ct));
            ct.ThrowIfCancellationRequested();
            return new PluginTranscriptionResult(text, "en", 1);
        });
        return (entered.Task, release);
    }

    private static async Task<(int Session, Task Stop)> DictateAsync(
        OrchestratorCompositionFixture fixture, string? profileId = null)
    {
        var session = await fixture.Orchestrator.StartAsync(profileId);
        Assert.True(session > 0);
        fixture.FeedNonSilentAudio();
        return (session, fixture.Orchestrator.StopAsync());
    }

    private static void AddPromptProfile(OrchestratorCompositionFixture fixture)
    {
        fixture.Provider.GetRequiredService<IPromptActionService>().AddAction(new PromptAction
        {
            Id = "prompt", Name = "Prompt", SystemPrompt = "Rewrite the input.",
            ProviderOverride = "plugin:integration.scripted-llm:scripted-llm-model",
        });
        fixture.Provider.GetRequiredService<IProfileService>().AddProfile(new Profile
        {
            Id = "profile", Name = "Profile", PromptActionId = "prompt",
        });
    }

    // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local -- this helper only asserts.
    private static void AssertNothingDelivered(OrchestratorCompositionFixture fixture, PublishedText published)
    {
        Assert.Empty(fixture.InsertionPlatform.Typed);
        Assert.Empty(fixture.InsertionPlatform.ClipboardWrites);
        Assert.Empty(fixture.History.Records);
        Assert.Empty(fixture.Statistics.Records);
        Assert.Empty(published.Completed);
        Assert.Empty(published.Failed);
        Assert.Empty(Directory.GetFiles(TypeWhisperEnvironment.AudioPath, "dictation-*"));
        // The headless run has no window detection, which logs its own entry.
        Assert.DoesNotContain(fixture.Provider.GetRequiredService<IErrorLogService>().Entries,
            entry => entry.Category is ErrorCategory.Transcription or ErrorCategory.Recording);
    }

    private static async Task<string?> SendAsync(string command)
    {
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(SocketPathResolver.ResolveControlSocketPath()));
        await using var stream = new NetworkStream(client);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { v = 1, cmd = command }) + "\n"));
        using var reader = new StreamReader(stream);
        return await BoundedTest.WaitAsync(reader.ReadLineAsync());
    }

    /// <summary>What webhooks and other plugins are told.</summary>
    private sealed class PublishedText : IDisposable
    {
        private readonly List<IDisposable> _subscriptions = [];

        internal PublishedText(OrchestratorCompositionFixture fixture)
        {
            _subscriptions.Add(fixture.EventBus.Subscribe<TranscriptionCompletedEvent>(completed =>
            {
                Completed.Add(completed.Text);
                return Task.CompletedTask;
            }));
            _subscriptions.Add(fixture.EventBus.Subscribe<TranscriptionFailedEvent>(failed =>
            {
                Failed.Add(failed.ErrorMessage);
                return Task.CompletedTask;
            }));
        }

        internal List<string> Completed { get; } = [];
        internal List<string> Failed { get; } = [];

        public void Dispose() => _subscriptions.ForEach(subscription => subscription.Dispose());
    }
}
