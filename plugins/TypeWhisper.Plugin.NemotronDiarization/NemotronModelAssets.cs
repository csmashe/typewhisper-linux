using System.Security.Cryptography;
using TypeWhisper.Plugins.Shared.Net;

namespace TypeWhisper.Plugin.NemotronDiarization;

/// <summary>One model file, pinned to the size and SHA-256 it has at the pinned revision.</summary>
internal sealed record NemotronModelFile(string Name, long Size, string Sha256);

/// <summary>
///     Downloads the fp32 ONNX export of NVIDIA Nemotron 3 Diarization by onnx-community and
///     publishes each file only after its hash matched.
/// </summary>
internal sealed class NemotronModelAssets(
    HttpClient http,
    string baseUrl,
    IReadOnlyList<NemotronModelFile> files,
    Func<string, long?>? availableBytes = null
)
{
    // A commit, not main: main can serve different bytes at the same URL.
    internal const string Revision = "353b6f8ad2cac3580e982d7fbdf0a010786b0406";
    internal const string ModelFileName = "model.onnx";
    internal const string DefaultBaseUrl =
        "https://huggingface.co/onnx-community/Nemotron-3-Diarization-ONNX/resolve/" + Revision + "/onnx";

    internal static IReadOnlyList<NemotronModelFile> DefaultFiles { get; } =
    [
        new(ModelFileName, 303_466, "12a7c98fc1ee6ec98ea728c7ffd9fcf6b245f3c9c1ea9f7c2a7cc47c023e3f9d"),
        new("model.onnx_data", 398_184_448, "c293d9b5930eb9f6172f095ced052c0d1bbdbeb2594a115497583ca209b1dbd6"),
    ];

    private const string SpaceDescription = "the Nemotron diarization model";

    internal long TotalBytes => files.Sum(file => file.Size);

    /// <summary>
    ///     Whether every file is present at its final name with its pinned size. A file only
    ///     gets that name after its hash matched, so the size check is enough here.
    /// </summary>
    internal bool IsReady(string directory) => files.All(file => IsPresent(directory, file));

    /// <summary>Whether any model file or partial download is on disk.</summary>
    internal static bool HasAny(string directory) =>
        Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any();

    internal async Task DownloadAsync(string directory, IProgress<double>? progress, CancellationToken ct)
    {
        await using var lease = await LockAsync(directory, ct).ConfigureAwait(false);
        Directory.CreateDirectory(directory);

        var missing = files.Where(file => !IsPresent(directory, file)).ToList();
        // ReSharper disable once ForeachCanBePartlyConvertedToQueryUsingAnotherGetEnumerator -- the loop deletes files; a LINQ projection would hide that side effect.
        foreach (var file in missing)
        {
            // A wrong-sized file at the final name is not ours to resume; the downloader's own
            // .partial file is, and its hash check decides whether the resumed bytes are kept.
            var path = Path.Join(directory, file.Name);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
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

    /// <summary>Deletes the model directory once no other app instance is downloading into it.</summary>
    internal static async Task RemoveAsync(string directory, CancellationToken ct)
    {
        await using var lease = await LockAsync(directory, ct).ConfigureAwait(false);
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // Two app instances share the directory. The lock sits beside it, not in it, so removing the
    // directory never unlinks a lock another instance holds or waits for.
    private static async Task<FileStream> LockAsync(string directory, CancellationToken ct)
    {
        var parent = Path.GetDirectoryName(directory)!;
        Directory.CreateDirectory(parent);
        return await InterProcessFileLock
            .AcquireAsync(Path.Join(parent, "." + Path.GetFileName(directory) + ".download.lock"), ct)
            .ConfigureAwait(false);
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
