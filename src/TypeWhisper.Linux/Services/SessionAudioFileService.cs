using System.Diagnostics;
using System.IO.Enumeration;
using System.Text.Json;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Stores dictation captures, recovers those of interrupted dictations, and prunes expired or
///     unreferenced recordings.
/// </summary>
public sealed class SessionAudioFileService
{
    private const string DictationFilePattern = "dictation-*.wav";
    internal const string PendingEntrySuffix = ".pending";

    private readonly string _audioDirectory;
    private readonly IHistoryService? _history;

    public SessionAudioFileService(string audioDirectory, IHistoryService? history = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(audioDirectory);
        _audioDirectory = Path.GetFullPath(audioDirectory);
        _history = history;
    }

    /// <summary>Whether a file in the recordings folder is the pending entry of a dictation.</summary>
    internal static bool IsPendingEntry(string fileName) =>
        FileSystemName.MatchesSimpleExpression(DictationFilePattern + PendingEntrySuffix, fileName, ignoreCase: false);

    public string SaveDictationCapture(byte[] wav)
    {
        Directory.CreateDirectory(_audioDirectory);
        var path = NewCapturePath();
        File.WriteAllBytes(path, wav);
        return path;
    }

    /// <summary>Removes the capture of a cancelled dictation.</summary>
    public static void DeleteCapture(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Retention removes the unreferenced capture later.
        }
    }

    /// <summary>
    ///     Like <see cref="SaveDictationCapture" /> for a path from <see cref="NewCapturePath" />, but
    ///     returns false when the capture cannot be written (full disk, permissions) and removes any
    ///     partial file.
    /// </summary>
    public bool TrySaveDictationCapture(string path, byte[] wav, out Exception? failure)
    {
        try
        {
            Directory.CreateDirectory(_audioDirectory);
            File.WriteAllBytes(path, wav);
            failure = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failure = ex;
            try
            {
                File.Delete(path);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // Retention removes an unreferenced partial capture later.
            }

            return false;
        }
    }

    public string NewCapturePath() => Path.Join(_audioDirectory, $"dictation-{Guid.NewGuid():N}.wav");

    /// <summary>
    ///     Stores the entry History should get when the app stops before the dictation ends, in a file
    ///     beside its capture. Call it before writing the capture, or a stop in between loses the
    ///     recording. Disposing the result removes the file. Null when the settings keep nothing for
    ///     recovery or the file cannot be written.
    /// </summary>
    public static IDisposable? TryKeepPendingEntry(string capturePath, TranscriptionRecord entry, AppSettings settings)
    {
        if (!RecoversInterrupted(settings))
            return null;

        FileStream? file = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(capturePath)!);
            // Held open while the dictation runs: the lock tells another instance that it is not a
            // leftover, and the system releases it however this process ends.
            file = new FileStream(capturePath + PendingEntrySuffix, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(JsonSerializer.SerializeToUtf8Bytes(entry));
            file.Flush();
            return new PendingEntry(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"[Dictation] Could not store the pending entry: {ex.GetType().Name}");
            if (file is not null)
                new PendingEntry(file).Dispose();
            return null;
        }
    }

    /// <summary>
    ///     Adds the pending entries an earlier run left behind to History. Entries stay on disk for
    ///     the next start when History cannot be read or written.
    /// </summary>
    public void RecoverInterrupted(AppSettings settings)
    {
        try
        {
            if (_history is null || !RecoversInterrupted(settings) || !Directory.Exists(_audioDirectory)
                || !_history.TryGetRecords(out var records))
                return;

            var saved = records.Select(record => record.AudioFileName).ToHashSet(StringComparer.Ordinal);
            var cutoff = RetentionCutoff(settings.DictationRecoveryRetentionDays);
            foreach (var path in Directory.GetFiles(_audioDirectory, DictationFilePattern + PendingEntrySuffix))
                RecoverLeftover(path, saved, cutoff);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Could not look for interrupted dictations: {ex.GetType().Name}");
        }
    }

    private void RecoverLeftover(string path, HashSet<string?> saved, DateTime cutoff)
    {
        try
        {
            // Throws for a dictation that is still running, in this instance or another.
            using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var capture = Path.GetFileName(path)[..^PendingEntrySuffix.Length];
            // The app can stop before saving the capture, or between saving the entry and removing this file.
            if (GetAudioPath(capture) is { } audio && File.GetLastWriteTimeUtc(audio) >= cutoff
                && !saved.Contains(capture) && ReadEntry(file) is { } entry)
                _history?.AddRecord(entry with { AudioFileName = capture });
            File.Delete(path);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Left a pending entry in place: {ex.GetType().Name}");
        }
    }

    private static TranscriptionRecord? ReadEntry(FileStream file)
    {
        try
        {
            return JsonSerializer.Deserialize<TranscriptionRecord>(file);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static DateTime RetentionCutoff(int days) => DateTime.UtcNow.AddDays(-Math.Clamp(days, 1, 365));

    // An entry added while one of these applies would not outlive the next start or have audio to retry.
    private static bool RecoversInterrupted(AppSettings settings) =>
        settings.SaveToHistoryEnabled
        && settings.HistoryRetentionMode != HistoryRetentionMode.UntilAppCloses
        && settings.DictationRecoveryRetentionDays != -1;

    private sealed class PendingEntry(FileStream file) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                File.Delete(file.Name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"[Dictation] Could not remove the pending entry: {ex.GetType().Name}");
            }

            file.Dispose();
        }
    }

    /// <summary>
    ///     Marks a capture whose History entry could not be saved, so <see cref="ApplyRetention(AppSettings)" />
    ///     does not take it for a discarded one. The mark is read-only permission, because a full disk can
    ///     refuse a rename or a marker file. Returns whether the mark was set.
    /// </summary>
    public static bool KeepUnsavedCapture(string path)
    {
        try
        {
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
            return IsUnsavedCapture(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsUnsavedCapture(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0;

    public string? GetAudioPath(string? audioFileName)
    {
        if (string.IsNullOrWhiteSpace(audioFileName) || Path.GetFileName(audioFileName) != audioFileName)
        {
            return null;
        }

        var path = Path.Join(_audioDirectory, audioFileName);
        try
        {
            return File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 ? path : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool HasAudio(string? audioFileName)
    {
        return GetAudioPath(audioFileName) is not null;
    }

    private void DeletePendingEntries()
    {
        try
        {
            if (!Directory.Exists(_audioDirectory))
                return;

            foreach (var file in Directory.GetFiles(_audioDirectory, DictationFilePattern + PendingEntrySuffix))
                File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"[Dictation] Could not remove pending entries: {ex.GetType().Name}");
        }
    }

    /// <summary>
    ///     Applies the recovery limit, and gives captures whose entries were not loaded or saved the
    ///     same lifetime as History entries: they would have been deleted with those entries.
    /// </summary>
    public void ApplyRetention(AppSettings settings)
    {
        if (!RecoversInterrupted(settings))
            DeletePendingEntries();

        ApplyRetention(
            settings.DictationRecoveryRetentionDays,
            settings.HistoryRetentionMode switch
            {
                HistoryRetentionMode.Duration => TimeSpan.FromMinutes(settings.HistoryRetentionMinutes),
                HistoryRetentionMode.UntilAppCloses => TimeSpan.Zero,
                _ => null,
            }
        );
    }

    /// <summary>
    ///     Deletes captures older than <paramref name="days" />, plus any capture no history record
    ///     still points at. <c>-1</c> is the "keep nothing" sentinel and deletes every capture; any
    ///     other value is clamped to 1..365. An orphan whose entry is pending, may be in an unreadable
    ///     or damaged history file, or could not be saved, stays until it is older than
    ///     <paramref name="historyRetention" />, where <c>null</c> sets no further limit.
    /// </summary>
    public void ApplyRetention(int days, TimeSpan? historyRetention = null)
    {
        try
        {
            if (!Directory.Exists(_audioDirectory))
            {
                return;
            }

            var cutoff = RetentionCutoff(days);
            var entryCutoff = historyRetention is { } age ? DateTime.UtcNow - age : DateTime.MinValue;
            // Read before History: a dictation ending in between saves its entry before removing its
            // pending entry, so one of the two still protects the capture.
            var captures = Directory.GetFiles(_audioDirectory, DictationFilePattern)
                .Select(file => (Path: file, IsPending: File.Exists(file + PendingEntrySuffix)))
                .ToList();
            var canPruneOrphans = false;
            DateTime? damagedFileSetAside = null;
            var referenced = new HashSet<string?>(StringComparer.Ordinal);
            if (_history is not null)
            {
                canPruneOrphans = _history.TryGetRecords(out var records);
                var problem = _history.FileProblem;
                canPruneOrphans &= problem is not { IsUnreadable: true };
                damagedFileSetAside = problem?.SetAsideUtc;
                foreach (var record in records)
                    referenced.Add(record.AudioFileName);
            }

            foreach (var (file, isPending) in captures)
            {
                try
                {
                    var written = File.GetLastWriteTimeUtc(file);
                    var entryMayBeMissing = isPending || !canPruneOrphans || written <= damagedFileSetAside
                                            || IsUnsavedCapture(file);
                    if (days == -1 || written < cutoff
                        || (!referenced.Contains(Path.GetFileName(file)) && !(entryMayBeMissing && written > entryCutoff)))
                        File.Delete(file);
                }
                catch
                {
                    /* best effort */
                }
            }
        }
        catch
        {
            /* best effort */
        }
    }
}
