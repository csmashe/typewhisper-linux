using System.Diagnostics;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     The recording in progress as a file, brought up to date every second, so that a crash loses
///     about a second of audio and quitting has little left to write. Saving renames this file, so a
///     recording is never both saved and recovered. A file that cannot be written ends this copy only;
///     the recording goes on in memory.
/// </summary>
internal sealed class RecorderPartialFile : IDisposable
{
    private const string Suffix = ".partial";
    private const int WritesPerDiskFlush = 10;
    private static readonly TimeSpan s_writeInterval = TimeSpan.FromSeconds(1);

    private readonly AudioRecordingService _audio;
    private readonly string _directory;
    private readonly string _path;
    private readonly Lock _sync = new();
    private readonly PeriodicTimer _timer = new(s_writeInterval);
    private readonly StreamingSampleRateConverter _converter = new(RecorderWavSegments.SampleRate);
    private AudioRecordingService.AudioCaptureSession? _capture;
    private FileStream? _file;
    private bool _directorySynced;
    private bool _failed;
    private int _nextChunk;
    private int _samples;
    private int _writesSinceDiskFlush;

    public RecorderPartialFile(AudioRecordingService audio, string directory)
    {
        _audio = audio;
        _directory = directory;
        _path = Path.Join(directory, $"recording-{Guid.NewGuid():N}.wav{Suffix}");
        // Off the audio callback, which must not wait for a disk.
        _ = Task.Run(WritePeriodicallyAsync);
    }

    public void BeginSegment(AudioRecordingService.AudioCaptureSession capture)
    {
        lock (_sync)
        {
            _capture = capture;
            _nextChunk = 0;
        }
    }

    /// <summary>Writes the rest of a stopped capture. Call before the next capture starts.</summary>
    public void EndSegment()
    {
        lock (_sync)
        {
            WriteNewAudioLocked(endOfSegment: true);
            _capture = null;
        }
    }

    /// <summary>
    ///     Turns the file into a saved recording. Null when it holds no audio or could not be written,
    ///     and the caller has to save the recording from memory.
    /// </summary>
    public (string FilePath, byte[] Wav)? TrySave()
    {
        lock (_sync)
        {
            if (_failed || _file is null || _samples == 0)
            {
                return null;
            }

            try
            {
                Finish(_file, _samples);
                var wav = new byte[_file.Length];
                _file.Position = 0;
                _file.ReadExactly(wav);
                return (CommitLocked(_file), wav);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                FailLocked(ex);
                return null;
            }
        }
    }

    /// <summary>
    ///     Writes the whole recording into the file and saves it, or returns null. A full disk then only
    ///     needs room for the part that is missing, and what does fit is there for the next start.
    /// </summary>
    public string? TrySave(byte[] wav)
    {
        lock (_sync)
        {
            try
            {
                _file ??= Create();
                _file.Position = 0;
                _file.Write(wav);
                _file.SetLength(wav.Length);
                return CommitLocked(_file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                FailLocked(ex);
                return null;
            }
        }
    }

    /// <summary>Removes the file, for a recording that was saved another way or has no audio.</summary>
    public void Delete()
    {
        try
        {
            Discard();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"[Recorder] Could not remove a partial recording: {ex.GetType().Name}");
        }

        Dispose();
    }

    /// <summary>Makes sure the next start finds nothing to recover, or throws and leaves the file as it is.</summary>
    public void Discard()
    {
        try
        {
            File.Delete(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In a read-only folder. The next start removes an empty file instead of recovering it.
            lock (_sync)
            {
                _file?.SetLength(0);
            }
        }
    }

    /// <summary>Closes the file but leaves it for the next start to recover.</summary>
    public void Dispose()
    {
        _timer.Dispose();
        lock (_sync)
        {
            _failed = true;
            CloseLocked();
        }
    }

    /// <summary>
    ///     Saves the partial files an earlier run left behind, oldest first. A file that cannot be
    ///     saved now stays for the next start.
    /// </summary>
    public static IReadOnlyList<RecoveredRecording> RecoverAll(string directory)
    {
        List<RecoveredRecording> recovered = [];
        try
        {
            if (!Directory.Exists(directory))
            {
                return recovered;
            }

            foreach (var path in Directory.GetFiles(directory, "recording-*.wav" + Suffix)
                         .OrderBy(File.GetLastWriteTimeUtc))
            {
                if (TryRecover(directory, path) is { } recording)
                {
                    recovered.Add(recording);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"[Recorder] Could not look for interrupted recordings: {ex.GetType().Name}");
        }

        return recovered;
    }

    internal static RecoveredRecording? TryRecover(string directory, string path)
    {
        try
        {
            var interruptedAt = File.GetLastWriteTime(path);
            // Throws while the recording still runs, in this instance or another.
            using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, bufferSize: 0);
            var samples = (int)Math.Clamp(
                (file.Length - RecorderWavSegments.HeaderSize) / 2, 0, RecorderWavSegments.MaximumSamples
            );
            if (samples == 0)
            {
                File.Delete(path);
                return null;
            }

            Finish(file, samples);
            // The list shows this time, and finishing the file has just changed it.
            File.SetLastWriteTime(path, interruptedAt);
            string filePath;
            try
            {
                filePath = RecorderFileNamer.CommitPartialFile(directory, interruptedAt, file);
            }
            catch (AtomicFileWriteIndeterminateCommitException ex)
            {
                // The recording has its final name; only a power loss could still undo that.
                Trace.WriteLine($"[Recorder] Could not sync the folder of a recovered recording: {ex.GetType().Name}");
                filePath = ex.PublishedPath;
            }

            return new RecoveredRecording(
                filePath,
                interruptedAt,
                TimeSpan.FromSeconds((double)samples / RecorderWavSegments.SampleRate)
            );
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"[Recorder] Left a partial recording in place: {ex.GetType().Name}");
            return null;
        }
    }

    // The sizes in the header are only known now; until then the file length tells how much there is.
    private static void Finish(FileStream file, int samples)
    {
        file.SetLength(RecorderWavSegments.HeaderSize + samples * 2L);
        file.Position = 0;
        file.Write(RecorderWavSegments.Header(samples));
    }

    private async Task WritePeriodicallyAsync()
    {
        while (await _timer.WaitForNextTickAsync().ConfigureAwait(false))
        {
            lock (_sync)
            {
                WriteNewAudioLocked(endOfSegment: false);
            }
        }
    }

    private void WriteNewAudioLocked(bool endOfSegment)
    {
        if (_failed || _capture is null)
        {
            return;
        }

        try
        {
            using var pcm = new MemoryStream();
            foreach (var chunk in _audio.ReadCapturedChunks(_capture, _nextChunk))
            {
                Append(pcm, _converter.Append(chunk, _capture.CaptureSampleRate));
                _nextChunk++;
            }

            if (endOfSegment)
            {
                Append(pcm, _converter.Complete());
            }

            if (pcm.Length == 0)
            {
                return;
            }

            _file ??= Create();
            _file.Write(pcm.GetBuffer().AsSpan(0, (int)pcm.Length));
            _samples += (int)pcm.Length / 2;
            // A crashed app needs no flush. This bounds the loss when the whole system goes down.
            if (++_writesSinceDiskFlush < WritesPerDiskFlush)
            {
                return;
            }

            _file.Flush(flushToDisk: true);
            _writesSinceDiskFlush = 0;
            SyncDirectoryLocked();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FailLocked(ex);
        }
    }

    // Without this, a power loss can remove the new file's name and with it all of its audio.
    private void SyncDirectoryLocked()
    {
        if (_directorySynced)
        {
            return;
        }

        try
        {
            AtomicFileWrite.FlushDirectoryToDisk(_directory);
            _directorySynced = true;
        }
        catch (IOException ex)
        {
            // The file itself is still good against a crash of the app. The next disk flush tries again.
            Trace.WriteLine($"[Recorder] Could not sync the folder of a partial recording: {ex.GetType().Name}");
        }
    }

    private void Append(MemoryStream pcm, float[] samples)
    {
        var room = RecorderWavSegments.MaximumSamples - _samples - (int)pcm.Length / 2;
        foreach (var sample in samples.AsSpan(0, Math.Min(samples.Length, room)))
        {
            var value = AudioRecordingService.ToPcm16(sample);
            pcm.WriteByte((byte)value);
            pcm.WriteByte((byte)(value >> 8));
        }
    }

    private FileStream Create()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            // Held while the recording runs: the lock tells another instance that this is not a
            // leftover, and the system releases it however this process ends.
            Share = FileShare.None,
            BufferSize = 0,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var file = new FileStream(_path, options);
        try
        {
            file.Write(RecorderWavSegments.Header(0));
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private string CommitLocked(FileStream file)
    {
        string filePath;
        try
        {
            filePath = RecorderFileNamer.CommitPartialFile(_directory, DateTime.Now, file);
        }
        catch (AtomicFileWriteIndeterminateCommitException ex)
        {
            filePath = ex.PublishedPath;
        }

        CloseLocked();
        return filePath;
    }

    private void FailLocked(Exception ex)
    {
        Trace.WriteLine($"[Recorder] Partial recording stopped, continuing in memory: {ex.GetType().Name}");
        // The file stays open and locked until the session ends, or another instance could recover it.
        _failed = true;
    }

    private void CloseLocked()
    {
        _file?.Dispose();
        _file = null;
    }
}

/// <summary>A recording that TypeWhisper was closed or crashed in the middle of.</summary>
internal sealed record RecoveredRecording(string FilePath, DateTime InterruptedAt, TimeSpan Duration);
