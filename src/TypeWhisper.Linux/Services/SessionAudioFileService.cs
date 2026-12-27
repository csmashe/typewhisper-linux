using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Linux.Services;

/// <summary>Stores dictation captures and prunes expired or unreferenced recordings.</summary>
public sealed class SessionAudioFileService
{
    private const string DictationFilePattern = "dictation-*.wav";
    private readonly string _audioDirectory;
    private readonly IHistoryService? _history;

    public SessionAudioFileService(string audioDirectory, IHistoryService? history = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(audioDirectory);
        _audioDirectory = Path.GetFullPath(audioDirectory);
        _history = history;
    }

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
    ///     Like <see cref="SaveDictationCapture" />, but returns null when the capture cannot be
    ///     written (full disk, permissions) and removes any partial file.
    /// </summary>
    public string? TrySaveDictationCapture(byte[] wav, out Exception? failure)
    {
        var path = NewCapturePath();
        try
        {
            Directory.CreateDirectory(_audioDirectory);
            File.WriteAllBytes(path, wav);
            failure = null;
            return path;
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

            return null;
        }
    }

    private string NewCapturePath() => Path.Join(_audioDirectory, $"dictation-{Guid.NewGuid():N}.wav");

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

    /// <summary>
    ///     Applies the recovery limit, and gives captures whose entries were not loaded or saved the
    ///     same lifetime as History entries: they would have been deleted with those entries.
    /// </summary>
    public void ApplyRetention(AppSettings settings) =>
        ApplyRetention(
            settings.DictationRecoveryRetentionDays,
            settings.HistoryRetentionMode switch
            {
                HistoryRetentionMode.Duration => TimeSpan.FromMinutes(settings.HistoryRetentionMinutes),
                HistoryRetentionMode.UntilAppCloses => TimeSpan.Zero,
                _ => null,
            }
        );

    /// <summary>
    ///     Deletes captures older than <paramref name="days" />, plus any capture no history record
    ///     still points at. <c>-1</c> is the "keep nothing" sentinel and deletes every capture; any
    ///     other value is clamped to 1..365. An orphan whose entry may be in an unreadable or damaged
    ///     history file, or could not be saved, stays until it is older than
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

            var cutoff = DateTime.UtcNow.AddDays(-Math.Clamp(days, 1, 365));
            var entryCutoff = historyRetention is { } age ? DateTime.UtcNow - age : DateTime.MinValue;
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

            foreach (
                var file in Directory.GetFiles(
                    _audioDirectory,
                    DictationFilePattern
                )
            )
            {
                try
                {
                    var written = File.GetLastWriteTimeUtc(file);
                    var entryMayBeMissing = !canPruneOrphans || written <= damagedFileSetAside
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
