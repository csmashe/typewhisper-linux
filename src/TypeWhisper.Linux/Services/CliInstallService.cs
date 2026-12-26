using System.Diagnostics;
using TypeWhisper.Core;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.ManagedArtifacts;
using TypeWhisper.PluginSDK.Processes;

namespace TypeWhisper.Linux.Services;

public sealed record CliInstallState(
    bool BundledCliAvailable,
    bool Installed,
    string? BundledPath,
    string InstallPath,
    string LauncherPath,
    bool LauncherDirectoryInPath
)
{
    internal string StatusKey { get; init; } = "General.CliStatusNotInstalled";
    internal object?[] StatusArgs { get; init; } = [];

    // Formatted when read, so a kept state follows a live language switch without a new probe.
    public string StatusText => Loc.Instance.GetString(StatusKey, StatusArgs);

    // The launcher classification GetState already computed, so Install can reuse it for its
    // pre-copy foreign-entry check instead of re-reading the launcher file. Internal: an
    // implementation detail, not part of the public state contract.
    internal CliInstallService.LauncherEntryClassification LauncherEntry { get; init; }
    internal bool BinaryOwned { get; init; }
}

public sealed record CliExample(string LabelKey, string Command);

public sealed class CliInstallService
{
    private const string CliFileName = "typewhisper-cli";
    private const UnixFileMode CliExecutableMode =
        UnixFileMode.UserRead
        | UnixFileMode.UserWrite
        | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead
        | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead
        | UnixFileMode.OtherExecute;

    private static readonly TimeSpan s_verificationTimeout = TimeSpan.FromSeconds(10);

    // Old install name, kept only so RemoveLegacyLauncher can find and retire it.
    private const string LegacyCliFileName = "typewhisper";
    private const string LauncherShebang = "#!/usr/bin/env sh";
    private const string LauncherOwnershipMarker = "# Installed by TypeWhisper";
    private const UnixFileMode CompletionFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private readonly Func<string?> _bundledPathProvider;
    private readonly Func<string> _installDirectoryProvider;
    private readonly Func<string> _launcherDirectoryProvider;
    private readonly Func<string, UnixFileMode> _unixFileModeReader;
    private readonly Func<string, CliVerificationResult> _verificationRunner;
    private readonly Func<IReadOnlyList<CliCompletionTarget>> _completionTargetsProvider;
    private readonly Func<string, string, string?> _completionScriptReader;
    private readonly ManagedFileTransaction _managedFiles;

    public CliInstallService(IProcessRunner processRunner)
        : this(
            FindBundledCliPath,
            DefaultInstallDirectory,
            DefaultLauncherDirectory,
            path => RunCliVerification(processRunner, path, s_verificationTimeout),
            ReadUnixFileMode,
            ManagedFileTransaction.DefaultStateRoot,
            DefaultCompletionTargets,
            (path, shell) => ReadCompletionScript(processRunner, path, shell)
        ) { }

    internal CliInstallService(
        Func<string?> bundledPathProvider,
        Func<string> installDirectoryProvider,
        Func<string> launcherDirectoryProvider,
        Func<string, CliVerificationResult>? verificationRunner = null,
        Func<string, UnixFileMode>? unixFileModeReader = null,
        string? managedArtifactStateRoot = null,
        // Tests that don't pass targets install no completions, so they never touch the real home.
        Func<IReadOnlyList<CliCompletionTarget>>? completionTargetsProvider = null,
        Func<string, string, string?>? completionScriptReader = null
    )
    {
        _bundledPathProvider = bundledPathProvider;
        _installDirectoryProvider = installDirectoryProvider;
        _launcherDirectoryProvider = launcherDirectoryProvider;
        _verificationRunner = verificationRunner ?? RunCliVerification;
        _unixFileModeReader = unixFileModeReader ?? ReadUnixFileMode;
        _completionTargetsProvider = completionTargetsProvider ?? (() => []);
        _completionScriptReader = completionScriptReader ?? ((_, _) => null);
        _managedFiles = new ManagedFileTransaction(
            managedArtifactStateRoot ?? TestStateRoot(installDirectoryProvider())
        );
    }

    // Only reached from tests, which install into a temp tree and want the manifest to live
    // beside it rather than in the real per-user state directory.
    private static string TestStateRoot(string installDirectory)
    {
        var full = Path.GetFullPath(installDirectory);
        return Path.Join(Path.GetDirectoryName(full) ?? full, "managed-artifacts-test");
    }

    public CliInstallState GetState()
    {
        var installDirectory = _installDirectoryProvider();
        var launcherDirectory = _launcherDirectoryProvider();
        var installPath = Path.Join(installDirectory, CliFileName);
        var launcherPath = Path.Join(launcherDirectory, CliFileName);
        var bundledPath = _bundledPathProvider();
        var launcherEntry = ClassifyLauncherEntry(launcherPath, installPath);
        var binaryOwned = ClassifyBinaryEntry(installPath, launcherPath, bundledPath);

        return CreateState(
            bundledPath,
            installPath,
            launcherPath,
            launcherDirectory,
            launcherEntry,
            binaryOwned
        );
    }

    public CliInstallState Install()
    {
        var state = GetState();
        if (state.BundledPath is null)
        {
            return state;
        }

        var launcherDirectory =
            Path.GetDirectoryName(state.LauncherPath)
            ?? throw new InvalidOperationException("Missing CLI launcher directory.");
        // Reuse the classification GetState already computed — nothing has touched the launcher
        // between GetState and here, so re-reading it would only repeat the same file probe.
        var launcherEntry = state.LauncherEntry;
        if (launcherEntry == LauncherEntryClassification.Foreign)
        {
            return CreateState(
                state.BundledPath,
                state.InstallPath,
                state.LauncherPath,
                launcherDirectory,
                launcherEntry,
                state.BinaryOwned
            );
        }

        var installDirectory =
            Path.GetDirectoryName(state.InstallPath)
            ?? throw new InvalidOperationException("Missing CLI install directory.");

        var bundledBytes = File.ReadAllBytes(state.BundledPath);
        var binaryResult = _managedFiles
            .InstallAsync(BuildBinarySpec(state.InstallPath, state.LauncherPath, bundledBytes))
            .GetAwaiter()
            .GetResult();
        if (!binaryResult.OwnsDestination)
        {
            return CreateState(
                state.BundledPath,
                state.InstallPath,
                state.LauncherPath,
                launcherDirectory,
                launcherEntry,
                binaryOwned: false
            );
        }

        var launcherResult = _managedFiles
            .InstallAsync(BuildLauncherSpec(state.LauncherPath, state.InstallPath))
            .GetAwaiter()
            .GetResult();
        if (!launcherResult.OwnsDestination)
        {
            return CreateState(
                state.BundledPath,
                state.InstallPath,
                state.LauncherPath,
                launcherDirectory,
                LauncherEntryClassification.Foreign,
                binaryOwned: true
            );
        }

        RemoveLegacyLauncher(launcherDirectory, installDirectory);
        InstallCompletions(state.InstallPath);

        return GetState();
    }

    // Best effort: tab completion is a convenience, so a failure here never fails the install.
    // The scripts come from the CLI just installed, so they always match its commands.
    private void InstallCompletions(string installPath)
    {
        foreach (var target in _completionTargetsProvider())
        {
            try
            {
                var script = _completionScriptReader(installPath, target.Shell);
                if (script is null)
                {
                    continue;
                }

                _managedFiles.InstallAsync(BuildCompletionSpec(target, script)).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.WriteLine(
                    $"[CliInstallService] could not install {target.Shell} completion {target.Path}: {ex.Message}"
                );
            }
        }
    }

    private static ManagedFileSpec BuildCompletionSpec(CliCompletionTarget target, string script)
    {
        // Every script the CLI generates carries this line, so a file the user wrote is never replaced.
        var marker =
            $"# TypeWhisper CLI completion for {target.Shell}. Generated by: {CliFileName} completions {target.Shell}";
        return new ManagedFileSpec
        {
            ArtifactId = $"cli-completion-{target.Shell}",
            DestinationPath = target.Path,
            DesiredBytes = ManagedFileSpec.Utf8(script),
            CreateMode = CompletionFileMode,
            OwnershipProbe = bytes => System.Text.Encoding.UTF8.GetString(bytes.Span)
                .Contains(marker, StringComparison.Ordinal),
        };
    }

    // zsh has no per-user completion directory, so the Settings hint tells zsh users how to load it.
    private static IReadOnlyList<CliCompletionTarget> DefaultCompletionTargets()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dataHome = AbsoluteOr(
            Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
            Path.Join(home, ".local", "share")
        );
        var configHome = AbsoluteOr(
            Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"),
            Path.Join(home, ".config")
        );
        // BASH_COMPLETION_USER_DIR may list several directories; the first is searched first.
        var bashDirectory = AbsoluteOr(
            Environment.GetEnvironmentVariable("BASH_COMPLETION_USER_DIR")?.Split(':')[0],
            Path.Join(dataHome, "bash-completion")
        );
        return
        [
            new CliCompletionTarget("bash", Path.Join(bashDirectory, "completions", CliFileName)),
            new CliCompletionTarget("fish", Path.Join(configHome, "fish", "completions", CliFileName + ".fish")),
        ];
    }

    // Relative values are invalid and ignored, as the XDG spec says.
    private static string AbsoluteOr(string? value, string fallback)
    {
        return string.IsNullOrWhiteSpace(value) || !Path.IsPathRooted(value) ? fallback : value;
    }

    internal static string? ReadCompletionScript(IProcessRunner processRunner, string path, string shell)
    {
        var result = processRunner.RunProbe(
            new ProcessCommand(path, ["completions", shell]),
            new ProcessOneShotOptions(Timeout: s_verificationTimeout)
        );
        return result is { Status: ProcessRunStatus.Exited, ExitCode: 0 }
            && !string.IsNullOrWhiteSpace(result.StandardOutputText)
            ? result.StandardOutputText
            : null;
    }

    public static IReadOnlyList<CliExample> BuildCliExamples()
    {
        return
        [
            new CliExample("General.CliExampleToken", "export TYPEWHISPER_API_TOKEN=\"paste-token-here\""),
            new CliExample("General.CliExampleHelp", "typewhisper-cli --help"),
            new CliExample("General.CliExampleStatus", "typewhisper-cli status"),
            new CliExample("General.CliExampleTranscribe", "typewhisper-cli transcribe recording.wav"),
            new CliExample("General.CliExampleLanguage", "typewhisper-cli transcribe recording.wav --language de"),
            new CliExample("General.CliExampleJson", "typewhisper-cli transcribe recording.wav --json"),
            new CliExample("General.CliExampleClipboardWayland", "typewhisper-cli transcribe recording.wav | wl-copy"),
            new CliExample("General.CliExampleClipboardX11", "typewhisper-cli transcribe recording.wav | xclip -selection clipboard"),
            new CliExample("General.CliExampleLast", "typewhisper-cli last"),
            new CliExample("General.CliExampleHistory", "typewhisper-cli history --limit 20"),
            new CliExample("General.CliExampleModels", "typewhisper-cli models"),
        ];
    }

    public static IReadOnlyList<string> BuildCurlExamples(int port)
    {
        return
        [
            "export TYPEWHISPER_API_TOKEN=\"paste-token-here\"",
            $"curl -H \"Authorization: Bearer $TYPEWHISPER_API_TOKEN\" http://localhost:{port}/v1/status",
            $"curl -H \"Authorization: Bearer $TYPEWHISPER_API_TOKEN\" http://localhost:{port}/v1/models",
            $"curl -H \"Authorization: Bearer $TYPEWHISPER_API_TOKEN\" -X POST http://localhost:{port}/v1/transcribe -F \"file=@recording.wav\"",
            $"curl -H \"Authorization: Bearer $TYPEWHISPER_API_TOKEN\" -X POST http://localhost:{port}/v1/dictation/start",
            $"curl -H \"Authorization: Bearer $TYPEWHISPER_API_TOKEN\" -X POST http://localhost:{port}/v1/dictation/stop",
        ];
    }

    private void VerifyCliIdentityAndVersion(string path)
    {
        var result = _verificationRunner(path);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"CLI verification failed with exit code {result.ExitCode}: {result.StandardError.Trim()}"
            );
        }

        var expected = $"{CliFileName} {AppVersion.Display}";
        var actual = result.StandardOutput.TrimEnd('\r', '\n');
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"CLI verification returned '{actual}'; expected '{expected}'."
            );
        }
    }

    private static CliVerificationResult RunCliVerification(string path)
    {
        return RunCliVerification(new ProcessRunner(), path, s_verificationTimeout);
    }

    // Parameterized so tests can use a short deadline instead of the production one.
    internal static CliVerificationResult RunCliVerification(string path, TimeSpan timeout)
    {
        return RunCliVerification(new ProcessRunner(), path, timeout);
    }

    private static CliVerificationResult RunCliVerification(
        IProcessRunner processRunner,
        string path,
        TimeSpan timeout
    )
    {
        // One deadline covering process exit and both reads: a grandchild inheriting the
        // redirected pipes would otherwise keep the drain blocked long after the CLI exited.
        var result = processRunner.RunProbe(
            new ProcessCommand(path, ["--version"]),
            new ProcessOneShotOptions(Timeout: timeout)
        );
        // ReSharper disable once ConvertIfStatementToSwitchStatement -- guard chain reads
        // better than a switch here.
        if (result.Status == ProcessRunStatus.StartFailed)
        {
            throw new InvalidOperationException(
                result.StartError ?? "Could not start CLI verification."
            );
        }

        if (result.Status == ProcessRunStatus.TimedOut)
        {
            throw new TimeoutException(
                $"CLI verification did not complete within {timeout.TotalSeconds:0} seconds."
            );
        }

        return new CliVerificationResult(
            result.ExitCode ?? -1,
            result.StandardOutputText,
            result.StandardErrorText
        );
    }

    // Earlier versions installed as "typewhisper", shadowing the desktop app's own command.
    // Renaming leaves that launcher behind, so delete it here — but only when it's provably
    // ours; e.g. the desktop app's own symlink at this name is foreign and left untouched.
    private void RemoveLegacyLauncher(string launcherDirectory, string installDirectory)
    {
        var legacyLauncherPath = Path.Join(launcherDirectory, LegacyCliFileName);
        var legacyInstallPath = Path.Join(installDirectory, LegacyCliFileName);
        try
        {
            _managedFiles
                .RemoveAsync(BuildLegacyLauncherSpec(legacyLauncherPath, legacyInstallPath))
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(
                $"[CliInstallService] could not remove legacy launcher {legacyLauncherPath}: {ex.Message}"
            );
        }
    }

    private static string BuildLauncherScript(string installPath)
    {
        return $"{LauncherShebang}\n{LauncherOwnershipMarker}\n{BuildLauncherExecLine(installPath)}";
    }

    private static string BuildLegacyLauncherScript(string installPath)
    {
        return $"{LauncherShebang}\n{BuildLauncherExecLine(installPath)}";
    }

    private static string BuildLauncherExecLine(string installPath)
    {
        return $"exec \"{installPath}\" \"$@\"";
    }

    private static string DefaultInstallDirectory()
    {
        return Path.Join(TypeWhisperEnvironment.BasePath, "Cli");
    }

    private static string DefaultLauncherDirectory()
    {
        // ~/.local/bin is the XDG-recommended per-user bin dir. Most distros
        // add it to PATH via /etc/profile.d or ~/.profile; if it's not there
        // yet the status text tells the user to add it.
        return Path.Join(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local",
            "bin"
        );
    }

    private static string? FindBundledCliPath()
    {
        return FindBundledCliPath(
            AppContext.BaseDirectory,
            FindDevelopmentSourceDirectory(AppContext.BaseDirectory)
        );
    }

    // The output directory sits at varying depths under src/ (bin/<Config>/net10.0,
    // plus optional RID and publish segments), so walk up until the directory holding
    // the CLI project appears instead of counting a fixed number of parents.
    internal static string? FindDevelopmentSourceDirectory(string baseDirectory)
    {
        var current = new DirectoryInfo(Path.GetFullPath(baseDirectory));
        for (var depth = 0; current is not null && depth < 8; depth++)
        {
            if (Directory.Exists(Path.Join(current.FullName, "TypeWhisper.Cli")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return null;
    }

    // Parameterized only so tests can probe isolated package and source trees.
    // A null sourceDirectory (packaged installs run outside any source tree)
    // limits discovery to the packaged Cli/ candidate.
    internal static string? FindBundledCliPath(string baseDirectory, string? sourceDirectory)
    {
        // For local development, prepare the CLI with:
        // dotnet publish src/TypeWhisper.Cli/TypeWhisper.Cli.csproj -c Debug -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false
        var candidates = new List<string> { Path.Join(baseDirectory, "Cli", CliFileName) };
        // ReSharper disable once InvertIf -- inverting would duplicate the trailing return.
        if (sourceDirectory is not null)
        {
            candidates.Add(
                Path.Join(
                    sourceDirectory,
                    "TypeWhisper.Cli",
                    "bin",
                    "Debug",
                    "net10.0",
                    "linux-x64",
                    "publish",
                    CliFileName
                )
            );
            candidates.Add(
                Path.Join(
                    sourceDirectory,
                    "TypeWhisper.Cli",
                    "bin",
                    "Release",
                    "net10.0",
                    "linux-x64",
                    "publish",
                    CliFileName
                )
            );
        }

        return candidates.Select(Path.GetFullPath).FirstOrDefault(IsCliAppHost);
    }

    private static bool IsCliAppHost(string path)
    {
        // A single-file publish never has the managed assembly beside the apphost;
        // every framework-dependent layout does. Rejecting the sibling keeps the
        // single-file installer from staging an apphost whose DLLs stay behind.
        // path already ends in the CliFileName segment, so path + ".dll" names the
        // sibling managed assembly a single-file publish never leaves behind.
        return FileExistsWithExactName(path) && !File.Exists(path + ".dll");
    }

    private static CliInstallState CreateState(
        string? bundledPath,
        string installPath,
        string launcherPath,
        string launcherDirectory,
        LauncherEntryClassification launcherEntry,
        bool binaryOwned
    )
    {
        var installed = launcherEntry == LauncherEntryClassification.Owned && binaryOwned;
        var inPath = IsDirectoryInPath(launcherDirectory);

        (string Key, object?[] Args) status = launcherEntry == LauncherEntryClassification.Foreign
            ? ("General.CliStatusForeignEntry", [launcherPath])
            : FileExistsWithExactName(installPath) && !binaryOwned
                ? ("General.CliStatusForeignEntry", [installPath])
            : installed
                ? inPath
                    ? ("General.CliStatusInstalled", [launcherPath])
                    : ("General.CliStatusInstalledNotInPath", [launcherPath, launcherDirectory])
                : bundledPath is null
                    ? ("General.CliStatusBinaryMissing", [])
                    : ("General.CliStatusNotInstalled", []);

        return new CliInstallState(
            bundledPath is not null,
            installed,
            bundledPath,
            installPath,
            launcherPath,
            inPath
        )
        {
            StatusKey = status.Key,
            StatusArgs = status.Args,
            LauncherEntry = launcherEntry,
            BinaryOwned = binaryOwned,
        };
    }

    private LauncherEntryClassification ClassifyLauncherEntry(
        string launcherPath,
        string installPath
    )
    {
        try
        {
            var classification = _managedFiles.Probe(
                BuildLauncherSpec(launcherPath, installPath)
            );
            return classification switch
            {
                ManagedFileClassification.Absent => LauncherEntryClassification.Absent,
                ManagedFileClassification.StaleOwned
                    when IsRelocatedLauncher(File.ReadAllText(launcherPath), launcherPath, installPath)
                    => LauncherEntryClassification.Relocated,
                ManagedFileClassification.CurrentOwned or ManagedFileClassification.StaleOwned
                    => LauncherEntryClassification.Owned,
                _ => LauncherEntryClassification.Foreign,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Refuse destructive changes when the entry cannot be inspected safely.
            return LauncherEntryClassification.Foreign;
        }
    }

    private bool ClassifyBinaryEntry(string installPath, string launcherPath, string? bundledPath)
    {
        try
        {
            var desired = bundledPath is null ? [] : File.ReadAllBytes(bundledPath);
            var classification = _managedFiles.Probe(
                BuildBinarySpec(installPath, launcherPath, desired)
            );
            return classification is ManagedFileClassification.CurrentOwned
                or ManagedFileClassification.StaleOwned;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    ///     Whether our public launcher vouches for the binary at <paramref name="installPath" />.
    ///     A previous release's binary is an opaque ELF carrying no marker of its own, and its
    ///     bytes differ every version, so the launcher is the only ownership evidence available
    ///     for a CLI installed before the manifest existed.
    /// </summary>
    private static bool LauncherClaimsInstallPath(string launcherPath, string installPath)
    {
        try
        {
            if (!FileExistsWithExactName(launcherPath))
            {
                return false;
            }

            var contents = File.ReadAllText(launcherPath);
            return IsRelocatedLauncher(contents, launcherPath, installPath)
                || (
                    HasMarkedOwnershipHeader(contents)
                    || IsLegacyOwnedLauncher(contents, installPath)
                )
                && contents.Contains(
                    BuildLauncherExecLine(installPath),
                    StringComparison.Ordinal
                );
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private ManagedFileSpec BuildBinarySpec(
        string installPath,
        string launcherPath,
        byte[] desiredBytes
    )
    {
        return new ManagedFileSpec
        {
            ArtifactId = "cli-private-binary",
            DestinationPath = installPath,
            DesiredBytes = desiredBytes,
            CreateMode = CliExecutableMode,
            OwnershipProbe = bytes => bytes.Span.SequenceEqual(desiredBytes),
            // Without this the first upgrade after the manifest lands sees a
            // previous-version binary, matches no probe, calls it foreign, and refuses
            // to update every existing CLI installation until the user deletes it by hand.
            LegacyOwnershipProbe = _ => LauncherClaimsInstallPath(launcherPath, installPath),
            StagedFileValidator = (path, _) =>
            {
                SetExecutableAndVerify(path);
                VerifyCliIdentityAndVersion(path);
                return Task.CompletedTask;
            },
        };
    }

    private static ManagedFileSpec BuildLauncherSpec(
        string launcherPath,
        string installPath
    )
    {
        var desired = ManagedFileSpec.Utf8(BuildLauncherScript(installPath));
        return new ManagedFileSpec
        {
            ArtifactId = "cli-public-launcher",
            DestinationPath = launcherPath,
            DesiredBytes = desired,
            CreateMode = CliExecutableMode,
            OwnershipProbe = bytes => HasMarkedOwnershipHeader(
                System.Text.Encoding.UTF8.GetString(bytes.Span)
            ),
            LegacyOwnershipProbe = bytes =>
            {
                var contents = System.Text.Encoding.UTF8.GetString(bytes.Span);
                return IsLegacyOwnedLauncher(contents, installPath)
                       || IsRelocatedLauncher(contents, launcherPath, installPath);
            },
        };
    }

    private static ManagedFileSpec BuildLegacyLauncherSpec(
        string launcherPath,
        string installPath
    )
    {
        return BuildLauncherSpec(launcherPath, installPath) with
        {
            ArtifactId = "cli-legacy-launcher",
        };
    }

    private static bool HasMarkedOwnershipHeader(string contents)
    {
        using var reader = new StringReader(contents);
        return string.Equals(reader.ReadLine(), LauncherShebang, StringComparison.Ordinal)
            && string.Equals(
                reader.ReadLine(),
                LauncherOwnershipMarker,
                StringComparison.Ordinal
            );
    }

    // The profile moved but the launcher in ~/.local/bin stayed behind. Only accept
    // the exact script we generated when the old directory is gone and the CLI moved.
    private static bool IsRelocatedLauncher(string contents, string launcherPath, string installPath)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var oldProfile = Path.Join(home, "TypeWhisper");
        if (!Path.IsPathRooted(home)
            || launcherPath != Path.Join(DefaultLauncherDirectory(), CliFileName)
            || !File.Exists(installPath)
            || Path.Exists(oldProfile))
        {
            return false;
        }

        var oldPath = Path.Join(oldProfile, "Cli", CliFileName);
        return IsLegacyOwnedLauncher(contents, oldPath)
               || contents == BuildLauncherScript(oldPath);
    }

    private static bool IsLegacyOwnedLauncher(string contents, string installPath)
    {
        var expected = BuildLegacyLauncherScript(installPath);
        var expectedWindows = expected.Replace("\n", "\r\n", StringComparison.Ordinal);
        return string.Equals(contents, expected, StringComparison.Ordinal)
            || string.Equals(contents, expected + "\n", StringComparison.Ordinal)
            || string.Equals(contents, expectedWindows, StringComparison.Ordinal)
            || string.Equals(contents, expectedWindows + "\r\n", StringComparison.Ordinal);
    }

    private static bool FileExistsWithExactName(string path)
    {
        var directory = Path.GetDirectoryName(path);
        var fileName = Path.GetFileName(path);
        if (
            string.IsNullOrWhiteSpace(directory)
            || string.IsNullOrWhiteSpace(fileName)
            || !Directory.Exists(directory)
        )
        {
            return false;
        }

        // Use EnumerateFiles + exact name comparison rather than File.Exists
        // to guard against case-insensitive filesystems (FAT32, case-folded
        // ext4 directories) that would treat "TypeWhisper-Cli" == "typewhisper-cli".
        return Directory
            .EnumerateFiles(directory, fileName)
            .Any(candidate =>
                string.Equals(Path.GetFileName(candidate), fileName, StringComparison.Ordinal)
            );
    }

    private static bool IsDirectoryInPath(string directory)
    {
        var full = NormalizeDirectory(directory);
        var processPath = Environment.GetEnvironmentVariable("PATH") ?? "";

        return SplitPath(processPath)
            .Select(NormalizeDirectory)
            .Any(path => string.Equals(path, full, StringComparison.Ordinal));
    }

    private static string[] SplitPath(string value)
    {
        return value.Split(
            Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
        );
    }

    private static string NormalizeDirectory(string directory)
    {
        return Path.GetFullPath(directory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private void SetExecutableAndVerify(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(path, CliExecutableMode);
        }
        else
        {
            throw new PlatformNotSupportedException(
                "CLI executable permissions can only be verified on Unix."
            );
        }

        var actualMode = _unixFileModeReader(path);
        if (actualMode != CliExecutableMode)
        {
            throw new InvalidOperationException(
                $"CLI executable mode verification failed for {path}: expected {CliExecutableMode}, found {actualMode}."
            );
        }
    }

    private static UnixFileMode ReadUnixFileMode(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return File.GetUnixFileMode(path);
        }

        throw new PlatformNotSupportedException(
            "CLI executable permissions can only be verified on Unix."
        );
    }

    internal sealed record CliCompletionTarget(string Shell, string Path);

    internal readonly record struct CliVerificationResult(
        int ExitCode,
        string StandardOutput,
        string StandardError
    );

    internal enum LauncherEntryClassification
    {
        Absent,
        Owned,
        Relocated,
        Foreign,
    }
}
