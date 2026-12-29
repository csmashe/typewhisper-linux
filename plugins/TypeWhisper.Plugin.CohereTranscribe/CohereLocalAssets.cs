using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using TypeWhisper.Plugins.Shared.Net;

namespace TypeWhisper.Plugin.CohereTranscribe;

internal sealed record CohereModelPaths(string Weights, string VadModel, string LanguageIdModel);

/// <summary>
///     Downloads the pinned model files and CrispASR runtimes into the plugin's asset folder. A model file gets its
///     final name only after its SHA-256 matched; a runtime folder appears only after its archive matched and was
///     unpacked completely.
/// </summary>
internal sealed class CohereLocalAssets(
    string assetRoot,
    HttpClient http,
    Func<string, long?>? availableBytes = null
)
{
    private const string RuntimeManifestName = ".typewhisper-runtime.json";
    private const string AuxiliaryLock = "auxiliary";
    // The CUDA build's largest file, libggml-cuda.so, is 261 MB; the whole build unpacks to 366 MB.
    private const long MaximumEntryBytes = 1L << 30;
    private const long MaximumExtractedBytes = 2L << 30;
    private static readonly TimeSpan s_idleTimeout = TimeSpan.FromSeconds(60);

    private string ModelsRoot => Path.Join(assetRoot, "Models");
    private string RuntimesRoot => Path.Join(assetRoot, "Runtimes", "CrispASR");

    /// <summary>CrispASR's own download cache. The plugin passes every model path, so it stays empty in practice.</summary>
    internal string CacheDirectory => Path.Join(RuntimesRoot, "cache");

    internal CohereModelPaths GetModelPaths(string modelId)
    {
        var model = CohereModelCatalog.Resolve(modelId);
        var auxiliary = Path.Join(ModelsRoot, "auxiliary");
        return new CohereModelPaths(
            Path.Join(ModelsRoot, model.Id, model.Weights.FileName),
            Path.Join(auxiliary, CohereModelCatalog.VadModel.FileName),
            Path.Join(auxiliary, CohereModelCatalog.LanguageIdModel.FileName)
        );
    }

    internal bool IsModelInstalled(string modelId) =>
        ModelTargets(modelId).All(target => HasExpectedSize(target.Path, target.Artifact.Size));

    internal long ModelBytes(string modelId) => ModelTargets(modelId).Sum(target => target.Artifact.Size);

    /// <summary>Bytes still to download for the model, counting kept partial downloads.</summary>
    private long RemainingModelBytes(string modelId) =>
        ModelTargets(modelId).Sum(target => RemainingBytes(target.Artifact, target.Path));

    internal async Task EnsureModelAsync(string modelId, Action<long>? onBytes, CancellationToken ct)
    {
        var model = CohereModelCatalog.Resolve(modelId);
        var targets = ModelTargets(modelId);
        var directory = Path.GetDirectoryName(targets[0].Path)!;
        Directory.CreateDirectory(directory);
        // Two app instances share the asset folder. The lock is per model, so another one can be deleted meanwhile.
        await using var lease = await LockAsync(modelId, ct).ConfigureAwait(false);

        DownloadSpace.EnsureAvailable(directory, RemainingModelBytes(modelId), model.DisplayName, availableBytes);
        long completed = 0;
        foreach (var (artifact, path) in targets)
        {
            await using var shared = artifact == model.Weights
                ? null
                : await LockAsync(AuxiliaryLock, ct).ConfigureAwait(false);
            if (!HasExpectedSize(path, artifact.Size))
            {
                var before = completed;
                await DownloadVerifiedAsync(artifact, path, bytes => onBytes?.Invoke(before + bytes), ct)
                    .ConfigureAwait(false);
            }

            completed += artifact.Size;
            onBytes?.Invoke(completed);
        }
    }

    /// <summary>
    ///     Deletes the model's weights. The shared 03-2026 VAD and language-ID files go with the last 03-2026 model.
    /// </summary>
    internal async Task DeleteModelAsync(string modelId, CancellationToken ct)
    {
        var model = CohereModelCatalog.Resolve(modelId);
        if (!Directory.Exists(ModelsRoot))
            return;

        // Waits out a download of the same files by another app instance.
        await using var lease = await LockAsync(modelId, ct).ConfigureAwait(false);
        var directory = Path.GetDirectoryName(GetModelPaths(modelId).Weights)!;
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);

        // Checked before the lock too: a download that holds it already has its model folder.
        if (!model.UsesAuxiliaryModels || AuxiliaryModelsInUse())
            return;

        await using var shared = await LockAsync(AuxiliaryLock, ct).ConfigureAwait(false);
        var auxiliary = Path.GetDirectoryName(GetModelPaths(modelId).VadModel)!;
        if (!AuxiliaryModelsInUse() && Directory.Exists(auxiliary))
            Directory.Delete(auxiliary, recursive: true);
    }

    private bool AuxiliaryModelsInUse() =>
        CohereModelCatalog.All.Any(model => model.UsesAuxiliaryModels
                                            && Directory.Exists(Path.GetDirectoryName(GetModelPaths(model.Id).Weights)));

    /// <summary>Locks one model's files, or with <see cref="AuxiliaryLock" /> those the 03-2026 models share.</summary>
    private Task<FileStream> LockAsync(string name, CancellationToken ct) =>
        InterProcessFileLock.AcquireAsync(Path.Join(ModelsRoot, $".{name}.download.lock"), ct);

    internal bool IsRuntimeInstalled(RuntimePackage package) =>
        FindExecutable(RuntimeDirectory(package), package) is not null;

    internal string GetExecutablePath(RuntimePackage package) =>
        FindExecutable(RuntimeDirectory(package), package)
        ?? throw new FileNotFoundException($"The CrispASR {package.Id} runtime is not installed.");

    internal async Task EnsureRuntimeAsync(RuntimePackage package, Action<long>? onBytes, CancellationToken ct)
    {
        if (IsRuntimeInstalled(package))
            return;

        var directory = RuntimeDirectory(package);
        var parent = Path.GetDirectoryName(directory)!;
        Directory.CreateDirectory(parent);
        await using var lease = await InterProcessFileLock
            .AcquireAsync(Path.Join(parent, $".{package.Id}.lock"), ct)
            .ConfigureAwait(false);
        if (IsRuntimeInstalled(package))
            return;

        foreach (var abandoned in Directory.EnumerateDirectories(parent, $".{package.Id}.*.staging"))
            TryDeleteDirectory(abandoned);

        var archive = ArchivePath(package);
        var description = $"the CrispASR {package.Id} runtime";
        // The unpacked runtime takes about three times its archive.
        DownloadSpace.EnsureAvailable(parent, RemainingBytes(package.Archive, archive) + 3 * package.Archive.Size,
            description, availableBytes);
        if (!HasExpectedSize(archive, package.Archive.Size))
            await DownloadVerifiedAsync(package.Archive, archive, onBytes, ct).ConfigureAwait(false);

        await InstallRuntimeAsync(package, archive, ct).ConfigureAwait(false);
        File.Delete(archive);
        onBytes?.Invoke(package.Archive.Size);
    }

    /// <summary>Unpacks a verified archive and publishes the runtime folder in one rename.</summary>
    internal async Task InstallRuntimeAsync(RuntimePackage package, string archive, CancellationToken ct)
    {
        var directory = RuntimeDirectory(package);
        var parent = Path.GetDirectoryName(directory)!;
        var staging = Path.Join(parent, $".{package.Id}.{Guid.NewGuid():N}.staging");
        try
        {
            await ExtractTarGzAsync(archive, staging, ct).ConfigureAwait(false);
            if (FindExecutableUnchecked(staging) is null)
                throw new InvalidDataException($"The CrispASR {package.Id} archive has no crispasr executable.");

            await WriteRuntimeManifestAsync(staging, package, ct).ConfigureAwait(false);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
            Directory.Move(staging, directory);
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    /// <summary>Deletes the CrispASR CUDA build; the next CUDA load installs it again.</summary>
    internal async Task DeleteRuntimeAsync(RuntimePackage package, CancellationToken ct)
    {
        var directory = RuntimeDirectory(package);
        var parent = Path.GetDirectoryName(directory)!;
        if (!Directory.Exists(parent))
            return;

        await using var lease = await InterProcessFileLock
            .AcquireAsync(Path.Join(parent, $".{package.Id}.lock"), ct)
            .ConfigureAwait(false);
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
        if (File.Exists(ArchivePath(package)))
            File.Delete(ArchivePath(package));
    }

    /// <summary>
    ///     Unpacks a .tar.gz into a new folder. Only plain files and folders inside it are accepted: a link, a path
    ///     that leaves the folder or an oversized entry rejects the archive. Archive modes are not trusted: files are
    ///     owner-only, executable only if marked so.
    /// </summary>
    internal static async Task ExtractTarGzAsync(string archivePath, string destination, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("The CrispASR runtime is unpacked on Linux only.");

        var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);
        long total = 0;
        await using var file = File.OpenRead(archivePath);
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
        await using var reader = new TarReader(gzip);
        while (await reader.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false) is { } entry)
        {
            var target = Path.GetFullPath(Path.Join(root, entry.Name));
            if (!(target + Path.DirectorySeparatorChar).StartsWith(root, StringComparison.Ordinal))
                throw new InvalidDataException($"The archive entry {entry.Name} leaves the runtime folder.");

            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(target);
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile:
                    if (entry.Length > MaximumEntryBytes || (total += entry.Length) > MaximumExtractedBytes)
                        throw new InvalidDataException("The CrispASR runtime archive is larger than expected.");

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    if ((entry.Mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                        mode |= UnixFileMode.UserExecute;
                    await using (var output = new FileStream(target, new FileStreamOptions
                                 {
                                     Mode = FileMode.CreateNew,
                                     Access = FileAccess.Write,
                                     Share = FileShare.None,
                                     Options = FileOptions.Asynchronous,
                                     UnixCreateMode = mode,
                                 }))
                    {
                        if (entry.DataStream is { } data)
                            await data.CopyToAsync(output, ct).ConfigureAwait(false);
                        if (output.Length != entry.Length)
                            throw new InvalidDataException($"The archive entry {entry.Name} is incomplete.");
                    }

                    File.SetUnixFileMode(target, mode);
                    break;
                case TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes:
                    break;
                default:
                    throw new InvalidDataException(
                        $"The archive entry {entry.Name} is a {entry.EntryType}, which a runtime never needs.");
            }
        }
    }

    private (RemoteArtifact Artifact, string Path)[] ModelTargets(string modelId)
    {
        var model = CohereModelCatalog.Resolve(modelId);
        var paths = GetModelPaths(modelId);
        return model.UsesAuxiliaryModels
            ?
            [
                (model.Weights, paths.Weights),
                (CohereModelCatalog.VadModel, paths.VadModel),
                (CohereModelCatalog.LanguageIdModel, paths.LanguageIdModel),
            ]
            : [(model.Weights, paths.Weights)];
    }

    private string RuntimeDirectory(RuntimePackage package) =>
        Path.Join(RuntimesRoot, CrispAsrRuntimeCatalog.Version, package.Id);

    private string ArchivePath(RuntimePackage package) =>
        Path.Join(RuntimesRoot, CrispAsrRuntimeCatalog.Version, package.Archive.FileName);

    private async Task DownloadVerifiedAsync(
        RemoteArtifact artifact,
        string path,
        Action<long>? onBytes,
        CancellationToken ct
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // A wrong-sized file at the final name is not ours to resume; the downloader's .partial file is.
        if (File.Exists(path))
            File.Delete(path);

        await ResilientDownloader.DownloadToFileAsync(
                http,
                artifact.Url,
                path,
                approxTotalBytes: artifact.Size,
                idleTimeout: s_idleTimeout,
                allowResume: true,
                onBytesOnDisk: bytes =>
                {
                    if (bytes > artifact.Size)
                        throw new InvalidDataException($"The downloaded {artifact.FileName} is larger than expected.");
                    onBytes?.Invoke(bytes);
                },
                verifyComplete: downloaded => Verify(artifact, downloaded),
                ct,
                new DownloadSpaceRequirement(artifact.FileName, 0, availableBytes))
            .ConfigureAwait(false);
    }

    internal static void Verify(RemoteArtifact artifact, string path)
    {
        long length;
        string actual;
        using (var stream = File.OpenRead(path))
        {
            length = stream.Length;
            actual = Convert.ToHexStringLower(SHA256.HashData(stream));
        }

        if (length != artifact.Size || !string.Equals(actual, artifact.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The downloaded {artifact.FileName} does not match its expected checksum.");
    }

    private static async Task WriteRuntimeManifestAsync(string directory, RuntimePackage package, CancellationToken ct)
    {
        var files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(file => new RuntimeFile(Path.GetRelativePath(directory, file), new FileInfo(file).Length))
            .ToList();
        await File.WriteAllTextAsync(Path.Join(directory, RuntimeManifestName),
            JsonSerializer.Serialize(new RuntimeManifest(package.Archive.Sha256, files)), ct).ConfigureAwait(false);
    }

    /// <summary>The executable of a completely unpacked runtime that came from this package's archive, or null.</summary>
    private static string? FindExecutable(string directory, RuntimePackage package)
    {
        try
        {
            var manifestPath = Path.Join(directory, RuntimeManifestName);
            if (!File.Exists(manifestPath) || new FileInfo(manifestPath).Length > 1_048_576)
                return null;

            var manifest = JsonSerializer.Deserialize<RuntimeManifest>(File.ReadAllText(manifestPath));
            if (manifest is not { Files.Count: > 0 }
                || !string.Equals(manifest.ArchiveSha256, package.Archive.Sha256, StringComparison.OrdinalIgnoreCase)
                // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract -- a hand-edited manifest can hold null entries.
                || manifest.Files.Any(file => file is null || !HasExpectedSize(Path.Join(directory, file.Path), file.Size)))
                return null;

            return FindExecutableUnchecked(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string? FindExecutableUnchecked(string directory) =>
        Directory.EnumerateFiles(directory, "crispasr", SearchOption.AllDirectories).FirstOrDefault();

    private static bool HasExpectedSize(string path, long size) =>
        new FileInfo(path) is { Exists: true } info && info.Length == size;

    private static long RemainingBytes(RemoteArtifact artifact, string path)
    {
        if (HasExpectedSize(path, artifact.Size))
            return 0;
        var partial = new FileInfo(path + ".partial");
        return partial.Exists ? Math.Max(0, artifact.Size - partial.Length) : artifact.Size;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the next install, which removes abandoned staging folders first.
        }
    }

    private sealed record RuntimeFile(string Path, long Size);

    private sealed record RuntimeManifest(string ArchiveSha256, IReadOnlyList<RuntimeFile> Files);
}
