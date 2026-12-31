// ReSharper disable AccessToDisposedClosure -- every hook runs while its dictation is awaited, before the fixture is disposed.
using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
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
        await using var run = new Run();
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
        await using var run = new Run();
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
        await using var run = new Run();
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
            await using var run = new Run();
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
            Assert.False(older.IsCompleted);
            stream.Dispose();
            await BoundedTest.WaitAsync(older);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task Escape_CancelsTheWaitingDictationFirstAndHistoryKeepsItsText() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new Run();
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
        await using var run = new Run();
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

    [Fact]
    [Trait("Category", "Integration")]
    public Task WaitingMessage_IsGoneWhileAnActionPluginRuns() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new Run();
        var action = new StatusReadingAction(() => run.Statuses.Last());
        typeof(PluginManager).GetField("_actionPlugins", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(run.Fixture.PluginManager, new List<IActionPlugin> { action });
        var older = await run.StartSlowAsync("older");
        run.Fixture.Llm.EnqueueStream("newer");
        var newer = await run.DictateAsync("newer", "action");
        await run.WaitForStatusAsync(Waiting);

        older.Release.SetResult();
        await BoundedTest.WaitAsync(Task.WhenAll(older.Stop, newer.Stop));

        Assert.Equal(Loc.Instance["Overlay.ProcessingPromptAction"], action.StatusWhileRunning);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task ShortWait_ShowsNoWaitingMessage() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new Run();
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
        await using var run = new Run();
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

    private sealed record Dictation(Task Stop, TaskCompletionSource Release);

    private sealed class Run : IAsyncDisposable
    {
        private readonly ConcurrentQueue<TaskCompletionSource> _releases = new();
        private TaskCompletionSource _entered = NewSignal();

        internal Run()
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
        internal async Task<Dictation> StartSlowAsync(string text)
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
        internal Dictation StartBlockedBeforeTranscription()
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
            return new Dictation(stop, release);
        }

        internal async Task<Dictation> DictateAsync(string text, string profileId = "plain")
        {
            Fixture.Plugin.EnqueueText(text);
            // Refused until the previous stop has let go of the microphone.
            while (await Fixture.Orchestrator.StartAsync(profileId) == 0)
                await Task.Delay(10);
            Fixture.FeedNonSilentAudio();
            return new Dictation(Fixture.Orchestrator.StopAsync(), NewSignal());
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
            _ = tracker.TryCancel(Field<List<CancellableDictation>>(tracker, "_dictations")[0]);
        }

        public ValueTask DisposeAsync() => Fixture.DisposeAsync();

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static T Field<T>(object owner, string name) =>
            (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
    }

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

    private sealed class StatusReadingAction(Func<string> readStatus) : IActionPlugin
    {
        internal string? StatusWhileRunning { get; private set; }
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
            StatusWhileRunning = readStatus();
            return Task.FromResult(new ActionResult(true));
        }
    }
}
