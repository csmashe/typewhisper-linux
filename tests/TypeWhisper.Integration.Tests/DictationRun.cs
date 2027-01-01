using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

internal sealed record PendingDictation(Task Stop, TaskCompletionSource Release);

/// <summary>Several dictations under way at once, for tests of their order and of action plugins.</summary>
internal sealed class DictationRun : IAsyncDisposable
{
    private readonly ConcurrentQueue<TaskCompletionSource> _releases = new();
    private TaskCompletionSource _entered = NewSignal();

    internal DictationRun()
    {
        // Any time limit the gate gets again is shortened, so no test waits for real minutes.
        var gate = Field<DictationInsertionOrderGate>(Fixture.Orchestrator, "_insertionOrder");
        foreach (var limit in typeof(DictationInsertionOrderGate)
                     .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                     .Where(field => field.FieldType == typeof(TimeSpan)))
        {
            limit.SetValue(gate, TimeSpan.FromMilliseconds(200));
        }

        Fixture.Orchestrator.OverlayStateChanged += (_, state) =>
        {
            if (state is { IsOverlayVisible: true, StatusText: { } status } && Statuses.LastOrDefault() != status)
                Statuses.Enqueue(status);
        };
        Fixture.Llm.BeforeDelta = async ct =>
        {
            if (!_releases.TryDequeue(out var release))
                return;
            _entered.TrySetResult();
            await release.Task.WaitAsync(ct);
        };
        var prompts = Fixture.Provider.GetRequiredService<IPromptActionService>();
        var profiles = Fixture.Provider.GetRequiredService<IProfileService>();
        foreach (var (id, plugin) in new[] { ("prompt", null), ("action", "test-action") })
        {
            prompts.AddAction(new PromptAction
            {
                Id = id, Name = id, SystemPrompt = "Rewrite the input.", TargetActionPluginId = plugin,
                ProviderOverride = "plugin:integration.scripted-llm:scripted-llm-model",
            });
            profiles.AddProfile(new Profile { Id = id, Name = id, PromptActionId = id });
        }
        // Without a profile of its own a dictation would fall back to one of the above.
        profiles.AddProfile(new Profile { Id = "plain", Name = "plain" });
    }

    internal OrchestratorCompositionFixture Fixture { get; } = new();
    internal ConcurrentQueue<string> Statuses { get; } = new();

    /// <summary>A dictation that stays in its AI step until it is released.</summary>
    internal async Task<PendingDictation> StartSlowAsync(string text)
    {
        var release = NewSignal();
        _entered = NewSignal();
        _releases.Enqueue(release);
        Fixture.Llm.EnqueueStream(text);
        var dictation = await DictateAsync(text, "prompt");
        await BoundedTest.WaitAsync(_entered.Task);
        return dictation with { Release = release };
    }

    /// <summary>Unlike a slow transcription, this leaves the engine to the next dictation.</summary>
    internal PendingDictation StartBlockedBeforeTranscription()
    {
        var release = NewSignal();
        using var entered = new ManualResetEventSlim();
        var first = 1;
        Fixture.Orchestrator.RecordingCaptured += (_, _) =>
        {
            if (Interlocked.Exchange(ref first, 0) == 0)
                return;
            entered.Set();
            // Ends by itself, so a failed test leaves no blocked thread behind.
            release.Task.Wait(TimeSpan.FromSeconds(5));
        };
        var stop = Task.Run(async () =>
        {
            Assert.True(await Fixture.Orchestrator.StartAsync() > 0);
            Fixture.FeedNonSilentAudio();
            await Fixture.Orchestrator.StopAsync();
        });
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        return new PendingDictation(stop, release);
    }

    internal async Task<PendingDictation> DictateAsync(string text, string profileId = "plain")
    {
        Fixture.Plugin.EnqueueText(text);
        // Refused until the previous stop has let go of the microphone.
        // Gives up before a blocked plugin is released by itself, or a start that waits for it would pass.
        var deadline = DateTime.UtcNow + BoundedTest.s_innerTimeout;
        while (true)
        {
            var started = await Fixture.Orchestrator.StartAsync(profileId) > 0;
            Assert.True(DateTime.UtcNow < deadline, "The dictation could not start in time.");
            if (started)
                break;
            await Task.Delay(10);
        }
        Fixture.FeedNonSilentAudio();
        return new PendingDictation(Fixture.Orchestrator.StopAsync(), NewSignal());
    }

    internal async Task WaitForStatusAsync(string status)
    {
        var deadline = DateTime.UtcNow + BoundedTest.s_innerTimeout;
        while (!Statuses.Contains(status))
        {
            Assert.True(DateTime.UtcNow < deadline, $"'{status}' never came: {string.Join(" | ", Statuses)}");
            await Task.Delay(10);
        }
    }

    /// <summary>Escape would hit the newest first.</summary>
    internal void CancelOldest()
    {
        var tracker = Field<DictationCancellationTracker>(Fixture.Orchestrator, "_cancellation");
        _ = tracker.TryCancel((CancellableDictation)Field<List<CancellableJob>>(tracker, "_jobs")[0]);
    }

    public ValueTask DisposeAsync() => Fixture.DisposeAsync();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    internal ScriptedAction InstallAction(Func<CancellationToken, Task<ActionResult>> execute)
    {
        var action = new ScriptedAction(execute);
        typeof(PluginManager).GetField("_actionPlugins", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(Fixture.PluginManager, new List<IActionPlugin> { action });
        return action;
    }

    /// <summary>A dictation whose text goes to the installed action plugin.</summary>
    internal async Task<PendingDictation> StartActionAsync(ScriptedAction action, string text)
    {
        Fixture.Llm.EnqueueStream(text);
        var dictation = await DictateAsync(text, "action");
        await BoundedTest.WaitAsync(action.Entered.Task);
        return dictation;
    }
}

internal sealed class ScriptedAction(Func<CancellationToken, Task<ActionResult>> execute) : IActionPlugin
{
    private int _calls;
    internal int Calls => Volatile.Read(ref _calls);
    internal CancellationToken Token { get; private set; }
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string PluginId => "test-action";
    public string PluginName => "Test action";
    public string PluginVersion => "1.0.0";
    public string ActionId => PluginId;
    public string ActionName => PluginName;
    public string? ActionIcon => null;
    public Task ActivateAsync(IPluginHostServices host) => Task.CompletedTask;
    public Task DeactivateAsync() => Task.CompletedTask;
    public void Dispose() { }

    public Task<ActionResult> ExecuteAsync(string input, ActionContext context, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        Token = ct;
        Entered.TrySetResult();
        return execute(ct);
    }
}
