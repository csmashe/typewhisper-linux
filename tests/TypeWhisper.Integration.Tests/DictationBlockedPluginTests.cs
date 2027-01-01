// ReSharper disable AccessToDisposedClosure -- every hook ends or is released before the fixture is disposed.
using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>Plugins that block their thread around a dictation must not hold up the ones after it.</summary>
public sealed class DictationBlockedPluginTests
{
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("speak", "inserted")]
    [InlineData("stop", "inserted")]
    [InlineData("speak", "transcription fails")]
    [InlineData("speak", "AI step fails")]
    public Task SpeechThatBlocks_LetsTheNextDictationThrough(string where, string end) => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        using var blocker = new Blocker();
        using var speech = UseSpeech(run, new BlockingTts(where, request => request.Text != Loc.Instance["Speech.Recording"], blocker));
        if (end == "AI step fails")
            run.Fixture.Llm.Failure = new InvalidOperationException("service down");
        Assert.True(await run.Fixture.Orchestrator.StartAsync(end == "AI step fails" ? "prompt" : "plain") > 0);
        if (where == "stop")
        {
            // Read out by the user meanwhile, so the readback of the finished text has to stop it first.
            speech.ReadBack("older text");
            await Task.Delay(100);
        }
        if (end == "transcription fails")
            run.Fixture.Plugin.EnqueueFailure("engine down");
        else
            run.Fixture.Plugin.EnqueueText("first");
        run.Fixture.FeedNonSilentAudio();
        var first = Task.Run(run.Fixture.Orchestrator.StopAsync);
        await BoundedTest.WaitAsync(blocker.Entered.Task);
        run.Fixture.Settings.Update(settings => settings with { SpokenFeedbackEnabled = false });

        var next = await run.DictateAsync("next");

        await BoundedTest.WaitAsync(Task.WhenAll(first, next.Stop));
        Assert.Equal(end == "inserted" ? ["first ", "next "] : ["next "], run.Fixture.InsertionPlatform.Typed);
        Assert.False(run.Fixture.Orchestrator.HasDictationInFlight);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task SpeechThatBlocksOnTheRecordingCue_StillLetsTheUserDictate() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        using var blocker = new Blocker();
        using var speech = UseSpeech(run, new BlockingTts("speak", _ => true, blocker));

        var session = await BoundedTest.WaitAsync(Task.Run(() => run.Fixture.Orchestrator.StartAsync("plain")));

        Assert.True(session > 0);
        run.Fixture.Plugin.EnqueueText("text");
        run.Fixture.FeedNonSilentAudio();
        await BoundedTest.WaitAsync(run.Fixture.Orchestrator.StopAsync());
        Assert.Equal(["text "], run.Fixture.InsertionPlatform.Typed);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task EventSubscriberThatBlocks_LetsTheNextDictationThrough() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        using var blocker = new Blocker();
        using var completed = run.Fixture.EventBus.Subscribe<TranscriptionCompletedEvent>(_ => blocker.BlockAsync());

        var first = await run.DictateAsync("first");
        await BoundedTest.WaitAsync(blocker.Entered.Task);
        var next = await run.DictateAsync("next");

        await BoundedTest.WaitAsync(Task.WhenAll(first.Stop, next.Stop));
        Assert.Equal(["first ", "next "], run.Fixture.InsertionPlatform.Typed);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task MemoryPluginThatBlocks_KeepsNeitherTheNextDictationNorHistoryWaiting() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        using var blocker = new Blocker();
        run.Fixture.Settings.Update(settings => settings with
        {
            MemoryEnabled = true, DefaultLlmProvider = "plugin:integration.scripted-llm:scripted-llm-model",
        });
        AddPlugin(run.Fixture.PluginManager, new BlockingMemory(blocker));
        run.Fixture.Llm.EnqueueStream("- The user wants meeting notes as a list");
        const string text = "I always want my meeting notes as a short list with bullet points.";

        var first = await run.DictateAsync(text);
        await BoundedTest.WaitAsync(blocker.Entered.Task);
        var next = await run.DictateAsync("next");

        await BoundedTest.WaitAsync(Task.WhenAll(first.Stop, next.Stop));
        Assert.Equal([text + " ", "next "], run.Fixture.InsertionPlatform.Typed);
        Assert.Contains(run.Fixture.History.Records, record => record.FinalText == text);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task HistoryThatBlocksForATextTheLockScreenDropped_LetsTheNextDictationThrough() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        using var blocker = new Blocker();
        var older = await run.StartSlowAsync("older");
        var newer = await run.DictateAsync("newer");
        await run.WaitForStatusAsync(Loc.Instance["Overlay.WaitingForPreviousDictation"]);
        run.Fixture.Statistics.OnRecorded = record =>
        {
            if (record.FinalText == "older")
                blocker.Block();
        };

        run.Fixture.SessionActivity.SetInputAllowed(false);
        older.Release.SetResult();
        await BoundedTest.WaitAsync(blocker.Entered.Task);
        // The newer one can have had its turn already while the screen was locked.
        await BoundedTest.WaitAsync(newer.Stop);

        Assert.False(older.Stop.IsCompleted);
        Assert.Contains(run.Fixture.History.Records, record => record.FinalText == "newer");
    });

    private static SpeechFeedbackService UseSpeech(DictationRun run, ITtsProviderPlugin provider)
    {
        run.Fixture.Settings.Update(settings => settings with { SpokenFeedbackEnabled = true });
        var speech = new SpeechFeedbackService(run.Fixture.Settings, run.Fixture.PluginManager, provider);
        typeof(DictationOrchestrator).GetField("_speechFeedback", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(run.Fixture.Orchestrator, speech);
        return speech;
    }

    [Fact]
    [Trait("Category", "Integration")]
    public Task UsageCountsThatBlock_LetTheNextDictationThrough() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        using var blocker = new Blocker();
        var dictionary = run.Fixture.Provider.GetRequiredService<IDictionaryService>();
        dictionary.AddEntry(new DictionaryEntry
        {
            Id = "rule", EntryType = DictionaryEntryType.Correction, Original = "first", Replacement = "fixed",
        });
        dictionary.UsageChanged += blocker.Block;

        var first = await run.DictateAsync("first");
        await BoundedTest.WaitAsync(blocker.Entered.Task);
        var next = await run.DictateAsync("next");

        await BoundedTest.WaitAsync(next.Stop);
        Assert.False(first.Stop.IsCompleted);
        Assert.Equal(["fixed ", "next "], run.Fixture.InsertionPlatform.Typed);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task OlderDictationBusyAfterItsInsertion_DoesNotComeBackAsInserting() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        run.Fixture.Settings.Update(settings => settings with
        {
            MemoryEnabled = true, CaptureLlmProvenance = true, PreviewBubbleAutoHideMilliseconds = 300,
            DefaultLlmProvider = "plugin:integration.scripted-llm:scripted-llm-model",
        });
        using var blocker = new Blocker();
        AddPlugin(run.Fixture.PluginManager, new BlockingMemory(blocker));
        run.Fixture.Llm.EnqueueStream("- The user wants meeting notes as a list");
        var older = await run.DictateAsync("I always want my meeting notes as a short list with bullet points.");
        await BoundedTest.WaitAsync(blocker.Entered.Task);

        await BoundedTest.WaitAsync((await run.DictateAsync("next")).Stop);
        var shown = run.Statuses.Count;
        await Task.Delay(800);

        Assert.False(older.Stop.IsCompleted);
        Assert.Equal(shown, run.Statuses.Count);
        Assert.Equal("idle", run.Fixture.Orchestrator.CurrentStateLabel);
        Assert.Equal("idle", run.Fixture.Orchestrator.StateLabelAfterCancel);
        Assert.False(run.Fixture.Provider.GetRequiredService<OverlayCoordinator>().PresentedState.IsOverlayVisible);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public Task SlowUsageCount_ChangesNeitherTheOrderOfEventsNorTheTextLearningWatches(bool newerIsTooLong) =>
        BoundedTest.RunAsync(async () =>
    {
        // Learning leaves long texts alone, and then watches nothing rather than the one before.
        var newer = newerIsTooLong ? new string('x', 2100) + " wrong" : "newer wrong";
        await using var run = new DictationRun();
        using var blocker = new Blocker();
        var fixture = run.Fixture;
        var learning = fixture.Provider.GetRequiredService<TargetAppCorrectionLearningService>();
        fixture.AtSpi.IsRunning = true;
        fixture.AtSpi.CurrentFocusedElement = new AtSpiElementRef("app", "/field");
        fixture.AtSpi.FieldText = $"older right {newer.Replace("wrong", "right")} ";
        fixture.Settings.Update(settings => settings with { TargetAppCorrectionLearningEnabled = true });
        var dictionary = fixture.Provider.GetRequiredService<IDictionaryService>();
        dictionary.AddEntry(new DictionaryEntry
        {
            Id = "rule", EntryType = DictionaryEntryType.Correction, Original = "wrong", Replacement = "right",
        });
        dictionary.UsageChanged += blocker.Block;
        var inserted = new ConcurrentQueue<string>();
        using var subscription = fixture.EventBus.Subscribe<TextInsertedEvent>(text =>
        {
            inserted.Enqueue(text.Text);
            return Task.CompletedTask;
        });

        var older = await run.DictateAsync("older wrong");
        await BoundedTest.WaitAsync(blocker.Entered.Task);
        var expected = newer.Replace("wrong", "right") + " ";
        await BoundedTest.WaitAsync((await run.DictateAsync(newer)).Stop);
        blocker.Dispose();
        await BoundedTest.WaitAsync(older.Stop);
        Assert.True(SpinWait.SpinUntil(() => inserted.Count == 2, TimeSpan.FromSeconds(5)));
        Assert.True(SpinWait.SpinUntil(() => learning.WatchedText == (newerIsTooLong ? null : expected), TimeSpan.FromSeconds(5)));
        // A late start of the older watch would show by now.
        await Task.Delay(300);

        Assert.Equal(["older right ", expected], inserted);
        Assert.Equal(newerIsTooLong ? null : expected, learning.WatchedText);
        Assert.Equal(2, Assert.Single(dictionary.Entries, entry => entry.Id == "rule").UsageCount);
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task SlowHistoryOfAFailedDictation_KeepsItsEventBeforeTheNextOnes() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        using var blocker = new Blocker();
        var events = new ConcurrentQueue<string>();
        using var failed = run.Fixture.EventBus.Subscribe<TranscriptionFailedEvent>(_ => Add("failed"));
        using var completed = run.Fixture.EventBus.Subscribe<TranscriptionCompletedEvent>(text => Add(text.Text));
        var messages = new ConcurrentQueue<string>();
        run.Fixture.Orchestrator.StatusMessage += (_, message) => messages.Enqueue(message);
        run.Fixture.History.RecordsChanged += blocker.Block;

        run.Fixture.Plugin.EnqueueFailure("engine down");
        Assert.True(await run.Fixture.Orchestrator.StartAsync("plain") > 0);
        run.Fixture.FeedNonSilentAudio();
        var first = run.Fixture.Orchestrator.StopAsync();
        await BoundedTest.WaitAsync(blocker.Entered.Task);
        Assert.True(SpinWait.SpinUntil(() => events.Count == 1, TimeSpan.FromSeconds(5)));
        var next = await run.DictateAsync("next");
        Assert.True(SpinWait.SpinUntil(() => run.Fixture.InsertionPlatform.Typed.Count == 1, TimeSpan.FromSeconds(5)));
        blocker.Dispose();
        await BoundedTest.WaitAsync(Task.WhenAll(first, next.Stop));
        Assert.True(SpinWait.SpinUntil(() => events.Count == 2, TimeSpan.FromSeconds(5)));

        Assert.Equal(["failed", "next"], events);
        Assert.Equal(Loc.Instance.GetString("Overlay.TypedChars", 4), messages.Last());
        return;

        Task Add(string text)
        {
            events.Enqueue(text);
            return Task.CompletedTask;
        }
    });

    [Fact]
    [Trait("Category", "Integration")]
    public Task Memory_IsTakenFromTheEarlierOfTwoDictations_AlsoWhenItsProviderIsSlow() => BoundedTest.RunAsync(async () =>
    {
        await using var run = new DictationRun();
        using var blocker = new Blocker();
        run.Fixture.Settings.Update(settings => settings with
        {
            MemoryEnabled = true, DefaultLlmProvider = "plugin:integration.scripted-llm:scripted-llm-model",
        });
        AddPlugin(run.Fixture.PluginManager, new BlockingMemory(blocker));
        const string earlier = "I always want my meeting notes as a short list with bullet points.";
        // The second dictation is already queued, and the first is held up right after its turn.
        var older = await run.StartSlowAsync(earlier);
        var newer = await run.DictateAsync("Please write all of my letters in a friendly and informal tone.");
        await run.WaitForStatusAsync(Loc.Instance["Overlay.WaitingForPreviousDictation"]);
        run.Fixture.Llm.EnqueueStream("- fact that is long enough");
        using var held = new Blocker();
        run.Fixture.Llm.OnAvailabilityRead = held.Block;

        older.Release.SetResult();
        await BoundedTest.WaitAsync(held.Entered.Task);
        await BoundedTest.WaitAsync(newer.Stop);
        Assert.False(older.Stop.IsCompleted);
        held.Dispose();
        await BoundedTest.WaitAsync(older.Stop);
        Assert.True(SpinWait.SpinUntil(() => run.Fixture.Llm.BatchCalls > 0, TimeSpan.FromSeconds(5)));

        Assert.Equal(1, run.Fixture.Llm.BatchCalls);
        Assert.Equal(earlier, run.Fixture.Llm.Prompts.Last().User);
    });

    private static void AddPlugin(PluginManager manager, ITypeWhisperPlugin plugin)
    {
        var assembly = typeof(DictationBlockedPluginTests).Assembly.Location;
        var manifest = new PluginManifest
        {
            Id = plugin.PluginId, Name = plugin.PluginName, Version = "1.0.0", AssemblyName = "fake.dll", PluginClass = "Fake",
        };
        Field<List<LoadedPlugin>>(manager, "_allPlugins").Add(new LoadedPlugin(manifest, plugin,
            new PluginAssemblyLoadContext(assembly), Path.GetDirectoryName(assembly)!, PluginLoader.ResolveMetadata(manifest)));
        Field<HashSet<string>>(manager, "_activatedPlugins").Add(plugin.PluginId);
    }

    private static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    /// <summary>Blocks the first caller until the test is over.</summary>
    private sealed class Blocker : IDisposable
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Block()
        {
            if (Interlocked.Increment(ref _calls) != 1)
                return;
            Entered.TrySetResult();
            // Ends by itself, so a failed test leaves no blocked thread behind.
            _release.Task.Wait(TimeSpan.FromSeconds(8));
        }

        internal Task BlockAsync()
        {
            Block();
            return Task.CompletedTask;
        }

        public void Dispose() => _release.TrySetResult();
    }

    private abstract class FakePlugin : ITypeWhisperPlugin
    {
        public string PluginId => "test-blocking";
        public string PluginName => PluginId;
        public string PluginVersion => "1.0.0";
        public Task ActivateAsync(IPluginHostServices host) => Task.CompletedTask;
        public Task DeactivateAsync() => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class BlockingTts(string where, Func<TtsSpeakRequest, bool> blocks, Blocker blocker)
        : FakePlugin, ITtsProviderPlugin
    {
        public string ProviderId => PluginId;
        public string ProviderDisplayName => PluginId;
        public bool IsConfigured => true;
        public IReadOnlyList<PluginVoiceInfo> AvailableVoices => [];
        public string? SelectedVoiceId => null;
        public void SelectVoice(string? voiceId) { }

        public Task<ITtsPlaybackSession> SpeakAsync(TtsSpeakRequest request, CancellationToken ct)
        {
            if (where == "speak" && blocks(request))
                blocker.Block();
            return Task.FromResult<ITtsPlaybackSession>(new Session(where == "stop" && request.Purpose == TtsPurpose.ManualReadback ? blocker : null));
        }

        private sealed class Session(Blocker? blocker) : ITtsPlaybackSession
        {
            public bool IsActive => true;
            public event EventHandler? Completed { add { } remove { } }
            public void Stop() => blocker?.Block();
        }
    }

    private sealed class BlockingMemory(Blocker blocker) : FakePlugin, IMemoryStoragePlugin
    {
        public Task StoreAsync(string content, CancellationToken ct = default) => blocker.BlockAsync();
        public Task<IReadOnlyList<string>> SearchAsync(string query, int maxResults = 5, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task DeleteAsync(string content, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClearAllAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> CountAsync(CancellationToken ct = default) => Task.FromResult(0);
    }
}
