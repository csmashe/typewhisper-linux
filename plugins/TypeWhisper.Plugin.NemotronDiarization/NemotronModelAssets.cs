using System.Security.Cryptography;
using TypeWhisper.Plugins.Shared.Net;

namespace TypeWhisper.Plugin.NemotronDiarization;

/// <summary>One model file, pinned to the size and SHA-256 it has at the pinned revision.</summary>
internal sealed record NemotronModelFile(string Name, long Size, string Sha256);

/// <summary>
///     The fp32 ONNX export of NVIDIA Nemotron 3 Diarization by onnx-community, pinned to one Hugging
///     Face revision. Each file gets its final name only after its size and SHA-256 matched.
/// </summary>
internal sealed class NemotronModelAssets(
    HttpClient http,
    string baseUrl,
    IReadOnlyList<NemotronModelFile> files,
    Func<string, long?>? availableBytes = null
)
{
    private const string Repository = "onnx-community/Nemotron-3-Diarization-ONNX";

    // A commit, not main: main can serve different bytes at the same URL.
    internal const string Revision = "353b6f8ad2cac3580e982d7fbdf0a010786b0406";
    internal const string ModelFileName = "model.onnx";
    private const string LockFileName = ".download.lock";
    internal const string DefaultBaseUrl = "https://huggingface.co/" + Repository + "/resolve/" + Revision + "/onnx";

    internal static IReadOnlyList<NemotronModelFile> DefaultFiles { get; } =
    [
        new(ModelFileName, 303_466, "12a7c98fc1ee6ec98ea728c7ffd9fcf6b245f3c9c1ea9f7c2a7cc47c023e3f9d"),
        new("model.onnx_data", 398_184_448, "c293d9b5930eb9f6172f095ced052c0d1bbdbeb2594a115497583ca209b1dbd6"),
    ];

    private const string SpaceDescription = "the Nemotron diarization model";

    internal long TotalBytes => files.Sum(file => file.Size);

    /// <summary>
    ///     Whether every file is present at its final name with its pinned size. A file only gets
    ///     that name after its hash matched, so the size check is enough here.
    /// </summary>
    internal bool IsReady(string directory) => files.All(file => IsPresent(directory, file));

    internal async Task DownloadAsync(string directory, IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        // Two app instances share this directory.
        await using var lease = await InterProcessFileLock
            .AcquireAsync(Path.Join(directory, LockFileName), ct)
            .ConfigureAwait(false);

        var missing = files.Where(file => !IsPresent(directory, file)).ToList();
        foreach (var path in missing.Select(file => Path.Join(directory, file.Name)).Where(File.Exists))
        {
            // A wrong-sized file at the final name is not ours to resume; the downloader's own
            // .partial file is, and its hash check decides whether the resumed bytes are kept.
            File.Delete(path);
        }

        DownloadSpace.EnsureAvailable(
            directory,
            missing.Sum(file => file.Size - PartialBytes(directory, file)),
            SpaceDescription,
            availableBytes
        );

        double total = TotalBytes;
        double completed = files.Except(missing).Sum(file => file.Size);
        progress?.Report(completed / total);
        foreach (var file in missing)
        {
            ct.ThrowIfCancellationRequested();
            var start = completed;
            await ResilientDownloader
                .DownloadToFileAsync(
                    http,
                    baseUrl + "/" + file.Name,
                    Path.Join(directory, file.Name),
                    approxTotalBytes: file.Size,
                    idleTimeout: TimeSpan.FromSeconds(60),
                    allowResume: true,
                    onBytesOnDisk: bytes =>
                    {
                        if (bytes > file.Size)
                        {
                            throw new InvalidDataException($"The downloaded {file.Name} is larger than expected.");
                        }

                        progress?.Report((start + bytes) / total);
                    },
                    verifyComplete: path => Verify(file, path),
                    ct,
                    new DownloadSpaceRequirement(SpaceDescription, 0, availableBytes)
                )
                .ConfigureAwait(false);
            completed += file.Size;
            progress?.Report(completed / total);
        }
    }

    /// <summary>Whether <paramref name="directory" /> holds anything besides the lock file.</summary>
    internal static bool HasFiles(string directory) =>
        Directory.Exists(directory)
        && Directory.EnumerateFileSystemEntries(directory).Any(entry => Path.GetFileName(entry) != LockFileName);

    /// <summary>
    ///     Deletes everything in <paramref name="directory" /> but the lock file, which must never be
    ///     unlinked. Returns false, deleting nothing, while another app instance downloads into it.
    /// </summary>
    internal static bool TryDelete(string directory)
    {
        using var lease = InterProcessFileLock.TryAcquire(Path.Join(directory, LockFileName));
        if (lease is null)
        {
            return false;
        }

        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            if (entry.Name == LockFileName)
            {
                continue;
            }

            if (entry is DirectoryInfo folder)
            {
                folder.Delete(recursive: true);
            }
            else
            {
                entry.Delete();
            }
        }

        return true;
    }

    private static bool IsPresent(string directory, NemotronModelFile file) =>
        new FileInfo(Path.Join(directory, file.Name)) is { Exists: true } info && info.Length == file.Size;

    private static long PartialBytes(string directory, NemotronModelFile file) =>
        new FileInfo(Path.Join(directory, file.Name + ".partial")) is { Exists: true } info
            ? Math.Min(info.Length, file.Size)
            : 0;

    private static void Verify(NemotronModelFile file, string path)
    {
        long length;
        string actual;
        using (var stream = File.OpenRead(path))
        {
            length = stream.Length;
            actual = Convert.ToHexString(SHA256.HashData(stream));
        }

        if (length == file.Size && string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        throw new InvalidDataException($"The downloaded {file.Name} does not match its expected checksum.");
    }
}
