using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Integration.Tests.TestDoubles;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class DisabledSpeechPluginTests
{
    private const string PluginId = "integration.disabled";
    private const string Model = "plugin:integration.disabled:scripted-model";
    private const string Name = "Offline speech";

    [Theory]
    [InlineData("en", false)]
    [InlineData("de", true)]
    [InlineData("es", false)]
    [InlineData("ja", true)]
    [InlineData("ru", false)]
    [InlineData("zh", true)]
    public Task KnownDisabledChoiceExplainsHowToEnableBeforeOpeningTheMic(string language, bool forced) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            var previous = Loc.Instance.CurrentLanguage;
            try
            {
                Loc.Instance.CurrentLanguage = language;
                var states = InstallDisabled(fixture, useAsDefault: !forced);
                if (forced)
                    AddProfile(fixture, Model);

                var session = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync(forced ? "profile" : null));

                Assert.Equal(0, session);
                Assert.Equal(0, fixture.AudioBoundary.OpenCount);
                var message = states.Last(state => state is { ShowFeedback: true, FeedbackIsError: true }).FeedbackText;
                Assert.Contains(Name, message);
                Assert.Contains(Loc.Instance["Nav.Plugins"], message);
                Assert.DoesNotContain(PluginId, message);
                Assert.Empty(fixture.History.Records);
            }
            finally
            {
                Loc.Instance.CurrentLanguage = previous;
            }
        });

    [Fact]
    public Task SwitchingOffTheLastUsedEnginePreventsAnotherRecording() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            var states = InstallDisabled(fixture, useAsDefault: true);
            await fixture.PluginManager.EnablePluginAsync(PluginId);
            var plugin = Assert.IsType<RecordingTranscriptionPlugin>(fixture.PluginManager.GetPlugin(PluginId)!.Instance);
            plugin.EnqueueText("worked");
            var session = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            Assert.True(session > 0);
            fixture.FeedNonSilentAudio();
            var result = fixture.WaitForResultAsync(session);
            await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
            Assert.Equal("ready", (await BoundedTest.WaitAsync(result)).Status);

            await fixture.PluginManager.DisablePluginAsync(PluginId);
            Assert.Equal(0, await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync()));
            Assert.Equal(1, fixture.AudioBoundary.OpenCount);
            Assert.Contains(Name, states.Last(s => s is { ShowFeedback: true, FeedbackIsError: true }).FeedbackText);
            Assert.Equal(TranscriptionRecordStatus.Succeeded, Assert.Single(fixture.History.Records).Status);
        });

    [Fact]
    public Task UsesTheLocalizedNameShownOnThePluginsPage() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            var previous = Loc.Instance.CurrentLanguage;
            try
            {
                Loc.Instance.CurrentLanguage = "de";
                var states = InstallDisabled(fixture, useAsDefault: true);
                var directory = Directory.CreateDirectory(Path.Join(IntegrationEnvironment.Root, "Localization"));
                var catalog = Path.Join(directory.FullName, "de.json");
                await File.WriteAllTextAsync(catalog, """{"Manifest.Name":"Lokale Stimme"}""");
                try
                {
                    Assert.Equal(0, await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync()));
                    Assert.Contains("Lokale Stimme", states.Last(s => s.ShowFeedback).FeedbackText);
                }
                finally
                {
                    File.Delete(catalog);
                }
            }
            finally
            {
                Loc.Instance.CurrentLanguage = previous;
            }
        });

    [Fact]
    public Task MissingOrPendingActivationDoesNotClaimTheSwitchIsOff() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            InstallDisabled(fixture, useAsDefault: true);
            var models = fixture.Provider.GetRequiredService<ModelManagerService>();
            Assert.Null(models.GetDisabledSpeechPlugin("plugin:missing:model"));
            Assert.Null(models.GetDisabledSpeechPlugin("plugin:malformed"));
            fixture.Settings.Update(settings => settings with
            {
                PluginEnabledState = new Dictionary<string, bool> { [PluginId] = true },
            });
            Assert.Null(models.GetDisabledSpeechPlugin(Model));
        });

    [Fact]
    public Task ManualActivationInProgressDoesNotReportThePluginAsDisabled() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            InstallDisabled(fixture, useAsDefault: true);
            var plugin = Assert.IsType<RecordingTranscriptionPlugin>(fixture.PluginManager.GetPlugin(PluginId)!.Instance);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            plugin.OnActivate = () =>
            {
                started.SetResult();
                return release.Task;
            };
            var enable = fixture.PluginManager.EnablePluginAsync(PluginId);
            int session;
            try
            {
                await BoundedTest.WaitAsync(started.Task);
                Assert.False(fixture.PluginManager.IsEnabled(PluginId));
                Assert.False(fixture.Settings.Current.PluginEnabledState[PluginId]);
                session = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
                Assert.True(session > 0);
            }
            finally
            {
                release.TrySetResult();
                await BoundedTest.WaitAsync(enable);
            }

            plugin.EnqueueText("ready now");
            fixture.FeedNonSilentAudio();
            var result = fixture.WaitForResultAsync(session);
            await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
            Assert.Equal("ready", (await BoundedTest.WaitAsync(result)).Status);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AnotherModelOnTheDisabledPluginCannotRescueAStart(bool forced) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            var states = InstallDisabled(fixture, useAsDefault: true);
            AddProfile(fixture, "plugin:integration.disabled:other");

            Assert.Equal(0, await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync(forced ? "profile" : null)));
            Assert.Equal(0, fixture.AudioBoundary.OpenCount);
            Assert.Contains(Name, states.Last(s => s is { ShowFeedback: true, FeedbackIsError: true }).FeedbackText);
        });

    [Fact]
    public Task AnotherDisabledPluginCannotRescueAStart() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            const string otherId = "integration.other-disabled";
            var states = InstallDisabled(fixture, useAsDefault: true, otherId);
            AddProfile(fixture, $"plugin:{otherId}:scripted-model");

            Assert.Equal(0, await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync()));
            Assert.Equal(0, fixture.AudioBoundary.OpenCount);
            Assert.Contains(Name, states.Last(s => s is { ShowFeedback: true, FeedbackIsError: true }).FeedbackText);
            Assert.Empty(fixture.History.Records);
        });

    [Fact]
    public Task HotkeyOnlyOverrideCanHelpOnlyWhenForced() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            var active = fixture.Settings.Current.SelectedModelId!;
            InstallDisabled(fixture, useAsDefault: true);
            fixture.Provider.GetRequiredService<IProfileService>().AddProfile(new Profile
            {
                Id = "hotkey", Name = "Hotkey", HotkeyData = "ctrl+alt+p", TranscriptionModelOverride = active,
            });

            Assert.Equal(0, await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync()));
            Assert.Equal(0, fixture.AudioBoundary.OpenCount);
            fixture.Plugin.EnqueueText("hello");
            var session = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync("hotkey"));
            Assert.True(session > 0);
            fixture.FeedNonSilentAudio();
            var result = fixture.WaitForResultAsync(session);
            await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
            Assert.Equal("ready", (await BoundedTest.WaitAsync(result)).Status);
        });

    [Fact]
    public Task AHotkeyDoesNotExcludeAnAppSpecificOverride() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture(focusedApp: ("editor", "Notes"));
            var active = fixture.Settings.Current.SelectedModelId!;
            InstallDisabled(fixture, useAsDefault: true);
            fixture.Provider.GetRequiredService<IProfileService>().AddProfile(new Profile
            {
                Id = "editor", Name = "Editor", ProcessNames = ["editor"], HotkeyData = "ctrl+alt+p",
                TranscriptionModelOverride = active,
            });

            fixture.Plugin.EnqueueText("hello");
            var session = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            Assert.True(session > 0);
            fixture.FeedNonSilentAudio();
            var result = fixture.WaitForResultAsync(session);
            await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
            Assert.Equal("ready", (await BoundedTest.WaitAsync(result)).Status);
            Assert.Equal("editor", Assert.Single(fixture.History.Records).ProfileId);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UsableOverrideStillRecordsWhenDefaultIsOff(bool forced) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            var active = fixture.Settings.Current.SelectedModelId!;
            InstallDisabled(fixture, useAsDefault: true);
            AddProfile(fixture, active);
            fixture.Plugin.EnqueueText("hello");

            var session = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync(forced ? "profile" : null));
            Assert.True(session > 0);
            fixture.FeedNonSilentAudio();
            var result = fixture.WaitForResultAsync(session);
            await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
            Assert.Equal("ready", (await BoundedTest.WaitAsync(result)).Status);
            Assert.Equal(1, fixture.Plugin.TranscriptionCount);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LateChoiceKeepsAudioAndReportsTheSameReasonUntilRetryCanRun(bool fromProfile) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            var states = InstallDisabled(fixture, useAsDefault: false);
            if (fromProfile)
                AddProfile(fixture, Model);
            var session = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
            Assert.True(session > 0);
            if (!fromProfile)
                fixture.Settings.Update(settings => settings with { SelectedModelId = Model });
            fixture.FeedNonSilentAudio();
            var result = fixture.WaitForResultAsync(session);
            await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());

            var terminal = await BoundedTest.WaitAsync(result);
            Assert.Equal("failed", terminal.Status);
            var message = terminal.Message;
            Assert.Contains(Name, message);
            Assert.Contains(Loc.Instance["Nav.Plugins"], message);
            Assert.Contains(states, state => state.FeedbackIsError && state.FeedbackText == message);
            var record = Assert.Single(fixture.History.Records);
            Assert.Equal(TranscriptionRecordStatus.TranscriptionFailed, record.Status);
            Assert.Equal(message, record.FailureMessage);
            Assert.NotNull(record.AudioFileName);
            Assert.Equal(0, fixture.Plugin.TranscriptionCount);
            var row = new HistoryRecordRow(record, fixture.Provider.GetRequiredService<HistorySectionViewModel>());
            Assert.True(row.ShowRetry);
            Assert.Equal(message, row.FailureMessage);
            Assert.Equal($"{Name} · {RecordingTranscriptionPlugin.ModelId}", row.ProcessingDetails
                .Single(detail => detail.Label == Loc.Instance["Dictation.Engine"]).Value);
            await BoundedTest.WaitAsync(row.RetryCommand.ExecuteAsync(null));
            Assert.Equal(Loc.Instance.GetString("History.RetryFailed", message!), row.RetryResult);
            Assert.True(row.ShowRetry);
            Assert.Equal(record.AudioFileName, Assert.Single(fixture.History.Records).AudioFileName);

            var plugin = Assert.IsType<RecordingTranscriptionPlugin>(fixture.PluginManager.GetPlugin(PluginId)!.Instance);
            plugin.EnqueueText("recovered");
            await fixture.PluginManager.EnablePluginAsync(PluginId);
            await BoundedTest.WaitAsync(row.RetryCommand.ExecuteAsync(null));
            Assert.Equal(TranscriptionRecordStatus.Succeeded, row.Record.Status);
            Assert.Equal("recovered", row.Record.RawText);
            Assert.Null(row.FailureMessage);
            Assert.Equal(Loc.Instance["History.RetryCopied"], row.RetryResult);
        });

    private static void AddProfile(OrchestratorCompositionFixture fixture, string model) =>
        fixture.Provider.GetRequiredService<IProfileService>().AddProfile(new Profile
        {
            Id = "profile", Name = "Profile", TranscriptionModelOverride = model,
        });

    private static ConcurrentQueue<DictationOverlayState> InstallDisabled(
        OrchestratorCompositionFixture fixture, bool useAsDefault, params string[] otherIds)
    {
        string[] ids = [PluginId, .. otherIds];
        PluginManagerTestAccess.SetLoadedPlugins(fixture.PluginManager, [.. ids.Select(DisabledPlugin)], []);
        fixture.Settings.Update(settings => settings with
        {
            SelectedModelId = useAsDefault ? Model : settings.SelectedModelId,
            PluginEnabledState = ids.ToDictionary(id => id, _ => false),
        });
        var states = new ConcurrentQueue<DictationOverlayState>();
        fixture.Orchestrator.OverlayStateChanged += (_, state) => states.Enqueue(state);
        return states;
    }

    private static LoadedPlugin DisabledPlugin(string id)
    {
        var manifest = new PluginManifest
        {
            Id = id, Name = Name, Version = "1.0", AssemblyName = "test.dll",
            PluginClass = nameof(RecordingTranscriptionPlugin), NetworkAccess = PluginNetworkAccess.Local,
            Categories = [PluginCategory.Transcription],
        };
        return new LoadedPlugin(manifest, new RecordingTranscriptionPlugin { PluginId = id },
            new PluginAssemblyLoadContext(typeof(RecordingTranscriptionPlugin).Assembly.Location),
            IntegrationEnvironment.Root, PluginLoader.ResolveMetadata(manifest));
    }
}
