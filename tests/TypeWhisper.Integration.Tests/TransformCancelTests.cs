// ReSharper disable AccessToDisposedClosure -- every hook runs before the run is disposed.
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Ipc;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;
using Xunit;
using static TypeWhisper.Integration.Tests.EscapeRun;

namespace TypeWhisper.Integration.Tests;

/// <summary>Escape, <c>record cancel</c>, the session lock and the time limit during Transform Selection.</summary>
public sealed class TransformCancelTests
{
    private static string Canceled => Loc.Instance["Overlay.Canceled"];

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("starting", true)]
    [InlineData("recording", true)]
    [InlineData("recognition", true)]
    [InlineData("recognition", false)]
    [InlineData("ai", true)]
    [InlineData("ai", false)]
    [InlineData("before insert", true)]
    public Task Escape_StopsTheTransformAndTheNextOneWorks(string at, bool obeys) => RunAsync(async run =>
    {
        var stage = new Stage();
        await ReachAsync(run, at, stage, obeys);
        Assert.True(run.Hotkey.IsCancelShortcutEnabled);

        run.PressEscape();

        if (at is "starting" or "before insert")
            stage.Release();
        await UntilAsync(() => !run.Transforms.IsActive && !run.Fixture.Audio.IsRecording);
        Assert.False(run.Hotkey.IsCancelShortcutEnabled);
        Assert.Equal(Canceled, run.Overlay.FeedbackText);
        Assert.False(run.Overlay.FeedbackIsError);
        AssertNothingDelivered(run);

        // An engine that ignores the cancel keeps its model, so its late text comes before the next one.
        if (at == "recognition" && !obeys)
            stage.Release();
        run.OnCopy = null;
        run.Ai.Answer = _ => Task.FromResult("SECOND");
        run.Fixture.Plugin.EnqueueText("make it concise");
        await run.RecordTransformAsync();
        run.Press(Transform);
        await UntilAsync(() => !run.Transforms.IsActive);
        stage.Release();
        await Task.Delay(100);

        Assert.Equal(["SECOND"], run.Inserted);
        Assert.Equal("Selection transformed.", run.Overlay.FeedbackText);
        Assert.Empty(run.Messages);
    });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(Transform)]
    [InlineData(Prompt)]
    public Task Escape_WhileAnotherInsertionIsUnderWay_StopsTheWaitingOne(int key) => RunAsync(async run =>
    {
        var ai = new Stage();
        if (key == Transform)
        {
            await ReachAsync(run, "ai", ai, obeys: true);
        }
        else
        {
            run.Ai.Hold(ai, obeys: true);
            run.Press(Prompt);
            await ai.Entered;
        }

        var other = new Stage();
        run.Fixture.InsertionPlatform.OnTyping = _ => other.Block();
        var inserting = Task.Run(() => run.Fixture.Provider.GetRequiredService<TextInsertionService>()
            .InsertTextAsync("other", targetProcessName: "codex"));
        await other.Entered;
        ai.Release();
        // Long enough to get to the insertion, which has to wait now.
        await Task.Delay(300);
        Assert.True(run.Hotkey.IsCancelShortcutEnabled);

        run.PressEscape();

        await UntilAsync(() => run is { Transforms.IsActive: false, Prompts.IsActive: false });
        Assert.Equal(Canceled, run.Overlay.FeedbackText);
        other.Release();
        await BoundedTest.WaitAsync(inserting);
        Assert.Equal(["other"], run.Inserted);
        Assert.NotEqual("REWRITTEN", run.Fixture.InsertionPlatform.Clipboard);
        Assert.Empty(run.Messages);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task TransformStartedDuringADictation_LeavesEscapeToTheRecording() => RunAsync(async run =>
    {
        await run.RecordDictationAsync();
        var stage = new Stage();
        await ReachAsync(run, "starting", stage, obeys: true);

        run.PressEscape();

        await UntilAsync(() => !run.Fixture.Audio.IsRecording && !run.Fixture.Orchestrator.HasDictationInFlight);
        Assert.Empty(run.Inserted);
        stage.Release();
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task Escape_BeforeTheSelectionIsRead_SendsNoCopy() => RunAsync(async run =>
    {
        var copies = 0;
        run.OnCopy = () => copies++;
        foreach (var key in new[] { Transform, Prompt })
        {
            var window = new Stage();
            run.Fixture.ActiveWindow!.Gate = window.HoldAsync();
            run.Press(key);
            await UntilAsync(() => run.Hotkey.IsCancelShortcutEnabled);
            run.PressEscape();
            window.Release();
            await UntilAsync(() => run is { Transforms.IsActive: false, Prompts.IsActive: false }
                && !run.Hotkey.IsCancelShortcutEnabled && run.Overlay.FeedbackText == Canceled);
            await Task.Delay(350);
        }

        Assert.Equal(0, copies);
    });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(Transform)]
    [InlineData(Prompt)]
    public Task Escape_WhileTheClipboardIsPrepared_SendsNoCopyAndRestoresIt(int key) => RunAsync(async run =>
    {
        var copies = 0;
        run.OnCopy = () => copies++;
        var prepared = new Stage();
        run.Fixture.InsertionPlatform.OnClipboardWrite = text =>
        {
            if (text != OldClipboard)
                prepared.Block();
        };
        _ = Task.Run(() => run.Press(key));
        await prepared.Entered;

        run.PressEscape();
        await UntilAsync(() => !run.Hotkey.IsCancelShortcutEnabled);
        prepared.Release();

        await UntilAsync(() => run is { Transforms.IsActive: false, Prompts.IsActive: false });
        Assert.Equal(0, copies);
        Assert.Equal(OldClipboard, run.Fixture.InsertionPlatform.Clipboard);
    });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("engine")]
    [InlineData("ai")]
    public Task ServiceThatBlocksItsThread_DoesNotHoldUpTheCancel(string service) => RunAsync(async run =>
    {
        var stage = new Stage();
        if (service == "ai")
        {
            run.Ai.HoldBlocking(stage);
            run.Fixture.Plugin.EnqueueText("make it concise");
        }
        else
        {
            run.Fixture.Plugin.EnqueueResult(_ =>
            {
                stage.Block();
                return Task.FromResult(new PluginTranscriptionResult("late", "en", 1));
            });
        }

        await run.RecordTransformAsync();
        run.Press(Transform);
        await stage.Entered;

        run.PressEscape();

        await UntilAsync(() => !run.Transforms.IsActive);
        Assert.False(stage.TimedOut);
        AssertNothingDelivered(run);
        stage.Release();
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task Escape_OnceTheTextIsBeingInserted_ChangesNothing() => RunAsync(async run =>
    {
        var stage = new Stage();
        run.Fixture.InsertionPlatform.OnTyping = _ => stage.Block();
        run.Fixture.Plugin.EnqueueText("make it concise");
        await run.RecordTransformAsync();
        run.Press(Transform);
        await stage.Entered;

        var armed = run.Hotkey.IsCancelShortcutEnabled;
        run.PressEscape();
        await run.Fixture.Orchestrator.RequestCancel(out var target);
        stage.Release();
        await UntilAsync(() => !run.Transforms.IsActive);

        Assert.False(armed);
        Assert.Equal(DictationCancelTarget.None, target);
        Assert.Equal(["REWRITTEN"], run.Inserted);
        Assert.Equal("Selection transformed.", run.Overlay.FeedbackText);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task ShortcutPressedWhileTheAiWorks_SaysItIsStillRunning() => RunAsync(async run =>
    {
        var stage = new Stage();
        await ReachAsync(run, "ai", stage, obeys: true);

        run.Press(Transform);

        await UntilAsync(() => run.Overlay.StatusText == Loc.Instance["Overlay.TransformStillRunning"]);
        Assert.False(run.Fixture.Audio.IsRecording);
        stage.Release();
        await UntilAsync(() => !run.Transforms.IsActive);
        Assert.Equal(1, run.Ai.Requests);
        Assert.Equal(["REWRITTEN"], run.Inserted);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task DoublePress_StopsOnlyTheNewestAndEscapeStaysArmedForTheOther() => RunAsync(async run =>
    {
        var dictation = new Stage();
        await run.StartSlowDictationAsync(dictation, "older");
        await run.RecordTransformAsync();

        run.PressEscape();
        run.PressEscape();

        await UntilAsync(() => !run.Transforms.IsActive && !run.Fixture.Audio.IsRecording);
        Assert.True(run.Fixture.Orchestrator.HasDictationInFlight);
        Assert.True(run.Hotkey.IsCancelShortcutEnabled);

        // A press that comes later is meant for it.
        await Task.Delay(350);
        run.PressEscape();
        await UntilAsync(() => !run.Fixture.Orchestrator.HasDictationInFlight);
        Assert.Empty(run.Inserted);
        Assert.False(run.Hotkey.IsCancelShortcutEnabled);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task DictationRecordingDuringATransform_IsHitFirstAndTheTransformStaysCancellable() => RunAsync(async run =>
    {
        var stage = new Stage();
        await ReachAsync(run, "ai", stage, obeys: true);
        await run.RecordDictationAsync();

        run.PressEscape();

        await UntilAsync(() => !run.Fixture.Audio.IsRecording && !run.Fixture.Orchestrator.HasDictationInFlight);
        Assert.True(run.Transforms.IsActive);
        Assert.False(run.Ai.Token.IsCancellationRequested);
        Assert.True(run.Hotkey.IsCancelShortcutEnabled);

        await Task.Delay(350);
        run.PressEscape();
        await UntilAsync(() => !run.Transforms.IsActive);
        await UntilAsync(() => run.Ai.Token.IsCancellationRequested);
        Assert.Empty(run.Inserted);
    });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("starting")]
    [InlineData("recording")]
    public Task SessionLock_ClosesTheMicrophoneOfATransform(string at) => RunAsync(async run =>
    {
        var stage = new Stage();
        await ReachAsync(run, at, stage, obeys: true);

        run.Fixture.SessionActivity.SetInputAllowed(false);

        stage.Release();
        await UntilAsync(() => !run.Fixture.Audio.IsRecording && !run.Transforms.IsActive);
        AssertNothingDelivered(run);

        // Nothing opens it again behind the lock screen.
        await BoundedTest.WaitAsync(run.Transforms.ToggleAsync());
        Assert.False(run.Fixture.Audio.IsRecording);
        Assert.False(run.Hotkey.IsCancelShortcutEnabled);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task RecordCancel_StopsTheRecordingAndTheProcessing() => RunAsync(async run =>
    {
        using var server = new ControlSocketServer(run.Fixture.Orchestrator, run.Hotkey, run.Fixture.Settings);
        server.Start();
        await run.RecordTransformAsync();
        var recording = await SendAsync("record.cancel");
        await UntilAsync(() => !run.Transforms.IsActive && !run.Fixture.Audio.IsRecording);
        var stage = new Stage();
        await ReachAsync(run, "ai", stage, obeys: true);
        var processing = await SendAsync("record.cancel");
        await UntilAsync(() => !run.Transforms.IsActive);
        var nothing = await SendAsync("record.cancel");

        Assert.Contains("\"canceled\":\"recording\"", recording);
        Assert.Contains("\"canceled\":\"processing\"", processing);
        Assert.Contains("\"canceled\":\"none\"", nothing);
        AssertNothingDelivered(run);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task SlowAnswers_AreOnlyLimitedOneByOne() => RunAsync(async run =>
    {
        // As long as a text request may take; the service then says itself what went wrong.
        Assert.True(run.Transforms.RequestDeadline > SseSilenceLimits.s_default.BeforeFirstText);
        run.Transforms.RequestDeadline = TimeSpan.FromSeconds(1);
        run.Fixture.Plugin.EnqueueResult(async ct =>
        {
            await Task.Delay(700, ct);
            return new PluginTranscriptionResult("make it concise", "en", 1);
        });
        run.Ai.Answer = async ct =>
        {
            await Task.Delay(700, ct);
            return "REWRITTEN";
        };
        await run.RecordTransformAsync();
        run.Press(Transform);

        await UntilAsync(() => !run.Transforms.IsActive);
        Assert.Equal(["REWRITTEN"], run.Inserted);
    });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("recognition")]
    [InlineData("ai")]
    public Task ServiceThatNeverAnswers_EndsAtTheLimitAndLeavesEscapeFree(string at) => RunAsync(async run =>
    {
        run.Transforms.RequestDeadline = TimeSpan.FromMilliseconds(500);
        var open = new TaskCompletionSource();
        run.MessageClosed = open.Task;
        var stage = new Stage();
        await ReachAsync(run, at, stage, obeys: false);

        await UntilAsync(() => run.Messages.Count > 0);

        Assert.Equal(["Transform selection timed out."], run.Messages);
        Assert.False(run.Hotkey.IsCancelShortcutEnabled);
        Assert.Empty(run.Inserted);
        open.SetResult();
        stage.Release();
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task SpokenCancel_ShowsTheTranslatedText() => RunAsync(async run =>
    {
        run.Fixture.Plugin.EnqueueText("never mind");
        await run.RecordTransformAsync();
        run.Press(Transform);
        await UntilAsync(() => !run.Transforms.IsActive);

        Assert.Equal(Canceled, run.Overlay.FeedbackText);
        AssertNothingDelivered(run);
    });

    /// <summary>Starts a transform that is then held at the given point.</summary>
    private static async Task ReachAsync(EscapeRun run, string at, Stage stage, bool obeys)
    {
        if (at == "starting")
        {
            run.OnCopy = stage.Block;
            // The key reader's thread would otherwise be the one that is held.
            _ = Task.Run(() => run.Press(Transform));
            await stage.Entered;
            return;
        }

        if (at == "recognition")
            run.EnqueueHeldText(stage, "late", obeys);
        else if (at != "recording")
            run.Fixture.Plugin.EnqueueText("make it concise");
        if (at == "ai")
            run.Ai.Hold(stage, obeys);
        await run.RecordTransformAsync();
        if (at == "recording")
            return;
        if (at == "before insert")
            run.OnCopy = stage.Block;
        run.Press(Transform);
        await stage.Entered;
    }

    private static void AssertNothingDelivered(EscapeRun run)
    {
        Assert.Empty(run.Inserted);
        Assert.Equal(0, run.Fixture.InsertionPlatform.PasteAttemptCount);
        Assert.Equal(OldClipboard, run.Fixture.InsertionPlatform.Clipboard);
        Assert.Empty(run.Messages);
    }

    private static Task RunAsync(Func<EscapeRun, Task> body) => BoundedTest.RunAsync(async () =>
    {
        await using var run = await CreateAsync();
        await body(run);
    });
}
