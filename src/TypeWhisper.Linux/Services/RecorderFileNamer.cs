using TypeWhisper.Core.Services;

namespace TypeWhisper.Linux.Services;

internal static class RecorderFileNamer
{
    private const int MaxPathAttempts = 1000;

    public static string CommitRecording(string directory, DateTime timestamp, byte[] wav)
    {
        return CommitRecording(directory, timestamp, wav, syncHooks: null);
    }

    internal static string CommitRecording(
        string directory,
        DateTime timestamp,
        byte[] wav,
        Action<string> syncDirectory
    )
    {
        return CommitRecording(
            directory,
            timestamp,
            wav,
            new AtomicFileWrite.SyncHooks((_, _) => { }, syncDirectory)
        );
    }

    private static string CommitRecording(
        string directory,
        DateTime timestamp,
        byte[] wav,
        AtomicFileWrite.SyncHooks? syncHooks
    )
    {
        return Commit(
            directory,
            timestamp,
            wavPath => AtomicFileWrite.WriteAllBytesCreateNew(
                wavPath,
                wav,
                attemptHardLink: true,
                syncHooks: syncHooks
            )
        );
    }

    /// <summary>Gives a complete, still open WAV file in <paramref name="directory" /> its recording name.</summary>
    public static string CommitPartialFile(string directory, DateTime timestamp, FileStream partial)
    {
        return Commit(directory, timestamp, wavPath => AtomicFileWrite.MoveCreateNew(partial, wavPath));
    }

    private static string Commit(string directory, DateTime timestamp, Action<string> publish)
    {
        var baseStem = $"recording-{timestamp:yyyy-MM-dd-HHmmss}";

        for (var attempt = 0; attempt < MaxPathAttempts; attempt++)
        {
            var stem = attempt == 0 ? baseStem : $"{baseStem} ({attempt})";
            var wavPath = Path.Join(directory, stem + ".wav");
            var transcriptPath = Path.Join(directory, stem + ".txt");
            if (PathIsOccupied(wavPath) || PathIsOccupied(transcriptPath))
            {
                continue;
            }

            try
            {
                publish(wavPath);
                return wavPath;
            }
            catch (IOException ex)
                when (ex is not AtomicFileWriteIndeterminateCommitException
                      && PathIsOccupied(wavPath))
            {
                // Another actor claimed the WAV candidate after the fast-path check.
            }
        }

        throw new IOException(
            $"Could not create a unique recorder WAV for '{baseStem}.wav' "
            + $"after {MaxPathAttempts} attempts."
        );
    }

    private static bool PathIsOccupied(string path)
    {
        return File.Exists(path) || Directory.Exists(path);
    }
}
