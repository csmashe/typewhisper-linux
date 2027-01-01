// ReSharper disable AccessToDisposedClosure -- every hook runs while its dictation is awaited, before the fixture is disposed.
using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>Action plugins that don't answer after a dictation, which later dictations wait for.</summary>
public sealed class DictationActionPluginTests
{
    private static string DidNotFinish => Loc.Instance.GetString("ActionResult.DidNotFinish", "Test action");
    private static string Canceled => Loc.Instance.GetString("ActionResult.Canceled", "Test action");

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("obeys")]
    [InlineData("ignores")]
    [InlineData("blocks")]
    [InlineData("fails late")]
    public Task ActionPastTheLimit_IsGivenUpAndTheNextDictationGoesAhead(string plugin) => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        run.Fixture.Orchestrator.ActionPluginLimit = TimeSpan.FromSeconds(1);
        var release = NewSignal();
        var action = run.InstallAction(async ct =>
        {
            if (plugin == "blocks")
                release.Task.Wait(TimeSpan.FromSeconds(8), CancellationToken.None);
            await (plugin == "obeys" ? release.Task.WaitAsync(ct) : release.Task);
            return plugin == "fails late" ? throw new InvalidOperationException("late") : new ActionResult(true, "late");
        });
        var messages = Messages(run);
        var completions = 0;
        using var subscription = run.Fixture.EventBus.Subscribe<ActionCompletedEvent>(_ =>
        {
            Interlocked.Increment(ref completions);
            return Task.CompletedTask;
        });
        var acting = await run.StartActionAsync(action, "issue");
        var next = await run.DictateAsync("next");

        await BoundedTest.WaitAsync(Task.WhenAll(acting.Stop, next.Stop));

        Assert.Equal(["next "], run.Fixture.InsertionPlatform.Typed);
        Assert.Equal(1, action.Calls);
        Assert.True(action.Token.IsCancellationRequested);
        Assert.Contains(DidNotFinish, messages);
        Assert.Contains(ErrorLog(run), entry => entry == DidNotFinish);
        AssertKept(run, "issue", "Action plugin did not finish in time.");
        var shown = Overlay(run);

        release.SetResult();
        if (plugin != "obeys")
        {
            Assert.True(SpinWait.SpinUntil(() => ErrorLog(run).Any(entry => entry.Contains("had stopped waiting")),
                TimeSpan.FromSeconds(5)));
        }
        Assert.Equal(shown, Overlay(run));
        Assert.DoesNotContain("late", messages);
        await Task.Delay(100);
        Assert.Equal(0, Volatile.Read(ref completions));
        Assert.Equal(2, run.Fixture.History.Records.Count);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task ActionPastTheLimit_SaysItMayHaveRunAndNotThatInsertionFailed() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        run.Fixture.Orchestrator.ActionPluginLimit = TimeSpan.FromMilliseconds(200);
        var action = run.InstallAction(async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new ActionResult(true);
        });
        var messages = Messages(run);

        await BoundedTest.WaitAsync((await run.StartActionAsync(action, "issue")).Stop);

        Assert.True(Overlay(run) is { ShowFeedback: true, FeedbackIsError: true });
        Assert.Equal(DidNotFinish, Overlay(run).FeedbackText);
        Assert.DoesNotContain(messages, message => message.StartsWith("Insertion failed", StringComparison.Ordinal));
        Assert.Equal("idle", run.Fixture.Orchestrator.CurrentStateLabel);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task ActionThatEndsJustAtTheLimit_HasOneOutcome() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        var limit = TimeSpan.FromMilliseconds(100);
        run.Fixture.Orchestrator.ActionPluginLimit = limit;
        for (var i = 1; i <= 8; i++)
        {
            var messages = Messages(run);
            var action = run.InstallAction(async _ =>
            {
                await Task.Delay(limit, CancellationToken.None);
                return new ActionResult(true, "done");
            });

            await BoundedTest.WaitAsync((await run.StartActionAsync(action, "issue")).Stop);

            Assert.Equal(1, action.Calls);
            Assert.Single(messages, message => message == "done" || message == DidNotFinish);
            var record = run.Fixture.History.Records.MaxBy(entry => entry.Timestamp)!;
            Assert.Equal(i, run.Fixture.History.Records.Count);
            Assert.Equal(messages.Contains("done") ? TextInsertionStatus.ActionHandled : TextInsertionStatus.ActionFailed,
                record.InsertionStatus);
        }
    });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public Task Escape_StopsTheActionAfterEveryWaitingDictation(int waiting, bool obeys) => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        var release = NewSignal();
        var action = run.InstallAction(async ct =>
        {
            await (obeys ? release.Task.WaitAsync(ct) : release.Task);
            return new ActionResult(true);
        });
        var acting = await run.StartActionAsync(action, "issue");
        var queued = new List<PendingDictation>();
        for (var i = 0; i < waiting; i++)
            queued.Add(await run.DictateAsync($"queued {i}"));
        if (waiting > 0)
            await run.WaitForStatusAsync(Loc.Instance["Overlay.WaitingForPreviousDictation"]);
        var hotkey = run.Fixture.Provider.GetRequiredService<HotkeyService>();

        for (var i = waiting - 1; i >= 0; i--)
        {
            Assert.False(action.Token.IsCancellationRequested);
            await BoundedTest.WaitAsync(run.Fixture.Orchestrator.CancelAsync());
            await BoundedTest.WaitAsync(queued[i].Stop);
        }
        Assert.False(acting.Stop.IsCompleted);
        Assert.True(hotkey.IsCancelShortcutEnabled);
        Assert.Equal("transcribing", run.Fixture.Orchestrator.CurrentStateLabel);
        if (waiting > 0)
            Assert.Equal(Loc.Instance["Overlay.ProcessingPromptAction"], Overlay(run).StatusText);

        await BoundedTest.WaitAsync(run.Fixture.Orchestrator.RequestCancel(out var target));
        Assert.Equal(DictationCancelTarget.Processing, target);
        Assert.Equal("idle", run.Fixture.Orchestrator.StateLabelAfterCancel);
        await BoundedTest.WaitAsync(acting.Stop);

        Assert.Equal(1, action.Calls);
        Assert.True(action.Token.IsCancellationRequested);
        Assert.False(hotkey.IsCancelShortcutEnabled);
        Assert.True(Overlay(run) is { ShowFeedback: true, FeedbackIsError: false });
        Assert.Equal(Canceled, Overlay(run).FeedbackText);
        Assert.Equal(waiting + 1, run.Fixture.History.Records.Count);
        AssertKept(run, "issue", "Action plugin canceled.");

        // The action may still be running, and the next dictation doesn't care.
        await BoundedTest.WaitAsync((await run.DictateAsync("next")).Stop);
        Assert.Equal(["next "], run.Fixture.InsertionPlatform.Typed);
        release.SetResult();
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task EscapeAfterANewerDictationTookTheOverlay_LogsTheMessage() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        var action = run.InstallAction(async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new ActionResult(true);
        });
        var acting = await run.StartActionAsync(action, "issue");
        await BoundedTest.WaitAsync((await run.DictateAsync("")).Stop);

        await BoundedTest.WaitAsync(run.Fixture.Orchestrator.CancelAsync());
        await BoundedTest.WaitAsync(acting.Stop);

        Assert.Contains(Canceled, ErrorLog(run));
    });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(true)]
    [InlineData(false)]
    public Task TimeoutOfThePluginItself_ShowsItsTextOrOursButNotBoth(bool explained) => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        var action = run.InstallAction(_ => throw (explained
            ? new TimeoutException("The service timed out.")
            : new TaskCanceledException("A task was canceled.")));

        await BoundedTest.WaitAsync((await run.StartActionAsync(action, "issue")).Stop);

        Assert.Equal(explained ? "The service timed out." : DidNotFinish, Overlay(run).FeedbackText);
        Assert.True(Overlay(run).FeedbackIsError);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task QuitWhileAnActionRuns_IsNotHeldUpAndKeepsTheDictation() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        var release = NewSignal();
        var action = run.InstallAction(async _ =>
        {
            await release.Task;
            return new ActionResult(true);
        });
        var acting = await run.StartActionAsync(action, "issue");

        await BoundedTest.WaitAsync(Task.Run(run.Fixture.Orchestrator.Dispose));

        // The recording and its pending History entry.
        Assert.Equal(2, Directory.GetFiles(TypeWhisperEnvironment.AudioPath, "dictation-*").Length);
        release.SetResult();
        await BoundedTest.WaitAsync(acting.Stop);
        Assert.Equal(1, action.Calls);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task ScreenLockedWhileADictationWaits_KeepsItsTextInHistory() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        var older = await run.StartSlowAsync("older");
        var newer = await run.DictateAsync("newer");
        await run.WaitForStatusAsync(Loc.Instance["Overlay.WaitingForPreviousDictation"]);

        run.Fixture.SessionActivity.SetInputAllowed(false);
        older.Release.SetResult();
        await BoundedTest.WaitAsync(Task.WhenAll(older.Stop, newer.Stop));

        Assert.Empty(run.Fixture.InsertionPlatform.Typed);
        Assert.Equal(["newer", "older"], run.Fixture.History.Records.Select(record => record.FinalText).Order());
        Assert.All(run.Fixture.History.Records, record =>
        {
            Assert.Equal(TextInsertionStatus.NoText, record.InsertionStatus);
            Assert.True(run.Fixture.Provider.GetRequiredService<SessionAudioFileService>().HasAudio(record.AudioFileName));
        });
    });

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static ConcurrentQueue<string> Messages(DictationRun run)
    {
        var messages = new ConcurrentQueue<string>();
        run.Fixture.Orchestrator.StatusMessage += (_, message) => messages.Enqueue(message);
        return messages;
    }

    private static DictationOverlayState Overlay(DictationRun run) =>
        run.Fixture.Provider.GetRequiredService<OverlayCoordinator>().PresentedState;

    private static List<string> ErrorLog(DictationRun run) =>
        [.. run.Fixture.Provider.GetRequiredService<IErrorLogService>().Entries.Select(entry => entry.Message)];

    private static void AssertKept(DictationRun run, string text, string reason)
    {
        var record = Assert.Single(run.Fixture.History.Records, record => record.FinalText == text);
        Assert.Equal(TextInsertionStatus.ActionFailed, record.InsertionStatus);
        Assert.Equal(reason, record.InsertionFailureReason);
    }
}
