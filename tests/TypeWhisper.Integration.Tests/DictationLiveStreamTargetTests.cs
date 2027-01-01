// ReSharper disable AccessToDisposedClosure -- every test awaits the work that uses the closures before the usings dispose anything.
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Integration.Tests.TestDoubles;
using TypeWhisper.Linux.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>Live audio goes only to the model that will transcribe the dictation.</summary>
public sealed class DictationLiveStreamTargetTests
{
    private const string OtherEngineId = "integration.other-transcription";
    private const string App = "editor";
    private const string ProfileId = "target";

    private static readonly string s_defaultModel =
        ModelManagerService.GetPluginModelId(RecordingTranscriptionPlugin.Id, RecordingTranscriptionPlugin.ModelId);

    private static readonly string s_otherModel =
        ModelManagerService.GetPluginModelId(OtherEngineId, RecordingTranscriptionPlugin.ModelId);

    private static readonly Profile s_appProfile = new()
    {
        Id = ProfileId, Name = "Other", ProcessNames = [App], TranscriptionModelOverride = s_otherModel,
    };

    [Fact]
    [Trait("Category", "Integration")]
    public Task ProfileMatchedByApp_KeepsTheAudioFromTheLoadedEngine() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            var other = AddOtherEngine(fixture, streams: false);
            AddProfile(fixture, s_appProfile);
            other.EnqueueText("Local text.");

            Assert.Equal("Local text.", (await DictateAsync(fixture)).Text);
            Assert.Empty(fixture.Plugin.StreamingSession!.ReceivedAudio);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task ProfileHotkey_KeepsTheAudioFromTheLoadedEngine() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            var other = AddOtherEngine(fixture, streams: false);
            AddProfile(fixture, s_appProfile with { ProcessNames = [], HotkeyData = "Ctrl+Alt+K" });
            other.EnqueueText("Local text.");

            Assert.Equal("Local text.", (await DictateAsync(fixture, ProfileId)).Text);
            Assert.Empty(fixture.Plugin.StreamingSession!.ReceivedAudio);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task ProfileForAnotherStreamingEngine_StreamsOnlyThere() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            var other = AddOtherEngine(fixture, streams: true);
            AddProfile(fixture, s_appProfile);

            var result = await DictateAsync(fixture, waitFor: other.StreamingSession!.FirstAudio.Task);

            Assert.Equal("Other stream.", result.Text);
            Assert.Empty(fixture.Plugin.StreamingSession!.ReceivedAudio);
            Assert.Equal(32_000, other.StreamingSession.ReceivedAudio.Length);
            Assert.Equal(0, other.TranscriptionCount);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task ProfileWithRetiredModelId_StreamsToTheCurrentModel() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            var other = AddOtherEngine(fixture, streams: true);
            other.TranscriptionModels =
                [new PluginModelInfo(RecordingTranscriptionPlugin.ModelId, "Other") { FormerIds = ["retired"] }];
            AddProfile(fixture, s_appProfile with
            {
                TranscriptionModelOverride = ModelManagerService.GetPluginModelId(OtherEngineId, "retired"),
            });

            var result = await DictateAsync(fixture, waitFor: other.StreamingSession!.FirstAudio.Task);

            Assert.Equal("Other stream.", result.Text);
            Assert.Empty(fixture.Plugin.StreamingSession!.ReceivedAudio);
            Assert.Equal(32_000, other.StreamingSession.ReceivedAudio.Length);
            Assert.Equal(0, other.TranscriptionCount);
        });

    // The engine left behind by a profile, an API request or the File transcription page.
    [Fact]
    [Trait("Category", "Integration")]
    public Task EngineLeftLoadedByOtherWork_ReceivesNothingFromTheDefaultModelsDictation() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: null);
            var other = AddOtherEngine(fixture, streams: true);
            fixture.Plugin.SupportsStreaming = false;
            await fixture.Provider.GetRequiredService<ModelManagerService>().LoadModelAsync(s_otherModel);
            fixture.Plugin.EnqueueText("Default text.");

            Assert.Equal("Default text.", (await DictateAsync(fixture)).Text);
            Assert.Empty(other.StreamingSession!.ReceivedAudio);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task AudioHeldWhileTheWindowIsRead_IsStreamedCompleteAndInOrder() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            var other = AddOtherEngine(fixture, streams: true);
            AddProfile(fixture, s_appProfile);
            var window = HoldWindow(fixture);
            var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            // Eight seconds at 16 kHz, each sample telling its place.
            var frames = Enumerable.Range(0, 250)
                .Select(frame => Enumerable.Range(0, 512).Select(i => (frame * 512 + i) % 30_000 / 32_767f).ToArray())
                .ToList();
            foreach (var frame in frames.Take(200))
            {
                fixture.Audio.ProcessAudioBufferForTest(frame);
            }

            await Task.Delay(100);
            Assert.Empty(fixture.Plugin.StreamingSession!.ReceivedAudio);
            Assert.Empty(other.StreamingSession!.ReceivedAudio);

            window.SetResult();
            foreach (var frame in frames.Skip(200))
            {
                fixture.Audio.ProcessAudioBufferForTest(frame);
            }

            await BoundedTest.WaitAsync(other.StreamingSession.FirstAudio.Task);
            Assert.Equal("Other stream.", (await StopAsync(fixture, sessionId)).Text);
            Assert.Equal(
                frames.SelectMany(static frame => frame)
                    .SelectMany(sample => BitConverter.GetBytes(AudioRecordingService.ToPcm16(sample))),
                other.StreamingSession.ReceivedAudio
            );
            Assert.Empty(fixture.Plugin.StreamingSession.ReceivedAudio);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task WindowThatIsNeverRead_StreamsNothingWhileAProfileCouldPickAnotherModel() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            AddOtherEngine(fixture, streams: true);
            AddProfile(fixture, s_appProfile);
            HoldWindow(fixture, appGivesUp: true);
            fixture.Plugin.EnqueueText("Default text.");

            Assert.Equal("Default text.", (await DictateAsync(fixture)).Text);
            Assert.Empty(fixture.Plugin.StreamingSession!.ReceivedAudio);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task NoProfileThatCouldPickAnotherModel_StreamsBeforeTheWindowIsRead() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            AddOtherEngine(fixture, streams: true);
            AddProfile(fixture, new Profile { Id = "style", Name = "Style", ProcessNames = [App] });
            AddProfile(fixture, s_appProfile with { Id = "off", IsEnabled = false });
            AddProfile(fixture, s_appProfile with { Id = "hotkey", ProcessNames = [], HotkeyData = "Ctrl+Alt+K" });
            var window = HoldWindow(fixture);

            var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            fixture.FeedNonSilentAudio();
            await BoundedTest.WaitAsync(fixture.Plugin.StreamingSession!.FirstAudio.Task);
            window.SetResult();

            Assert.Equal("Default stream.", (await StopAsync(fixture, sessionId)).Text);
        });

    // The address bar of a browser can't be read here, so only the extension's report settles it.
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false, null, null)]
    [InlineData(true, "https://bank.example.com/", null)]
    [InlineData(true, "https://other.example.org/", "Default stream.")]
    [InlineData(true, null, "Default stream.")]
    public Task WebsiteProfile_StreamsOnlyOnceTheWebsiteIsKnown(bool reports, string? url, string? streamed) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel, app: "firefox");
            var other = AddOtherEngine(fixture, streams: false);
            AddProfile(fixture, s_appProfile with { ProcessNames = [], UrlPatterns = ["bank.example.com"] });
            if (reports)
            {
                Assert.NotNull(fixture.Provider.GetRequiredService<BrowserExtensionContextStore>().Report(
                    "extension-1", true, url, "Window",
                    new ActiveWindowSnapshot("firefox", "Window", null, null, "integration-scripted")));
            }

            fixture.Plugin.EnqueueText("Default text.");
            other.EnqueueText("Local text.");

            var result = await DictateAsync(
                fixture, waitFor: streamed is null ? null : fixture.Plugin.StreamingSession!.FirstAudio.Task);

            Assert.Equal(streamed ?? (reports ? "Local text." : "Default text."), result.Text);
            Assert.Equal(streamed is null ? 0 : 32_000, fixture.Plugin.StreamingSession!.ReceivedAudio.Length);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task DefaultModelChangedWhileRecording_EndsTheStream() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            var other = AddOtherEngine(fixture, streams: false);
            other.EnqueueText("Local text.");
            var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            fixture.FeedNonSilentAudio();
            await BoundedTest.WaitAsync(fixture.Plugin.StreamingSession!.FirstAudio.Task);

            fixture.Settings.Update(current => current with { SelectedModelId = s_otherModel });
            fixture.FeedNonSilentAudio();

            Assert.Equal("Local text.", (await StopAsync(fixture, sessionId)).Text);
            Assert.Equal(32_000, fixture.Plugin.StreamingSession.ReceivedAudio.Length);
        });

    // As an API request for another model does; this dictation is still transcribed by the same one.
    [Fact]
    [Trait("Category", "Integration")]
    public Task AnotherEngineLoadedWhileRecording_KeepsTheStream() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            var other = AddOtherEngine(fixture, streams: true);
            const string second = "second-model";
            other.TranscriptionModels = [new PluginModelInfo(second, "Second")];
            var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            fixture.FeedNonSilentAudio();
            await fixture.Provider.GetRequiredService<ModelManagerService>()
                .LoadModelAsync(ModelManagerService.GetPluginModelId(OtherEngineId, second));
            fixture.FeedNonSilentAudio();
            await BoundedTest.WaitAsync(fixture.Plugin.StreamingSession!.FirstAudio.Task);

            Assert.Equal("Default stream.", (await StopAsync(fixture, sessionId)).Text);
            Assert.Equal(64_000, fixture.Plugin.StreamingSession.ReceivedAudio.Length);
            Assert.Empty(other.StreamingSession!.ReceivedAudio);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task ProfileAddedWhileTheWindowIsRead_EndsTheStream() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            var other = AddOtherEngine(fixture, streams: false);
            other.EnqueueText("Local text.");
            var window = HoldWindow(fixture);
            var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            fixture.FeedNonSilentAudio();
            await BoundedTest.WaitAsync(fixture.Plugin.StreamingSession!.FirstAudio.Task);

            AddProfile(fixture, s_appProfile);
            fixture.FeedNonSilentAudio();
            await BoundedTest.WaitAsync(fixture.Plugin.StreamingSession.Closed.Task);

            Assert.Equal(32_000, fixture.Plugin.StreamingSession.ReceivedAudio.Length);
            window.SetResult();
            Assert.Equal("Local text.", (await StopAsync(fixture, sessionId)).Text);
        });

    // The engine already has the new selection then, while the old model still counts as loaded.
    [Fact]
    [Trait("Category", "Integration")]
    public Task AnotherModelOfTheEngineJustLoading_ReceivesNothing() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            const string second = "second-model";
            var secondModel = ModelManagerService.GetPluginModelId(RecordingTranscriptionPlugin.Id, second);
            fixture.Plugin.TranscriptionModels =
                [new PluginModelInfo(RecordingTranscriptionPlugin.ModelId, "First"), new PluginModelInfo(second, "Second")];
            var models = fixture.Provider.GetRequiredService<ModelManagerService>();
            var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var goOn = new ManualResetEventSlim();
            models.PropertyChanged += (_, _) =>
            {
                if (fixture.Plugin.SelectedModelId != second || models.ActiveModelId != s_defaultModel)
                {
                    return;
                }

                publishing.TrySetResult();
                goOn.Wait(TimeSpan.FromSeconds(5));
            };
            fixture.Plugin.EnqueueText("Default text.");
            var load = Task.Run(() => models.LoadModelAsync(secondModel));
            await BoundedTest.WaitAsync(publishing.Task);

            var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            fixture.FeedNonSilentAudio();
            await Task.Delay(200);
            goOn.Set();
            await BoundedTest.WaitAsync(load);

            Assert.Equal("Default text.", (await StopAsync(fixture, sessionId)).Text);
            Assert.DoesNotContain(second, fixture.Plugin.StreamedModels);
            Assert.Empty(fixture.Plugin.StreamingSession!.ReceivedAudio);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CanceledWhileConnecting_SendsNothing() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            var window = HoldWindow(fixture);
            var connecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Plugin.BeforeStreamConnects = _ =>
            {
                connecting.SetResult();
                return connected.Task;
            };
            await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            fixture.FeedNonSilentAudio();
            await BoundedTest.WaitAsync(connecting.Task);

            // The stop still waits for the window while the connect completes.
            var cancel = fixture.Orchestrator.CancelAsync();
            connected.SetResult();
            await Task.Delay(200);
            window.SetResult();
            await BoundedTest.WaitAsync(cancel);

            Assert.Empty(fixture.Plugin.StreamingSession!.ReceivedAudio);
            Assert.Equal(0, fixture.Plugin.StreamingSession.FinalizeCount);
        });

    // The stream then belongs to the second model, although the first one is selected again.
    [Fact]
    [Trait("Category", "Integration")]
    public Task AnotherModelSelectedOnlyWhileConnecting_ReceivesNothing() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            const string second = "second-model";
            fixture.Plugin.TranscriptionModels =
                [new PluginModelInfo(RecordingTranscriptionPlugin.ModelId, "First"), new PluginModelInfo(second, "Second")];
            var models = fixture.Provider.GetRequiredService<ModelManagerService>();
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Plugin.BeforeStreamTakesModel = () => models.LoadModelAsync(
                ModelManagerService.GetPluginModelId(RecordingTranscriptionPlugin.Id, second));
            fixture.Plugin.BeforeStreamConnects = async ct =>
            {
                await models.LoadModelAsync(s_defaultModel, ct);
                connected.SetResult();
            };
            fixture.Plugin.EnqueueText("Default text.");

            Assert.Equal("Default text.", (await DictateAsync(fixture, waitFor: connected.Task)).Text);
            Assert.Equal([second], fixture.Plugin.StreamedModels);
            Assert.Empty(fixture.Plugin.StreamingSession!.ReceivedAudio);
        });

    // Same model, but a translation isn't streamed.
    [Fact]
    [Trait("Category", "Integration")]
    public Task ProfileThatTranslates_StreamsNothing() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            fixture.Plugin.SupportsTranslation = true;
            AddProfile(fixture, new Profile
            {
                Id = "translate", Name = "Translate", ProcessNames = [App], SelectedTask = "translate",
            });
            var window = HoldWindow(fixture);
            fixture.Plugin.EnqueueText("Translated text.");
            var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            fixture.FeedNonSilentAudio();
            await Task.Delay(100);
            window.SetResult();
            await BoundedTest.WaitAsync(fixture.RecordingStarted.Task);
            fixture.FeedNonSilentAudio();

            Assert.Equal("Translated text.", (await StopAsync(fixture, sessionId)).Text);
            Assert.True(fixture.Plugin.ReceivedTranslate);
            Assert.Empty(fixture.Plugin.StreamingSession!.ReceivedAudio);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task CanceledWhileStillStarting_SendsNothing() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            var connecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Plugin.BeforeStreamConnects = _ =>
            {
                connecting.SetResult();
                return connected.Task;
            };
            // The start checks once more for a locked session after the stream was opened.
            using var goOn = new ManualResetEventSlim();
            fixture.SessionActivity.OnInputAllowedRead = () =>
            {
                if (fixture.Orchestrator.IsRecording)
                {
                    goOn.Wait(TimeSpan.FromSeconds(5));
                }
            };
            var start = Task.Run(() => fixture.Orchestrator.StartAsync());
            await BoundedTest.WaitAsync(connecting.Task);
            fixture.FeedNonSilentAudio();

            await BoundedTest.WaitAsync(fixture.Orchestrator.CancelAsync());
            connected.SetResult();
            await Task.Delay(200);
            Assert.False(start.IsCompleted);
            goOn.Set();
            await BoundedTest.WaitAsync(start);

            Assert.Empty(fixture.Plugin.StreamingSession!.ReceivedAudio);
        });

    // The cancel only queues the work that cuts the stream off, so the connect can finish first.
    [Fact]
    [Trait("Category", "Integration")]
    public Task CanceledWhileConnecting_SendsNothing_WhenTheCutOffRunsLate() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            var connecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Plugin.BeforeStreamConnects = _ =>
            {
                connecting.SetResult();
                return connected.Task;
            };
            using var goOn = new ManualResetEventSlim();
            // Keeps the start running, so the stop can't cut the stream off either.
            fixture.SessionActivity.OnInputAllowedRead = () =>
            {
                if (fixture.Orchestrator.IsRecording)
                {
                    goOn.Wait(TimeSpan.FromSeconds(5));
                }
            };
            var start = Task.Run(() => fixture.Orchestrator.StartAsync());
            await BoundedTest.WaitAsync(connecting.Task);
            fixture.FeedNonSilentAudio();
            // Registered last, so it runs before the callback that cuts the stream off.
            await using var late = fixture.Orchestrator.RecordingDictation!.Token.Register(
                () => goOn.Wait(TimeSpan.FromSeconds(5)));

            var session = fixture.Plugin.StreamingSession!;
            var cancel = fixture.Orchestrator.CancelAsync();
            connected.SetResult();
            try
            {
                // Not through BoundedTest, which would count this pair of signals as work still running.
                await Task.WhenAny(session.FirstAudio.Task, session.Closed.Task).WaitAsync(BoundedTest.s_innerTimeout);
            }
            finally
            {
                goOn.Set();
                await BoundedTest.WaitAsync(cancel);
                await BoundedTest.WaitAsync(start);
            }

            Assert.Empty(session.ReceivedAudio);
            Assert.Equal(0, session.FinalizeCount);
        });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(true)]
    [InlineData(false)]
    public Task StoppedWhileConnecting_SendsAllAudio(bool connects) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            var window = HoldWindow(fixture);
            var connecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Plugin.BeforeStreamConnects = ct =>
            {
                connecting.SetResult();
                return connected.Task.WaitAsync(ct);
            };
            fixture.Plugin.EnqueueText("Default text.");
            var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            fixture.FeedNonSilentAudio();
            fixture.FeedNonSilentAudio();
            await BoundedTest.WaitAsync(connecting.Task);

            // The stop waits for the window, so a connect can still complete during it.
            var stop = StopAsync(fixture, sessionId);
            try
            {
                if (connects)
                {
                    connected.SetResult();
                    await BoundedTest.WaitAsync(fixture.Plugin.StreamingSession!.FirstAudio.Task);
                }
            }
            finally
            {
                window.SetResult();
                await Task.WhenAny(stop);
            }

            var result = await stop;

            // Without a connection the whole recording, plus 0.3 s of silence, is transcribed after the stop.
            Assert.Equal(connects ? "Default stream." : "Default text.", result.Text);
            Assert.Equal(connects ? 64_000 : 0, fixture.Plugin.StreamingSession!.ReceivedAudio.Length);
            Assert.Equal(connects ? 0 : 73_600, fixture.Plugin.ReceivedPcmBytes);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task PollingPreview_WaitsForTheProfileMatch() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(loaded: s_defaultModel);
            fixture.Plugin.SupportsStreaming = false;
            fixture.Settings.Update(current => current with { OnlineAsrBatchLiveTranscriptionEnabled = true });
            AddOtherEngine(fixture, streams: false);
            AddProfile(fixture, s_appProfile);
            HoldWindow(fixture, appGivesUp: true);
            fixture.Plugin.EnqueueText("Final text.");
            var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());

            // The first poll is due after 3 s and needs speech.
            for (var i = 0; i < 36; i++)
            {
                fixture.FeedNonSilentAudio();
                await Task.Delay(100);
            }

            Assert.Equal(0, fixture.Plugin.TranscriptionCount);
            Assert.Equal("Final text.", (await StopAsync(fixture, sessionId)).Text);
        });

    /// <summary>Holds the window until the returned source completes, or until the app gives up on it.</summary>
    private static TaskCompletionSource HoldWindow(OrchestratorCompositionFixture fixture, bool appGivesUp = false)
    {
        if (!appGivesUp)
        {
            fixture.ActiveWindow!.GateOutlastsLimit = true;
            fixture.Orchestrator.WindowReadLimit = Timeout.InfiniteTimeSpan;
        }

        var window = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.ActiveWindow!.Gate = window.Task;
        return window;
    }

    private static async Task<OrchestratorCompositionFixture> CreateAsync(string? loaded, string app = App)
    {
        var fixture = new OrchestratorCompositionFixture(focusedApp: (app, "Window"));
        fixture.Plugin.SupportsStreaming = true;
        fixture.Plugin.StreamingSession = new ScriptedStreamingSession("Default stream.");
        fixture.Settings.Update(current => current with
        {
            LiveTranscriptionEnabled = true,
            LiveTranscriptionStreamingEnabled = true,
        });
        if (loaded is not null)
        {
            await fixture.Provider.GetRequiredService<ModelManagerService>().LoadModelAsync(loaded);
        }

        return fixture;
    }

    private static RecordingTranscriptionPlugin AddOtherEngine(OrchestratorCompositionFixture fixture, bool streams)
    {
        var other = new RecordingTranscriptionPlugin
        {
            PluginId = OtherEngineId,
            ProviderId = OtherEngineId,
            SupportsStreaming = streams,
            StreamingSession = new ScriptedStreamingSession("Other stream."),
        };
        fixture.AddTranscriptionEngine(other);
        return other;
    }

    private static void AddProfile(OrchestratorCompositionFixture fixture, Profile profile) =>
        fixture.Provider.GetRequiredService<IProfileService>().AddProfile(profile);

    private static async Task<DictationSessionResult> DictateAsync(
        OrchestratorCompositionFixture fixture,
        string? forcedProfileId = null,
        Task? waitFor = null)
    {
        var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync(forcedProfileId));
        Assert.True(sessionId > 0);
        fixture.FeedNonSilentAudio();
        await BoundedTest.WaitAsync(fixture.RecordingStarted.Task);
        if (waitFor is not null)
        {
            await BoundedTest.WaitAsync(waitFor);
        }

        return await StopAsync(fixture, sessionId);
    }

    private static async Task<DictationSessionResult> StopAsync(OrchestratorCompositionFixture fixture, int sessionId)
    {
        var resultTask = fixture.WaitForResultAsync(sessionId);
        await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
        var result = await BoundedTest.WaitAsync(resultTask);
        Assert.Equal("ready", result.Status);
        return result;
    }
}
