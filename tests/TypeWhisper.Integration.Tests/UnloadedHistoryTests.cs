using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>A History file that is damaged or cannot be read is reported, and no audio is lost over it.</summary>
public sealed class UnloadedHistoryTests
{
    private static string HistoryPath => Path.Join(TypeWhisperEnvironment.DataPath, "history.json");

    [Fact]
    public Task DictationThatCannotBeSaved_IsReported_AndItsAudioOutlivesTheNextStart() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        var states = new ConcurrentQueue<DictationOverlayState>();
        fixture.Orchestrator.OverlayStateChanged += (_, state) => states.Enqueue(state);
        await File.WriteAllTextAsync(HistoryPath, "[]");
        fixture.Plugin.EnqueueText("spoken text");

        await using (LockHistory())
            await DictateAsync(fixture);

        Assert.Empty(new HistoryService(HistoryPath).Records);
        // The next start: History is readable again and has no entry for the recording.
        NextStart(fixture);
        Assert.Single(DictationFiles());
        Assert.Contains(fixture.Provider.GetRequiredService<IErrorLogService>().Entries,
            entry => entry.Message.Contains("could not be saved to History", StringComparison.Ordinal));
        var feedback = states.Last(state => state.ShowFeedback);
        Assert.True(feedback.FeedbackIsError);
        Assert.Contains(Loc.Instance["Overlay.HistorySaveFailed"], feedback.FeedbackText);
    });

    [Fact]
    public Task FailedDictationThatCannotBeSaved_IsReported_AndItsAudioOutlivesTheNextStart() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        var states = new ConcurrentQueue<DictationOverlayState>();
        fixture.Orchestrator.OverlayStateChanged += (_, state) => states.Enqueue(state);
        await File.WriteAllTextAsync(HistoryPath, "[]");
        fixture.Plugin.EnqueueFailure("provider unavailable");

        await using (LockHistory())
            await DictateAsync(fixture);

        NextStart(fixture);
        Assert.Single(DictationFiles());
        Assert.Contains(fixture.Provider.GetRequiredService<IErrorLogService>().Entries,
            entry => entry.Message.Contains("could not be saved to History", StringComparison.Ordinal));
        var feedback = states.Last(state => state.ShowFeedback).FeedbackText;
        Assert.Contains("provider unavailable", feedback);
        Assert.Contains(Loc.Instance["Overlay.HistorySaveFailed"], feedback);
    });

    [Fact]
    public Task UnreadableHistory_IsWrittenToTheErrorLogOnce() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        await File.WriteAllTextAsync(HistoryPath, "[]");

        await using (LockHistory())
        {
            _ = fixture.History.Records;
            _ = fixture.History.Records;
        }

        Assert.Single(fixture.Provider.GetRequiredService<IErrorLogService>().Entries,
            entry => entry.Message.Contains(HistoryPath, StringComparison.Ordinal));
    });

    [Fact]
    public Task DamagedHistory_WritesThePathOfTheKeptCopyToTheErrorLog() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        await File.WriteAllTextAsync(HistoryPath, "[{\"Id\":\"cut");

        _ = fixture.History.Records;

        var copy = Assert.Single(Directory.GetFiles(TypeWhisperEnvironment.DataPath, "history.json.broken-*"));
        Assert.Single(fixture.Provider.GetRequiredService<IErrorLogService>().Entries,
            entry => entry.Message.Contains(copy, StringComparison.Ordinal));
    });

    [Fact]
    public Task DamagedCopyFromAnEarlierVersion_IsWrittenToTheErrorLogOnce() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        await File.WriteAllTextAsync(HistoryPath, "[]");
        var copy = HistoryPath + ".broken-20260101000000-old";
        await File.WriteAllTextAsync(copy, "[{\"Id\":\"cut");
        var errorLog = fixture.Provider.GetRequiredService<IErrorLogService>();

        _ = fixture.History.Records;
        // Two later starts.
        _ = new HistoryService(HistoryPath, errorLog: errorLog).Records;
        _ = new HistoryService(HistoryPath, errorLog: errorLog).Records;

        Assert.Single(errorLog.Entries, entry => entry.Message.Contains(copy, StringComparison.Ordinal));
    });

    // .NET takes an exclusive lock, so this also stands in for an unreadable file when the tests run as root.
    private static FileStream LockHistory() => new(HistoryPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private static string[] DictationFiles() => Directory.GetFiles(TypeWhisperEnvironment.AudioPath, "dictation-*.wav");

    private static void NextStart(OrchestratorCompositionFixture fixture) =>
        new SessionAudioFileService(TypeWhisperEnvironment.AudioPath, new HistoryService(HistoryPath))
            .ApplyRetention(fixture.Settings.Current);

    private static async Task DictateAsync(OrchestratorCompositionFixture fixture)
    {
        Assert.True(await fixture.Orchestrator.StartAsync() > 0);
        fixture.FeedNonSilentAudio();
        await fixture.Orchestrator.StopAsync();
    }
}
