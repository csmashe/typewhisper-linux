using System.Runtime.Serialization;
using System.Runtime.Versioning;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.HistorySearch;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.PluginSDK;
using TypeWhisper.Tests;
using Xunit;
using static TypeWhisper.Linux.Tests.SpeechFeedbackServiceTests;

namespace TypeWhisper.Linux.Tests;

public sealed class HistorySectionViewModelTests : IDisposable
{
    private static readonly TimeSpan s_readbackGuard = TimeSpan.FromSeconds(5);

    private readonly string _tempDir = TestPaths.CreateTempDirectory(
        "TypeWhisper.HistorySectionViewModelTests"
    );

    public void Dispose()
    {
        try
        {
            TestPaths.DeleteDirectory(_tempDir);
        }
        catch
        {
            // Best-effort cleanup for temp test directories.
        }
    }

    [Fact]
    public void Selection_SurvivesRefreshAndDropsDeletedIds()
    {
        var history = CreateHistoryService();
        var record = CreateRecord("selected");
        history.AddRecord(record);
        var sut = CreateViewModel(history, CreateDictionaryService());
        sut.ToggleSelectingCommand.Execute(null);
        var row = Assert.Single(Assert.Single(sut.Groups).Entries);
        row.IsSelected = true;

        history.AddRecord(CreateRecord("later"));
        RefreshHistory(sut);

        Assert.True(row.IsSelected);
        Assert.Equal([record.Id], sut.SnapshotSelectedIds());
        Assert.Equal(1, sut.SelectedCount);
        history.DeleteRecord(record.Id);
        RefreshHistory(sut);

        Assert.Empty(sut.SnapshotSelectedIds());
        Assert.Equal(0, sut.SelectedCount);
        Assert.False(sut.HasSelection);
    }

    [Fact]
    public void SelectAllShown_SelectsOnlyFilteredRecords()
    {
        var history = CreateHistoryService();
        for (var i = 0; i < 45; i++)
        {
            history.AddRecord(CreateRecord($"matching {i}"));
        }

        history.AddRecord(CreateRecord("unrelated"));
        var sut = CreateViewModel(history, CreateDictionaryService());
        sut.SearchQuery = "matching";
        sut.ToggleSelectingCommand.Execute(null);
        Assert.True(sut.HasMore);

        sut.SelectAllShownCommand.Execute(null);

        Assert.Equal(45, sut.SelectedCount);
        Assert.Equal(
            history.Records.Where(record => record.FinalText.StartsWith("matching", StringComparison.Ordinal))
                .OrderByDescending(record => record.Timestamp).Select(record => record.Id),
            sut.SnapshotSelectedIds()
        );
        sut.LoadMore();
        Assert.All(sut.Groups.SelectMany(group => group.Entries), row => Assert.True(row.IsSelected));
        sut.ClearSelection();
        Assert.False(sut.HasSelection);
        Assert.All(sut.Groups.SelectMany(group => group.Entries), row => Assert.False(row.IsSelected));
    }

    [Fact]
    public void ToggleSelecting_OffClearsSelection()
    {
        var history = CreateHistoryService();
        history.AddRecord(CreateRecord("selected"));
        var sut = CreateViewModel(history, CreateDictionaryService());
        var row = Assert.Single(Assert.Single(sut.Groups).Entries);
        sut.ToggleSelectingCommand.Execute(null);
        row.IsSelected = true;
        Assert.True(row.IsSelecting);
        Assert.Equal(Loc.Instance["History.DoneSelecting"], sut.SelectionButtonText);
        Assert.Equal(Loc.Instance.GetString("History.SelectedCount", 1), sut.SelectionSummary);

        sut.ToggleSelectingCommand.Execute(null);

        Assert.False(sut.IsSelecting);
        Assert.False(row.IsSelecting);
        Assert.False(row.IsSelected);
        Assert.False(sut.HasSelection);
        Assert.Empty(sut.SnapshotSelectedIds());
        Assert.Equal(Loc.Instance["History.SelectEntries"], sut.SelectionButtonText);
    }

    [Fact]
    public async Task DeleteSelectedAsync_DeletesSnapshotStopsReadbackAndKeepsLaterEntries()
    {
        var history = CreateHistoryService();
        history.AddRecord(CreateRecord("read this"));
        var session = new ControlledPlaybackSession();
        using var speech = new SpeechFeedbackService(
            CreateSettingsService(),
            TestPluginManagerFactory.Create(),
            new ControlledTtsProvider(session)
        );
        var sut = CreateViewModel(history, CreateDictionaryService(), speech: speech);
        var row = Assert.Single(Assert.Single(sut.Groups).Entries);
        sut.ToggleSelectingCommand.Execute(null);
        row.IsSelected = true;
        row.ToggleReadAloudCommand.Execute(null);
        await session.HandlerAttached.Task.WaitAsync(s_readbackGuard);
        var snapshot = sut.SnapshotSelectedIds();
        var later = CreateRecord("later");
        history.AddRecord(later);

        Assert.True(await sut.DeleteSelectedAsync(snapshot));

        Assert.False(row.IsReadingAloud);
        await session.StopCalled.Task.WaitAsync(s_readbackGuard);
        Assert.Equal(1, session.StopCount);
        Assert.Equal(later.Id, Assert.Single(history.Records).Id);
        Assert.Equal(Loc.Instance.GetString("History.DeletedSelected", 1), sut.Notice);
        Assert.True(sut.HasNotice);
        Assert.False(sut.HasSelection);
    }

    [Fact]
    public async Task DeleteSelectedAsync_NoticeCountsOnlyRecordsThatStillExisted()
    {
        var history = CreateHistoryService();
        var first = CreateRecord("first");
        var second = CreateRecord("second");
        history.AddRecord(first);
        history.AddRecord(second);
        var sut = CreateViewModel(history, CreateDictionaryService());
        sut.IsSelecting = true;
        sut.SelectAllShownCommand.Execute(null);
        var snapshot = sut.SnapshotSelectedIds();
        Assert.Equal(2, snapshot.Count);
        history.DeleteRecord(first.Id);

        Assert.True(await sut.DeleteSelectedAsync(snapshot));

        Assert.Empty(history.Records);
        Assert.Equal(Loc.Instance.GetString("History.DeletedSelected", 1), sut.Notice);
    }

    [Fact]
    public async Task DeleteSelectedAsync_FailureKeepsSelectionAndShowsNotice()
    {
        var history = CreateHistoryService();
        var record = CreateRecord("selected");
        history.AddRecord(record);
        var sut = CreateViewModel(history, CreateDictionaryService());
        sut.ToggleSelectingCommand.Execute(null);
        sut.SelectAllShownCommand.Execute(null);
        var path = Path.Join(_tempDir, "history.json");
        File.Delete(path);
        Directory.CreateDirectory(path);

        Assert.False(await sut.DeleteSelectedAsync(sut.SnapshotSelectedIds()));

        Assert.Equal(record.Id, Assert.Single(history.Records).Id);
        Assert.Equal(1, sut.SelectedCount);
        Assert.Equal(Loc.Instance["History.DeleteSelectedFailed"], sut.Notice);
        Assert.True(sut.HasNotice);
    }

    [Theory]
    [InlineData(".txt")]
    [InlineData(".csv")]
    [InlineData(".md")]
    [InlineData(".json")]
    public void BuildExportContent_UsesSelectionAndRejectsMissingIds(string extension)
    {
        var history = CreateHistoryService();
        var first = CreateRecord("first selected", timestamp: DateTime.UtcNow.AddMinutes(-2));
        var second = CreateRecord("second selected", timestamp: DateTime.UtcNow.AddMinutes(-1));
        history.AddRecord(first);
        history.AddRecord(second);
        history.AddRecord(CreateRecord("unselected"));
        var sut = CreateViewModel(history, CreateDictionaryService());
        string[] selected = [first.Id, second.Id, first.Id];
        Assert.Contains("unselected", sut.BuildExportContent(extension));
        Assert.Equal(sut.BuildExportContent(extension), sut.BuildExportContent(extension, []));
        sut.SearchQuery = "unselected";
        history.UpdateRecord(first.Id, "updated selected");

        var exported = sut.BuildExportContent(extension, selected);

        Assert.Contains("updated selected", exported);
        Assert.Contains("second selected", exported);
        Assert.DoesNotContain("unselected", exported);
        Assert.True(exported.IndexOf("second selected", StringComparison.Ordinal)
            < exported.IndexOf("updated selected", StringComparison.Ordinal));
        history.DeleteRecord(first.Id);
        var destination = Path.Join(_tempDir, "export" + extension);
        File.WriteAllText(destination, "existing export");
        var exception = Assert.Throws<InvalidOperationException>(() =>
            File.WriteAllText(destination, sut.BuildExportContent(extension, selected)));
        Assert.Equal(Loc.Instance["History.ExportSelectionMissing"], exception.Message);
        Assert.Equal("existing export", File.ReadAllText(destination));
    }

    [Fact]
    public void SnapshotSelectedIds_KeepsEntriesHiddenByTheCurrentFilter()
    {
        var history = CreateHistoryService();
        var selected = CreateRecord("alpha selected");
        history.AddRecord(selected);
        history.AddRecord(CreateRecord("beta unselected"));
        var sut = CreateViewModel(history, CreateDictionaryService());
        sut.ToggleSelectingCommand.Execute(null);
        Assert.Single(sut.Groups.SelectMany(group => group.Entries), row => row.Record.Id == selected.Id)
            .IsSelected = true;

        sut.SearchQuery = "beta";

        Assert.Equal(1, sut.SelectedCount);
        Assert.True(sut.HasSelection);
        Assert.Equal([selected.Id], sut.SnapshotSelectedIds());
        var exported = sut.BuildExportContent(".txt", sut.SnapshotSelectedIds());
        Assert.Contains("alpha selected", exported);
        Assert.DoesNotContain("beta unselected", exported);
    }

    [Fact]
    public void EmptyStateText_DamagedHistory_DoesNotClaimThereWereNoRecordings()
    {
        File.WriteAllText(Path.Join(_tempDir, "history.json"), "[{\"Id\":\"cut");
        var history = CreateHistoryService();
        // Startup retention replaces the damaged file with an empty list.
        history.PurgeOldRecords(TimeSpan.FromDays(90));
        var sut = CreateViewModel(history, CreateDictionaryService());

        Assert.NotEqual(Loc.Instance["History.EmptyState"], sut.EmptyStateText);
        var copy = Assert.Single(Directory.GetFiles(_tempDir, "history.json.broken-*"));
        Assert.Equal(Loc.Instance.GetString("History.FileDamaged", copy), sut.FileProblemText);

        // New entries don't bring the old ones back.
        history.AddRecord(CreateRecord("later entry"));
        RefreshHistory(sut);
        Assert.True(sut.HasFileProblem);

        File.Delete(copy);
        RefreshHistory(sut);
        Assert.False(sut.HasFileProblem);
    }

    [Fact]
    public void EmptyStateText_UnreadableHistory_DoesNotClaimThereWereNoRecordings()
    {
        var path = Path.Join(_tempDir, "history.json");
        File.WriteAllText(path, "[]");
        using var unreadable = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var history = CreateHistoryService();
        Assert.Empty(history.Records);
        var sut = CreateViewModel(history, CreateDictionaryService());
        RefreshHistory(sut);

        Assert.NotEqual(Loc.Instance["History.EmptyState"], sut.EmptyStateText);
        Assert.Equal(Loc.Instance.GetString("History.FileUnreadable", path), sut.FileProblemText);
    }

    [Fact]
    public void FileProblem_HistoryReadableAgainWhileThePageRefreshes_IsNotShownAsEmpty()
    {
        CreateHistoryService().AddRecord(CreateRecord("existing entry"));
        var unreadable = new FileStream(
            Path.Join(_tempDir, "history.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var sut = CreateViewModel(CreateHistoryService(), CreateDictionaryService());
        Assert.True(SpinWait.SpinUntil(() => !sut.IsLoading, TimeSpan.FromSeconds(5)));
        // Raised once the list is built, so the list's reads fail and the later ones succeed.
        sut.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(sut.SelectedCount))
                unreadable.Dispose();
        };

        RefreshHistory(sut);

        Assert.Empty(sut.Groups);
        Assert.True(sut.HasFileProblem);

        RefreshHistory(sut);
        Assert.Single(sut.Groups);
        Assert.False(sut.HasFileProblem);
    }

    [Fact]
    public async Task EmptyStateText_DistinguishesNoMatchesFromNoHistory()
    {
        var history = CreateHistoryService();
        // An unloaded history loads on the thread pool, and ShowEmptyState stays false until then.
        await history.EnsureLoadedAsync();
        var sut = CreateViewModel(history, CreateDictionaryService());
        Assert.Equal(Loc.Instance["History.EmptyState"], sut.EmptyStateText);

        history.AddRecord(CreateRecord("existing entry"));
        RefreshHistory(sut);
        sut.SearchQuery = "absent term";

        Assert.True(sut.ShowEmptyState);
        Assert.Equal(Loc.Instance["History.NoMatches"], sut.EmptyStateText);

        sut.SearchQuery = "";

        Assert.False(sut.ShowEmptyState);
        Assert.Single(sut.Groups.SelectMany(group => group.Entries));
    }

    [Fact]
    public void BuildExportContent_ReportsOnlyTheRecordsTheExportWrites()
    {
        var history = CreateHistoryService();
        var succeeded = CreateRecord("succeeded entry");
        var failed = CreateRecord("failed entry") with
        {
            Status = TranscriptionRecordStatus.TranscriptionFailed,
        };
        history.AddRecord(succeeded);
        history.AddRecord(failed);
        var sut = CreateViewModel(history, CreateDictionaryService());

        var exported = sut.BuildExportContent(
            ".txt",
            [succeeded.Id, failed.Id],
            out var exportedCount
        );

        Assert.Equal(1, exportedCount);
        Assert.Contains("succeeded entry", exported);
        Assert.DoesNotContain("failed entry", exported);
    }

    private static void RefreshHistory(HistorySectionViewModel viewModel)
    {
        // These tests have no UI event loop to drain the refresh posted by RecordsChanged.
        typeof(HistorySectionViewModel).GetMethod(
            "Refresh",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
        )!.Invoke(viewModel, null);
    }

    [Fact]
    public async Task ToggleReadAloud_StartsAndStopsRowReadback()
    {
        var history = CreateHistoryService();
        history.AddRecord(CreateRecord("read this") with { Language = "de" });
        var session = new ControlledPlaybackSession();
        var provider = new ControlledTtsProvider(session);
        using var speech = new SpeechFeedbackService(
            CreateSettingsService(),
            TestPluginManagerFactory.Create(),
            provider
        );
        var sut = CreateViewModel(history, CreateDictionaryService(), speech: speech);
        var row = Assert.Single(Assert.Single(sut.Groups).Entries);
        var changed = new List<string?>();
        row.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        Assert.True(row.HasTranscript);
        Assert.Equal(Loc.Instance["History.ReadAloud"], row.ReadAloudButtonText);

        row.ToggleReadAloudCommand.Execute(null);
        await session.HandlerAttached.Task.WaitAsync(s_readbackGuard);

        Assert.True(row.IsReadingAloud);
        Assert.Equal(Loc.Instance["History.StopReading"], row.ReadAloudButtonText);
        Assert.Contains(nameof(row.IsReadingAloud), changed);
        Assert.Contains(nameof(row.ReadAloudButtonText), changed);
        Assert.Equal("de", Assert.Single(provider.Requests).Language);
        row.ToggleReadAloudCommand.Execute(null);

        Assert.False(row.IsReadingAloud);
        Assert.Equal(Loc.Instance["History.ReadAloud"], row.ReadAloudButtonText);
        await session.StopCalled.Task.WaitAsync(s_readbackGuard);
        Assert.Equal(1, session.StopCount);
        Assert.Single(provider.Requests);
    }

    [Fact]
    public async Task ToggleReadAloud_ShowsProviderFailureOnRow_AndClearsItOnRetry()
    {
        var history = CreateHistoryService();
        history.AddRecord(CreateRecord("read this") with { Language = "en" });
        var provider = new ControlledTtsProvider(controlResponses: true);
        using var speech = new SpeechFeedbackService(
            CreateSettingsService(),
            TestPluginManagerFactory.Create(),
            provider
        );
        var posted = new SemaphoreSlim(0);
        var sut = CreateViewModel(history, CreateDictionaryService(), speech: speech,
            postToUi: action =>
            {
                action();
                posted.Release();
            });
        var row = Assert.Single(Assert.Single(sut.Groups).Entries);
        row.IsExpanded = true;

        row.ToggleReadAloudCommand.Execute(null);
        var call = await provider.NextRequestAsync();
        call.Session.TrySetException(new PluginRequestException(
            "Speech API error 400: Language en is not available.",
            PluginRequestFailureKind.InvalidRequest,
            400));
        Assert.True(await posted.WaitAsync(s_readbackGuard));

        Assert.False(row.IsReadingAloud);
        Assert.Equal(Loc.Instance["History.ReadAloud"], row.ReadAloudButtonText);
        Assert.True(row.ShowReadAloudError);
        Assert.Equal(
            Loc.Instance.GetString("History.ReadAloudFailed", "Speech API error 400: Language en is not available."),
            row.ReadAloudError);

        row.ToggleReadAloudCommand.Execute(null);
        Assert.False(row.ShowReadAloudError);
        Assert.Equal("", row.ReadAloudError);
        _ = await provider.NextRequestAsync();
        sut.StopReadAloud(row);
    }

    [Fact]
    public async Task ToggleReadAloud_RedactsTheTextItSent_WhenTheRecordChangesMidReadback()
    {
        var history = CreateHistoryService();
        history.AddRecord(CreateRecord("secret sent text"));
        var provider = new ControlledTtsProvider(controlResponses: true);
        using var speech = new SpeechFeedbackService(
            CreateSettingsService(),
            TestPluginManagerFactory.Create(),
            provider
        );
        var posted = new SemaphoreSlim(0);
        var sut = CreateViewModel(history, CreateDictionaryService(), speech: speech,
            postToUi: action =>
            {
                action();
                posted.Release();
            });
        var row = Assert.Single(Assert.Single(sut.Groups).Entries);
        row.IsExpanded = true;

        row.ToggleReadAloudCommand.Execute(null);
        var call = await provider.NextRequestAsync();
        row.Record = row.Record with { RawText = "replacement", FinalText = "replacement" };
        call.Session.TrySetException(new HttpRequestException("rejected: secret sent text"));
        Assert.True(await posted.WaitAsync(s_readbackGuard));

        Assert.True(row.ShowReadAloudError);
        Assert.DoesNotContain("secret sent text", row.ReadAloudError);
    }

    [Fact]
    public async Task StopReadAloud_StaysQuietWhenTheProviderThenFails()
    {
        var history = CreateHistoryService();
        history.AddRecord(CreateRecord("read this"));
        var provider = new ControlledTtsProvider(controlResponses: true);
        using var speech = new SpeechFeedbackService(
            CreateSettingsService(),
            TestPluginManagerFactory.Create(),
            provider
        );
        var posted = new SemaphoreSlim(0);
        var sut = CreateViewModel(history, CreateDictionaryService(), speech: speech,
            postToUi: action =>
            {
                action();
                posted.Release();
            });
        var row = Assert.Single(Assert.Single(sut.Groups).Entries);
        row.IsExpanded = true;
        row.ToggleReadAloudCommand.Execute(null);
        var call = await provider.NextRequestAsync();

        row.ToggleReadAloudCommand.Execute(null);
        Assert.True(await posted.WaitAsync(s_readbackGuard));
        call.Session.TrySetException(new HttpRequestException("The request was aborted."));

        Assert.False(row.IsReadingAloud);
        Assert.False(row.ShowReadAloudError);
    }

    [Fact]
    public void CollapsingRow_ClearsReadAloudError()
    {
        var history = CreateHistoryService();
        history.AddRecord(CreateRecord("read this"));
        var sut = CreateViewModel(history, CreateDictionaryService());
        var row = Assert.Single(Assert.Single(sut.Groups).Entries);
        row.IsExpanded = true;
        row.ReadAloudError = "failed";
        Assert.True(row.ShowReadAloudError);

        row.IsExpanded = false;

        Assert.Equal("", row.ReadAloudError);
        Assert.False(row.ShowReadAloudError);
    }

    [Theory]
    [InlineData("collapse")]
    [InlineData("edit")]
    [InlineData("delete")]
    [InlineData("expand-other")]
    public async Task CollapseEditAndDelete_CancelOnlyThatRowsReadback(string action)
    {
        var history = CreateHistoryService();
        var record = CreateRecord("row A");
        history.AddRecord(record);
        var otherRecord = CreateRecord("row B");
        history.AddRecord(otherRecord);
        var firstSession = new ControlledPlaybackSession();
        var newerSession = new ControlledPlaybackSession();
        var provider = new ControlledTtsProvider(firstSession, newerSession);
        using var speech = new SpeechFeedbackService(
            CreateSettingsService(),
            TestPluginManagerFactory.Create(),
            provider
        );
        var sut = CreateViewModel(history, CreateDictionaryService(), speech: speech);
        var rows = sut.Groups.SelectMany(group => group.Entries).ToArray();
        var row = rows.Single(entry => entry.Record.Id == record.Id);
        var other = rows.Single(entry => entry.Record.Id == otherRecord.Id);
        row.IsExpanded = true;
        row.ToggleReadAloudCommand.Execute(null);
        await firstSession.HandlerAttached.Task.WaitAsync(s_readbackGuard);
        sut.StopReadAloud(other);
        Assert.True(row.IsReadingAloud);

        switch (action)
        {
            case "collapse":
                row.IsExpanded = false;
                break;
            case "edit":
                row.StartEditCommand.Execute(null);
                break;
            case "delete":
                row.DeleteCommand.Execute(null);
                break;
            case "expand-other":
                other.IsExpanded = true;
                break;
        }

        Assert.False(row.IsReadingAloud);
        await firstSession.StopCalled.Task.WaitAsync(s_readbackGuard);
        Assert.Equal(1, firstSession.StopCount);
        speech.ReadBack("newer caller");
        sut.StopReadAloud(row);
        Assert.True(newerSession.IsActive);
        Assert.Equal(0, newerSession.StopCount);
    }

    [Fact]
    public async Task ClearAll_StopsRowReadback()
    {
        var history = CreateHistoryService();
        history.AddRecord(CreateRecord("read this"));
        var session = new ControlledPlaybackSession();
        using var speech = new SpeechFeedbackService(
            CreateSettingsService(),
            TestPluginManagerFactory.Create(),
            new ControlledTtsProvider(session)
        );
        var sut = CreateViewModel(history, CreateDictionaryService(), speech: speech);
        var row = Assert.Single(Assert.Single(sut.Groups).Entries);
        row.ToggleReadAloudCommand.Execute(null);
        await session.HandlerAttached.Task.WaitAsync(s_readbackGuard);
        Assert.True(row.IsReadingAloud);

        sut.ClearAll();

        Assert.False(row.IsReadingAloud);
        await session.StopCalled.Task.WaitAsync(s_readbackGuard);
        Assert.Equal(1, session.StopCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleRowCleanup_DoesNotStopSupersedingSpeech(bool automatic)
    {
        var history = CreateHistoryService();
        history.AddRecord(CreateRecord("row A"));
        var session = new ControlledPlaybackSession();
        var newerSession = new ControlledPlaybackSession();
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings { SpokenFeedbackEnabled = true });
        using var speech = new SpeechFeedbackService(
            settings.Object,
            TestPluginManagerFactory.Create(),
            new ControlledTtsProvider(session, newerSession)
        );
        var sut = CreateViewModel(history, CreateDictionaryService(), speech: speech);
        var row = Assert.Single(Assert.Single(sut.Groups).Entries);
        row.ToggleReadAloudCommand.Execute(null);
        await session.HandlerAttached.Task.WaitAsync(s_readbackGuard);
        if (automatic)
        {
            speech.SpeakAutomaticTranscription("newer transcription");
        }
        else
        {
            speech.StartReadBack("newer caller", null);
        }

        await newerSession.HandlerAttached.Task.WaitAsync(s_readbackGuard);
        sut.StopReadAloud(row);

        Assert.Equal(1, session.StopCount);
        Assert.True(newerSession.IsActive);
        Assert.Equal(0, newerSession.StopCount);
    }

    [Theory]
    [InlineData(TranscriptionRecordStatus.Succeeded, TextInsertionStatus.Pasted, true, true, false)]
    [InlineData(TranscriptionRecordStatus.Succeeded, TextInsertionStatus.Failed, true, true, true)]
    [InlineData(TranscriptionRecordStatus.TranscriptionFailed, TextInsertionStatus.Unknown, true, true, true)]
    [InlineData(TranscriptionRecordStatus.ProcessingFailed, TextInsertionStatus.Unknown, true, true, true)]
    [InlineData(TranscriptionRecordStatus.TranscriptionFailed, TextInsertionStatus.Unknown, false, true, false)]
    [InlineData(TranscriptionRecordStatus.TranscriptionFailed, TextInsertionStatus.Unknown, true, false, false)]
    public void RetryVisibility_RequiresFailureAudioAndRecoveryService(TranscriptionRecordStatus status,
        TextInsertionStatus insertion, bool audioExists, bool canRetry, bool visible)
    {
        var audio = new SessionAudioFileService(Path.Join(_tempDir, "audio"));
        var path = audioExists ? audio.SaveDictationCapture([1]) : "missing.wav";
        var record = CreateRecord("raw") with
        {
            Status = status, InsertionStatus = insertion, AudioFileName = Path.GetFileName(path),
            FailureMessage = "failure containing raw",
        };
        var owner = CreateViewModel(CreateHistoryService(), CreateDictionaryService(),
            retry: canRetry ? (_, _, _) => Task.FromResult(record) : null);
        var row = new HistoryRecordRow(record, owner);
        Assert.Equal(visible, row.ShowRetry);
        Assert.Equal(status != TranscriptionRecordStatus.Succeeded, row.HasFailure);
        Assert.Equal(row.HasFailure || visible, row.ShowRetryPanel);
        if (row.HasFailure)
            Assert.DoesNotContain("raw", row.FailureMessage);
    }

    [Fact]
    public void FailureMessage_BlankFailure_ShowsLocalizedFallback()
    {
        var record = CreateRecord("final") with
        {
            Status = TranscriptionRecordStatus.TranscriptionFailed, FailureMessage = "   ",
        };
        var row = new HistoryRecordRow(record, CreateViewModel(CreateHistoryService(), CreateDictionaryService()));

        Assert.Equal(Loc.Instance["Common.UnknownError"], row.FailureMessage);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("missing")]
    [InlineData("canceled")]
    public async Task Retry_ShowsProgressAndLocalizedResult(string outcome)
    {
        var record = CreateRecord("private raw text") with { Status = TranscriptionRecordStatus.ProcessingFailed };
        var completion = new TaskCompletionSource<TranscriptionRecord>();
        var owner = CreateViewModel(CreateHistoryService(), CreateDictionaryService(),
            retry: (_, _, _) => completion.Task);
        var row = new HistoryRecordRow(record, owner);
        var retry = row.RetryCommand.ExecuteAsync(null);
        Assert.True(row.IsRetrying);
        Assert.False(row.HasRetryResult);
        switch (outcome)
        {
            case "success":
                completion.SetResult(record with { Status = TranscriptionRecordStatus.Succeeded, FailureMessage = null });
                break;
            case "canceled":
                completion.SetException(new OperationCanceledException());
                break;
            case "missing":
                completion.SetException(new FileNotFoundException());
                break;
            default:
                completion.SetException(new InvalidOperationException("failure: private raw text"));
                break;
        }
        await retry;
        Assert.False(row.IsRetrying);
        Assert.True(row.HasRetryResult);
        Assert.Equal(outcome switch
        {
            "success" => Loc.Instance["History.RetryCopied"],
            "missing" => Loc.Instance["History.RetryAudioMissing"],
            "canceled" => Loc.Instance["History.RetryCanceled"],
            _ => Loc.Instance.GetString("History.RetryFailed", "failure: [redacted]"),
        }, row.RetryResult);
    }

    [Fact]
    public void SaveEdit_CreatesReviewableCorrectionSuggestion()
    {
        var history = CreateHistoryService();
        var dictionary = CreateDictionaryService();
        var record = CreateRecord("I use Kubernets daily.");
        history.AddRecord(record);
        var sut = CreateViewModel(history, dictionary);
        var row = new HistoryRecordRow(record, sut);

        sut.SaveEdit(row, "I use Kubernetes daily.");

        var suggestion = Assert.Single(row.CorrectionSuggestions);
        Assert.True(suggestion.IsApproved);
        Assert.Equal("Kubernets", suggestion.Original);
        Assert.Equal("Kubernetes", suggestion.Replacement);
        Assert.Single(history.Records[0].PendingCorrectionSuggestions);
    }

    [Fact]
    public void SaveApprovedCorrections_LearnsApprovedSuggestionsOnly()
    {
        var history = CreateHistoryService();
        var dictionary = CreateDictionaryService();
        var record = CreateRecord("Use Kubernets and Postgres.");
        history.AddRecord(record);
        var sut = CreateViewModel(history, dictionary);
        var row = new HistoryRecordRow(record, sut);

        sut.SaveEdit(row, "Use Kubernetes and Postgres.");
        row.SaveApprovedCorrectionsCommand.Execute(null);

        var entry = Assert.Single(dictionary.Entries);
        Assert.Equal(DictionaryEntryType.Correction, entry.EntryType);
        Assert.Equal(DictionaryEntrySource.CorrectionSuggestion, entry.Source);
        Assert.Equal("Kubernets", entry.Original);
        Assert.Equal("Kubernetes", entry.Replacement);
        Assert.Empty(row.CorrectionSuggestions);
        Assert.Empty(history.Records[0].PendingCorrectionSuggestions);
    }

    [Fact]
    public void AddToDictionary_AddsHistoryTextAsTerm()
    {
        var history = CreateHistoryService();
        var dictionary = CreateDictionaryService();
        var record = CreateRecord("Kubernetes");
        history.AddRecord(record);
        var sut = CreateViewModel(history, dictionary);
        var row = new HistoryRecordRow(record, sut);

        row.AddToDictionaryCommand.Execute(null);

        var entry = Assert.Single(dictionary.Entries);
        Assert.Equal(DictionaryEntryType.Term, entry.EntryType);
        Assert.Equal("Kubernetes", entry.Original);
    }

    [Fact]
    public void SaveEdit_AutoLearnsCorrectionsWhenEnabled()
    {
        var history = CreateHistoryService();
        var dictionary = CreateDictionaryService();
        var settings = CreateSettingsService(true);
        var record = CreateRecord("I use Kubernets daily.");
        history.AddRecord(record);
        var sut = CreateViewModel(history, dictionary, settings);
        var row = new HistoryRecordRow(record, sut);

        sut.SaveEdit(row, "I use Kubernetes daily.");

        Assert.Empty(row.CorrectionSuggestions);
        var entry = Assert.Single(dictionary.Entries);
        Assert.Equal("Kubernets", entry.Original);
        Assert.Equal("Kubernetes", entry.Replacement);
    }

    [Fact]
    public void RevealRecord_LoadsPagesDownToAnOlderEntryAndExpandsIt()
    {
        var history = CreateHistoryService();
        var start = DateTime.UtcNow.AddHours(-1);
        var oldest = CreateRecord("oldest", timestamp: start);
        history.AddRecord(oldest);
        for (var i = 1; i < 90; i++)
        {
            history.AddRecord(CreateRecord($"newer {i}", timestamp: start.AddSeconds(i)));
        }

        var sut = CreateViewModel(history, CreateDictionaryService());
        var revealed = 0;
        sut.RecordRevealed += () => revealed++;
        Assert.DoesNotContain(sut.Groups.SelectMany(group => group.Entries), row => row.Record.Id == oldest.Id);

        Assert.True(sut.RevealRecord(oldest.Id));

        var row = Assert.Single(sut.Groups.SelectMany(group => group.Entries), entry => entry.Record.Id == oldest.Id);
        Assert.True(row.IsExpanded);
        Assert.False(sut.HasMore);
        Assert.Equal(1, revealed);
        Assert.Same(row, sut.TakeRevealedRecord());
        Assert.Null(sut.TakeRevealedRecord());
    }

    [Fact]
    public void RevealRecord_ClearsOnlyTheSearchThatHidesTheEntry()
    {
        var history = CreateHistoryService();
        var target = CreateRecord("beta");
        history.AddRecord(target);
        history.AddRecord(CreateRecord("alpha") with { AppProcessName = "other" });
        var sut = CreateViewModel(history, CreateDictionaryService());
        sut.SelectedAppFilter = "test";
        sut.SearchQuery = "alpha";

        Assert.True(sut.RevealRecord(target.Id));

        Assert.Equal("", sut.SearchQuery);
        Assert.Equal("test", sut.SelectedAppFilter);
        Assert.True(Assert.Single(sut.Groups.SelectMany(group => group.Entries)).IsExpanded);
    }

    [Fact]
    public void RevealRecord_ClearsOnlyTheAppFilterThatHidesTheEntry()
    {
        var history = CreateHistoryService();
        var target = CreateRecord("shared word") with { AppProcessName = "other" };
        history.AddRecord(target);
        history.AddRecord(CreateRecord("shared word too"));
        history.AddRecord(CreateRecord("unrelated"));
        var sut = CreateViewModel(history, CreateDictionaryService());
        sut.SelectedAppFilter = "test";
        sut.SearchQuery = "shared";

        Assert.True(sut.RevealRecord(target.Id));

        Assert.Equal("shared", sut.SearchQuery);
        Assert.Equal(Loc.Instance["History.AllApps"], sut.SelectedAppFilter);
        var rows = sut.Groups.SelectMany(group => group.Entries).ToList();
        Assert.Equal(2, rows.Count);
        Assert.True(Assert.Single(rows, row => row.Record.Id == target.Id).IsExpanded);
    }

    // The index writes a change only when the test asks for it, which then runs what the page queued meanwhile.
    private Task WithIndexedSearch(HistoryService history, Func<HistorySectionViewModel, Func<Task>, Task> test) =>
        WithIndexedSearch(history, (sut, indexWrites, runPosted) => test(sut, async () =>
        {
            await indexWrites();
            runPosted();
        }));

    private async Task WithIndexedSearch(
        HistoryService history, Func<HistorySectionViewModel, Func<Task>, Action, Task> test)
    {
        using var index = new HistorySearchIndex(Path.Join(_tempDir, HistorySearchIndex.DirectoryName));
        var indexer = new HistorySearchIndexer(history, index, (_, _) => { }, null, TimeSpan.FromMinutes(5),
            TimeSpan.FromMilliseconds(20), TimeSpan.Zero);
        var posted = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        try
        {
            indexer.Start();
            await indexer.WaitForQueuedWorkAsync();
            var sut = CreateViewModel(history, CreateDictionaryService(), postToUi: posted.Enqueue,
                search: new HistorySearchService(index, indexer, (_, _) => { }));
            await test(sut, () => indexer.WaitForQueuedWorkAsync(), () =>
            {
                while (posted.TryDequeue(out var action))
                {
                    action();
                }
            });
        }
        finally
        {
            await indexer.StopAsync();
        }
    }

    private static string[] ShownIds(HistorySectionViewModel sut) =>
        sut.Groups.SelectMany(group => group.Entries).Select(row => row.Record.Id).ToArray();

    [Fact]
    public async Task SaveEdit_KeepsTheEntryInPlaceInASearchUntilTheIndexHasIt()
    {
        var history = CreateHistoryService();
        var start = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var older = CreateRecord("The walrus sang near the harbour", timestamp: start);
        // Its raw text never matches, so only the edited text decides.
        var edited = CreateRecord("The walrus sang near the harbour", raw: "Inaudible", timestamp: start.AddMinutes(1));
        var newer = CreateRecord("The walrus sang near the harbour", timestamp: start.AddMinutes(2));
        foreach (var record in new[] { older, edited, newer })
        {
            history.AddRecord(record);
        }

        await WithIndexedSearch(history, async (sut, indexCatchesUp) =>
        {
            sut.SearchQuery = "harbour walrus";
            string[] order = [newer.Id, edited.Id, older.Id];
            Assert.Equal(order, ShownIds(sut));
            var row = sut.Groups[0].Entries[1];

            row.StartEditCommand.Execute(null);
            row.EditText += " today";
            row.SaveEditCommand.Execute(null);

            Assert.Equal(order, ShownIds(sut));
            await indexCatchesUp();
            // The longer text ranks below the others.
            order = [newer.Id, older.Id, edited.Id];
            Assert.Equal(order, ShownIds(sut));

            // Text that no longer matches leaves once the index has it.
            row.StartEditCommand.Execute(null);
            row.EditText = "Something else";
            row.SaveEditCommand.Execute(null);
            Assert.Equal(order, ShownIds(sut));
            await indexCatchesUp();
            Assert.Equal([newer.Id, older.Id], ShownIds(sut));
        });
    }

    [Fact]
    public async Task OpenSearch_ShowsANewEntryOnceTheIndexHasIt()
    {
        var history = CreateHistoryService();
        await WithIndexedSearch(history, async (sut, indexCatchesUp) =>
        {
            sut.SearchQuery = "harbour walrus";
            var added = CreateRecord("The walrus sang near the harbour");
            history.AddRecord(added);
            Assert.Empty(ShownIds(sut));

            await indexCatchesUp();

            Assert.Equal([added.Id], ShownIds(sut));
        });
    }

    [Fact]
    public async Task OpenSearch_WaitsForAnEditToEndBeforeItShowsNewEntries()
    {
        var history = CreateHistoryService();
        var first = CreateRecord("The walrus sang near the harbour");
        history.AddRecord(first);
        await WithIndexedSearch(history, async (sut, indexCatchesUp) =>
        {
            sut.SearchQuery = "harbour walrus";
            var group = Assert.Single(sut.Groups);
            var row = Assert.Single(group.Entries);
            row.StartEditCommand.Execute(null);
            row.EditText = "Unsaved harbour";
            var added = CreateRecord("The walrus sang near the harbour again");
            history.AddRecord(added);

            await indexCatchesUp();

            Assert.Same(group, Assert.Single(sut.Groups));
            Assert.Equal("Unsaved harbour", row.EditText);
            row.CancelEditCommand.Execute(null);
            await indexCatchesUp();
            Assert.Equal(2, ShownIds(sut).Length);
            Assert.Contains(added.Id, ShownIds(sut));
        });
    }

    [Fact]
    public async Task OpenSearch_LeavesTheListAloneWhenTheIndexChangesNothingInIt()
    {
        var history = CreateHistoryService();
        history.AddRecord(CreateRecord("The walrus sang near the harbour"));
        history.AddRecord(CreateRecord("The walrus sang near the harbour"));
        await WithIndexedSearch(history, async (sut, indexCatchesUp) =>
        {
            sut.SearchQuery = "harbour walrus";
            var group = Assert.Single(sut.Groups);
            Assert.Equal(2, group.Entries.Count);

            history.AddRecord(CreateRecord("Weather report"));
            await indexCatchesUp();

            Assert.Same(group, Assert.Single(sut.Groups));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenSearch_RanksTheSameEntriesOnceTheIndexHasThemAndNoEditIsOpen(bool editing)
    {
        var history = CreateHistoryService();
        var start = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var focused = CreateRecord("Budget, budget, budget.", timestamp: start);
        var mention = CreateRecord(
            "The report mentions the budget once among many other words about rain and wind.",
            timestamp: start.AddMinutes(1)
        );
        await WithIndexedSearch(history, async (sut, indexCatchesUp) =>
        {
            history.AddRecord(focused);
            history.AddRecord(mention);
            sut.SearchQuery = "budget";
            Assert.Equal([mention.Id, focused.Id], ShownIds(sut));

            if (editing)
            {
                var row = sut.Groups[0].Entries[0];
                row.StartEditCommand.Execute(null);
                await indexCatchesUp();
                Assert.Equal([mention.Id, focused.Id], ShownIds(sut));
                row.CancelEditCommand.Execute(null);
            }

            await indexCatchesUp();

            Assert.Equal([focused.Id, mention.Id], ShownIds(sut));
        });
    }

    [Fact]
    public async Task SaveEdit_KeepsTheEntryWhenAnIndexUpdateFromBeforeTheEditArrivesAfterIt()
    {
        var history = CreateHistoryService();
        var edited = CreateRecord("The walrus sang near the harbour", raw: "Inaudible");
        history.AddRecord(edited);
        await WithIndexedSearch(history, async (sut, indexWrites, runPosted) =>
        {
            sut.SearchQuery = "harbour walrus";
            var row = Assert.Single(Assert.Single(sut.Groups).Entries);
            history.AddRecord(CreateRecord("Weather report"));
            await indexWrites();

            row.StartEditCommand.Execute(null);
            row.EditText += " today";
            row.SaveEditCommand.Execute(null);
            runPosted();

            Assert.Equal([edited.Id], ShownIds(sut));
            await indexWrites();
            runPosted();
            Assert.Equal([edited.Id], ShownIds(sut));
        });
    }

    private static void EditFirst(HistorySectionViewModel sut, string text)
    {
        var row = sut.Groups[0].Entries[0];
        row.StartEditCommand.Execute(null);
        row.EditText = text;
        row.SaveEditCommand.Execute(null);
    }

    [Fact]
    public async Task SaveEdit_DropsAFailedEntryThatNoLongerMatchesAtOnce()
    {
        var history = CreateHistoryService();
        history.AddRecord(CreateRecord("The walrus sang", raw: "Inaudible") with
        {
            Status = TranscriptionRecordStatus.ProcessingFailed,
        });
        await WithIndexedSearch(history, (sut, _) =>
        {
            sut.SearchQuery = "walrus";
            Assert.Single(ShownIds(sut));

            EditFirst(sut, "Something else");

            Assert.Empty(ShownIds(sut));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task SaveEdit_KeepsTheEntryInPlaceWhenItsNewTextStillHoldsTheQuery()
    {
        var history = CreateHistoryService();
        var start = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var older = CreateRecord("The walrus sang", timestamp: start);
        var edited = CreateRecord("The walrus sang", raw: "Inaudible", timestamp: start.AddMinutes(1));
        history.AddRecord(older);
        history.AddRecord(edited);
        await WithIndexedSearch(history, (sut, _) =>
        {
            sut.SearchQuery = "walrus";
            string[] order = [edited.Id, older.Id];
            Assert.Equal(order, ShownIds(sut));

            EditFirst(sut, "The walrus sang today");

            Assert.Equal(order, ShownIds(sut));
            return Task.CompletedTask;
        });
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public async Task SaveEdit_KeepsTheEntryWhileTheIndexWaitsToBeDeleted()
    {
        // File modes do not stop root.
        if (Environment.UserName == "root")
        {
            return;
        }

        var history = CreateHistoryService();
        var edited = CreateRecord("The walrus sang near the harbour", raw: "Inaudible");
        history.AddRecord(edited);
        var directory = Path.Join(_tempDir, HistorySearchIndex.DirectoryName);
        var file = Path.Join(directory, HistorySearchIndex.FileName);
        await WithIndexedSearch(history, async (sut, indexWrites, runPosted) =>
        {
            sut.SearchQuery = "harbour walrus";
            var removed = CreateRecord("Weather report");
            history.AddRecord(removed);
            await indexWrites();
            File.SetUnixFileMode(file, UnixFileMode.UserRead);
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                history.DeleteRecord(removed.Id);
                await Assert.ThrowsAsync<InvalidOperationException>(indexWrites);

                EditFirst(sut, "Something else");
                runPosted();

                Assert.Equal([edited.Id], ShownIds(sut));
            }
            finally
            {
                // The file first: once the folder is writable, the indexer may delete it.
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            await indexWrites();
            runPosted();
            Assert.Empty(ShownIds(sut));
        });
    }

    [Fact]
    public async Task SaveEdit_DropsAnEntryThatNoLongerMatchesAtOnceWhenTheIndexIsOff()
    {
        var history = CreateHistoryService();
        history.AddRecord(CreateRecord("The walrus sang", raw: "Inaudible"));
        using var index = new HistorySearchIndex(Path.Join(_tempDir, HistorySearchIndex.DirectoryName));
        // Never started, as when the index could not be opened.
        var indexer = new HistorySearchIndexer(history, index, (_, _) => { });
        await history.EnsureLoadedAsync();
        var sut = CreateViewModel(history, CreateDictionaryService(),
            search: new HistorySearchService(index, indexer, (_, _) => { }));
        sut.SearchQuery = "walrus";
        Assert.Single(ShownIds(sut));

        EditFirst(sut, "Something else");

        Assert.Empty(ShownIds(sut));
    }

    [Fact]
    public async Task OpenSearch_ShowsNewEntriesAfterAnotherEntryEndsTheEditByExpanding()
    {
        var history = CreateHistoryService();
        var start = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        history.AddRecord(CreateRecord("The walrus sang near the harbour", timestamp: start));
        history.AddRecord(CreateRecord("The walrus sang near the harbour", timestamp: start.AddMinutes(1)));
        await WithIndexedSearch(history, async (sut, indexCatchesUp) =>
        {
            sut.SearchQuery = "harbour walrus";
            var rows = sut.Groups[0].Entries.ToArray();
            rows[0].IsExpanded = true;
            rows[0].StartEditCommand.Execute(null);
            history.AddRecord(CreateRecord("The walrus sang near the harbour again", timestamp: start.AddMinutes(2)));
            await indexCatchesUp();

            rows[1].IsExpanded = true;
            await indexCatchesUp();

            Assert.Equal(3, ShownIds(sut).Length);
            Assert.True(rows[1].IsExpanded);
            Assert.False(rows[0].IsEditing);
        });
    }

    [Fact]
    public async Task RevealRecord_ClearsASearchThatRanksTheEntryPastWhatTheTimelineShows()
    {
        var history = CreateHistoryService();
        var start = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        // Equal matches rank newest first, so the oldest of more than a search ranks is left out.
        var target = CreateRecord("Köln", timestamp: start);
        history.AddRecord(target);
        for (var i = 1; i <= 1000; i++)
        {
            history.AddRecord(CreateRecord("Köln", timestamp: start.AddMinutes(i)));
        }

        using var index = new HistorySearchIndex(Path.Join(_tempDir, HistorySearchIndex.DirectoryName));
        var indexer = new HistorySearchIndexer(history, index, (_, _) => { }, null, TimeSpan.Zero,
            TimeSpan.FromMilliseconds(20), TimeSpan.Zero);
        try
        {
            indexer.Start();
            await indexer.WaitForQueuedWorkAsync();
            var sut = CreateViewModel(history, CreateDictionaryService(),
                search: new HistorySearchService(index, indexer, (_, _) => { }));
            // Only the index finds "Köln" by this spelling.
            sut.SearchQuery = "koeln";
            sut.BuildExportContent(".txt", null, out var shown);
            Assert.Equal(1000, shown);

            Assert.True(sut.RevealRecord(target.Id));

            Assert.Equal("", sut.SearchQuery);
            Assert.True(Assert.Single(sut.Groups.SelectMany(group => group.Entries), row => row.Record.Id == target.Id).IsExpanded);
        }
        finally
        {
            await indexer.StopAsync();
        }
    }

    [Fact]
    public void RevealRecord_KeepsTheOpenEntrysUnsavedEdit()
    {
        var history = CreateHistoryService();
        var record = CreateRecord("original");
        history.AddRecord(record);
        var sut = CreateViewModel(history, CreateDictionaryService());
        var row = Assert.Single(Assert.Single(sut.Groups).Entries);
        row.ToggleExpandCommand.Execute(null);
        row.StartEditCommand.Execute(null);
        row.EditText = "unsaved";

        Assert.True(sut.RevealRecord(record.Id));

        Assert.True(row.IsExpanded);
        Assert.True(row.IsEditing);
        Assert.Equal("unsaved", row.EditText);
    }

    [Fact]
    public void RevealRecord_MissingEntryReturnsFalse()
    {
        var history = CreateHistoryService();
        history.AddRecord(CreateRecord("kept"));
        var sut = CreateViewModel(history, CreateDictionaryService());
        sut.SearchQuery = "kept";

        Assert.False(sut.RevealRecord("deleted"));

        Assert.Equal("kept", sut.SearchQuery);
        Assert.Null(sut.TakeRevealedRecord());
    }

    [Fact]
    public void Refresh_UtcPlus13_GroupsLateUtcRecordUnderLocalTodayAndFormatsLocalTime()
    {
        var timeZone = TimeZoneInfo.CreateCustomTimeZone(
            "History tests UTC+13",
            TimeSpan.FromHours(13),
            "History tests UTC+13",
            "History tests UTC+13"
        );
        var utcNow = new DateTime(2030, 1, 2, 23, 45, 0, DateTimeKind.Utc);
        var history = CreateHistoryService();
        var record = CreateRecord(
            "crosses midnight",
            timestamp: new DateTime(2030, 1, 2, 23, 30, 0, DateTimeKind.Utc)
        );
        history.AddRecord(record);

        var sut = CreateViewModel(
            history,
            CreateDictionaryService(),
            timeZone: timeZone,
            utcNow: () => utcNow
        );

        var group = Assert.Single(sut.Groups);
        Assert.Equal(Loc.Instance["History.GroupToday"], group.Name);
        var row = Assert.Single(group.Entries);
        Assert.Equal(new DateTime(2030, 1, 3, 12, 30, 0), row.LocalTimestamp);
        Assert.Equal("12:30", row.TimeLabel);
    }

    [Fact]
    public void Refresh_UtcMinus11_TreatsUnspecifiedTimestampAsUtcAndGroupsLocalYesterday()
    {
        var timeZone = TimeZoneInfo.CreateCustomTimeZone(
            "History tests UTC-11",
            TimeSpan.FromHours(-11),
            "History tests UTC-11",
            "History tests UTC-11"
        );
        var utcNow = new DateTime(2030, 1, 3, 12, 0, 0, DateTimeKind.Utc);
        var history = CreateHistoryService();
        var record = CreateRecord(
            "legacy timestamp",
            timestamp: new DateTime(2030, 1, 3, 10, 30, 0, DateTimeKind.Unspecified)
        );
        history.AddRecord(record);

        var sut = CreateViewModel(
            history,
            CreateDictionaryService(),
            timeZone: timeZone,
            utcNow: () => utcNow
        );

        var group = Assert.Single(sut.Groups);
        Assert.Equal(Loc.Instance["History.GroupYesterday"], group.Name);
        var row = Assert.Single(group.Entries);
        Assert.Equal(new DateTime(2030, 1, 2, 23, 30, 0), row.LocalTimestamp);
        Assert.Equal("23:30", row.TimeLabel);
    }

    [Fact]
    public async Task Search_ListsRankedMatchesBestFirstInOneGroupWithTheirDates()
    {
        var history = CreateHistoryService();
        var focused = CreateRecord("Budget, budget, budget.", timestamp: new DateTime(2030, 1, 1, 9, 15, 0, DateTimeKind.Utc));
        var mention = CreateRecord(
            "The report mentions the budget once among many other words about rain and wind.",
            timestamp: new DateTime(2030, 1, 2, 10, 0, 0, DateTimeKind.Utc)
        );
        history.AddRecord(focused);
        history.AddRecord(mention);
        history.AddRecord(CreateRecord("weather", timestamp: new DateTime(2030, 1, 2, 11, 0, 0, DateTimeKind.Utc)));
        using var index = new HistorySearchIndex(Path.Join(_tempDir, HistorySearchIndex.DirectoryName));
        var indexer = new HistorySearchIndexer(history, index, (_, _) => { }, null, TimeSpan.Zero,
            TimeSpan.FromMilliseconds(20), TimeSpan.Zero);
        try
        {
            indexer.Start();
            await indexer.WaitForQueuedWorkAsync();
            var sut = CreateViewModel(
                history,
                CreateDictionaryService(),
                timeZone: TimeZoneInfo.Utc,
                utcNow: () => new DateTime(2030, 1, 2, 12, 0, 0, DateTimeKind.Utc),
                search: new HistorySearchService(index, indexer, (_, _) => { })
            );

            // No entry holds "budget planning" as written, so only the index finds them, the focused entry above the newer one.
            sut.SearchQuery = "budget planning";

            var group = Assert.Single(sut.Groups);
            Assert.Equal(Loc.Instance["History.GroupSearchResults"], group.Name);
            Assert.Equal([focused.Id, mention.Id], group.Entries.Select(row => row.Record.Id));
            Assert.Equal($"{new DateTime(2030, 1, 1):d} 09:15", group.Entries[0].TimeLabel);

            sut.SearchQuery = "";

            Assert.Equal(
                [Loc.Instance["History.GroupToday"], Loc.Instance["History.GroupYesterday"]],
                sut.Groups.Select(dateGroup => dateGroup.Name)
            );
            Assert.Equal("09:15", sut.Groups[1].Entries[0].TimeLabel);
        }
        finally
        {
            await indexer.StopAsync();
        }
    }

    [Fact]
    public void Search_WithoutTheIndexListsPlainMatchesNewestFirst()
    {
        var history = CreateHistoryService();
        var older = CreateRecord("budget older", timestamp: DateTime.UtcNow.AddDays(-10));
        var newer = CreateRecord("budget newer");
        history.AddRecord(older);
        history.AddRecord(newer);
        history.AddRecord(CreateRecord("weather"));
        var sut = CreateViewModel(history, CreateDictionaryService());

        sut.SearchQuery = "BUDGET";

        var group = Assert.Single(sut.Groups);
        Assert.Equal(Loc.Instance["History.GroupSearchResults"], group.Name);
        Assert.Equal([newer.Id, older.Id], group.Entries.Select(row => row.Record.Id));
    }

    private HistoryService CreateHistoryService()
    {
        return new HistoryService(Path.Join(_tempDir, "history.json"), Path.Join(_tempDir, "audio"));
    }

    private DictionaryService CreateDictionaryService()
    {
        return new DictionaryService(Path.Join(_tempDir, "dictionary.json"));
    }

    private SettingsService CreateSettingsService(
        bool autoAddCorrections = false,
        bool captureProvenance = false
    )
    {
        var settings = new SettingsService(
            Path.Join(_tempDir, $"settings-{Guid.NewGuid():N}.json")
        );
        settings.Save(
            AppSettings.Default with
            {
                AutoAddDictionaryCorrections = autoAddCorrections,
                CaptureLlmProvenance = captureProvenance,
            }
        );
        return settings;
    }

    private HistorySectionViewModel CreateViewModel(
        HistoryService history,
        DictionaryService dictionary,
        SettingsService? settings = null,
        TimeZoneInfo? timeZone = null,
        Func<DateTime>? utcNow = null,
        Func<string, Action<string>, CancellationToken, Task<TranscriptionRecord>>? retry = null,
        SpeechFeedbackService? speech = null,
        Action<Action>? postToUi = null,
        HistorySearchService? search = null
    ) =>
        new(
            history,
            dictionary,
            settings ?? CreateSettingsService(),
            new SessionAudioFileService(Path.Join(_tempDir, "audio")),
            // AudioPlaybackService opens audio hardware in its constructor — not
            // available in CI. GetUninitializedObject bypasses the constructor so
            // tests that never trigger audio playback don't fail on device init.
#pragma warning disable SYSLIB0050
            (AudioPlaybackService)
            FormatterServices.GetUninitializedObject(typeof(AudioPlaybackService)),
            timeZone ?? TimeZoneInfo.Local,
            utcNow ?? (() => DateTime.UtcNow),
            retry,
            speech,
            postToUi,
            search
        );
#pragma warning restore SYSLIB0050

    private static TranscriptionRecord CreateRecord(
        string finalText,
        string? raw = null,
        IReadOnlyList<LlmCallProvenance>? llmCalls = null,
        DateTime? timestamp = null
    )
    {
        return new TranscriptionRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            Timestamp = timestamp ?? DateTime.UtcNow,
            RawText = raw ?? finalText,
            FinalText = finalText,
            DurationSeconds = 2.4,
            AppProcessName = "test",
            LlmCalls = llmCalls ?? [],
        };
    }

    private static LlmCallProvenance CreateCall(
        string stage = "PromptAction",
        string providerName = "OpenAI",
        string modelId = "gpt-4",
        bool ranLocally = false,
        string? injectedContext = null
    )
    {
        return new LlmCallProvenance
        {
            Stage = stage,
            SystemPromptSent = "You are helpful.",
            UserPromptSent = "process this",
            ProviderName = providerName,
            ProviderId = "com.test.provider",
            ModelId = modelId,
            RanLocally = ranLocally,
            InjectedMemoryContext = injectedContext,
        };
    }

    [Fact]
    public void ProcessingDetails_OlderEntryShowsOnlyTheEngine()
    {
        var record = CreateRecord("text") with { EngineUsed = "whisper", ModelUsed = "base" };

        var row = Assert.Single(HistoryRecordRow.BuildProcessingDetails(record));

        Assert.Equal(new HistoryDetailRow(Loc.Instance["Dictation.Engine"], "whisper · base"), row);
    }

    [Fact]
    public void ProcessingDetails_ShowTranscriptionAndLlmRows()
    {
        var record = CreateRecord("text") with
        {
            EngineUsed = "whisper",
            ModelUsed = null,
            TranscriptionSeconds = 1.24,
            LlmProvider = "OpenAI",
            LlmModel = "gpt-4o",
            LlmSeconds = 125.4,
        };

        Assert.Equal(
            [
                new HistoryDetailRow(Loc.Instance["Dictation.Engine"], "whisper"),
                new HistoryDetailRow(Loc.Instance["History.Details.TranscriptionTime"],
                    Loc.Instance.GetString("History.Details.Seconds", 1.24)),
                new HistoryDetailRow(Loc.Instance["History.Details.Llm"], "OpenAI · gpt-4o"),
                new HistoryDetailRow(Loc.Instance["History.Details.LlmTime"],
                    Loc.Instance.GetString("History.Details.MinutesSeconds", 2L, 5L)),
            ],
            HistoryRecordRow.BuildProcessingDetails(record)
        );
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    public void FormatProcessingTime_MissingOrInvalid_IsNull(double? seconds)
    {
        Assert.Null(HistoryRecordRow.FormatProcessingTime(seconds));
    }

    [Fact]
    public void FormatProcessingTime_SwitchesToMinutesBeforeShowingSixtySeconds()
    {
        Assert.Equal(Loc.Instance.GetString("History.Details.Seconds", 59.9),
            HistoryRecordRow.FormatProcessingTime(59.9));
        Assert.Equal(Loc.Instance.GetString("History.Details.MinutesSeconds", 1L, 0L),
            HistoryRecordRow.FormatProcessingTime(59.96));
    }

    [Fact]
    public void RetryAddingTheFirstPrompt_UpdatesInspectOnTheExpandedFailedRow()
    {
        var history = CreateHistoryService();
        var failed = CreateRecord("spoken text") with { Status = TranscriptionRecordStatus.ProcessingFailed };
        history.AddRecord(failed);
        var vm = CreateViewModel(history, CreateDictionaryService(), CreateSettingsService(captureProvenance: true));
        var row = Assert.Single(Assert.Single(vm.Groups).Entries);
        row.IsExpanded = true;
        Assert.False(row.ShowInspectorToggle);
        Assert.Empty(row.InspectorCalls);
        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.True(history.TryReplaceRecord(failed with { LlmCalls = [CreateCall()] }));
        RefreshHistory(vm);

        Assert.Same(row, Assert.Single(Assert.Single(vm.Groups).Entries));
        Assert.Contains(nameof(row.ShowInspectorToggle), changed);
        Assert.Contains(nameof(row.HasLlmCalls), changed);
        Assert.True(row.ShowInspectorToggle);
        row.ToggleInspectorCommand.Execute(null);
        Assert.True(row.ShowInspector);
        Assert.False(Assert.Single(row.InspectorCalls).HasResponse);

        Assert.True(history.TryReplaceRecord(failed));
        RefreshHistory(vm);
        Assert.False(row.ShowInspectorToggle);
        Assert.False(row.ShowInspector);
        Assert.Empty(row.InspectorCalls);
    }

    [Fact]
    public void InspectorCalls_ProjectsProvenanceWithLabels()
    {
        var history = CreateHistoryService();
        var dictionary = CreateDictionaryService();
        var record = CreateRecord(
            "final text",
            raw: "raw text",
            llmCalls:
            [
                CreateCall(
                    "Cleanup",
                    injectedContext: "remembered fact"
                ),
            ]
        );
        history.AddRecord(record);
        var sut = CreateViewModel(history, dictionary);
        var row = new HistoryRecordRow(record, sut);

        Assert.True(row.HasLlmCalls);
        var call = Assert.Single(row.InspectorCalls);
        Assert.Equal(Loc.Instance["History.Inspect.StageCleanup"], call.StageLabel);
        Assert.Equal("OpenAI · gpt-4", call.ProviderModelLabel);
        Assert.Equal("You are helpful.", call.SystemPromptSent);
        Assert.Equal("process this", call.UserPromptSent);
        Assert.Equal("remembered fact", call.InjectedMemoryContext);
        Assert.True(call.HasSystemPrompt);
        Assert.True(call.HasUserPrompt);
        Assert.True(call.HasInjectedContext);
    }

    [Fact]
    public void NetworkBadge_ReflectsLocalVsCloudProvider()
    {
        var cloud = new LlmCallDisplay(CreateCall(ranLocally: false, providerName: "OpenAI"));
        var local = new LlmCallDisplay(CreateCall(ranLocally: true, providerName: "Ollama"));

        Assert.Equal(
            Loc.Instance.GetString("History.Inspect.SentToProvider", "OpenAI"),
            cloud.NetworkBadgeText
        );
        Assert.False(cloud.RanLocally);
        Assert.Equal(Loc.Instance["History.Inspect.StayedLocal"], local.NetworkBadgeText);
        Assert.True(local.RanLocally);
    }

    [Fact]
    public void HasLlmCalls_FalseWhenEmpty_ShowRawVsFinalGating()
    {
        var history = CreateHistoryService();
        var dictionary = CreateDictionaryService();

        // No LLM calls, raw == final: no inspector content at all.
        var plain = CreateRecord("same text");
        // No LLM calls but raw != final: diff-only inspector content.
        var diffOnly = CreateRecord("final text", raw: "raw text");
        history.AddRecord(plain);
        history.AddRecord(diffOnly);
        var sut = CreateViewModel(history, dictionary);

        var plainRow = new HistoryRecordRow(plain, sut);
        Assert.False(plainRow.HasLlmCalls);
        Assert.False(plainRow.ShowRawVsFinal);
        Assert.False(plainRow.HasInspectorContent);

        var diffRow = new HistoryRecordRow(diffOnly, sut);
        Assert.False(diffRow.HasLlmCalls);
        Assert.True(diffRow.ShowRawVsFinal);
        Assert.True(diffRow.HasInspectorContent);
    }

    [Fact]
    public void NoLlmCallsMessage_GuidesToSetting_WhenProvenanceCaptureOff()
    {
        var history = CreateHistoryService();
        var dictionary = CreateDictionaryService();
        var record = CreateRecord("final text", raw: "raw text"); // no LLM calls
        history.AddRecord(record);

        // Capture off: point the user at the setting instead of implying no LLM ran.
        var offRow = new HistoryRecordRow(
            record,
            CreateViewModel(history, dictionary, CreateSettingsService(captureProvenance: false))
        );
        Assert.Equal(Loc.Instance["History.Inspect.CaptureOff"], offRow.NoLlmCallsMessage);

        // Capture on: the entry genuinely made no LLM call.
        var onRow = new HistoryRecordRow(
            record,
            CreateViewModel(history, dictionary, CreateSettingsService(captureProvenance: true))
        );
        Assert.Equal(Loc.Instance["History.Inspect.NoLlmCalls"], onRow.NoLlmCallsMessage);
    }

    [Fact]
    public void ShowInspectorToggle_RequiresExpandedAndContent()
    {
        var history = CreateHistoryService();
        var dictionary = CreateDictionaryService();
        var record = CreateRecord("final", raw: "raw", llmCalls: [CreateCall()]);
        history.AddRecord(record);
        var sut = CreateViewModel(history, dictionary);
        var row = new HistoryRecordRow(record, sut);

        // Collapsed: toggle hidden even though there is content.
        Assert.False(row.ShowInspectorToggle);

        row.IsExpanded = true;
        Assert.True(row.ShowInspectorToggle);
        Assert.False(row.ShowInspector);

        row.ToggleInspectorCommand.Execute(null);
        Assert.True(row.ShowInspector);

        // Collapsing resets inspector visibility.
        row.IsExpanded = false;
        Assert.False(row.IsInspectorVisible);
        Assert.False(row.ShowInspector);
    }
}
