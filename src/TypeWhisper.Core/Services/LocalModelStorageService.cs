using System.Diagnostics;
using System.Globalization;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services;

/// <summary>
/// Manages custom storage for large local model assets.
/// </summary>
public sealed class LocalModelStorageService
{
    // Large on-disk assets each local-model plugin keeps under its PluginData folder.
    // Small per-plugin settings.json stays in AppData and is intentionally not migrated,
    // so an unplugged custom-storage drive can never lose plugin configuration.
    internal static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> s_pluginAssetEntries =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["com.typewhisper.whisper-cpp"] = ["Models", "Runtimes"],
            ["com.typewhisper.sherpa-onnx"] = ["Models", "Runtimes"],
            ["com.typewhisper.gigaam"] = ["Models"],
            ["com.typewhisper.cohere-transcribe"] = ["Models", "Runtimes"],
            ["com.typewhisper.gemma-local"] = ["Models"],
            ["com.typewhisper.parakeet-ctc"] = ["model"],
            ["com.typewhisper.supertonic-tts"] = ["Models"],
            ["com.typewhisper.nemotron-diarization"] = ["Models"],
            ["com.typewhisper.granite-speech"] =
            [
                "python",
                "hf-cache",
                ".setup-complete",
                "python-embed.zip",
                "get-pip.py",
            ],
        };

    // The dictionary boosting model's record of its verified files. The plugin rewrites it, so two good
    // copies can differ; the one beside the target's files is kept.
    private const string VerifiedAssetsFileName = "verified-assets.json";

    private const string RuntimesFolderName = "Runtimes";

    /// <summary>Where the downloads of one storage location are.</summary>
    /// <param name="Models">The app's own models.</param>
    /// <param name="PluginData">One folder per plugin.</param>
    /// <param name="CudaRuntime">The CUDA libraries the engines share, kept beside <paramref name="PluginData" />.</param>
    private sealed record StorageLayout(string Models, string PluginData, string CudaRuntime);

    private readonly ISettingsService _settings;
    private readonly Action? _unloadActiveModels;
    // ReSharper disable once ReplaceWithFieldKeyword -- assigned in the constructor, where the `field` keyword is inaccessible.
    private readonly string _defaultModelStoragePath;
    private readonly string _defaultPluginDataPath;

    public LocalModelStorageService(
        ISettingsService settings,
        Action? unloadActiveModels = null,
        string? defaultModelStoragePath = null,
        string? defaultPluginDataPath = null)
    {
        _settings = settings;
        _unloadActiveModels = unloadActiveModels;
        _defaultModelStoragePath = defaultModelStoragePath ?? TypeWhisperEnvironment.ModelsPath;
        _defaultPluginDataPath = defaultPluginDataPath ?? TypeWhisperEnvironment.PluginDataPath;
    }

    // Test seam: a link that fails stands in for a target on another drive.
    internal Func<string, string, bool> TryHardLink { get; init; } = AtomicFileWrite.TryHardLink;

    public string ResolvedModelStoragePath =>
        LocalModelStoragePaths.ResolveModelStoragePath(_settings.Current, _defaultModelStoragePath);

    /// <summary>Whether downloads are kept outside the default folder.</summary>
    public bool IsUsingCustomPath => !PathsEqual(ResolvedModelStoragePath, _defaultModelStoragePath);

    private StorageLayout DefaultLayout =>
        new(
            _defaultModelStoragePath,
            _defaultPluginDataPath,
            Path.Join(Path.GetDirectoryName(Path.GetFullPath(_defaultPluginDataPath)), RuntimesFolderName, "cuda"));

    private static StorageLayout CustomLayout(string root) =>
        new(
            root,
            Path.Join(root, LocalModelStoragePaths.PluginDataFolderName),
            Path.Join(root, RuntimesFolderName, "cuda"));

    /// <summary>
    /// Resolves and validates the active local model storage path.
    /// </summary>
    public static string ResolveAvailableModelStoragePath(AppSettings settings)
    {
        var root = LocalModelStoragePaths.ResolveModelStoragePath(settings);
        if (AppSettings.NormalizeLocalModelStoragePath(settings.LocalModelStoragePath) is null)
        {
            Directory.CreateDirectory(root);
            return root;
        }

        EnsureExistingWritableCustomRoot(root);
        return root;
    }

    /// <summary>
    /// Resolves and validates the active plugin asset directory.
    /// </summary>
    public static string ResolveAvailablePluginAssetDirectory(
        AppSettings? settings,
        string pluginId,
        string? defaultPluginDataPath = null
    )
    {
        var directory =
            LocalModelStoragePaths.ResolvePluginAssetDirectory(settings, pluginId, defaultPluginDataPath);
        if (settings is null
            || AppSettings.NormalizeLocalModelStoragePath(settings.LocalModelStoragePath) is null)
        {
            Directory.CreateDirectory(directory);
            return directory;
        }

        ResolveAvailableModelStoragePath(settings);
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>
    /// Moves the downloaded models and runtimes to the target path and makes it the active storage
    /// path. The default folder clears the custom path.
    /// </summary>
    /// <returns>The files and folders that stayed in the old location.</returns>
    public Task<IReadOnlyList<string>> MoveDownloadsAndUsePathAsync(string targetPath, CancellationToken ct = default) =>
        MoveDownloadsAndUsePathAsync(targetPath, UnloadActiveModelsAsync, ct);

    internal async Task<IReadOnlyList<string>> MoveDownloadsAndUsePathAsync(
        string targetPath,
        Func<Task> beforeMove,
        CancellationToken ct)
    {
        var targetRoot = PrepareWritableTarget(targetPath);
        var sourceRoot = ResolvedModelStoragePath;
        var stayed = await RestoreDefaultLayoutAsync(beforeMove);
        if (PathsEqual(sourceRoot, targetRoot))
        {
            return stayed;
        }

        var source = IsUsingCustomPath ? CustomLayout(sourceRoot) : DefaultLayout;

        // A target inside a folder being moved would be copied into itself.
        var nestedIn = new[] { source.PluginData, source.Models, source.CudaRuntime }.FirstOrDefault(folder =>
            PathsEqual(targetRoot, folder) || IsNestedUnder(targetRoot, folder));
        if (nestedIn is not null)
        {
            throw new LocalModelStorageUnavailableException(
                LocalModelStorageUnavailableReason.NestedUnderCurrentFolder,
                targetRoot,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Target model storage folder '{0}' must not be, or be inside, the current folder '{1}'.",
                    targetRoot,
                    nestedIn),
                currentPath: nestedIn);
        }

        return PathsEqual(targetRoot, _defaultModelStoragePath)
            ? await MoveAsync(source, DefaultLayout, null, keepTargetFiles: false, beforeMove, ct).ConfigureAwait(false)
            : [.. stayed, .. await MoveAsync(source, CustomLayout(targetRoot), targetRoot, keepTargetFiles: false, beforeMove, ct)
                .ConfigureAwait(false)];
    }

    /// <summary>
    /// Picking the default folder used to save it as a custom one, which put the plugins' downloads
    /// inside it, where Reset lost them. Moves such downloads back to where the default looks.
    /// </summary>
    /// <returns>The files and folders that stayed.</returns>
    public Task<IReadOnlyList<string>> RestoreDefaultLayoutAsync() =>
        RestoreDefaultLayoutAsync(UnloadActiveModelsAsync);

    private async Task<IReadOnlyList<string>> RestoreDefaultLayoutAsync(Func<Task> beforeMove)
    {
        if (IsUsingCustomPath)
        {
            return [];
        }

        var source = CustomLayout(_defaultModelStoragePath);
        if (Directory.Exists(source.PluginData) || Directory.Exists(source.CudaRuntime))
        {
            return await MoveAsync(source, DefaultLayout, null, keepTargetFiles: true, beforeMove, CancellationToken.None)
                .ConfigureAwait(false);
        }

        if (_settings.Current.LocalModelStoragePath is not null)
        {
            ResetToDefault();
        }

        return [];
    }

    private Task UnloadActiveModelsAsync()
    {
        _unloadActiveModels?.Invoke();
        return Task.CompletedTask;
    }

    private async Task<IReadOnlyList<string>> MoveAsync(
        StorageLayout source,
        StorageLayout target,
        string? newStoragePath,
        bool keepTargetFiles,
        Func<Task> beforeMove,
        CancellationToken ct)
    {
        await beforeMove().ConfigureAwait(false);

        var migrated = new MigratedTargets();
        var entries = await Task.Run(() =>
        {
            var found = FindDownloads(source, target);
            foreach (var (from, to) in found)
            {
                CopyEntry(from, to, keepTargetFiles, migrated, ct);
            }

            return found;
        }, ct).ConfigureAwait(false);

        _settings.Update(current => current with { LocalModelStoragePath = newStoragePath });

        // Settings already point at the target, so this cleanup is best-effort: a failure or
        // interruption wastes disk space, never data — hence CancellationToken.None after the commit.
        return await Task.Run(
            () =>
            {
                foreach (var (from, to) in entries)
                {
                    TryCleanUp(() => DeleteMigratedEntry(from, to, migrated));
                }

                return entries.Select(entry => entry.Source).Where(HoldsData).ToArray();
            },
            CancellationToken.None).ConfigureAwait(false);
    }

    private List<(string Source, string Target)> FindDownloads(StorageLayout source, StorageLayout target)
    {
        var entries = new List<(string Source, string Target)>();
        if (!PathsEqual(source.Models, target.Models))
        {
            entries.AddRange(
                EntriesIn(source.Models)
                    .Where(entry => entry.Name is not (LocalModelStoragePaths.PluginDataFolderName or RuntimesFolderName))
                    .Select(entry => (entry.Path, Path.Join(target.Models, entry.Name))));
        }

        if (PathsEqual(source.PluginData, _defaultPluginDataPath))
        {
            // Plugin settings, secrets and user data are in the same folders and stay.
            entries.AddRange(
                s_pluginAssetEntries.SelectMany(plugin => plugin.Value.Select(name => (
                    Path.Join(source.PluginData, plugin.Key, name),
                    Path.Join(target.PluginData, plugin.Key, name)))));
        }
        else
        {
            // A custom location holds nothing but downloads.
            entries.AddRange(
                EntriesIn(source.PluginData)
                    .Select(entry => (entry.Path, Path.Join(target.PluginData, entry.Name))));
        }

        entries.Add((source.CudaRuntime, target.CudaRuntime));
        return entries;
    }

    private static IEnumerable<(string Path, string Name)> EntriesIn(string directory) =>
        Directory.Exists(directory)
            ? Directory.EnumerateFileSystemEntries(directory).Select(path => (path, Path.GetFileName(path)))
            : [];

    // Lock files stay and are empty.
    private static bool HoldsData(string path)
    {
        try
        {
            return Directory.Exists(path)
                ? new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Any(file => file.Length > 0)
                : new FileInfo(path) is { Exists: true, Length: > 0 };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Resets local model storage to the default app data path.
    /// </summary>
    public void ResetToDefault() =>
        _settings.Update(current => current with { LocalModelStoragePath = null });

    private static string PrepareWritableTarget(string targetPath)
    {
        var normalized = AppSettings.NormalizeLocalModelStoragePath(targetPath)
            ?? throw new ArgumentException("A model storage path is required.", nameof(targetPath));

        var fullPath = Path.GetFullPath(normalized);
        Directory.CreateDirectory(fullPath);

        EnsureWritable(fullPath);

        return fullPath;
    }

    private static void EnsureExistingWritableCustomRoot(string fullPath)
    {
        if (!Directory.Exists(fullPath))
        {
            throw new LocalModelStorageUnavailableException(
                LocalModelStorageUnavailableReason.DoesNotExist,
                fullPath,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Model storage folder does not exist: {0}",
                    fullPath));
        }

        EnsureWritable(fullPath);
    }

    private static void EnsureWritable(string fullPath)
    {
        var probePath = Path.Join(fullPath, $".typewhisper-write-test-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(probePath, "");
            File.Delete(probePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LocalModelStorageUnavailableException(
                LocalModelStorageUnavailableReason.NotWritable,
                fullPath,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Model storage folder is not writable: {0}",
                    fullPath),
                innerException: ex);
        }
    }

    /// <summary>
    ///     The targets this run copied itself, stamped with the size and modification time they had
    ///     immediately after the copy. Deletion is gated on this rather than on any inference from
    ///     the target's contents — equal size is not proof of equal bytes, and a wrong guess costs
    ///     the user the only remaining copy of a multi-gigabyte model. Hashing instead would roughly
    ///     double migration I/O and still be a time-of-check race; a replacement moves the timestamp.
    /// </summary>
    private sealed class MigratedTargets
    {
        private readonly Dictionary<string, (Stamp Source, Stamp Target)> _written = new(StringComparer.Ordinal);

        public void Record(Stamp? source, string target)
        {
            // Unstattable right after writing it: leave it unrecorded so cleanup keeps
            // the source rather than deleting against an unverifiable copy.
            if (source is { } copied && StampOf(target) is { } written)
            {
                _written[target] = (copied, written);
            }
        }

        /// <summary>Also false when the source was replaced since: the target is then a copy of something else.</summary>
        public bool AreUnchanged(string source, string target) =>
            _written.TryGetValue(target, out var written)
            && StampOf(source) == written.Source
            && StampOf(target) == written.Target;

        public static Stamp? StampOf(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? new Stamp(info.Length, info.LastWriteTimeUtc) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        public readonly record struct Stamp(long Length, DateTime LastWriteUtc);
    }

    // Files land at target only via an atomic same-directory rename, so a crash or I/O error
    // mid-copy never leaves a partial file visible there.
    private void CopyEntry(
        string source,
        string target,
        bool keepTargetFiles,
        MigratedTargets migrated,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (Directory.Exists(source))
        {
            Directory.CreateDirectory(target);
            foreach (var child in Directory.EnumerateFileSystemEntries(source))
            {
                CopyEntry(
                    child,
                    Path.Join(target, SafeLeafName(Path.GetFileName(child), nameof(child))),
                    keepTargetFiles,
                    migrated,
                    ct);
            }

            return;
        }

        // Another process may hold a lock file; the new location gets its own.
        if (!File.Exists(source) || source.EndsWith(".lock", StringComparison.Ordinal))
            return;

        if (File.Exists(target))
        {
            // Something already occupies the name. A size mismatch is definitely not our copy, so
            // fail rather than migrate onto an unrelated file. A size match may be a resumed
            // migration's own output but is not proven to be, so the target is deliberately NOT
            // recorded — costing disk rather than risking the source.
            if (!keepTargetFiles
                && Path.GetFileName(target) != VerifiedAssetsFileName
                && !FileLengthsMatch(source, target))
            {
                throw new IOException(string.Format(
                    CultureInfo.InvariantCulture,
                    "Cannot migrate '{0}': a different file already exists at '{1}'.",
                    source,
                    target));
            }

            return;
        }

        var targetDir = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(targetDir);

        var sourceStamp = MigratedTargets.StampOf(source);

        // On the same drive a second name needs no space. A link would only name the link again.
        if (new FileInfo(source).LinkTarget is null && TryHardLink(source, target))
        {
            migrated.Record(sourceStamp, target);
            return;
        }

        var stagingTarget = Path.Join(
            targetDir,
            $".{Path.GetFileName(target)}.tw-migrate-{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(source, stagingTarget);
            using (var copy = File.OpenHandle(stagingTarget))
            {
                RandomAccess.FlushToDisk(copy);
            }

            if (!FileLengthsMatch(source, stagingTarget))
            {
                throw new IOException(string.Format(
                    CultureInfo.InvariantCulture,
                    "The copy of '{0}' is incomplete.",
                    source));
            }

            File.Move(stagingTarget, target);
            migrated.Record(sourceStamp, target);
        }
        catch
        {
            try
            {
                File.Delete(stagingTarget);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // best-effort staging cleanup
            }

            throw;
        }
    }


    // Deletes source only once its copy is confirmed at target. Runs only after the settings
    // commit, so a failure wastes disk space but cannot make the active model root incomplete.
    private static void DeleteMigratedEntry(string source, string target, MigratedTargets migrated)
    {
        if (Directory.Exists(source))
        {
            foreach (var child in Directory.EnumerateFileSystemEntries(source))
            {
                DeleteMigratedEntry(
                    child,
                    Path.Join(target, SafeLeafName(Path.GetFileName(child), nameof(child))),
                    migrated);
            }

            TryDeleteDirectoryIfEmpty(source);
            return;
        }

        // Provenance, not resemblance: only a target this run wrote is known to be the source's
        // copy, and both must still carry the size and timestamp they had then — a file swapped
        // out on either side between the copy and this cleanup pass spares the source.
        if (!File.Exists(source) || !migrated.AreUnchanged(source, target))
        {
            return;
        }

        TryDeleteFile(source);
    }

    // The per-entry delete helpers swallow their own I/O failures, but the directory walks
    // around them do not — and cleanup runs after the settings commit, so an unreadable
    // source directory must not surface as a failed migration.
    private static void TryCleanUp(Action cleanUp)
    {
        try
        {
            cleanUp();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning(
                "Model storage migration cleanup failed: {0}",
                ex.Message);
        }
    }

    private static bool FileLengthsMatch(string source, string target)
    {
        try
        {
            return new FileInfo(source).Length == new FileInfo(target).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning(
                "Could not delete migrated source file '{0}': {1}",
                path,
                ex.Message);
        }
    }

    private static string SafeLeafName(string value, string parameterName)
    {
        var safeName = Path.GetFileName(value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(safeName) || safeName is "." or "..")
            throw new InvalidOperationException($"Invalid path segment for {parameterName}.");

        return safeName;
    }

    private static void TryDeleteDirectoryIfEmpty(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                Directory.Delete(path);
        }
        catch (IOException ex)
        {
            Trace.TraceWarning(
                "Could not delete empty model storage directory '{0}': {1}",
                path,
                ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            Trace.TraceWarning(
                "Could not delete empty model storage directory '{0}': {1}",
                path,
                ex.Message);
        }
    }

    // Linux filesystems are case-sensitive, so compare paths ordinally (not OrdinalIgnoreCase
    // as on Windows) — otherwise distinct directories like Models/ and models/ would be
    // treated as the same root and migration would be skipped.
    private static bool PathsEqual(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.Ordinal);

    // True when child is strictly nested under ancestor. Ordinal comparison matches
    // PathsEqual: Linux filesystems are case-sensitive, so distinct casings are
    // distinct paths.
    private static bool IsNestedUnder(string child, string ancestor)
    {
        var ancestorFull = Path.GetFullPath(ancestor)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var childFull = Path.GetFullPath(child)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        return childFull.Length > ancestorFull.Length
            && childFull.StartsWith(ancestorFull + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
