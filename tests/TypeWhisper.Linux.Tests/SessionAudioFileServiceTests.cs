using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class SessionAudioFileServiceTests : IDisposable
{
    [Fact]
    public void ApplyRetention_WithoutHistory_KeepsFreshCapture()
    {
        var service = new SessionAudioFileService(_audioDirectory);
        var path = service.SaveDictationCapture([1, 2, 3]);
        service.ApplyRetention(30);
        Assert.True(File.Exists(path));
    }

    private readonly string _audioDirectory = TestPaths.CreateTempDirectory(
        "TypeWhisper.SessionAudioFileServiceTests"
    );

    public void Dispose()
    {
        TestPaths.DeleteDirectory(_audioDirectory);
    }

    [Theory]
    [InlineData(2, true, true)]
    [InlineData(40, true, false)]
    [InlineData(2, false, false)]
    [InlineData(40, false, false)]
    public void ApplyRetention_PrunesExpiredAndOrphanedCaptures(int age, bool referenced, bool kept)
    {
        var history = new HistoryService(Path.Join(_audioDirectory, "history.json"), _audioDirectory);
        var service = new SessionAudioFileService(_audioDirectory, history);
        var path = service.SaveDictationCapture([1, 2, 3]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-age));
        if (referenced)
            history.AddRecord(new TranscriptionRecord
            {
                Id = "test", Timestamp = DateTime.UtcNow, RawText = "", FinalText = "",
                AudioFileName = Path.GetFileName(path), Status = TranscriptionRecordStatus.TranscriptionFailed,
            });
        service.ApplyRetention(30);
        Assert.Equal(kept, File.Exists(path));
        if (!kept)
            return;

        service.ApplyRetention(-1);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ApplyRetention_UnreadableHistory_KeepsCaptures_ThenReadableEmptyHistoryPrunesOrphans()
    {
        var historyPath = Path.Join(_audioDirectory, "history.json");
        File.WriteAllText(historyPath, "[]");
        var history = new HistoryService(historyPath, _audioDirectory);
        var service = new SessionAudioFileService(_audioDirectory, history);
        var first = service.SaveDictationCapture([1]);
        var second = service.SaveDictationCapture([2]);

        using (new FileStream(historyPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            service.ApplyRetention(30);

            Assert.True(File.Exists(first));
            Assert.True(File.Exists(second));
        }

        service.ApplyRetention(30);

        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
    }

    [Fact]
    public void RecoverInterrupted_EntryAlreadySaved_IsNotAddedAgain()
    {
        var (history, service, capture, pending) = LeaveInterruptedDictation();
        history.AddRecord(FailedEntry("saved") with { AudioFileName = Path.GetFileName(capture) });

        service.RecoverInterrupted(AppSettings.Default);

        Assert.Equal("saved", Assert.Single(history.Records).Id);
        Assert.False(File.Exists(pending));
    }

    [Fact]
    public void RecoverInterrupted_WithoutRecordingOrReadableEntry_AddsNothing()
    {
        var (history, service, capture, pending) = LeaveInterruptedDictation();
        File.Delete(capture);
        var damaged = service.SaveDictationCapture([1]);
        File.WriteAllText(damaged + SessionAudioFileService.PendingEntrySuffix, "{");

        service.RecoverInterrupted(AppSettings.Default);
        service.ApplyRetention(AppSettings.Default);

        Assert.Empty(history.Records);
        Assert.False(File.Exists(pending));
        Assert.False(File.Exists(damaged));
        Assert.False(File.Exists(damaged + SessionAudioFileService.PendingEntrySuffix));
    }

    [Fact]
    public void RecoverInterrupted_UnreadableHistory_KeepsDictationForTheNextStart()
    {
        var (history, service, capture, _) = LeaveInterruptedDictation();
        var historyPath = Path.Join(_audioDirectory, "history.json");
        File.WriteAllText(historyPath, "[]");
        using (new FileStream(historyPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            service.RecoverInterrupted(AppSettings.Default);
            service.ApplyRetention(AppSettings.Default);
        }

        service.RecoverInterrupted(AppSettings.Default);
        service.ApplyRetention(AppSettings.Default);

        Assert.Equal(Path.GetFileName(capture), Assert.Single(history.Records).AudioFileName);
        Assert.True(File.Exists(capture));
    }

    [Fact]
    public void ApplyRetention_UnreadableHistory_DoesNotKeepPendingAudioPastHistoryLimit()
    {
        var (history, service, capture, pending) = LeaveInterruptedDictation();
        File.SetLastWriteTimeUtc(capture, DateTime.UtcNow.AddDays(-2));
        File.WriteAllText(HistoryPath, "[]");
        var settings = AppSettings.Default with
        {
            HistoryRetentionMode = HistoryRetentionMode.Duration,
            HistoryRetentionMinutes = 24 * 60,
        };

        using (new FileStream(HistoryPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            service.RecoverInterrupted(settings);
            service.ApplyRetention(settings);
        }

        Assert.False(File.Exists(capture));
        service.RecoverInterrupted(settings);
        Assert.False(File.Exists(pending));
        Assert.Empty(history.Records);
    }

    [Fact]
    public void KeepPendingEntry_ThatCannotBeWritten_ReturnsNull()
    {
        var blocked = Path.Join(_audioDirectory, "not-a-directory");
        File.WriteAllText(blocked, "");
        Assert.Null(SessionAudioFileService.TryKeepPendingEntry(
            Path.Join(blocked, "dictation-1.wav"), FailedEntry("entry"), AppSettings.Default));
    }

    [Fact]
    public void RecoverInterrupted_WhilePreviousInstanceStillExits_RecoversAtTheNextStart()
    {
        var (history, service, capture, pending) = LeaveInterruptedDictation();
        using (new FileStream(pending, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            service.RecoverInterrupted(AppSettings.Default);
            service.ApplyRetention(AppSettings.Default);
        }

        Assert.Empty(history.Records);
        Assert.True(File.Exists(capture));

        service.RecoverInterrupted(AppSettings.Default);
        service.ApplyRetention(AppSettings.Default);

        var record = Assert.Single(history.Records);
        Assert.Equal(TranscriptionRecordStatus.TranscriptionFailed, record.Status);
        Assert.Equal(Path.GetFileName(capture), record.AudioFileName);
        Assert.True(File.Exists(capture));
    }

    [Fact]
    public void RecoverInterrupted_ExpiredRecording_AddsNothing()
    {
        var (history, service, capture, pending) = LeaveInterruptedDictation();
        File.SetLastWriteTimeUtc(capture, DateTime.UtcNow.AddDays(-40));

        service.RecoverInterrupted(AppSettings.Default);
        service.ApplyRetention(AppSettings.Default);

        Assert.Empty(history.Records);
        Assert.False(File.Exists(pending));
        Assert.False(File.Exists(capture));
    }

    [Fact]
    public void ApplyRetention_DictationEndsWhileItRuns_KeepsItsRecording()
    {
        var history = new HistoryService(Path.Join(_audioDirectory, "history.json"), _audioDirectory);
        var racing = DispatchProxy.Create<IHistoryService, RacingHistory>();
        var service = new SessionAudioFileService(_audioDirectory, racing);
        var capture = service.SaveDictationCapture([1, 2, 3]);
        var pending = SessionAudioFileService.TryKeepPendingEntry(capture, FailedEntry("pending"), AppSettings.Default);
        Assert.NotNull(pending);
        // ReSharper disable once SuspiciousTypeConversion.Global -- DispatchProxy generates the type that inherits both at runtime.
        var proxy = (RacingHistory)racing;
        proxy.Inner = history;
        proxy.AfterRead = () =>
        {
            history.AddRecord(FailedEntry("finished") with { AudioFileName = Path.GetFileName(capture) });
            pending.Dispose();
        };

        service.ApplyRetention(AppSettings.Default);

        Assert.Single(history.Records);
        Assert.True(File.Exists(capture));
    }

    // Public for DispatchProxy, which derives from it.
    public class RacingHistory : DispatchProxy
    {
        public IHistoryService Inner { get; set; } = null!;
        public Action AfterRead { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(Inner, args);
            if (targetMethod.Name == nameof(IHistoryService.TryGetRecords))
                AfterRead();
            return result;
        }
    }

    private (HistoryService History, SessionAudioFileService Service, string Capture, string Pending)
        LeaveInterruptedDictation()
    {
        var history = new HistoryService(Path.Join(_audioDirectory, "history.json"), _audioDirectory);
        var service = new SessionAudioFileService(_audioDirectory, history);
        var capture = service.SaveDictationCapture([1, 2, 3]);
        var pending = capture + SessionAudioFileService.PendingEntrySuffix;
        File.WriteAllText(pending, JsonSerializer.Serialize(FailedEntry("interrupted")));
        return (history, service, capture, pending);
    }

    private static TranscriptionRecord FailedEntry(string id) => new()
    {
        Id = id, Timestamp = DateTime.UtcNow, RawText = "", FinalText = "",
        Status = TranscriptionRecordStatus.TranscriptionFailed,
    };

    [Fact]
    public void ApplyRetention_DamagedHistory_KeepsItsAudioAfterANewListIsSaved()
    {
        var old = SaveDamagedHistoryWithCapture();
        var history = new HistoryService(HistoryPath, _audioDirectory);
        history.PurgeOldRecords(TimeSpan.FromDays(90));
        new SessionAudioFileService(_audioDirectory, history).ApplyRetention(30);
        Assert.True(File.Exists(old));

        // The next start loads the empty list that replaced the damaged file.
        Assert.Equal("[]", File.ReadAllText(HistoryPath));
        new SessionAudioFileService(_audioDirectory, new HistoryService(HistoryPath, _audioDirectory)).ApplyRetention(30);

        Assert.True(File.Exists(old));
    }

    [Theory]
    [InlineData(HistoryRetentionMode.Forever, 0, 30, true)]
    [InlineData(HistoryRetentionMode.Duration, 90 * 24 * 60, 30, true)]
    [InlineData(HistoryRetentionMode.Duration, 24 * 60, 30, false)]
    [InlineData(HistoryRetentionMode.UntilAppCloses, 0, 30, false)]
    [InlineData(HistoryRetentionMode.Forever, 0, 1, false)]
    [InlineData(HistoryRetentionMode.Forever, 0, -1, false)]
    public void ApplyRetention_AudioOfMissingEntries_ExpiresWithTheRetentionSettings(
        HistoryRetentionMode mode, int historyMinutes, int recoveryDays, bool kept)
    {
        var damaged = SaveDamagedHistoryWithCapture();
        var history = new HistoryService(HistoryPath, _audioDirectory);
        history.PurgeOldRecords(TimeSpan.FromDays(90));
        var service = new SessionAudioFileService(_audioDirectory, history);
        var unsaved = service.SaveDictationCapture([2]);
        // Newer than the damaged copy, so only the mark can keep it.
        File.SetLastWriteTimeUtc(
            Assert.Single(Directory.GetFiles(_audioDirectory, "history.json.broken-*")), DateTime.UtcNow.AddDays(-2).AddSeconds(1));
        Assert.True(SessionAudioFileService.KeepUnsavedCapture(unsaved));
        File.SetLastWriteTimeUtc(unsaved, DateTime.UtcNow.AddDays(-2).AddMinutes(1));

        service.ApplyRetention(AppSettings.Default with
        {
            HistoryRetentionMode = mode,
            HistoryRetentionMinutes = historyMinutes,
            DictationRecoveryRetentionDays = recoveryDays,
        });

        Assert.Equal(kept, File.Exists(damaged));
        Assert.Equal(kept, File.Exists(unsaved));
    }

    [Theory]
    [InlineData(HistoryRetentionMode.Forever, 0, true)]
    [InlineData(HistoryRetentionMode.Duration, 90 * 24 * 60, true)]
    [InlineData(HistoryRetentionMode.Duration, 24 * 60, false)]
    [InlineData(HistoryRetentionMode.UntilAppCloses, 0, false)]
    public void ApplyRetention_UnreadableHistory_KeepsCapturesWithinTheHistoryRetention(
        HistoryRetentionMode mode, int historyMinutes, bool kept)
    {
        File.WriteAllText(HistoryPath, "[]");
        var service = new SessionAudioFileService(_audioDirectory, new HistoryService(HistoryPath, _audioDirectory));
        var path = service.SaveDictationCapture([1]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));

        using (new FileStream(HistoryPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            service.ApplyRetention(AppSettings.Default with
            {
                HistoryRetentionMode = mode, HistoryRetentionMinutes = historyMinutes,
            });
        }

        Assert.Equal(kept, File.Exists(path));
    }

    [Fact]
    public void ApplyRetention_DamagedCopy_DoesNotKeepLaterDiscardedCaptures_NorAnyOnceRemoved()
    {
        var old = SaveDamagedHistoryWithCapture();
        var history = new HistoryService(HistoryPath, _audioDirectory);
        history.PurgeOldRecords(TimeSpan.FromDays(90));
        var service = new SessionAudioFileService(_audioDirectory, history);
        var discarded = service.SaveDictationCapture([2]);
        File.SetLastWriteTimeUtc(discarded, DateTime.UtcNow.AddMinutes(1));

        service.ApplyRetention(AppSettings.Default);

        Assert.True(File.Exists(old));
        Assert.False(File.Exists(discarded));

        File.Delete(Assert.Single(Directory.GetFiles(_audioDirectory, "history.json.broken-*")));
        service.ApplyRetention(AppSettings.Default);

        Assert.False(File.Exists(old));
    }

    [Fact]
    public void ApplyRetention_SameDamageTwice_KeepsRecordingsMadeInBetween()
    {
        SaveDamagedHistoryWithCapture();
        new HistoryService(HistoryPath, _audioDirectory).PurgeOldRecords(TimeSpan.FromDays(90));
        File.SetLastWriteTimeUtc(
            Assert.Single(Directory.GetFiles(_audioDirectory, "history.json.broken-*")), DateTime.UtcNow.AddDays(-3));
        var between = SaveDamagedHistoryWithCapture();
        new HistoryService(HistoryPath, _audioDirectory).PurgeOldRecords(TimeSpan.FromDays(90));

        new SessionAudioFileService(_audioDirectory, new HistoryService(HistoryPath, _audioDirectory))
            .ApplyRetention(AppSettings.Default);

        Assert.True(File.Exists(between));
    }

    [Fact]
    public void ReadOnlyCapture_IsStillDeletedWithItsEntry()
    {
        var history = new HistoryService(HistoryPath, _audioDirectory);
        var path = new SessionAudioFileService(_audioDirectory, history).SaveDictationCapture([1]);
        Assert.True(SessionAudioFileService.KeepUnsavedCapture(path));
        history.AddRecord(new TranscriptionRecord
        {
            Id = "test", Timestamp = DateTime.UtcNow, RawText = "", FinalText = "", AudioFileName = Path.GetFileName(path),
        });

        history.ClearAll();

        Assert.False(File.Exists(path));
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public void KeepUnsavedCapture_NeedsNoNewDirectoryEntry()
    {
        var service = new SessionAudioFileService(_audioDirectory);
        var path = service.SaveDictationCapture([1]);
        var mode = File.GetUnixFileMode(_audioDirectory);
        // Like a full disk, a read-only folder refuses a rename or a marker file.
        File.SetUnixFileMode(_audioDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.True(SessionAudioFileService.KeepUnsavedCapture(path));
        }
        finally
        {
            File.SetUnixFileMode(_audioDirectory, mode);
        }

        new SessionAudioFileService(_audioDirectory, new HistoryService(HistoryPath)).ApplyRetention(AppSettings.Default);
        Assert.True(File.Exists(path));
    }

    private string HistoryPath => Path.Join(_audioDirectory, "history.json");

    private string SaveDamagedHistoryWithCapture()
    {
        var path = new SessionAudioFileService(_audioDirectory).SaveDictationCapture([1]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        File.WriteAllText(HistoryPath, "[{\"Id\":\"cut");
        return path;
    }

    [Fact]
    public void AudioPath_RejectsTraversalAndSymbolicLinks()
    {
        var service = new SessionAudioFileService(_audioDirectory);
        var path = service.SaveDictationCapture([1]);
        Assert.Null(service.GetAudioPath("../" + Path.GetFileName(path)));
        Assert.Null(service.GetAudioPath(path));
        File.CreateSymbolicLink(Path.Join(_audioDirectory, "dictation-link.wav"), path);
        Assert.False(service.HasAudio("dictation-link.wav"));
    }

    [Fact]
    public void ApplyRetention_Disabled_RemovesOnlyDictationWavs()
    {
        var service = new SessionAudioFileService(_audioDirectory);

        var dictationFile = Path.Join(
            _audioDirectory,
            $"dictation-{Guid.NewGuid():N}.wav"
        );
        var otherFile = Path.Join(
            _audioDirectory,
            $"recording-{Guid.NewGuid():N}.wav"
        );

        File.WriteAllText(dictationFile, "dictation");
        File.WriteAllText(otherFile, "other");

        service.ApplyRetention(-1);

        Assert.False(File.Exists(dictationFile));
        Assert.True(File.Exists(otherFile));
    }

    [Fact]
    public void SaveDictationCapture_Throws_WhenAudioDirectoryPathIsBlockedByAFile()
    {
        var blockingFile = Path.Join(_audioDirectory, "not-a-directory");
        File.WriteAllText(blockingFile, "blocked");
        var service = new SessionAudioFileService(Path.Join(blockingFile, "captures"));

        Assert.ThrowsAny<IOException>(() => service.SaveDictationCapture([1, 2, 3]));
    }
}
