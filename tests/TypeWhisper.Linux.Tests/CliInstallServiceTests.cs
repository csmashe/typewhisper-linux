using System.Runtime.Versioning;
using TypeWhisper.Linux.Services;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class CliInstallServiceTests : IDisposable
{
    private const UnixFileMode ExpectedExecutableMode =
        UnixFileMode.UserRead
        | UnixFileMode.UserWrite
        | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead
        | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead
        | UnixFileMode.OtherExecute;
    private readonly string? _originalPath = Environment.GetEnvironmentVariable("PATH");

    private readonly string _tempDir = TestPaths.CreateTempDirectory("tw-cli-test");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("PATH", _originalPath);
        try
        {
            TestPaths.DeleteDirectory(_tempDir);
        }
        catch
        {
            // Best-effort cleanup for temp test directories.
        }
    }

    [Fact]
    public void FindBundledCliPath_prefers_packaged_candidate_over_development_publish()
    {
        var baseDirectory = Path.Join(_tempDir, "app");
        var sourceDirectory = Path.Join(_tempDir, "src");
        var packagedPath = Path.Join(baseDirectory, "Cli", "typewhisper-cli");
        var publishPath = DevelopmentPublishPath(sourceDirectory, "Debug");
        WriteCliFile(packagedPath);
        WriteCliFile(publishPath);

        var result = CliInstallService.FindBundledCliPath(baseDirectory, sourceDirectory);

        Assert.Equal(packagedPath, result);
    }

    [Theory]
    [InlineData("Debug")]
    [InlineData("Release")]
    public void FindBundledCliPath_finds_single_file_development_publish(string configuration)
    {
        var baseDirectory = Path.Join(_tempDir, "app");
        var sourceDirectory = Path.Join(_tempDir, "src");
        var publishPath = DevelopmentPublishPath(sourceDirectory, configuration);
        WriteCliFile(publishPath);

        var result = CliInstallService.FindBundledCliPath(baseDirectory, sourceDirectory);

        Assert.Equal(publishPath, result);
    }

    [Fact]
    public void FindBundledCliPath_ignores_framework_dependent_development_outputs()
    {
        var baseDirectory = Path.Join(_tempDir, "app", "bin");
        var sourceDirectory = Path.Join(_tempDir, "src");
        WriteFrameworkDependentCli(Path.Join(baseDirectory, "..", "TypeWhisper.Cli"));
        WriteFrameworkDependentCli(
            Path.Join(sourceDirectory, "TypeWhisper.Cli", "bin", "Debug", "net10.0")
        );
        WriteFrameworkDependentCli(
            Path.Join(sourceDirectory, "TypeWhisper.Cli", "bin", "Release", "net10.0")
        );
        WriteFrameworkDependentCli(
            Path.Join(
                sourceDirectory,
                "TypeWhisper.Cli",
                "bin",
                "Debug",
                "net10.0",
                "linux-x64",
                "publish"
            )
        );

        var result = CliInstallService.FindBundledCliPath(baseDirectory, sourceDirectory);

        Assert.Null(result);
    }

    [Theory]
    [InlineData("bin", "Debug", "net10.0")]
    [InlineData("bin", "Debug", "net10.0", "linux-x64")]
    [InlineData("bin", "Release", "net10.0", "linux-x64", "publish")]
    public void FindDevelopmentSourceDirectory_resolves_rid_specific_output_layouts(
        params string[] outputSegments
    )
    {
        var sourceDirectory = Path.Join(_tempDir, "src");
        Directory.CreateDirectory(Path.Join(sourceDirectory, "TypeWhisper.Cli"));
        var baseDirectory = Path.Join(
            [sourceDirectory, "TypeWhisper.Linux", .. outputSegments]
        );
        Directory.CreateDirectory(baseDirectory);

        var result = CliInstallService.FindDevelopmentSourceDirectory(baseDirectory);

        Assert.Equal(sourceDirectory, result);
    }

    [Fact]
    public void FindDevelopmentSourceDirectory_returns_null_outside_a_source_tree()
    {
        var baseDirectory = Path.Join(_tempDir, "opt", "typewhisper");
        Directory.CreateDirectory(baseDirectory);

        Assert.Null(CliInstallService.FindDevelopmentSourceDirectory(baseDirectory));
    }

    [Fact]
    public void GetState_reports_missing_bundle()
    {
        var service = new CliInstallService(
            () => null,
            () => Path.Join(_tempDir, "install"),
            () => Path.Join(_tempDir, "bin")
        );

        var state = service.GetState();

        Assert.False(state.BundledCliAvailable);
        Assert.False(state.Installed);
        Assert.Contains("not found", state.StatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Install_copies_single_file_and_writes_launcher()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        string? verifiedPath = null;
        WriteBundle(sourceDir, "v1");
        File.WriteAllText(Path.Join(sourceDir, "typewhisper-cli.dll"), "must-not-copy");
        File.WriteAllText(
            Path.Join(sourceDir, "typewhisper-cli.runtimeconfig.json"),
            "must-not-copy"
        );
        Environment.SetEnvironmentVariable("PATH", launcherDir);

        var service = new CliInstallService(
            () => Path.Join(sourceDir, "typewhisper-cli"),
            () => installDir,
            () => launcherDir,
            path =>
            {
                verifiedPath = path;
                return SuccessfulVerification(path);
            }
        );

        var state = service.Install();

        Assert.True(state.BundledCliAvailable);
        Assert.True(state.Installed);
        Assert.True(state.LauncherDirectoryInPath);
        Assert.Equal("apphost-v1", File.ReadAllText(Path.Join(installDir, "typewhisper-cli")));
        Assert.False(File.Exists(Path.Join(installDir, "typewhisper-cli.dll")));
        Assert.False(File.Exists(Path.Join(installDir, "typewhisper-cli.runtimeconfig.json")));
        Assert.Equal(
            ExpectedLauncher(Path.Join(installDir, "typewhisper-cli")),
            File.ReadAllText(Path.Join(launcherDir, "typewhisper-cli"))
        );
        Assert.NotNull(verifiedPath);
        Assert.StartsWith(
            Path.Join(installDir, ".typewhisper-cli."),
            verifiedPath,
            StringComparison.Ordinal
        );
        Assert.EndsWith(".tmp", verifiedPath, StringComparison.Ordinal);
        AssertNoTemporaryCliFiles(installDir);
        Assert.False(File.Exists(Path.Join(installDir, "typewhisper")));
        Assert.False(File.Exists(Path.Join(launcherDir, "typewhisper")));
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public void Install_writes_bash_and_fish_completions_generated_by_the_installed_cli()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var bashPath = Path.Join(_tempDir, "data", "bash-completion", "completions", "typewhisper-cli");
        var fishPath = Path.Join(_tempDir, "config", "fish", "completions", "typewhisper-cli.fish");
        var generatedFrom = new List<string>();
        WriteBundle(sourceDir, "v1");
        var service = CreateCompletionService(sourceDir, installDir, bashPath, fishPath, (path, shell) =>
        {
            generatedFrom.Add($"{path} {shell}");
            return CompletionScript(shell, "v1");
        });

        var state = service.Install();

        Assert.True(state.Installed);
        var installPath = Path.Join(installDir, "typewhisper-cli");
        Assert.Equal([$"{installPath} bash", $"{installPath} fish"], generatedFrom);
        Assert.Equal(CompletionScript("bash", "v1"), File.ReadAllText(bashPath));
        Assert.Equal(CompletionScript("fish", "v1"), File.ReadAllText(fishPath));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            File.GetUnixFileMode(bashPath)
        );
    }

    [Fact]
    public void Install_updates_its_own_completion_and_leaves_a_users_file_alone()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var bashPath = Path.Join(_tempDir, "completions", "typewhisper-cli");
        var fishPath = Path.Join(_tempDir, "completions", "typewhisper-cli.fish");
        Directory.CreateDirectory(Path.Join(_tempDir, "completions"));
        File.WriteAllText(fishPath, "complete -c typewhisper-cli -a mine\n");
        WriteBundle(sourceDir, "v1");
        CreateCompletionService(sourceDir, installDir, bashPath, fishPath,
            (_, shell) => CompletionScript(shell, "v1")).Install();
        WriteBundle(sourceDir, "v2");

        var state = CreateCompletionService(sourceDir, installDir, bashPath, fishPath,
            (_, shell) => CompletionScript(shell, "v2")).Install();

        Assert.True(state.Installed);
        Assert.Equal(CompletionScript("bash", "v2"), File.ReadAllText(bashPath));
        Assert.Equal("complete -c typewhisper-cli -a mine\n", File.ReadAllText(fishPath));
    }

    [Fact]
    public void Install_succeeds_when_completions_cannot_be_generated()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var bashPath = Path.Join(_tempDir, "completions", "typewhisper-cli");
        var fishPath = Path.Join(_tempDir, "completions", "typewhisper-cli.fish");
        WriteBundle(sourceDir, "v1");

        var state = CreateCompletionService(sourceDir, installDir, bashPath, fishPath,
            (_, shell) => shell == "bash" ? throw new InvalidOperationException("boom") : null).Install();

        Assert.True(state.Installed);
        Assert.False(File.Exists(bashPath));
        Assert.False(File.Exists(fishPath));
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public void ReadCompletionScript_returns_the_clis_output_only_when_it_succeeds()
    {
        var cli = Path.Join(_tempDir, "fake-cli");
        File.WriteAllText(
            cli,
            "#!/bin/sh\n[ \"$1 $2\" = \"completions bash\" ] && { printf 'script\\n'; exit 0; }\nexit 1\n"
        );
        File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var runner = new ProcessRunner();

        Assert.Equal("script\n", CliInstallService.ReadCompletionScript(runner, cli, "bash"));
        Assert.Null(CliInstallService.ReadCompletionScript(runner, cli, "fish"));
        Assert.Null(CliInstallService.ReadCompletionScript(runner, Path.Join(_tempDir, "missing"), "bash"));
    }

    [Fact]
    public void Install_preserves_and_reports_foreign_launcher()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var installPath = Path.Join(installDir, "typewhisper-cli");
        var launcherPath = Path.Join(launcherDir, "typewhisper-cli");
        WriteBundle(sourceDir, "new");
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(launcherDir);
        File.WriteAllText(installPath, "old-apphost");
        File.WriteAllText(Path.Join(installDir, "typewhisper-cli.dll"), "old-dll");
        File.WriteAllText(Path.Join(installDir, "keep"), "sentinel");
        const string foreignLauncher =
            "#!/usr/bin/env sh\n# Installed by TypeWhisperer\nexec /other/tool \"$@\"";
        File.WriteAllText(launcherPath, foreignLauncher);

        var verificationCalled = false;
        var service = CreateService(
            sourceDir,
            installDir,
            launcherDir,
            _ =>
            {
                verificationCalled = true;
                throw new InvalidOperationException("Verification must not run.");
            }
        );

        var beforeInstall = service.GetState();
        var state = service.Install();

        Assert.False(beforeInstall.Installed);
        Assert.False(beforeInstall.UpdateAvailable);
        Assert.False(state.Installed);
        Assert.Equal(foreignLauncher, File.ReadAllText(launcherPath));
        Assert.Equal("old-apphost", File.ReadAllText(installPath));
        Assert.Equal("old-dll", File.ReadAllText(Path.Join(installDir, "typewhisper-cli.dll")));
        Assert.Equal("sentinel", File.ReadAllText(Path.Join(installDir, "keep")));
        Assert.False(File.Exists(Path.Join(installDir, "typewhisper-cli.runtimeconfig.json")));
        Assert.False(verificationCalled);
        AssertNoTemporaryCliFiles(installDir);
        Assert.Contains(launcherPath, state.StatusText, StringComparison.Ordinal);
        Assert.Contains("not managed", state.StatusText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("untouched", state.StatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Install_refuses_unrecorded_private_binary_without_running_verification()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var installPath = Path.Join(installDir, "typewhisper-cli");
        WriteBundle(sourceDir, "new");
        Directory.CreateDirectory(installDir);
        File.WriteAllText(installPath, "foreign-private-binary");
        var verificationCalled = false;
        var service = CreateService(
            sourceDir,
            installDir,
            launcherDir,
            _ =>
            {
                verificationCalled = true;
                return SuccessfulVerification(installPath);
            }
        );

        var state = service.Install();

        Assert.False(state.Installed);
        Assert.False(verificationCalled);
        Assert.Equal("foreign-private-binary", File.ReadAllText(installPath));
        Assert.False(File.Exists(Path.Join(launcherDir, "typewhisper-cli")));
        Assert.Contains(installPath, state.StatusText, StringComparison.Ordinal);
        Assert.Contains("not managed", state.StatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Install_refuses_customized_recorded_launcher()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var launcherPath = Path.Join(launcherDir, "typewhisper-cli");
        WriteBundle(sourceDir, "v1");
        var service = CreateService(sourceDir, installDir, launcherDir);
        Assert.True(service.Install().Installed);
        File.AppendAllText(launcherPath, "# user customization\n");

        var state = service.Install();

        Assert.False(state.Installed);
        Assert.EndsWith("# user customization\n", File.ReadAllText(launcherPath));
        Assert.Contains("not managed", state.StatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetState_offers_an_explicit_update_only_for_a_changed_bundle(bool inPath)
    {
        var bundle = Path.Join(_tempDir, "bundle");
        var install = Path.Join(_tempDir, "install");
        var bin = Path.Join(_tempDir, "bin");
        Environment.SetEnvironmentVariable("PATH", inPath ? bin : _tempDir);
        WriteBundle(bundle, "v1");
        var service = CreateService(bundle, install, bin);
        var current = service.Install();
        Assert.True(current.Installed);
        Assert.False(current.UpdateAvailable);

        WriteBundle(bundle, "v2");
        var upgraded = CreateService(bundle, install, bin);
        var stale = upgraded.GetState();
        Assert.True(stale.Installed);
        Assert.True(stale.UpdateAvailable);
        Assert.Contains("update available", stale.StatusText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(current.LauncherPath, stale.StatusText);
        Assert.Equal(inPath, stale.LauncherDirectoryInPath);
        Assert.EndsWith(current.StatusText, stale.StatusText, StringComparison.Ordinal);
        Assert.Equal("apphost-v1", File.ReadAllText(stale.InstallPath));

        var updated = upgraded.Install();

        Assert.Equal("apphost-v2", File.ReadAllText(updated.InstallPath));
        Assert.False(updated.UpdateAvailable);
        Assert.Equal(current.StatusText, updated.StatusText);
        Assert.Equal(updated.StatusText, upgraded.GetState().StatusText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Changed_bundle_does_not_replace_a_customized_entry(bool editLauncher)
    {
        var bundle = Path.Join(_tempDir, "bundle");
        WriteBundle(bundle, "v1");
        var service = CreateService(bundle, Path.Join(_tempDir, "install"), Path.Join(_tempDir, "bin"));
        var installed = service.Install();
        var edited = editLauncher ? installed.LauncherPath : installed.InstallPath;
        File.WriteAllText(edited, "personal copy");
        WriteBundle(bundle, "v2");

        var state = service.GetState();
        Assert.Contains("not managed", state.StatusText, StringComparison.OrdinalIgnoreCase);
        Assert.False(state.UpdateAvailable);
        Assert.False(service.Install().Installed);
        Assert.Equal("personal copy", File.ReadAllText(edited));
        if (editLauncher)
            Assert.Equal("apphost-v1", File.ReadAllText(installed.InstallPath));
    }

    [Fact]
    public void Missing_bundle_cannot_offer_an_update_for_a_managed_install()
    {
        var bundle = Path.Join(_tempDir, "bundle");
        var install = Path.Join(_tempDir, "install");
        var bin = Path.Join(_tempDir, "bin");
        WriteBundle(bundle, "v1");
        var current = CreateService(bundle, install, bin).Install();

        var state = new CliInstallService(() => null, () => install, () => bin).GetState();

        Assert.True(state.Installed);
        Assert.False(state.UpdateAvailable);
        Assert.Equal(current.StatusText, state.StatusText);
    }

    [Fact]
    public void Install_atomically_replaces_owned_install()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var installPath = Path.Join(installDir, "typewhisper-cli");
        var launcherPath = Path.Join(launcherDir, "typewhisper-cli");
        WriteBundle(sourceDir, "v1");
        var service = CreateService(sourceDir, installDir, launcherDir);
        service.Install();
        WriteBundle(sourceDir, "v2");
        var sawOldInstallDuringVerification = false;
        service = CreateService(
            sourceDir,
            installDir,
            launcherDir,
            path =>
            {
                sawOldInstallDuringVerification =
                    File.ReadAllText(installPath) == "apphost-v1"
                    && File.ReadAllText(path) == "apphost-v2";
                return SuccessfulVerification(path);
            }
        );

        var state = service.Install();

        Assert.True(state.Installed);
        Assert.True(sawOldInstallDuringVerification);
        Assert.Equal("apphost-v2", File.ReadAllText(installPath));
        Assert.Equal(ExpectedLauncher(installPath), File.ReadAllText(launcherPath));
        AssertNoTemporaryCliFiles(installDir);
    }

    [Fact]
    public void Install_sets_and_verifies_executable_mode_before_verification()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var modeWasRead = false;
        UnixFileMode? verifiedMode = null;
        WriteBundle(sourceDir, "v1");
        var service = CreateService(
            sourceDir,
            installDir,
            launcherDir,
            path =>
            {
                Assert.True(modeWasRead);
                return SuccessfulVerification(path);
            },
            path =>
            {
                modeWasRead = true;
                if (!OperatingSystem.IsLinux())
                {
                    throw new PlatformNotSupportedException();
                }

                var mode = File.GetUnixFileMode(path);
                verifiedMode = mode;
                return mode;
            }
        );

        var state = service.Install();

        Assert.True(state.Installed);
        Assert.Equal(ExpectedExecutableMode, verifiedMode);
        Assert.Equal(
            ExpectedExecutableMode,
            File.GetUnixFileMode(Path.Join(installDir, "typewhisper-cli"))
        );
    }

    // First upgrade after the manifest lands: the old binary predates recorded state and
    // its bytes differ from the new bundle, so the launcher's marker is the only evidence it's ours.
    [Fact]
    public void Install_upgrades_a_pre_manifest_binary_vouched_for_by_our_launcher()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var installPath = Path.Join(installDir, "typewhisper-cli");
        var launcherPath = Path.Join(launcherDir, "typewhisper-cli");
        WriteBundle(sourceDir, "new");
        WriteBundle(installDir, "old");
        Directory.CreateDirectory(launcherDir);
        File.WriteAllText(launcherPath, ExpectedLauncher(installPath));
        var service = CreateService(sourceDir, installDir, launcherDir);

        var state = service.Install();

        Assert.True(state.Installed);
        Assert.Equal("apphost-new", File.ReadAllText(installPath));
        AssertNoTemporaryCliFiles(installDir);
    }

    [Fact]
    public void Install_refuses_a_pre_manifest_binary_with_no_launcher_vouching_for_it()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var installPath = Path.Join(installDir, "typewhisper-cli");
        WriteBundle(sourceDir, "new");
        WriteBundle(installDir, "foreign");
        var service = CreateService(sourceDir, installDir, launcherDir);

        var state = service.Install();

        Assert.False(state.Installed);
        Assert.Equal("apphost-foreign", File.ReadAllText(installPath));
    }

    [Fact]
    public void Install_repairs_an_installed_cli_whose_execute_bit_was_removed()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var installPath = Path.Join(installDir, "typewhisper-cli");
        WriteBundle(sourceDir, "v1");
        WriteBundle(installDir, "v1");
        // Same bytes as the bundle, but stripped of execute: reporting this as
        // installed would leave the user with a CLI that cannot run.
        File.SetUnixFileMode(installPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var service = CreateService(sourceDir, installDir, launcherDir, SuccessfulVerification);

        var state = service.Install();

        Assert.True(state.Installed);
        Assert.Equal(ExpectedExecutableMode, File.GetUnixFileMode(installPath));
        AssertNoTemporaryCliFiles(installDir);
    }

    [Fact]
    public void Install_executable_mode_verification_failure_preserves_old_cli()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var installPath = Path.Join(installDir, "typewhisper-cli");
        var launcherPath = Path.Join(launcherDir, "typewhisper-cli");
        var versionVerificationCalled = false;
        WriteBundle(sourceDir, "old");
        CreateService(sourceDir, installDir, launcherDir).Install();
        WriteBundle(sourceDir, "new");
        var service = CreateService(
            sourceDir,
            installDir,
            launcherDir,
            path =>
            {
                versionVerificationCalled = true;
                return SuccessfulVerification(path);
            },
            _ => UnixFileMode.UserRead
        );

        var error = Assert.Throws<InvalidOperationException>(service.Install);

        Assert.Contains("mode verification failed", error.Message, StringComparison.Ordinal);
        Assert.False(versionVerificationCalled);
        Assert.Equal("apphost-old", File.ReadAllText(installPath));
        Assert.Equal(ExpectedLauncher(installPath), File.ReadAllText(launcherPath));
        AssertNoTemporaryCliFiles(installDir);
    }

    [Fact]
    public void Install_verification_failure_preserves_old_cli_and_removes_temp()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var installPath = Path.Join(installDir, "typewhisper-cli");
        var launcherPath = Path.Join(launcherDir, "typewhisper-cli");
        WriteBundle(sourceDir, "old");
        CreateService(sourceDir, installDir, launcherDir).Install();
        WriteBundle(sourceDir, "new");
        var service = CreateService(
            sourceDir,
            installDir,
            launcherDir,
            _ => new CliInstallService.CliVerificationResult(17, "", "loader failure")
        );

        var error = Assert.Throws<InvalidOperationException>(service.Install);

        Assert.Contains("exit code 17", error.Message, StringComparison.Ordinal);
        Assert.Equal("apphost-old", File.ReadAllText(installPath));
        Assert.Equal(ExpectedLauncher(installPath), File.ReadAllText(launcherPath));
        AssertNoTemporaryCliFiles(installDir);
    }

    [Fact]
    public void Install_version_mismatch_preserves_old_cli_and_removes_temp()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var installPath = Path.Join(installDir, "typewhisper-cli");
        var launcherPath = Path.Join(launcherDir, "typewhisper-cli");
        WriteBundle(sourceDir, "old");
        CreateService(sourceDir, installDir, launcherDir).Install();
        WriteBundle(sourceDir, "new");
        var service = CreateService(
            sourceDir,
            installDir,
            launcherDir,
            _ =>
                new CliInstallService.CliVerificationResult(
                    0,
                    "typewhisper-cli 999.0.0\n",
                    ""
                )
        );

        var error = Assert.Throws<InvalidOperationException>(service.Install);

        Assert.Contains("expected", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(AppVersion.Display, error.Message, StringComparison.Ordinal);
        Assert.Equal("apphost-old", File.ReadAllText(installPath));
        Assert.Equal(ExpectedLauncher(installPath), File.ReadAllText(launcherPath));
        AssertNoTemporaryCliFiles(installDir);
    }

    [Fact]
    public void Install_same_source_and_target_does_not_truncate_cli()
    {
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var installPath = Path.Join(installDir, "typewhisper-cli");
        WriteBundle(installDir, "same");
        // A genuinely already-installed CLI carries the executable mode we publish;
        // a 0644 file here is drift the installer is now expected to repair.
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(installPath, ExpectedExecutableMode);
        }

        var verificationCalled = false;
        var service = CreateService(
            installDir,
            installDir,
            launcherDir,
            _ =>
            {
                verificationCalled = true;
                throw new InvalidOperationException("Verification must not run.");
            }
        );

        var state = service.Install();

        Assert.True(state.Installed);
        Assert.False(verificationCalled);
        Assert.Equal("apphost-same", File.ReadAllText(installPath));
        Assert.Equal(
            ExpectedLauncher(installPath),
            File.ReadAllText(Path.Join(launcherDir, "typewhisper-cli"))
        );
        AssertNoTemporaryCliFiles(installDir);
    }

    [Fact]
    public void Install_updates_and_marks_legacy_owned_launcher()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var installPath = Path.Join(installDir, "typewhisper-cli");
        var launcherPath = Path.Join(launcherDir, "typewhisper-cli");
        WriteBundle(sourceDir, "v2");
        Directory.CreateDirectory(launcherDir);
        File.WriteAllText(launcherPath, ExpectedLegacyLauncher(installPath));
        var service = CreateService(sourceDir, installDir, launcherDir);

        var state = service.Install();

        Assert.True(state.Installed);
        Assert.Equal("apphost-v2", File.ReadAllText(installPath));
        Assert.Equal(ExpectedLauncher(installPath), File.ReadAllText(launcherPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Install_repairs_only_the_unmodified_launcher_after_profile_migration(bool customized)
    {
        var originalHome = Environment.GetEnvironmentVariable("HOME");
        try
        {
            Environment.SetEnvironmentVariable("HOME", _tempDir);
            var source = Path.Join(_tempDir, "bundle");
            var launcherDir = Directory.CreateDirectory(Path.Join(_tempDir, ".local", "bin")).FullName;
            var launcher = Path.Join(launcherDir, "typewhisper-cli");
            var installDir = Directory.CreateDirectory(Path.Join(_tempDir, ".local", "share", "TypeWhisper", "Cli")).FullName;
            var installed = Path.Join(installDir, "typewhisper-cli");
            File.WriteAllText(installed, "apphost-v1");
            WriteBundle(source, "v2");
            var script = ExpectedLegacyLauncher(Path.Join(_tempDir, "TypeWhisper", "Cli", "typewhisper-cli"))
                         + (customized ? "\n# keep my changes" : "");
            File.WriteAllText(launcher, script);
            var service = CreateService(source, installDir, launcherDir);

            Assert.False(service.GetState().Installed);
            Assert.Equal(!customized, service.Install().Installed);
            Assert.Equal(customized ? script : ExpectedLauncher(installed), File.ReadAllText(launcher));
            Assert.Equal(customized ? "apphost-v1" : "apphost-v2", File.ReadAllText(installed));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", originalHome);
        }
    }

    [Fact]
    public void Install_preserves_legacy_lookalike_with_different_exec_target()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var launcherPath = Path.Join(launcherDir, "typewhisper-cli");
        WriteBundle(sourceDir, "v1");
        Directory.CreateDirectory(launcherDir);
        var foreignLauncher = ExpectedLegacyLauncher(
            Path.Join(_tempDir, "other", "typewhisper-cli")
        );
        File.WriteAllText(launcherPath, foreignLauncher);
        var service = CreateService(sourceDir, installDir, launcherDir);

        var state = service.Install();

        Assert.False(state.Installed);
        Assert.Equal(foreignLauncher, File.ReadAllText(launcherPath));
        Assert.False(Directory.Exists(installDir));
        Assert.Contains("not managed", state.StatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Install_preserves_symlink_launcher_and_target()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var launcherPath = Path.Join(launcherDir, "typewhisper-cli");
        var linkTarget = Path.Join(_tempDir, "package-typewhisper-cli");
        WriteBundle(sourceDir, "v1");
        Directory.CreateDirectory(launcherDir);
        File.WriteAllText(linkTarget, ExpectedLauncher(Path.Join(installDir, "typewhisper-cli")));
        File.CreateSymbolicLink(launcherPath, linkTarget);
        var service = CreateService(sourceDir, installDir, launcherDir);

        var state = service.Install();

        Assert.False(state.Installed);
        Assert.Equal(linkTarget, new FileInfo(launcherPath).LinkTarget);
        Assert.Equal(
            ExpectedLauncher(Path.Join(installDir, "typewhisper-cli")),
            File.ReadAllText(linkTarget)
        );
        Assert.False(Directory.Exists(installDir));
        Assert.Contains("untouched", state.StatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Install_retires_marked_legacy_named_launcher()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var legacyLauncherPath = Path.Join(launcherDir, "typewhisper");
        WriteBundle(sourceDir, "v1");
        Directory.CreateDirectory(launcherDir);
        File.WriteAllText(
            legacyLauncherPath,
            ExpectedLauncher(Path.Join(installDir, "typewhisper"))
        );
        var service = CreateService(sourceDir, installDir, launcherDir);

        var state = service.Install();

        Assert.True(state.Installed);
        Assert.False(File.Exists(legacyLauncherPath));
        Assert.True(File.Exists(Path.Join(launcherDir, "typewhisper-cli")));
    }

    [Fact]
    public void Install_retires_unmarked_legacy_named_launcher()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var legacyLauncherPath = Path.Join(launcherDir, "typewhisper");
        WriteBundle(sourceDir, "v1");
        Directory.CreateDirectory(launcherDir);
        File.WriteAllText(
            legacyLauncherPath,
            ExpectedLegacyLauncher(Path.Join(installDir, "typewhisper"))
        );
        var service = CreateService(sourceDir, installDir, launcherDir);

        var state = service.Install();

        Assert.True(state.Installed);
        Assert.False(File.Exists(legacyLauncherPath));
    }

    [Fact]
    public void Install_preserves_foreign_legacy_named_launcher()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var legacyLauncherPath = Path.Join(launcherDir, "typewhisper");
        WriteBundle(sourceDir, "v1");
        Directory.CreateDirectory(launcherDir);
        // Points somewhere else entirely, so it is not the launcher this service wrote.
        var foreignLauncher = ExpectedLegacyLauncher(Path.Join(_tempDir, "other", "typewhisper"));
        File.WriteAllText(legacyLauncherPath, foreignLauncher);
        var service = CreateService(sourceDir, installDir, launcherDir);

        var state = service.Install();

        Assert.True(state.Installed);
        Assert.Equal(foreignLauncher, File.ReadAllText(legacyLauncherPath));
    }

    [Fact]
    public void Install_preserves_desktop_app_symlink_at_legacy_name()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var legacyLauncherPath = Path.Join(launcherDir, "typewhisper");
        // The tarball installer symlinks ~/.local/bin/typewhisper at the desktop app.
        var desktopAppPath = Path.Join(_tempDir, "app", "typewhisper");
        WriteBundle(sourceDir, "v1");
        Directory.CreateDirectory(launcherDir);
        Directory.CreateDirectory(Path.Join(_tempDir, "app"));
        File.WriteAllText(desktopAppPath, "desktop-app");
        File.CreateSymbolicLink(legacyLauncherPath, desktopAppPath);
        var service = CreateService(sourceDir, installDir, launcherDir);

        var state = service.Install();

        Assert.True(state.Installed);
        Assert.Equal(desktopAppPath, new FileInfo(legacyLauncherPath).LinkTarget);
        Assert.Equal("desktop-app", File.ReadAllText(desktopAppPath));
    }

    [Fact]
    public void Install_preserves_differently_cased_foreign_launcher()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        WriteBundle(sourceDir, "v1");
        Directory.CreateDirectory(launcherDir);
        var aliasPath = Path.Join(launcherDir, "TypeWhisper-Cli");
        const string foreignLauncher = "#!/usr/bin/env sh\nexec /other/tool \"$@\"";
        File.WriteAllText(aliasPath, foreignLauncher);
        var service = CreateService(sourceDir, installDir, launcherDir);

        var state = service.Install();

        Assert.False(state.Installed);
        Assert.Equal(foreignLauncher, File.ReadAllText(aliasPath));
        Assert.False(Directory.Exists(installDir));
        Assert.Contains("not managed", state.StatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Install_preserves_directory_at_launcher_path()
    {
        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var launcherPath = Path.Join(launcherDir, "typewhisper-cli");
        WriteBundle(sourceDir, "v1");
        Directory.CreateDirectory(launcherPath);
        File.WriteAllText(Path.Join(launcherPath, "keep"), "content");
        var service = CreateService(sourceDir, installDir, launcherDir);

        var state = service.Install();

        Assert.False(state.Installed);
        Assert.True(Directory.Exists(launcherPath));
        Assert.Equal("content", File.ReadAllText(Path.Join(launcherPath, "keep")));
        Assert.False(Directory.Exists(installDir));
        Assert.Contains("not managed", state.StatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Examples_include_linux_bearer_token_setup()
    {
        var examples = CliInstallService.BuildCliExamples();
        var cli = examples.Select(example => example.Command).ToList();
        Assert.Contains("typewhisper-cli last", cli);
        Assert.Contains("typewhisper-cli transcribe recording.wav | wl-copy", cli);
        Assert.Contains("typewhisper-cli transcribe recording.wav | xclip -selection clipboard", cli);
        Assert.Equal(examples.Count, examples.Select(example => example.LabelKey).Distinct().Count());
        Assert.All(
            examples,
            example => Assert.StartsWith("General.CliExample", example.LabelKey, StringComparison.Ordinal)
        );
        Assert.Contains("typewhisper-cli history --limit 20", cli);
        var curl = CliInstallService.BuildCurlExamples(9876);

        Assert.Contains(
            cli,
            command => command.Contains("TYPEWHISPER_API_TOKEN", StringComparison.Ordinal)
        );
        Assert.All(
            cli.Skip(1),
            command => Assert.StartsWith("typewhisper-cli ", command, StringComparison.Ordinal)
        );
        Assert.DoesNotContain(
            cli,
            command => command.StartsWith("typewhisper ", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(
            cli,
            command => command.Contains("--port", StringComparison.Ordinal)
        );
        Assert.Contains(
            curl,
            command =>
                command.Contains(
                    "Authorization: Bearer $TYPEWHISPER_API_TOKEN",
                    StringComparison.Ordinal
                )
        );
        Assert.Contains(
            curl,
            command =>
                command.Contains("localhost:9876", StringComparison.Ordinal)
                && command.Contains(
                    "Authorization: Bearer $TYPEWHISPER_API_TOKEN",
                    StringComparison.Ordinal
                )
        );
    }

    // The tests below leave verificationRunner at its default so the real
    // RunCliVerification runs against a script fixture — a real process
    // launch, args, and stdout/stderr capture — instead of a stub.

    [Fact]
    public void Install_real_verifier_runs_cli_with_version_argument()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        // Exits 64 unless "--version" is the sole argument, so a runner that forgot
        // the argument (or passed extras) fails verification instead of passing.
        WriteExecutableBundle(
            sourceDir,
            $"""
            #!/bin/sh
            [ "$#" -eq 1 ] || exit 64
            [ "$1" = "--version" ] || exit 64
            printf 'typewhisper-cli %s\n' '{AppVersion.Display}'
            """
        );
        var service = new CliInstallService(
            () => Path.Join(sourceDir, "typewhisper-cli"),
            () => installDir,
            () => launcherDir
        );

        var state = service.Install();

        Assert.True(state.Installed);
        AssertNoTemporaryCliFiles(installDir);
    }

    [Fact]
    public void Install_real_verifier_surfaces_exit_code_and_stderr()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var installPath = Path.Join(installDir, "typewhisper-cli");
        WriteExecutableBundle(
            sourceDir,
            $"""
            #!/bin/sh
            printf 'typewhisper-cli %s\n' '{AppVersion.Display}'
            """
        );
        new CliInstallService(
            () => Path.Join(sourceDir, "typewhisper-cli"),
            () => installDir,
            () => launcherDir
        ).Install();
        var oldBytes = File.ReadAllBytes(installPath);
        WriteExecutableBundle(
            sourceDir,
            """
            #!/bin/sh
            echo 'loader failure' >&2
            exit 3
            """
        );
        var service = new CliInstallService(
            () => Path.Join(sourceDir, "typewhisper-cli"),
            () => installDir,
            () => launcherDir
        );

        var error = Assert.Throws<InvalidOperationException>(service.Install);

        Assert.Contains("exit code 3", error.Message, StringComparison.Ordinal);
        Assert.Contains("loader failure", error.Message, StringComparison.Ordinal);
        Assert.Equal(oldBytes, File.ReadAllBytes(installPath));
        AssertNoTemporaryCliFiles(installDir);
    }

    [Fact]
    public void Install_real_verifier_times_out_when_output_pipe_stays_open()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var sourceDir = Path.Join(_tempDir, "bundle");
        var installDir = Path.Join(_tempDir, "install");
        var launcherDir = Path.Join(_tempDir, "bin");
        var installPath = Path.Join(installDir, "typewhisper-cli");
        // The backgrounded child inherits stdout, so the pipe stays open after the
        // script itself exits 0. Waiting only on process exit would then block in
        // ReadToEnd forever; the deadline has to cover the reads too.
        WriteExecutableBundle(
            sourceDir,
            $"""
            #!/bin/sh
            printf 'typewhisper-cli %s\n' '{AppVersion.Display}'
            """
        );
        new CliInstallService(
            () => Path.Join(sourceDir, "typewhisper-cli"),
            () => installDir,
            () => launcherDir
        ).Install();
        var oldBytes = File.ReadAllBytes(installPath);
        WriteExecutableBundle(
            sourceDir,
            $"""
            #!/bin/sh
            sleep 30 &
            printf 'typewhisper-cli %s\n' '{AppVersion.Display}'
            exit 0
            """
        );
        var service = new CliInstallService(
            () => Path.Join(sourceDir, "typewhisper-cli"),
            () => installDir,
            () => launcherDir,
            path => CliInstallService.RunCliVerification(path, TimeSpan.FromSeconds(2))
        );

        Assert.Throws<TimeoutException>(service.Install);

        Assert.Equal(oldBytes, File.ReadAllBytes(installPath));
        AssertNoTemporaryCliFiles(installDir);
    }

    private static void WriteExecutableBundle(string sourceDir, string script)
    {
        Directory.CreateDirectory(sourceDir);
        var path = Path.Join(sourceDir, "typewhisper-cli");
        File.WriteAllText(path, script + "\n");
    }

    private static CliInstallService CreateService(
        string sourceDir,
        string installDir,
        string launcherDir,
        Func<string, CliInstallService.CliVerificationResult>? verificationRunner = null,
        Func<string, UnixFileMode>? unixFileModeReader = null
    )
    {
        return new CliInstallService(
            () => Path.Join(sourceDir, "typewhisper-cli"),
            () => installDir,
            () => launcherDir,
            verificationRunner ?? SuccessfulVerification,
            unixFileModeReader
        );
    }

    private CliInstallService CreateCompletionService(
        string sourceDir,
        string installDir,
        string bashPath,
        string fishPath,
        Func<string, string, string?> completionScriptReader
    )
    {
        var launcherDir = Path.Join(_tempDir, "bin");
        Environment.SetEnvironmentVariable("PATH", launcherDir);
        return new CliInstallService(
            () => Path.Join(sourceDir, "typewhisper-cli"),
            () => installDir,
            () => launcherDir,
            SuccessfulVerification,
            completionTargetsProvider: () =>
            [
                new CliInstallService.CliCompletionTarget("bash", bashPath),
                new CliInstallService.CliCompletionTarget("fish", fishPath),
            ],
            completionScriptReader: completionScriptReader
        );
    }

    private static string CompletionScript(string shell, string version)
    {
        return $"# TypeWhisper CLI completion for {shell}. Generated by: typewhisper-cli completions {shell}\n"
            + $"# {version}\n";
    }

    private static void WriteBundle(string sourceDir, string version)
    {
        Directory.CreateDirectory(sourceDir);
        File.WriteAllText(Path.Join(sourceDir, "typewhisper-cli"), $"apphost-{version}");
    }

    private static string DevelopmentPublishPath(string sourceDirectory, string configuration)
    {
        return Path.Join(
            sourceDirectory,
            "TypeWhisper.Cli",
            "bin",
            configuration,
            "net10.0",
            "linux-x64",
            "publish",
            "typewhisper-cli"
        );
    }

    private static void WriteCliFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "apphost");
    }

    private static void WriteFrameworkDependentCli(string directory)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Join(directory, "typewhisper-cli"), "apphost");
        File.WriteAllText(Path.Join(directory, "typewhisper-cli.dll"), "assembly");
        File.WriteAllText(
            Path.Join(directory, "typewhisper-cli.runtimeconfig.json"),
            "{}"
        );
    }

    private static CliInstallService.CliVerificationResult SuccessfulVerification(string path)
    {
        Assert.True(File.Exists(path));
        return new CliInstallService.CliVerificationResult(
            0,
            $"typewhisper-cli {AppVersion.Display}\n",
            ""
        );
    }

    private static void AssertNoTemporaryCliFiles(string installDir)
    {
        Assert.Empty(Directory.EnumerateFiles(installDir, ".typewhisper-cli.*.tmp"));
    }

    private static string ExpectedLauncher(string installPath)
    {
        return $"#!/usr/bin/env sh\n# Installed by TypeWhisper\nexec \"{installPath}\" \"$@\"";
    }

    private static string ExpectedLegacyLauncher(string installPath)
    {
        return $"#!/usr/bin/env sh\nexec \"{installPath}\" \"$@\"";
    }
}
