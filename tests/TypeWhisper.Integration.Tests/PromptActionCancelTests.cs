// ReSharper disable AccessToDisposedClosure -- every hook runs before the run is disposed.
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Ipc;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.PluginSDK.Models;
using Xunit;
using static TypeWhisper.Integration.Tests.EscapeRun;

namespace TypeWhisper.Integration.Tests;

/// <summary>Prompt actions started by their own shortcut, and action plugins that get their answer.</summary>
public sealed class PromptActionCancelTests
{
    private static string Canceled => Loc.Instance["Overlay.Canceled"];
    private static string Running => Loc.Instance.GetString("Overlay.RunningPromptAction", "Direct");
    private static string Kept => Loc.Instance["PromptPalette.ResultKept"];

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("selection", true)]
    [InlineData("ai", true)]
    [InlineData("ai", false)]
    public Task Escape_StopsTheActionAndTheNextOneWorks(string at, bool obeys) => RunAsync(async run =>
    {
        var stage = new Stage();
        if (at == "selection")
            run.OnCopy = stage.Block;
        else
            run.Ai.Hold(stage, obeys);
        _ = Task.Run(() => run.Press(Prompt));
        await stage.Entered;
        Assert.True(run.Hotkey.IsCancelShortcutEnabled);
        if (at == "ai")
            await UntilAsync(() => run.Overlay is { IsOverlayVisible: true } shown && shown.StatusText == Running);

        run.PressEscape();

        if (at == "selection")
            stage.Release();
        await UntilAsync(() => !run.Prompts.IsActive);
        Assert.False(run.Hotkey.IsCancelShortcutEnabled);
        Assert.Equal(Canceled, run.Overlay.FeedbackText);
        AssertNothingDelivered(run);

        run.OnCopy = null;
        run.Ai.Answer = _ => Task.FromResult("SECOND");
        run.Press(Prompt);
        await UntilAsync(() => run.Inserted.Count > 0);
        stage.Release();
        await Task.Delay(100);
        Assert.Equal(["SECOND"], run.Inserted);
        Assert.Empty(run.Messages);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task AiThatBlocksItsThread_DoesNotHoldUpTheCancel() => RunAsync(async run =>
    {
        var stage = new Stage();
        run.Ai.HoldBlocking(stage);
        run.Press(Prompt);
        await stage.Entered;
        run.PressEscape();
        await UntilAsync(() => !run.Prompts.IsActive);
        Assert.False(stage.TimedOut);
        AssertNothingDelivered(run);
        stage.Release();
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task DictationWhoseMicrophoneIsClosed_DoesNotComeBeforeANewerAction() => RunAsync(async run =>
    {
        // Holds the dictation between the end of its recording and its transcription.
        var stopped = new Stage();
        run.Fixture.Orchestrator.RecordingStateChanged += (_, recording) =>
        {
            if (!recording)
                stopped.Block();
        };
        run.Fixture.Plugin.EnqueueText("dictated");
        await run.RecordDictationAsync();
        await Task.Delay(400);
        run.Press(Dictate);
        await stopped.Entered;
        var ai = new Stage();
        run.Ai.Hold(ai, obeys: true);
        run.Press(Prompt);
        await ai.Entered;

        run.PressEscape();

        await UntilAsync(() => !run.Prompts.IsActive);
        Assert.False(stopped.TimedOut);
        stopped.Release();
        // Its History entry comes after the text and would land in the next test.
        await UntilAsync(() => !run.Fixture.Orchestrator.HasDictationInFlight);
        Assert.Equal(["dictated"], run.Inserted.Select(text => text.Trim()));
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task HistoryRetryThatIgnoresTheCancel_LeavesTheNextPressToTheOlderAction() => RunAsync(async run =>
    {
        run.Fixture.Plugin.EnqueueFailure("failed");
        await run.RecordDictationAsync();
        await Task.Delay(400);
        run.Press(Dictate);
        await UntilAsync(() => !run.Fixture.Orchestrator.HasDictationInFlight && run.Fixture.History.Records.Count == 1);
        var ai = new Stage();
        run.Ai.Hold(ai, obeys: true);
        run.Press(Prompt);
        await ai.Entered;
        var engine = new Stage();
        run.EnqueueHeldText(engine, "late", obeys: false);
        var retry = run.Fixture.Orchestrator.RetryFromHistoryAsync(run.Fixture.History.Records[0].Id);
        await engine.Entered;

        run.PressEscape();
        Assert.True(run.Prompts.IsActive);
        await Task.Delay(350);
        run.PressEscape();

        await UntilAsync(() => !run.Prompts.IsActive);
        engine.Release();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BoundedTest.WaitAsync(retry));
        Assert.Empty(run.Inserted);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task DoublePress_StopsAHistoryRetryStartedInBetween() => RunAsync(async run =>
    {
        run.Fixture.Plugin.EnqueueFailure("failed");
        await run.RecordDictationAsync();
        await Task.Delay(400);
        run.Press(Dictate);
        await UntilAsync(() => !run.Fixture.Orchestrator.HasDictationInFlight && run.Fixture.History.Records.Count == 1);
        var engine = new Stage();
        run.EnqueueHeldText(engine, "late", obeys: true);
        run.Fixture.Orchestrator.Cancellation.BeginJob();
        _ = run.Fixture.Orchestrator.RequestCancel(out _);
        var retry = run.Fixture.Orchestrator.RetryFromHistoryAsync(run.Fixture.History.Records[0].Id);
        await engine.Entered;

        var canceling = run.Fixture.Orchestrator.RequestCancel(out var target, onlyNewer: true);

        Assert.Equal(DictationCancelTarget.HistoryRetry, target);
        await BoundedTest.WaitAsync(canceling);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BoundedTest.WaitAsync(retry));
    });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(true)]
    [InlineData(false)]
    public Task ActionFromThePalette_LeavesTheOtherOnesProgressVisible(bool paletteEndsFirst) => RunAsync(async run =>
    {
        var ai = new Stage();
        run.Ai.Hold(ai, obeys: true);
        run.Press(Prompt);
        await ai.Entered;
        await UntilAsync(() => run.Overlay.StatusText == Running);
        var plugin = new Stage();
        var fromPalette = run.DeliverFromPaletteAsync("Palette", async ct =>
        {
            await plugin.HoldAsync(ct);
            return new ActionResult(true, DisplayDuration: 1);
        });
        await plugin.Entered;

        if (paletteEndsFirst)
        {
            plugin.Release();
            await BoundedTest.WaitAsync(fromPalette);
            Assert.True(run.Prompts.IsActive);
        }
        else
        {
            ai.Release();
            await UntilAsync(() => !run.Prompts.IsActive);
        }

        var left = paletteEndsFirst ? Running : Loc.Instance.GetString("Overlay.RunningPromptAction", "Palette");
        // The finished action's own message may come first.
        await UntilAsync(() => run.Overlay is { IsOverlayVisible: true, ShowFeedback: false } shown && shown.StatusText == left);

        ai.Release();
        plugin.Release();
        await BoundedTest.WaitAsync(fromPalette);
        await UntilAsync(() => !run.Prompts.IsActive && run.Overlay.StatusText != left);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task SecondPress_SendsNoSecondRequest() => RunAsync(async run =>
    {
        var stage = new Stage();
        run.Ai.Hold(stage, obeys: true);
        run.Press(Prompt);
        await stage.Entered;

        run.Press(Prompt);

        await UntilAsync(() => run.Overlay.FeedbackText == Loc.Instance["PromptPalette.StillRunning"]);
        stage.Release();
        await UntilAsync(() => !run.Prompts.IsActive);
        Assert.Equal(1, run.Ai.Requests);
        Assert.Equal(["REWRITTEN"], run.Inserted);
        Assert.False(run.Hotkey.IsCancelShortcutEnabled);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task Escape_OnceTheAnswerIsBeingInserted_ChangesNothing() => RunAsync(async run =>
    {
        var stage = new Stage();
        run.Fixture.InsertionPlatform.OnTyping = _ => stage.Block();
        run.Press(Prompt);
        await stage.Entered;

        var armed = run.Hotkey.IsCancelShortcutEnabled;
        run.PressEscape();
        stage.Release();
        await UntilAsync(() => !run.Prompts.IsActive);

        Assert.False(armed);
        Assert.Equal(["REWRITTEN"], run.Inserted);
        Assert.NotEqual(Canceled, run.Overlay.FeedbackText);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task RecordCancel_StopsTheAction() => RunAsync(async run =>
    {
        using var server = new ControlSocketServer(run.Fixture.Orchestrator, run.Hotkey, run.Fixture.Settings);
        server.Start();
        var stage = new Stage();
        run.Ai.Hold(stage, obeys: false);
        run.Press(Prompt);
        await stage.Entered;

        var reply = await SendAsync("record.cancel");

        Assert.Contains("\"canceled\":\"processing\"", reply);
        await UntilAsync(() => !run.Prompts.IsActive);
        AssertNothingDelivered(run);
        stage.Release();
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task RecordingStartedBeforeTheAction_IsStillHitFirst() => RunAsync(async run =>
    {
        await run.RecordDictationAsync();
        var stage = new Stage();
        run.Ai.Hold(stage, obeys: true);
        run.Press(Prompt);
        await stage.Entered;
        // The dictation keeps the overlay.
        Assert.True(run.Overlay.IsRecording);

        run.PressEscape();

        await UntilAsync(() => !run.Fixture.Audio.IsRecording && !run.Fixture.Orchestrator.HasDictationInFlight);
        Assert.True(run.Prompts.IsActive);
        Assert.True(run.Hotkey.IsCancelShortcutEnabled);
        stage.Release();
        await UntilAsync(() => !run.Prompts.IsActive);
        Assert.Equal(["REWRITTEN"], run.Inserted);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task FailureMessage_LeavesEscapeAndTheShortcutFree() => RunAsync(async run =>
    {
        var open = new TaskCompletionSource();
        run.MessageClosed = open.Task;
        run.Ai.Answer = _ => throw new InvalidOperationException("no luck");
        run.Press(Prompt);
        await UntilAsync(() => run.Messages.Count > 0);

        Assert.Contains("no luck", run.Messages[0]);
        Assert.False(run.Hotkey.IsCancelShortcutEnabled);
        run.Ai.Answer = _ => Task.FromResult("SECOND");
        run.Press(Prompt);
        await UntilAsync(() => run.Inserted.Count > 0);
        Assert.Equal(["SECOND"], run.Inserted);
        open.SetResult();
    });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("obeys")]
    [InlineData("ignores")]
    [InlineData("blocks")]
    public Task ActionPluginThatNeverAnswers_SaysSoOnceAndKeepsTheAnswer(string plugin) => RunAsync(async run =>
    {
        // The same limit as after a dictation.
        Assert.Equal(TimeSpan.FromMinutes(3), run.Fixture.Orchestrator.ActionPluginLimit);
        run.Fixture.Orchestrator.ActionPluginLimit = TimeSpan.FromMilliseconds(300);
        var stage = new Stage();
        var action = run.InstallAction(async ct =>
        {
            if (plugin == "blocks")
                stage.Block();
            await stage.HoldAsync(plugin == "obeys" ? ct : CancellationToken.None);
            return new ActionResult(true, "late");
        });

        run.Press(Prompt);
        await UntilAsync(() => run.Messages.Count > 0);

        var message = Loc.Instance.GetString("ActionResult.DidNotFinish", "Test action");
        Assert.Equal([$"{message}\n\n{Kept}"], run.Messages);
        Assert.False(run.Overlay.ShowFeedback);
        Assert.Equal("REWRITTEN", run.KeptAnswer);
        Assert.False(run.Hotkey.IsCancelShortcutEnabled);
        await UntilAsync(() => action.Token.IsCancellationRequested);
        stage.Release();
        if (plugin != "obeys")
            await UntilAsync(() => run.ErrorLog.Any(entry => entry.Contains("had stopped waiting")));
        Assert.Single(run.Messages);
        Assert.Equal(1, action.Calls);
    });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(true)]
    [InlineData(false)]
    public Task Escape_WhileTheActionPluginWorks_SaysItMayHaveRun(bool obeys) => RunAsync(async run =>
    {
        var stage = new Stage();
        var action = run.InstallAction(async ct =>
        {
            await stage.HoldAsync(obeys ? ct : CancellationToken.None);
            return new ActionResult(true, "late");
        });
        run.Press(Prompt);
        await BoundedTest.WaitAsync(action.Entered.Task);
        Assert.True(run.Hotkey.IsCancelShortcutEnabled);
        Assert.Equal(Running, run.Overlay.StatusText);

        run.PressEscape();

        await UntilAsync(() => !run.Prompts.IsActive);
        Assert.Equal(Loc.Instance.GetString("ActionResult.Canceled", "Test action"), run.Overlay.FeedbackText);
        Assert.False(run.Overlay.FeedbackIsError);
        Assert.Empty(run.Messages);
        Assert.Equal("REWRITTEN", run.KeptAnswer);
        Assert.False(run.Hotkey.IsCancelShortcutEnabled);
        stage.Release();
    });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("result", "Linear rejected it")]
    [InlineData("timeout", "Linear timed out")]
    [InlineData("exception", "Prompt processing failed: Linear broke")]
    public Task ActionPluginWithItsOwnText_ShowsItOnceAndKeepsTheAnswer(string failure, string text) => RunAsync(async run =>
    {
        run.InstallAction(_ => failure switch
        {
            "result" => Task.FromResult(new ActionResult(false, text)),
            "timeout" => throw new TimeoutException(text),
            _ => throw new InvalidOperationException("Linear broke"),
        });

        run.Press(Prompt);
        await UntilAsync(() => run.Messages.Count > 0);
        await UntilAsync(() => !run.Prompts.IsActive);

        Assert.Equal([$"{text}\n\n{Kept}"], run.Messages);
        Assert.False(run.Overlay.ShowFeedback);
        Assert.Equal("REWRITTEN", run.KeptAnswer);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task ActionPluginThatSucceeds_ShowsItsTextInTheOverlay() => RunAsync(async run =>
    {
        run.InstallAction(_ => Task.FromResult(new ActionResult(true, "Issue created")));
        run.Press(Prompt);
        await UntilAsync(() => run.Overlay.FeedbackText == "Issue created");
        await UntilAsync(() => !run.Prompts.IsActive);

        Assert.Empty(run.Messages);
        Assert.Null(run.KeptAnswer);
        Assert.False(run.Hotkey.IsCancelShortcutEnabled);
    });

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
