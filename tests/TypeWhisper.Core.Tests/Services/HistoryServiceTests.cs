using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>Covers <see cref="HistoryService" />: record persistence, exports, retention purging, and audio-file cleanup.</summary>
public sealed class HistoryServiceTests : IDisposable
{
    private readonly string _audioDirectory;
    private readonly string _filePath;
    private readonly HistoryService _sut;
    private readonly string _tempDir;

    public HistoryServiceTests()
    {
        _tempDir = Path.Join(Path.GetTempPath(), $"tw_history_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _filePath = Path.Join(_tempDir, "history.json");
        _audioDirectory = Path.Join(_tempDir, "audio");
        Directory.CreateDirectory(_audioDirectory);
        _sut = new HistoryService(_filePath, _audioDirectory);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, true);
        }
        catch
        {
            // best effort
        }
    }

    [Fact]
    public void TryGetRecords_TreatsACorruptHistoryResetToEmptyAsUntrustworthy()
    {
        File.WriteAllText(_filePath, "{ not json");
        var corrupt = new HistoryService(_filePath, _audioDirectory);

        Assert.False(corrupt.TryGetRecords(out var records));
        Assert.Empty(records);

        corrupt.AddRecord(CreateRecord("record", DateTime.UtcNow));

        Assert.True(corrupt.TryGetRecords(out var healed));
        Assert.Single(healed);
    }

    [Fact]
    public void RecordsAvailable_IsFalseAfterUnreadableFileAndTrueAfterSuccessfulRetry()
    {
        Directory.CreateDirectory(_filePath);

        Assert.Empty(_sut.Records);
        Assert.False(_sut.RecordsAvailable);

        Directory.Delete(_filePath);
        File.WriteAllText(_filePath, "[]");
        Assert.Empty(_sut.Records);
        Assert.True(_sut.RecordsAvailable);
    }

    [Fact]
    public void RecordsAvailable_IsTrueForMissingHistory()
    {
        Assert.Empty(_sut.Records);
        Assert.True(_sut.RecordsAvailable);
    }

    [Fact]
    public void RecordsChanged_ContinuesAfterThrowingSubscriber()
    {
        var called = false;
        _sut.RecordsChanged += () => throw new InvalidOperationException("listener failed");
        _sut.RecordsChanged += () => called = true;
        _sut.AddRecord(CreateRecord("record", DateTime.UtcNow));
        Assert.True(called);
        Assert.Single(_sut.Records);
    }

    [Fact]
    public void ModelUsed_PersistsCorrectly()
    {
        var record = new TranscriptionRecord
        {
            Id = Guid.NewGuid().ToString(),
            Timestamp = DateTime.UtcNow,
            RawText = "hello",
            FinalText = "hello",
            EngineUsed = "plugin:com.test:model-1",
            ModelUsed = "plugin:com.test:model-1",
        };

        _sut.AddRecord(record);

        var freshService = new HistoryService(_filePath);
        var loaded = freshService.Records.First(r => r.Id == record.Id);
        Assert.Equal("plugin:com.test:model-1", loaded.ModelUsed);
    }

    [Fact]
    public void ModelUsed_NullByDefault()
    {
        var record = new TranscriptionRecord
        {
            Id = Guid.NewGuid().ToString(),
            Timestamp = DateTime.UtcNow,
            RawText = "test",
            FinalText = "test",
        };

        _sut.AddRecord(record);

        var freshService = new HistoryService(_filePath);
        var loaded = freshService.Records.First(r => r.Id == record.Id);
        Assert.Null(loaded.ModelUsed);
    }

    [Fact]
    public void InsertionMetadata_PersistsCorrectly()
    {
        var record = new TranscriptionRecord
        {
            Id = Guid.NewGuid().ToString(),
            Timestamp = DateTime.UtcNow,
            RawText = "hello",
            FinalText = "hello",
            InsertionStatus = TextInsertionStatus.MissingPasteTool,
            InsertionFailureReason = "Automatic paste tool is unavailable.",
        };

        _sut.AddRecord(record);

        var freshService = new HistoryService(_filePath);
        var loaded = freshService.Records.First(r => r.Id == record.Id);
        Assert.Equal(TextInsertionStatus.MissingPasteTool, loaded.InsertionStatus);
        Assert.Equal("Automatic paste tool is unavailable.", loaded.InsertionFailureReason);
    }

    [Fact]
    public void PendingCorrectionSuggestions_PersistCorrectly()
    {
        var record = new TranscriptionRecord
        {
            Id = Guid.NewGuid().ToString(),
            Timestamp = DateTime.UtcNow,
            RawText = "hello",
            FinalText = "hello",
        };
        _sut.AddRecord(record);

        _sut.SetPendingCorrectionSuggestions(
            record.Id,
            [new CorrectionSuggestion("Kubernets", "Kubernetes") { Confidence = 0.9 }]
        );

        var freshService = new HistoryService(_filePath);
        var loaded = freshService.Records.First(r => r.Id == record.Id);
        var suggestion = Assert.Single(loaded.PendingCorrectionSuggestions);
        Assert.Equal("Kubernets", suggestion.Original);
        Assert.Equal("Kubernetes", suggestion.Replacement);
        Assert.Equal(0.9, suggestion.Confidence);
    }

    [Theory]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Local)]
    public void HumanReadableExportsUseLocalTimeAndJsonKeepsTheStoredTimestamp(DateTimeKind kind)
    {
        var timestamp = new DateTime(2026, 12, 23, 2, 30, 45, kind);
        var local = kind == DateTimeKind.Local ? timestamp : timestamp.ToLocalTime();
        var records = new[] { CreateRecord("record", timestamp) };

        Assert.Contains($"[{local:dd.MM.yyyy HH:mm}]", _sut.ExportToText(records));
        Assert.Contains($"## {local:dd.MM.yyyy HH:mm}", _sut.ExportToMarkdown(records));
        Assert.Contains(local.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), _sut.ExportToCsv(records));
        using var json = System.Text.Json.JsonDocument.Parse(_sut.ExportToJson(records));
        Assert.Equal(timestamp.ToString("o"), json.RootElement[0].GetProperty("timestamp").GetString());
    }

    [Fact]
    public void ExportToMarkdown_FormatsCorrectly()
    {
        var records = new List<TranscriptionRecord>
        {
            new()
            {
                Id = "1",
                Timestamp = new DateTime(2026, 3, 15, 10, 30, 0, DateTimeKind.Utc),
                RawText = "hello world",
                FinalText = "Hello, world!",
                AppProcessName = "notepad",
                DurationSeconds = 2.5,
                Language = "en",
            },
        };

        var result = _sut.ExportToMarkdown(records);

        Assert.Contains("# TypeWhisper", result);
        Assert.Contains("Hello, world!", result);
        Assert.Contains("notepad", result);
        Assert.Contains("2.5", result);
    }

    [Fact]
    public void ExportToCsv_EscapesLabelsAppTextAndLanguage()
    {
        var records = new List<TranscriptionRecord>
        {
            new()
            {
                Id = "1",
                Timestamp = new DateTime(2026, 3, 15, 10, 30, 0, DateTimeKind.Utc),
                RawText = "hello",
                FinalText = "Hello, \"world\"",
                AppProcessName = "browser, tab",
                DurationSeconds = 1.5,
                Language = "en,us",
            },
        };

        var result = _sut.ExportToCsv(records);

        Assert.Contains("\"browser, tab\"", result);
        Assert.Contains("\"Hello, \"\"world\"\"\"", result);
        Assert.Contains("\"en,us\"", result);
    }

    [Fact]
    public void ExportToJson_ProducesValidJson()
    {
        var records = new List<TranscriptionRecord>
        {
            new()
            {
                Id = "1",
                Timestamp = new DateTime(2026, 3, 15, 10, 30, 0, DateTimeKind.Utc),
                RawText = "hello",
                FinalText = "Hello!",
                AppProcessName = "code",
                DurationSeconds = 1.0,
                Language = "en",
                InsertionStatus = TextInsertionStatus.Pasted,
            },
        };

        var result = _sut.ExportToJson(records);

        Assert.Contains("\"text\"", result);
        Assert.Contains("Hello!", result);
        Assert.Contains("\"insertion_status\": \"Pasted\"", result);
        Assert.StartsWith("[", result.Trim());
        Assert.EndsWith("]", result.Trim());
    }

    [Fact]
    public void Exports_SkipRecordsThatDidNotSucceed()
    {
        var records = new List<TranscriptionRecord>
        {
            new()
            {
                Id = "ok",
                Timestamp = new DateTime(2026, 3, 15, 10, 30, 0, DateTimeKind.Utc),
                RawText = "kept raw",
                FinalText = "kept final",
                AppProcessName = "notepad",
                DurationSeconds = 2.5,
                Language = "en",
            },
            new()
            {
                Id = "failed",
                Timestamp = new DateTime(2026, 3, 15, 10, 35, 0, DateTimeKind.Utc),
                RawText = "",
                FinalText = "",
                AppProcessName = "dropped-app",
                Status = TranscriptionRecordStatus.TranscriptionFailed,
                FailureMessage = "dropped failure",
            },
        };

        foreach (var export in new[]
                 {
                     _sut.ExportToText(records), _sut.ExportToCsv(records),
                     _sut.ExportToMarkdown(records), _sut.ExportToJson(records),
                 })
        {
            Assert.Contains("kept final", export);
            Assert.DoesNotContain("dropped-app", export);
            Assert.DoesNotContain("dropped failure", export);
        }

        Assert.Contains("1", _sut.ExportToText(records).Split('\n')[2]);
    }

    [Fact]
    public void PurgeOldRecords_RemovesEntriesOlderThanRetention()
    {
        var now = DateTime.UtcNow;
        var stale = CreateRecord("stale", now.AddHours(-2));
        var fresh = CreateRecord("fresh", now.AddMinutes(-20));

        _sut.AddRecord(stale);
        _sut.AddRecord(fresh);

        _sut.PurgeOldRecords(TimeSpan.FromHours(1));

        Assert.DoesNotContain(_sut.Records, record => record.Id == stale.Id);
        Assert.Contains(_sut.Records, record => record.Id == fresh.Id);
    }

    [Fact]
    public void PurgeOldRecords_WithNothingExpired_StillHealsACorruptHistoryResetToEmpty()
    {
        File.WriteAllText(_filePath, "{ not json");
        var corrupt = new HistoryService(_filePath, _audioDirectory);

        corrupt.PurgeOldRecords(TimeSpan.FromHours(1));

        Assert.True(corrupt.TryGetRecords(out var records));
        Assert.Empty(records);
    }

    [Fact]
    public void PurgeOldRecords_NullRetentionDoesNothing()
    {
        var record = CreateRecord("keep", DateTime.UtcNow.AddDays(-30));
        _sut.AddRecord(record);

        _sut.PurgeOldRecords(null);

        Assert.Contains(_sut.Records, entry => entry.Id == record.Id);
    }

    [Fact]
    public void PurgeOldRecords_DeletesAssociatedAudioFiles()
    {
        const string audioFile = "expired.wav";
        File.WriteAllText(Path.Join(_audioDirectory, audioFile), "audio");
        var record = CreateRecord("expired", DateTime.UtcNow.AddHours(-3), audioFile);
        _sut.AddRecord(record);

        _sut.PurgeOldRecords(TimeSpan.FromHours(1));

        Assert.False(File.Exists(Path.Join(_audioDirectory, audioFile)));
    }

    [Fact]
    public void PurgeOldRecords_KeepsAudioStillReferencedByRetainedRecord()
    {
        var audioPath = Path.Join(_audioDirectory, "shared.wav");
        File.WriteAllText(audioPath, "audio");
        _sut.AddRecord(CreateRecord("expired", DateTime.UtcNow.AddHours(-3), "shared.wav"));
        _sut.AddRecord(CreateRecord("retained", DateTime.UtcNow, "shared.wav"));

        _sut.PurgeOldRecords(TimeSpan.FromHours(1));

        Assert.Equal("retained", Assert.Single(_sut.Records).Id);
        Assert.True(File.Exists(audioPath));
    }

    [Fact]
    public void ClearAll_DeletesAssociatedAudioFiles()
    {
        const string audioFile = "session.wav";
        File.WriteAllText(Path.Join(_audioDirectory, audioFile), "audio");
        _sut.AddRecord(CreateRecord("session", DateTime.UtcNow, audioFile));

        _sut.ClearAll();

        Assert.Empty(_sut.Records);
        Assert.False(File.Exists(Path.Join(_audioDirectory, audioFile)));
    }

    [Fact]
    public void ClearCount_CountsEveryRemovalThatEmptiesHistoryBeforeItsChangeIsRaised()
    {
        _sut.AddRecord(CreateRecord("one", DateTime.UtcNow));
        _sut.AddRecord(CreateRecord("two", DateTime.UtcNow));
        var seen = new List<long>();
        _sut.RecordsChanged += () => seen.Add(_sut.ClearCount);

        _sut.DeleteRecord("one");
        _sut.DeleteRecord("two");
        _sut.AddRecord(CreateRecord("three", DateTime.UtcNow));
        _sut.ClearAll();
        _sut.ClearAll();

        Assert.Equal([0L, 1L, 1L, 2L], seen);
        Assert.Equal(2, _sut.ClearCount);
    }

    [Fact]
    public void TryDeleteRecords_DeletesOnlyGivenIdsAndRaisesOnce()
    {
        _sut.AddRecord(CreateRecord("one", DateTime.UtcNow));
        _sut.AddRecord(CreateRecord("two", DateTime.UtcNow));
        _sut.AddRecord(CreateRecord("three", DateTime.UtcNow));
        var events = 0;
        _sut.RecordsChanged += () => events++;

        Assert.True(_sut.TryDeleteRecords(["one", "two", "one", "missing"]));

        Assert.Equal("three", Assert.Single(_sut.Records).Id);
        Assert.Equal(1, events);
        Assert.True(_sut.TryDeleteRecords(["missing"]));
        Assert.Equal(1, events);
    }

    [Fact]
    public void TryDeleteRecords_EmptyIdsIsNoOp()
    {
        _sut.AddRecord(CreateRecord("one", DateTime.UtcNow));
        var events = 0;
        _sut.RecordsChanged += () => events++;

        Assert.True(_sut.TryDeleteRecords([]));

        Assert.Equal("one", Assert.Single(_sut.Records).Id);
        Assert.Equal(0, events);
    }

    [Fact]
    public void TryDeleteRecords_KeepsAudioStillReferencedByRemainingRecord()
    {
        var audioPath = Path.Join(_audioDirectory, "shared.wav");
        File.WriteAllText(audioPath, "audio");
        _sut.AddRecord(CreateRecord("one", DateTime.UtcNow, "shared.wav"));
        _sut.AddRecord(CreateRecord("two", DateTime.UtcNow, "shared.wav"));

        Assert.True(_sut.TryDeleteRecords(["one"]));
        Assert.True(File.Exists(audioPath));
        Assert.True(_sut.TryDeleteRecords(["two"]));
        Assert.False(File.Exists(audioPath));
    }

    [Fact]
    public void TryDeleteRecords_PreservesRecordAddedAfterSnapshot()
    {
        _sut.AddRecord(CreateRecord("one", DateTime.UtcNow));
        _sut.AddRecord(CreateRecord("two", DateTime.UtcNow));
        var snapshot = _sut.Records.Select(record => record.Id).ToArray();
        var otherService = new HistoryService(_filePath, _audioDirectory);
        otherService.AddRecord(CreateRecord("later", DateTime.UtcNow));

        Assert.True(_sut.TryDeleteRecords(snapshot));

        Assert.Equal("later", Assert.Single(_sut.Records).Id);
        Assert.Equal("later", Assert.Single(new HistoryService(_filePath).Records).Id);
    }

    [Fact]
    public void TryDeleteRecords_ReturnsFalseAndChangesNothingWhenWriteFails()
    {
        var audioPath = Path.Join(_audioDirectory, "one.wav");
        File.WriteAllText(audioPath, "audio");
        _sut.AddRecord(CreateRecord("one", DateTime.UtcNow, "one.wav") with
        {
            FinalText = "two words",
            DurationSeconds = 2.5,
        });
        _sut.AddRecord(CreateRecord("two", DateTime.UtcNow));
        var records = _sut.Records.ToArray();
        var totals = (_sut.TotalRecords, _sut.TotalWords, _sut.TotalDuration);
        var persisted = File.ReadAllBytes(_filePath);
        var events = 0;
        _sut.RecordsChanged += () => events++;
        File.Move(_filePath, _filePath + ".saved");
        Directory.CreateDirectory(_filePath);

        Assert.False(_sut.TryDeleteRecords(["one", "two"]));

        Assert.Equal(records, _sut.Records);
        Assert.Equal(totals, (_sut.TotalRecords, _sut.TotalWords, _sut.TotalDuration));
        Assert.True(File.Exists(audioPath));
        Assert.Equal(0, events);
        Directory.Delete(_filePath);
        File.Move(_filePath + ".saved", _filePath);
        Assert.Equal(persisted, File.ReadAllBytes(_filePath));
        Assert.Equal(records.Select(record => record.Id),
            new HistoryService(_filePath).Records.Select(record => record.Id));
    }

    [Fact]
    public void DeleteRecord_KeepsAudioReferencedByAnotherRecord()
    {
        var audioPath = Path.Join(_audioDirectory, "shared.wav");
        File.WriteAllText(audioPath, "audio");
        _sut.AddRecord(CreateRecord("one", DateTime.UtcNow, "shared.wav"));
        _sut.AddRecord(CreateRecord("two", DateTime.UtcNow, "SHARED.wav"));

        _sut.DeleteRecord("one");

        Assert.True(File.Exists(audioPath));
        Assert.Equal("two", Assert.Single(_sut.Records).Id);
    }

    [Fact]
    public void DeleteRecord_PropagatesWriteFailureInsteadOfReportingSuccess()
    {
        _sut.AddRecord(CreateRecord("one", DateTime.UtcNow));
        File.Move(_filePath, _filePath + ".saved");
        Directory.CreateDirectory(_filePath);

        var failure = Record.Exception(() => _sut.DeleteRecord("one"));

        Assert.True(failure is IOException or UnauthorizedAccessException, $"unexpected: {failure}");
        Assert.Equal("one", Assert.Single(_sut.Records).Id);
        Directory.Delete(_filePath);
        File.Move(_filePath + ".saved", _filePath);
    }

    private static TranscriptionRecord CreateRecord(
        string id,
        DateTime createdAt,
        string? audioFileName = null
    )
    {
        return new TranscriptionRecord
        {
            Id = id,
            Timestamp = createdAt,
            CreatedAt = createdAt,
            RawText = "test",
            FinalText = "test",
            AudioFileName = audioFileName,
        };
    }
}