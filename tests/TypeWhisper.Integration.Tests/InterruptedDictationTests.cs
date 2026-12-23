using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux;
using TypeWhisper.Linux.Services;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>
///     A kill is reproduced by copying the data folder while the dictation runs: the copy holds what
///     the killed process would leave behind, and the startup stages then run against it.
/// </summary>
public sealed class InterruptedDictationTests
{
    [Fact]
    public Task KilledDuringTranscription_IsFailedInHistoryAfterRestart() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        var dictation = await StartBlockedDictationAsync(fixture);
        using var killed = new KilledCopy();

        var history = await killed.RestartAsync(fixture.Settings);

        AssertRecovered(killed, Assert.Single(history.Records));
        // Another restart must not add it again.
        Assert.Single((await killed.RestartAsync(fixture.Settings)).Records);

        await dictation.FinishAsync();
    });

    [Fact]
    public Task KilledDuringPostProcessing_IsFailedInHistoryAfterRestart() => BoundedTest.RunAsync(async () =>
    {
        var pipeline = new BlockingPipeline();
        await using var fixture = new OrchestratorCompositionFixture(pipeline: pipeline);
        fixture.Plugin.EnqueueText("transcribed");
        var stop = await RecordAsync(fixture);
        await BoundedTest.WaitAsync(pipeline.Entered.Task);
        using var killed = new KilledCopy();

        var history = await killed.RestartAsync(fixture.Settings);

        AssertRecovered(killed, Assert.Single(history.Records));
        pipeline.Release.SetResult();
        await BoundedTest.WaitAsync(stop);
    });

    [Fact]
    public Task KilledWithTwoDictationsPending_RecoversBoth() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        var first = await StartBlockedDictationAsync(fixture);
        // The second waits for the model the first still uses, after its recording was saved.
        fixture.Plugin.EnqueueText("second");
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Orchestrator.RecordingCaptured += (_, _) => captured.TrySetResult();
        var second = await RecordAsync(fixture);
        await BoundedTest.WaitAsync(captured.Task);
        using var killed = new KilledCopy();

        var records = (await killed.RestartAsync(fixture.Settings)).Records;

        Assert.Equal(2, records.Count);
        Assert.All(records, record => AssertRecovered(killed, record));
        await first.FinishAsync();
        await BoundedTest.WaitAsync(second);
    });

    [Fact]
    public Task RunningDictation_IsHiddenAndLeftAloneByASecondStart_ThenSavedOnce() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        var dictation = await StartBlockedDictationAsync(fixture);
        Assert.Empty(fixture.History.Records);

        var secondInstance = await RunStartupStagesAsync(TypeWhisperEnvironment.BasePath, fixture.Settings);
        fixture.Provider.GetRequiredService<SessionAudioFileService>().ApplyRetention(fixture.Settings.Current);

        Assert.Empty(secondInstance.Records);
        await dictation.FinishAsync();
        var record = Assert.Single(fixture.History.Records);
        Assert.Equal(TranscriptionRecordStatus.Succeeded, record.Status);
        Assert.True(fixture.Provider.GetRequiredService<SessionAudioFileService>().HasAudio(record.AudioFileName));
        Assert.Single(fixture.Statistics.Records);
        AssertOnlyRecordingsLeft(1);
    });

    [Theory]
    [InlineData("failure")]
    [InlineData("discard")]
    public Task EndedDictation_LeavesNothingToRecover(string outcome) => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        if (outcome == "failure")
            fixture.Plugin.EnqueueFailure("provider unavailable");
        else
            fixture.Plugin.EnqueueText("");
        await BoundedTest.WaitAsync(await RecordAsync(fixture));

        AssertOnlyRecordingsLeft(1);
        using var copy = new KilledCopy();
        var records = (await copy.RestartAsync(fixture.Settings)).Records;
        if (outcome == "failure")
            Assert.Equal("provider unavailable", Assert.Single(records).FailureMessage);
        else
        {
            Assert.Empty(records);
            Assert.Empty(copy.AudioFiles);
        }
    });

    [Theory]
    [InlineData("history off", false)]
    [InlineData("history off", true)]
    [InlineData("until app closes", false)]
    [InlineData("until app closes", true)]
    [InlineData("no recovery", false)]
    [InlineData("no recovery", true)]
    public Task SettingsThatKeepNothing_LeaveNothingAfterRestart(string setting, bool changedWhileRunning)
        => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        if (!changedWhileRunning)
            Apply();
        var dictation = await StartBlockedDictationAsync(fixture);
        if (changedWhileRunning)
            Apply();
        else
            AssertOnlyRecordingsLeft(1);
        using var killed = new KilledCopy();

        var history = await killed.RestartAsync(fixture.Settings);

        Assert.Empty(history.Records);
        Assert.Empty(killed.AudioFiles);
        // Quitting while the dictation still runs clears the folder as well.
        fixture.Provider.GetRequiredService<SessionAudioFileService>().ApplyRetention(fixture.Settings.Current);
        AssertOnlyRecordingsLeft(0);
        await dictation.FinishAsync();
        return;

        void Apply() => fixture.Settings.Save(setting switch
        {
            "history off" => fixture.Settings.Current with { SaveToHistoryEnabled = false },
            "until app closes" => fixture.Settings.Current with { HistoryRetentionMode = HistoryRetentionMode.UntilAppCloses },
            _ => fixture.Settings.Current with { DictationRecoveryRetentionDays = -1 },
        });
    });

    private static void AssertRecovered(KilledCopy killed, TranscriptionRecord record)
    {
        Assert.Equal(TranscriptionRecordStatus.TranscriptionFailed, record.Status);
        Assert.Equal("", record.RawText);
        Assert.Equal("", record.FinalText);
        Assert.False(string.IsNullOrWhiteSpace(record.FailureMessage));
        Assert.Contains(record.AudioFileName, killed.AudioFiles);
    }

    private static void AssertOnlyRecordingsLeft(int count)
    {
        var files = Directory.GetFiles(TypeWhisperEnvironment.AudioPath);
        Assert.Equal(count, files.Length);
        Assert.All(files, file => Assert.EndsWith(".wav", file));
    }

    private static async Task<Task> RecordAsync(OrchestratorCompositionFixture fixture)
    {
        Assert.True(await fixture.Orchestrator.StartAsync() > 0);
        fixture.FeedNonSilentAudio();
        return fixture.Orchestrator.StopAsync();
    }

    private static async Task<BlockedDictation> StartBlockedDictationAsync(OrchestratorCompositionFixture fixture)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Plugin.EnqueueResult(async ct =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            return new PluginTranscriptionResult("finished", "en", 1);
        });
        var stop = await RecordAsync(fixture);
        await BoundedTest.WaitAsync(entered.Task);
        return new BlockedDictation(stop, release);
    }

    private static async Task<IHistoryService> RunStartupStagesAsync(string dataRoot, ISettingsService settings)
    {
        var audio = Path.Join(dataRoot, "Audio");
        var history = new HistoryService(Path.Join(dataRoot, "Data", "history.json"), audio);
        await using var services = new ServiceCollection()
            .AddSingleton(settings)
            .AddSingleton<IHistoryService>(history)
            .AddSingleton<IUsageStatisticsService>(new RecordingUsageStatistics())
            .AddSingleton(new SessionAudioFileService(audio, history))
            .AddSingleton<HistoryRetentionCoordinator>()
            .BuildServiceProvider();
        foreach (var stage in App.CreateBootstrapStages(services).Where(stage => stage.Name
                     is App.BootstrapStageNames.HistoryLoad
                     or App.BootstrapStageNames.SessionCleanup
                     or App.BootstrapStageNames.RetentionInitialization))
        {
            await stage.Action();
        }

        return history;
    }

    private sealed record BlockedDictation(Task Stop, TaskCompletionSource Release)
    {
        public Task FinishAsync()
        {
            Release.SetResult();
            return BoundedTest.WaitAsync(Stop);
        }
    }

    private sealed class KilledCopy : IDisposable
    {
        private readonly string _root = Path.Join(IntegrationEnvironment.Root, $"killed-{Guid.NewGuid():N}");

        public KilledCopy()
        {
            // cp, because .NET would refuse to open the files the running dictation holds.
            using var copy = Process.Start("cp", ["-a", TypeWhisperEnvironment.BasePath, _root]);
            copy.WaitForExit();
            Assert.Equal(0, copy.ExitCode);
        }

        public IEnumerable<string?> AudioFiles =>
            Directory.GetFiles(Path.Join(_root, "Audio")).Select(Path.GetFileName);

        public Task<IHistoryService> RestartAsync(ISettingsService settings) => RunStartupStagesAsync(_root, settings);

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }

    private sealed class BlockingPipeline : IPostProcessingPipeline
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<PostProcessingResult> ProcessAsync(string rawText, PipelineOptions options, CancellationToken ct = default)
        {
            Entered.SetResult();
            await Release.Task.WaitAsync(ct);
            return new PostProcessingResult { Text = rawText };
        }
    }
}
