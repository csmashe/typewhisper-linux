extern alias SherpaOnnx;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Moq;
using TypeWhisper.Core.Audio;
using TypeWhisper.Plugin.WhisperCpp;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Whisper.net.LibraryLoader;
// The WhisperCpp plugin's (global) copy of the shared provisioner; the WhisperCpp ref is
// not aliased, so this is the unambiguous CudaRuntimeProvisioner/CudaRuntimeProfile.
using TypeWhisper.Plugins.Shared.Cuda;
// SherpaOnnx's own types live behind the extern alias (see the test csproj).
using SherpaOnnx::TypeWhisper.Plugin.SherpaOnnx;
// SherpaOnnx's separate copy of the shared provisioner (for the sherpa injection fakes).
using SherpaCuda = SherpaOnnx::TypeWhisper.Plugins.Shared.Cuda;

namespace TypeWhisper.PluginSystem.Tests;

public partial class WhisperCppPluginTests
{
    private const float TranscriptionNoSpeechThreshold = 0.8f;
    private static readonly TimeSpan s_coordinationTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task FailedDeleteKeepsTheSelectedWhisperModel()
    {
        if (!OperatingSystem.IsLinux() || Environment.UserName == "root")
            return;

        using var temp = new TempAssetDir();
        var host = CreateHostMock(temp.Path);
        using var plugin = new WhisperCppPlugin();
        await plugin.ActivateAsync(host.Object);
        plugin.SelectModel("tiny");
        WriteDummyModel(temp.Path, "ggml-tiny.bin");
        var directory = Path.Join(temp.Path, "Models");
        var mode = File.GetUnixFileMode(directory);
        try
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                plugin.DeleteModelAsync("tiny", CancellationToken.None));
            Assert.Equal("tiny", plugin.SelectedModelId);
            Assert.True(plugin.IsModelDownloaded("tiny"));
        }
        finally
        {
            File.SetUnixFileMode(directory, mode);
        }

        await plugin.DeleteModelAsync("tiny", CancellationToken.None);
        Assert.False(plugin.IsModelDownloaded("tiny"));
        Assert.Null(plugin.SelectedModelId);
    }

    [Fact]
    public void ProviderDisplayName_IsEnglishWithoutACatalogAndFollowsTheInterfaceLanguage()
    {
        using var plugin = new WhisperCppPlugin();
        Assert.Equal("Local (whisper.cpp)", plugin.ProviderDisplayName);

        plugin.SetLocalization(new TypeWhisper.Linux.Services.Plugins.PluginLocalization(
            Path.Join(PluginCatalogTestData.PluginsDirectory, "TypeWhisper.Plugin.WhisperCpp"), "de"));

        Assert.Equal("Lokal (whisper.cpp)", plugin.ProviderDisplayName);
    }

    [Fact]
    public void InitializeCudaDependencies_CustomPluginAssetDirectory_UsesSharedConfiguredRoot()
    {
        using var temp = new TempAssetDir();
        var storageRoot = Path.Join(temp.Path, "selected-storage");
        var pluginAssetDirectory = Path.Join(
            storageRoot,
            "PluginData",
            "com.typewhisper.whisper-cpp"
        );
        var host = CreateHostMock(pluginAssetDirectory);
        using var plugin = new WhisperCppPlugin();

        plugin.InitializeCudaDependenciesForTests(host.Object);

        Assert.Equal(
            Path.Join(storageRoot, "Runtimes", "cuda"),
            plugin.CudaRuntimeCacheRootForTests
        );

        // Moving the model storage while the plugin is active moves the runtime it checks and clears.
        var movedRoot = Path.Join(temp.Path, "moved-storage");
        host.SetupGet(h => h.PluginAssetDirectory)
            .Returns(Path.Join(movedRoot, "PluginData", "com.typewhisper.whisper-cpp"));
        _ = plugin.IsCudaRuntimeProvisioned;
        Assert.Equal(Path.Join(movedRoot, "Runtimes", "cuda"), plugin.CudaRuntimeCacheRootForTests);

        // So does turning the plugin off and on again.
        movedRoot = Path.Join(temp.Path, "moved-again");
        host.SetupGet(h => h.PluginAssetDirectory)
            .Returns(Path.Join(movedRoot, "PluginData", "com.typewhisper.whisper-cpp"));
        plugin.InitializeCudaDependenciesForTests(host.Object);
        Assert.Equal(Path.Join(movedRoot, "Runtimes", "cuda"), plugin.CudaRuntimeCacheRootForTests);
    }

    [Fact]
    public async Task AccumulateSegmentsAsync_SpeechThenTrailingSilence_UsesMinimumProbability()
    {
        var result = await WhisperCppPlugin.AccumulateSegmentsAsync(
            AsAsyncEnumerable(
                Segment("  Hello world.  ", 0.05f, language: "en", endSeconds: 1.25),
                Segment(" Thank you. ", 0.95f, language: "en", endSeconds: 1.5)
            ),
            TranscriptionNoSpeechThreshold
        );

        Assert.Equal("Hello world.", result.Text);
        Assert.Equal(0.05f, result.NoSpeechProbability);
        Assert.Equal("en", result.DetectedLanguage);
        Assert.Equal(1.5, result.DurationSeconds);
    }

    [Fact]
    public async Task AccumulateSegmentsAsync_MeasuredDuration_ReportsInputLengthNotLastSegmentEnd()
    {
        // 39273 frames at 16 kHz, whose last whisper segment ended at 2.0s.
        var wav = WavEncoder.Encode(new float[39_273]);

        var result = await WhisperCppPlugin.AccumulateSegmentsAsync(
            AsAsyncEnumerable(Segment("The meeting starts tomorrow morning.", 0.05f, endSeconds: 2.0)),
            TranscriptionNoSpeechThreshold,
            WhisperCppPlugin.CalculateWavDurationSeconds(wav)
        );

        Assert.Equal(2.4545625, result.DurationSeconds, precision: 9);
    }

    [Fact]
    public void CalculateWavDurationSeconds_ReadsTheDataChunkAndRejectsMalformedHeaders()
    {
        Assert.Equal(2.0, WhisperCppPlugin.CalculateWavDurationSeconds(WavEncoder.Encode(new float[32_000])), precision: 9);
        Assert.Equal(0, WhisperCppPlugin.CalculateWavDurationSeconds([]));
        Assert.Equal(0, WhisperCppPlugin.CalculateWavDurationSeconds("RIFF\0\0\0\0WAVX"u8.ToArray()));
    }

    [Fact]
    public async Task AccumulateSegmentsAsync_AllSegmentsSilent_ReturnsEmptyTextAndMinimumProbability()
    {
        var result = await WhisperCppPlugin.AccumulateSegmentsAsync(
            AsAsyncEnumerable(Segment("Noise", 0.9f), Segment("Thank you.", 0.95f)),
            TranscriptionNoSpeechThreshold
        );

        Assert.Empty(result.Text);
        Assert.Equal(0.9f, result.NoSpeechProbability);
    }

    [Fact]
    public async Task AccumulateSegmentsAsync_NoSegments_ReturnsEmptyTextAndNullProbability()
    {
        var result = await WhisperCppPlugin.AccumulateSegmentsAsync(
            AsAsyncEnumerable(),
            TranscriptionNoSpeechThreshold
        );

        Assert.Empty(result.Text);
        Assert.Null(result.NoSpeechProbability);
    }

    [Fact]
    public async Task AccumulateSegmentsAsync_MultipleSpeechSegments_JoinsTextAndUsesMinimumProbability()
    {
        var result = await WhisperCppPlugin.AccumulateSegmentsAsync(
            AsAsyncEnumerable(Segment(" First ", 0.1f), Segment(" second. ", 0.3f)),
            TranscriptionNoSpeechThreshold
        );

        Assert.Equal("First second.", result.Text);
        Assert.Equal(0.1f, result.NoSpeechProbability);
    }

    [Fact]
    public async Task AccumulateSegmentsAsync_SilenceThenSpeech_UsesMinimumProbabilityRegardlessOfOrder()
    {
        var result = await WhisperCppPlugin.AccumulateSegmentsAsync(
            AsAsyncEnumerable(Segment("Thank you.", 0.95f), Segment(" Speech ", 0.05f)),
            TranscriptionNoSpeechThreshold
        );

        Assert.Equal("Speech", result.Text);
        Assert.Equal(0.05f, result.NoSpeechProbability);
    }

    [Fact]
    public void SupportedAccelerationBackends_IncludesCpuCudaAndVulkan()
    {
        var plugin = new WhisperCppPlugin();

        Assert.Contains(TranscriptionAccelerationBackend.Cpu, plugin.SupportedAccelerationBackends);
        Assert.Contains(
            TranscriptionAccelerationBackend.NvidiaCuda,
            plugin.SupportedAccelerationBackends);
        Assert.Contains(
            TranscriptionAccelerationBackend.Vulkan,
            plugin.SupportedAccelerationBackends);
    }

    [Fact]
    public void DefaultAccelerationStatus_ReportsCpu()
    {
        var plugin = new WhisperCppPlugin();

        Assert.Equal(TranscriptionAccelerationBackend.Cpu, plugin.AccelerationStatus.ActiveBackend);
        Assert.False(plugin.AccelerationStatus.RequiresRestart);
    }

    [Fact]
    public void SetAccelerationPreference_Vulkan_PreparesUntilLoaded()
    {
        using var plugin = new WhisperCppPlugin();
        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.Vulkan);
        Assert.Equal("Preparing Vulkan", plugin.AccelerationStatus.DisplayText);
        plugin.MarkNativeRuntimeLoadedForTests("vulkan");
        var loaded = plugin.CreateLoadedAccelerationStatus("vulkan", TranscriptionAccelerationPreference.Vulkan);
        Assert.Equal(TranscriptionAccelerationBackend.Vulkan, loaded.ActiveBackend);
        Assert.Equal("Using Vulkan", loaded.DisplayText);
    }

    [Theory]
    [InlineData("cpu", TranscriptionAccelerationPreference.Vulkan, true, "CPU", "Vulkan")]
    [InlineData("vulkan", TranscriptionAccelerationPreference.Cpu, false, "Vulkan", "CPU")]
    [InlineData("vulkan", TranscriptionAccelerationPreference.NvidiaCuda, true, "Vulkan", "NVIDIA CUDA")]
    [InlineData("cuda", TranscriptionAccelerationPreference.Vulkan, true, "NVIDIA CUDA", "Vulkan")]
    [InlineData("cpu", TranscriptionAccelerationPreference.NvidiaCuda, true, "CPU", "NVIDIA CUDA")]
    public void SetAccelerationPreference_RespectsNativePin(
        string pin, TranscriptionAccelerationPreference preference, bool restart,
        string pinnedName, string requestedName)
    {
        using var plugin = new WhisperCppPlugin();
        plugin.MarkNativeRuntimeLoadedForTests(pin);
        plugin.SetAccelerationPreference(preference);
        Assert.Equal(restart, plugin.AccelerationStatus.RequiresRestart);
        if (restart)
            Assert.Equal($"Process is pinned to {pinnedName}. Restart to switch to {requestedName}.",
                plugin.AccelerationStatus.Detail);
        else
            Assert.Equal(TranscriptionAccelerationBackend.Cpu, plugin.AccelerationStatus.ActiveBackend);
    }

    [Theory]
    [InlineData("libwhisper.so")]
    [InlineData("libggml-whisper.so")]
    [InlineData("libggml-vulkan-whisper.so")]
    [InlineData("libggml-cpu-whisper.so")]
    [InlineData("libggml-base-whisper.so")]
    public void VulkanPreflight_MissingRuntimeFile_RejectsBeforeNativeLoad(string missing)
    {
        using var temp = new TempAssetDir();
        var runtime = Path.Join(temp.Path, "runtimes", "vulkan", "linux-x64");
        Directory.CreateDirectory(runtime);
        foreach (var name in new[]
        {
            "libwhisper.so",
            "libggml-whisper.so",
            "libggml-vulkan-whisper.so",
            "libggml-cpu-whisper.so",
            "libggml-base-whisper.so",
        })
        {
            if (name != missing) File.WriteAllText(Path.Join(runtime, name), "fixture");
        }
        var detail = WhisperCppPlugin.CheckVulkanAvailability(temp.Path, () => null);
        Assert.NotNull(detail);
        Assert.Contains(missing, detail);
    }

    [Fact]
    public void VulkanPreflight_CompleteSet_Accepted()
    {
        using var temp = new TempAssetDir();
        var runtime = Path.Join(temp.Path, "runtimes", "vulkan", "linux-x64");
        Directory.CreateDirectory(runtime);
        foreach (var name in new[]
        {
            "libwhisper.so",
            "libggml-whisper.so",
            "libggml-vulkan-whisper.so",
            "libggml-cpu-whisper.so",
            "libggml-base-whisper.so",
        })
        {
            File.WriteAllText(Path.Join(runtime, name), "fixture");
        }
        var detail = WhisperCppPlugin.CheckVulkanAvailability(temp.Path, () => null);
        Assert.Null(detail);
    }

    [Theory]
    [InlineData("The system Vulkan loader (libvulkan.so.1) is not installed.")]
    [InlineData("No Vulkan GPU found.")]
    public void VulkanPreflight_UnavailableHost_PreservesReason(string reason)
    {
        using var temp = new TempAssetDir();
        var detail = WhisperCppPlugin.CheckVulkanAvailability(temp.Path, () => reason);
        Assert.Equal(reason, detail);
    }

    [Fact]
    public void SetAccelerationPreference_Cpu_TracksPreference()
    {
        var plugin = new WhisperCppPlugin();

        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);

        Assert.Equal(TranscriptionAccelerationPreference.Cpu, plugin.AccelerationPreference);
        Assert.Equal(TranscriptionAccelerationBackend.Cpu, plugin.AccelerationStatus.ActiveBackend);
    }

    [Fact]
    public void SetAccelerationPreference_NvidiaCuda_TracksPreferenceAndShowsPending()
    {
        var plugin = new WhisperCppPlugin();

        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.NvidiaCuda);

        Assert.Equal(
            TranscriptionAccelerationPreference.NvidiaCuda,
            plugin.AccelerationPreference);
        Assert.Equal(
            TranscriptionAccelerationBackend.NvidiaCuda,
            plugin.AccelerationStatus.ActiveBackend);
    }

    [Fact]
    public void SetAccelerationPreference_NvidiaCuda_WhenRuntimePinnedToCpu_RequiresRestart()
    {
        var plugin = new WhisperCppPlugin();
        plugin.MarkNativeRuntimeLoadedForTests("cpu");

        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.NvidiaCuda);

        Assert.Equal(
            TranscriptionAccelerationPreference.NvidiaCuda,
            plugin.AccelerationPreference);
        // The native runtime is pinned to CPU; the request is surfaced as
        // restart-required rather than silently dropped.
        Assert.Equal(TranscriptionAccelerationBackend.Cpu, plugin.AccelerationStatus.ActiveBackend);
        Assert.True(plugin.AccelerationStatus.RequiresRestart);
        Assert.NotNull(plugin.AccelerationStatus.Detail);
        Assert.Contains(
            "restart",
            plugin.AccelerationStatus.Detail!,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SetAccelerationPreference_Cpu_WhenRuntimePinnedToCuda_DoesNotRequireRestart()
    {
        var plugin = new WhisperCppPlugin();
        plugin.MarkNativeRuntimeLoadedForTests("cuda");

        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);

        Assert.Equal(TranscriptionAccelerationPreference.Cpu, plugin.AccelerationPreference);
        // A [Cuda]-pinned native runtime can run CPU compute by rebuilding the factory
        // with UseGpu=false — no restart, just a reload. The status reflects the pending
        // switch to CPU rather than reporting a (false) restart requirement.
        Assert.Equal(TranscriptionAccelerationBackend.Cpu, plugin.AccelerationStatus.ActiveBackend);
        Assert.False(plugin.AccelerationStatus.RequiresRestart);
    }

    [Fact]
    public void SetAccelerationPreference_WhenCudaPinnedRunningCpu_TogglesWithoutRestart()
    {
        var plugin = new WhisperCppPlugin();
        // Models a first-load GPU-context failure: the native runtime pinned [Cuda] but
        // the factory fell back to CPU compute. A later CUDA preference must NOT report
        // restart-required (the [Cuda] .so set is already loaded; GPU is a reload away).
        plugin.MarkNativeRuntimeLoadedForTests("cuda", effectiveCompute: "cpu");

        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.NvidiaCuda);
        Assert.Equal(
            TranscriptionAccelerationBackend.NvidiaCuda,
            plugin.AccelerationStatus.ActiveBackend);
        Assert.False(plugin.AccelerationStatus.RequiresRestart);

        // And switching back to CPU stays on CPU, still without a restart.
        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        Assert.Equal(TranscriptionAccelerationBackend.Cpu, plugin.AccelerationStatus.ActiveBackend);
        Assert.False(plugin.AccelerationStatus.RequiresRestart);
    }

    // The on-demand CUDA runtime is downloaded into NativeDirectory, but Whisper.net
    // is pointed at it via RuntimeOptions.LibraryPath. Its loader takes
    // Path.GetDirectoryName(LibraryPath) and appends runtimes/cuda/<platform>-<arch>.
    // This contract is what makes the downloaded runtime resolvable; assert the two
    // properties stay in lockstep so a layout change can't silently break GPU loads.
    [Fact]
    public void WhisperCudaRuntimeInstaller_LibraryPath_ResolvesToNativeDirectory()
    {
        using var http = new HttpClient();
        var root = Path.Join(Path.GetTempPath(), "tw-whisper-cuda-" + Guid.NewGuid().ToString("N"));
        var installer = new WhisperCudaRuntimeInstaller(root, http);

        // Mirrors the directory Whisper.net's NativeLibraryLoader searches for
        // linux-x64: LibraryPath's parent + runtimes/cuda/linux-x64.
        var loaderSearchDir = Path.Join(
            Path.GetDirectoryName(installer.LibraryPath)!,
            "runtimes",
            "cuda",
            "linux-x64");

        Assert.Equal(installer.NativeDirectory, loaderSearchDir);
        Assert.False(installer.IsInstalled); // nothing extracted into a fresh temp root
    }

    // The csproj pins Whisper.net / Whisper.net.Runtime, and the on-demand CUDA build
    // is the whisper.net.runtime.cuda.linux nu pkg at WhisperCudaRuntimeInstaller.
    // RuntimeVersion. whisper.cpp's native ABI isn't stable across releases, so if
    // these drift the downloaded CUDA runtime fails to load against the managed
    // binding. Fail the build the moment they diverge, as the csproj comment promises.
    [Fact]
    public void WhisperNetPackageVersions_StayInLockStepWithCudaRuntimeVersion()
    {
        var csproj = File.ReadAllText(WhisperCppCsprojPath());

        var managed = WhisperNetVersionRegex().Match(csproj);
        var runtime = WhisperNetRuntimeVersionRegex().Match(csproj);
        var vulkan = WhisperNetVulkanRuntimeVersionRegex().Match(csproj);

        Assert.True(managed.Success, "Could not find the Whisper.net <PackageReference> in the csproj.");
        Assert.True(runtime.Success, "Could not find the Whisper.net.Runtime <PackageReference> in the csproj.");
        Assert.True(vulkan.Success, "Could not find the Whisper.net.Runtime.Vulkan <PackageReference> in the csproj.");

        Assert.Equal(WhisperCudaRuntimeInstaller.RuntimeVersion, managed.Groups[1].Value);
        Assert.Equal(WhisperCudaRuntimeInstaller.RuntimeVersion, runtime.Groups[1].Value);
        Assert.Equal(WhisperCudaRuntimeInstaller.RuntimeVersion, vulkan.Groups[1].Value);
    }

    [GeneratedRegex("""<PackageReference\s+Include="Whisper\.net"\s+Version="([^"]+)"\s*/>""")]
    private static partial Regex WhisperNetVersionRegex();

    [GeneratedRegex("""<PackageReference\s+Include="Whisper\.net\.Runtime"\s+Version="([^"]+)"\s*/>""")]
    private static partial Regex WhisperNetRuntimeVersionRegex();

    [GeneratedRegex("""<PackageReference\s+Include="Whisper\.net\.Runtime\.Vulkan"\s+Version="([^"]+)"\s*/>""")]
    private static partial Regex WhisperNetVulkanRuntimeVersionRegex();

    // CI-portable state-machine test: a CUDA load whose backend is switched to CPU mid-
    // provision must abort rather than pin the process to a backend the user no longer
    // wants. The injected provisioner blocks inside EnsureReadyAsync so the test can flip
    // the backend before the post-provision re-check runs. No native load is reached.
    [Fact]
    public async Task LoadModelAsync_BackendSwitchedDuringProvision_AbortsLoad()
    {
        // EnsureCudaRuntimeReadyAsync's Linux-x64 platform gate throws before the fake
        // provisioner runs on unsupported hosts, so `Started` would never complete and the
        // await below would hang. The CI/dev target is Linux x64; skip elsewhere.
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        using var temp = new TempAssetDir();
        var host = CreateHostMock(temp.Path);
        var provisioner = new BlockingProvisioner();
        var installer = new NoopWhisperInstaller(temp.Path);
        using var loadCts = new CancellationTokenSource();
        Task? loadTask = null;

        try
        {
            var plugin = new WhisperCppPlugin();
            plugin.SetCudaDependenciesForTests(provisioner, installer);
            await plugin.ActivateAsync(host.Object);
            WriteDummyModel(temp.Path, "ggml-tiny.bin");

            plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.NvidiaCuda);
            var runningLoadTask = plugin.LoadModelAsync("tiny", loadCts.Token);
            loadTask = runningLoadTask;

            // ReSharper disable once MethodSupportsCancellation -- fixed hang-guard; wiring loadCts.Token here would make the deadline racy with the finally's teardown cancel instead of fixed.
            await provisioner.Started.WaitAsync(s_coordinationTimeout);
            // User switches to CPU while the (blocked) CUDA provision is in flight.
            plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
            provisioner.Release();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                // ReSharper disable once MethodSupportsCancellation -- fixed hang-guard; wiring loadCts.Token here would make the deadline racy with the finally's teardown cancel instead of fixed.
                () => runningLoadTask.WaitAsync(s_coordinationTimeout)
            );
            Assert.Contains("Compute backend changed", ex.Message);
        }
        finally
        {
            provisioner.Release();
            // ReSharper disable once MethodHasAsyncOverload -- synchronous Cancel is the teardown signal; CancelAsync buys nothing in cleanup.
            loadCts.Cancel();
            await CompleteBestEffort(loadTask);
        }
    }

    [Theory]
    [InlineData("old")]
    [InlineData("new")]
    [InlineData(null)]
    public async Task LoadModelAsync_StorageMovedDuringProvision_LoadsRuntimeFromTheFolderThatHasIt(string? runtimeIn)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        using var temp = new TempAssetDir();
        var oldDir = Path.Join(temp.Path, "old", "PluginData", "com.typewhisper.whisper-cpp");
        var newDir = Path.Join(temp.Path, "new", "PluginData", "com.typewhisper.whisper-cpp");
        var host = CreateHostMock(oldDir);
        var provisioner = new BlockingProvisioner();
        var installer = new NoopWhisperInstaller(oldDir);
        using var loadCts = new CancellationTokenSource();
        Task? loadTask = null;
        var originalLibraryPath = RuntimeOptions.LibraryPath;
        var originalLibraryOrder = RuntimeOptions.RuntimeLibraryOrder;
        string? libraryPath = null;
        string? loadedModelPath = null;

        try
        {
            var plugin = new WhisperCppPlugin
            {
                TryLoadCudaLibraries = _ => null,
                OpenFactory = (modelPath, _) =>
                {
                    loadedModelPath = modelPath;
                    libraryPath = RuntimeOptions.LibraryPath;
                    throw new InvalidOperationException("No native load in tests.");
                },
            };
            plugin.SetCudaDependenciesForTests(provisioner, installer, oldDir);
            await plugin.ActivateAsync(host.Object);
            WriteDummyModel(oldDir, "ggml-tiny.bin");
            plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.NvidiaCuda);
            var runningLoadTask = plugin.LoadModelAsync("tiny", loadCts.Token);
            loadTask = runningLoadTask;

            // ReSharper disable once MethodSupportsCancellation -- fixed hang-guard; wiring loadCts.Token here would make the deadline racy with the finally's teardown cancel instead of fixed.
            await provisioner.Started.WaitAsync(s_coordinationTimeout);
            var populated = runtimeIn is null
                ? null
                : new WhisperCudaRuntimeInstaller(runtimeIn == "new" ? newDir : oldDir, new HttpClient());
            if (populated is not null)
                WriteDummyRuntime(populated);
            if (runtimeIn == "new")
            {
                Directory.Move(Path.Join(oldDir, "Models"), Path.Join(newDir, "Models"));
            }

            host.SetupGet(h => h.PluginAssetDirectory).Returns(newDir);
            _ = plugin.IsCudaRuntimeProvisioned;
            provisioner.Release();

            await Assert.ThrowsAsync<InvalidOperationException>(
                // ReSharper disable once MethodSupportsCancellation -- fixed hang-guard; wiring loadCts.Token here would make the deadline racy with the finally's teardown cancel instead of fixed.
                () => runningLoadTask.WaitAsync(s_coordinationTimeout)
            );
            // A native load without the runtime would fail until a restart, so none is tried.
            Assert.Equal(populated?.LibraryPath, libraryPath);
            Assert.Equal(
                runtimeIn is null ? null : Path.Join(runtimeIn == "new" ? newDir : oldDir, "Models", "ggml-tiny.bin"),
                loadedModelPath
            );
        }
        finally
        {
            provisioner.Release();
            // ReSharper disable once MethodHasAsyncOverload -- synchronous Cancel is the teardown signal; CancelAsync buys nothing in cleanup.
            loadCts.Cancel();
            await CompleteBestEffort(loadTask);
            RuntimeOptions.LibraryPath = originalLibraryPath;
            RuntimeOptions.RuntimeLibraryOrder = originalLibraryOrder;
        }
    }

    // Once Whisper.net's one-shot native loader has failed (poisoned static), a subsequent
    // load must fail fast with the restart-required message and NOT re-enter FromPath.
    [Fact]
    public async Task LoadModelAsync_AfterNativeRuntimeLoadFailed_FailsFastWithRestartMessage()
    {
        using var temp = new TempAssetDir();
        var host = CreateHostMock(temp.Path);

        var plugin = new WhisperCppPlugin();
        await plugin.ActivateAsync(host.Object);
        WriteDummyModel(temp.Path, "ggml-tiny.bin");
        plugin.MarkNativeRuntimeLoadFailedForTests();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => plugin.LoadModelAsync("tiny", CancellationToken.None));
        Assert.Contains("restart", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // An empty or zero-filled library fails to load instead of crashing the worker.
    [Theory]
    [InlineData(0)]
    [InlineData(4096)]
    public async Task LoadModelAsync_DamagedCudaLibrary_TranscribesOnTheCpuAndSaysWhy(int zeroBytes)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        using var temp = new TempAssetDir();
        var installer = new NoopWhisperInstaller(temp.Path);
        Directory.CreateDirectory(installer.NativeDirectory);
        var cpuRuntime = Path.Join(AppContext.BaseDirectory, "runtimes", "linux-x64");
        foreach (var library in Directory.GetFiles(cpuRuntime, "*.so"))
            File.Copy(library, Path.Join(installer.NativeDirectory, Path.GetFileName(library)));
        await File.WriteAllBytesAsync(
            Path.Join(installer.NativeDirectory, "libggml-cuda-whisper.so"), new byte[zeroBytes]);
        WriteUntrainedModel(temp.Path, "ggml-tiny.bin");

        var provisioner = new BlockingProvisioner();
        provisioner.Release();
        using var plugin = new WhisperCppPlugin();
        plugin.SetCudaDependenciesForTests(provisioner, installer);
        await plugin.ActivateAsync(CreateHostMock(temp.Path).Object);
        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.NvidiaCuda);

        await plugin.LoadModelAsync("tiny", CancellationToken.None);
        await plugin.TranscribeAsync(WavEncoder.Encode(new float[16_000]), "en", false, null, CancellationToken.None);

        Assert.Equal(TranscriptionAccelerationBackend.Cpu, plugin.AccelerationStatus.ActiveBackend);
        Assert.Contains("Status.CudaLoadFailed", plugin.AccelerationStatus.Detail, StringComparison.Ordinal);
        Assert.Equal(TranscriptionAccelerationPreference.NvidiaCuda, plugin.AccelerationPreference);
    }

    [Theory]
    [InlineData(true, 0, 0.1)]
    [InlineData(false, 0.7, 0.73)]
    public async Task CudaDownloadProgress_LeavesOutLibrariesThatAreAlreadyThere(
        bool librariesPresent, double afterLibraries, double atTenPercentOfTheRuntime)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        using var temp = new TempAssetDir();
        using var plugin = new WhisperCppPlugin();
        plugin.SetCudaDependenciesForTests(
            new ReadyProvisioner(temp.Path, librariesPresent), new TenPercentInstaller(temp.Path));
        var progress = new RecordedProgress();

        await plugin.EnsureCudaRuntimeReadyAsync(progress, CancellationToken.None);

        Assert.Equal([afterLibraries, atTenPercentOfTheRuntime], await progress.WaitForAsync(2));
    }

    private sealed class ReadyProvisioner : CudaRuntimeProvisioner
    {
        public ReadyProvisioner(string root, bool librariesPresent)
            : base(root, new HttpClient())
        {
            SystemLibraryProbeForTests = _ => librariesPresent;
        }

        public override Task EnsureReadyAsync(CudaRuntimeProfile profile, IProgress<double>? progress, CancellationToken ct)
        {
            progress?.Report(1);
            return Task.CompletedTask;
        }
    }

    private sealed class TenPercentInstaller(string root) : WhisperCudaRuntimeInstaller(root, new HttpClient())
    {
        public override Task EnsureInstalledAsync(IProgress<double>? progress, CancellationToken ct)
        {
            progress?.Report(0.1);
            return Task.CompletedTask;
        }
    }

    // whisper.cpp accepts a model without tensors "for testing", so a header is enough to run it.
    private static void WriteUntrainedModel(string assetDir, string fileName)
    {
        WriteDummyModel(assetDir, fileName);
        using var writer = new BinaryWriter(File.Create(Path.Join(assetDir, "Models", fileName)));
        const int mels = 80;
        const int fftBins = 201;
        // Magic, then vocabulary, audio (context, state, heads, layers), text (the same), mels, float16.
        foreach (var value in new[] { 0x67676d6c, 51865, 1500, 64, 1, 4, 448, 64, 1, 4, mels, 1, mels, fftBins })
            writer.Write(value);
        writer.Write(new byte[mels * fftBins * sizeof(float)]);
        // No vocabulary entries; whisper.cpp fills them in.
        writer.Write(0);
    }

    private static Mock<IPluginHostServices> CreateHostMock(string assetDir)
    {
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.PluginDataDirectory).Returns(assetDir);
        host.Setup(h => h.PluginAssetDirectory).Returns(assetDir);
        return host;
    }

    private static void WriteDummyModel(string assetDir, string fileName)
    {
        var modelsDir = Path.Join(assetDir, "Models");
        Directory.CreateDirectory(modelsDir);
        File.WriteAllText(Path.Join(modelsDir, fileName), "dummy");
    }

    private static void WriteDummyRuntime(WhisperCudaRuntimeInstaller installer)
    {
        Directory.CreateDirectory(installer.NativeDirectory);
        foreach (var file in new[]
                 {
                     "libggml-base-whisper.so", "libggml-cpu-whisper.so", "libggml-cuda-whisper.so",
                     "libggml-whisper.so", "libwhisper.so",
                 })
            File.WriteAllText(Path.Join(installer.NativeDirectory, file), "dummy");
        Assert.True(installer.IsInstalled);
    }

    private static WhisperCppTranscriptionSegment Segment(
        string text,
        float noSpeechProbability,
        string? language = null,
        double endSeconds = 0
    ) => new(text, language, TimeSpan.FromSeconds(endSeconds), noSpeechProbability);

    private static async IAsyncEnumerable<WhisperCppTranscriptionSegment> AsAsyncEnumerable(
        params WhisperCppTranscriptionSegment[] segments
    )
    {
        foreach (var segment in segments)
        {
            await Task.Yield();
            yield return segment;
        }
    }

    private static async Task CompleteBestEffort(Task? task)
    {
        if (task is null)
            return;

        try
        {
            await task.WaitAsync(s_coordinationTimeout);
        }
        catch
        {
            // Cleanup is observation-only and must remain bounded.
        }
    }

    // A provisioner that blocks inside EnsureReadyAsync until released, signaling when it
    // has started so a test can deterministically interleave a backend switch.
    private sealed class BlockingProvisioner : CudaRuntimeProvisioner
    {
        private readonly TaskCompletionSource _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public BlockingProvisioner()
            : base(Path.GetTempPath(), new HttpClient()) { }

        public Task Started => _started.Task;

        public void Release() => _release.TrySetResult();

        public override async Task EnsureReadyAsync(
            CudaRuntimeProfile profile,
            IProgress<double>? progress,
            CancellationToken ct)
        {
            _started.TrySetResult();
            await _release.Task.WaitAsync(ct);
        }
    }

    private sealed class NoopWhisperInstaller : WhisperCudaRuntimeInstaller
    {
        public NoopWhisperInstaller(string root)
            : base(root, new HttpClient()) { }

        public override Task EnsureInstalledAsync(IProgress<double>? progress, CancellationToken ct)
        {
            progress?.Report(1.0);
            return Task.CompletedTask;
        }
    }

    private sealed class TempAssetDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Join(
            System.IO.Path.GetTempPath(),
            "tw-whisper-asset-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // best effort
            }
        }
    }

    // Resolve the plugin csproj relative to THIS test file so the assertion doesn't
    // depend on the csproj being copied to test output (mirrors LocalizationResourcesTests).
    private static string WhisperCppCsprojPath([CallerFilePath] string thisFile = "")
    {
        var testDir = Path.GetDirectoryName(thisFile)!;
        return Path.GetFullPath(
            Path.Join(
                testDir, "..", "..",
                "plugins", "TypeWhisper.Plugin.WhisperCpp",
                "TypeWhisper.Plugin.WhisperCpp.csproj"));
    }
}

public partial class SherpaOnnxPluginTests
{
    private static readonly TimeSpan s_coordinationTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void InitializeCudaDependencies_CustomPluginAssetDirectory_UsesSharedConfiguredRoot()
    {
        using var temp = new TempAssetDir();
        var storageRoot = Path.Join(temp.Path, "selected-storage");
        var pluginAssetDirectory = Path.Join(
            storageRoot,
            "PluginData",
            "com.typewhisper.sherpa-onnx"
        );
        var host = CreateHostMock(pluginAssetDirectory);
        using var plugin = new SherpaOnnxPlugin();

        plugin.InitializeCudaDependenciesForTests(host.Object);

        Assert.Equal(
            Path.Join(storageRoot, "Runtimes", "cuda"),
            plugin.CudaRuntimeCacheRootForTests
        );

        // Moving the model storage while the plugin is active moves the runtime it checks and clears.
        var movedRoot = Path.Join(temp.Path, "moved-storage");
        host.SetupGet(h => h.PluginAssetDirectory)
            .Returns(Path.Join(movedRoot, "PluginData", "com.typewhisper.sherpa-onnx"));
        _ = plugin.IsCudaRuntimeProvisioned;
        Assert.Equal(Path.Join(movedRoot, "Runtimes", "cuda"), plugin.CudaRuntimeCacheRootForTests);

        // So does turning the plugin off and on again.
        movedRoot = Path.Join(temp.Path, "moved-again");
        host.SetupGet(h => h.PluginAssetDirectory)
            .Returns(Path.Join(movedRoot, "PluginData", "com.typewhisper.sherpa-onnx"));
        plugin.InitializeCudaDependenciesForTests(host.Object);
        Assert.Equal(Path.Join(movedRoot, "Runtimes", "cuda"), plugin.CudaRuntimeCacheRootForTests);
    }

    [Fact]
    public void SupportedAccelerationBackends_IsCpuAndNvidiaCuda()
    {
        var plugin = new SherpaOnnxPlugin();

        Assert.Contains(TranscriptionAccelerationBackend.Cpu, plugin.SupportedAccelerationBackends);
        Assert.Contains(
            TranscriptionAccelerationBackend.NvidiaCuda,
            plugin.SupportedAccelerationBackends);
    }

    [Fact]
    public void DefaultAccelerationStatus_ReportsCpu()
    {
        var plugin = new SherpaOnnxPlugin();

        Assert.Equal(TranscriptionAccelerationBackend.Cpu, plugin.AccelerationStatus.ActiveBackend);
        Assert.False(plugin.AccelerationStatus.RequiresRestart);
    }

    [Fact]
    public async Task SetAccelerationPreference_NvidiaCuda_TracksPreferenceAndShowsPending()
    {
        var plugin = new SherpaOnnxPlugin();
        var host = CreateHost();
        await plugin.ActivateAsync(host);

        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.NvidiaCuda);

        Assert.Equal(
            TranscriptionAccelerationPreference.NvidiaCuda,
            plugin.AccelerationPreference);
        // Pending until the next model load actually provisions + pins the runtime.
        Assert.Equal(
            TranscriptionAccelerationBackend.NvidiaCuda,
            plugin.AccelerationStatus.ActiveBackend);
    }

    [Fact]
    public void SetAccelerationPreference_NvidiaCuda_WhenRuntimePinnedToCpu_RequiresRestart()
    {
        var plugin = new SherpaOnnxPlugin();
        plugin.MarkNativeRuntimeLoadedForTests("cpu");

        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.NvidiaCuda);

        Assert.Equal(
            TranscriptionAccelerationPreference.NvidiaCuda,
            plugin.AccelerationPreference);
        Assert.Equal(TranscriptionAccelerationBackend.Cpu, plugin.AccelerationStatus.ActiveBackend);
        Assert.True(plugin.AccelerationStatus.RequiresRestart);
        Assert.NotNull(plugin.AccelerationStatus.Detail);
        Assert.Contains(
            "restart",
            plugin.AccelerationStatus.Detail!,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SetAccelerationPreference_Cpu_WhenRuntimePinnedToCuda_DoesNotRequireRestart()
    {
        var plugin = new SherpaOnnxPlugin();
        plugin.MarkNativeRuntimeLoadedForTests("cuda");

        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);

        Assert.Equal(TranscriptionAccelerationPreference.Cpu, plugin.AccelerationPreference);
        // A CUDA-wired ORT runtime can build a CPU recognizer with no restart — just a
        // reload. The status reflects the switch to CPU rather than a (false) restart flag.
        Assert.Equal(TranscriptionAccelerationBackend.Cpu, plugin.AccelerationStatus.ActiveBackend);
        Assert.False(plugin.AccelerationStatus.RequiresRestart);
    }

    [Fact]
    public void SetAccelerationPreference_WhenCudaWiredRunningCpu_TogglesWithoutRestart()
    {
        var plugin = new SherpaOnnxPlugin();
        // Models a first-load CUDA-recognizer failure: the CUDA ORT runtime is wired into
        // the process, but the recognizer fell back to CPU. A later CUDA preference must
        // NOT report restart-required (a CUDA recognizer is just a reload away).
        plugin.MarkNativeRuntimeLoadedForTests("cuda", effectiveProvider: "cpu");

        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.NvidiaCuda);
        Assert.False(plugin.AccelerationStatus.RequiresRestart);

        // Switching back to CPU stays on CPU, still without a restart.
        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        Assert.Equal(TranscriptionAccelerationBackend.Cpu, plugin.AccelerationStatus.ActiveBackend);
        Assert.False(plugin.AccelerationStatus.RequiresRestart);
    }

    // The GPU runtime tarball is downloaded then dlopen'd, so its integrity is pinned
    // by SHA-256 and verified before extraction. Lock in the fail-closed contract: a
    // download whose bytes don't match the pinned digest must throw (so it never
    // reaches extraction), rather than silently caching unverified native code.
    [Fact]
    public void SherpaCudaRuntimeInstaller_VerifySha256_RejectsArtifactNotMatchingPinnedDigest()
    {
        var path = Path.Join(
            Path.GetTempPath(),
            "tw-sherpa-cuda-bad-" + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(path, "not the real sherpa-onnx GPU tarball");
        try
        {
            var ex = Assert.Throws<InvalidOperationException>(
                () => SherpaCudaRuntimeInstaller.VerifySha256(path));
            Assert.Contains("Checksum mismatch", ex.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // libonnxruntime_providers_cuda.so MUST be extracted (so ORT can discover it next
    // to libonnxruntime.so and load it host-first at session creation) but MUST NEVER
    // be preloaded directly: its ELF constructors dereference a ProviderHost that
    // libonnxruntime.so installs only when IT loads the provider through its own
    // provider-bridge. dlopen'ing it ourselves runs those constructors with a null
    // host → uncatchable segfault. Lock the invariant so a future "preload everything"
    // refactor can't silently reintroduce it (see SherpaOnnxNativeRuntime.PreloadOrder).
    [Fact]
    public void SherpaCudaProvider_IsExtractedButNeverPreloaded()
    {
        Assert.Contains(
            "libonnxruntime_providers_cuda.so",
            SherpaCudaRuntimeInstaller.CoreRuntimeFiles);
        Assert.DoesNotContain(
            "libonnxruntime_providers_cuda.so",
            SherpaOnnxNativeRuntime.PreloadOrder);
    }

    // The csproj pins org.k2fsa.sherpa.onnx, and the on-demand GPU build is the
    // v{RuntimeVersion} release tarball at SherpaCudaRuntimeInstaller. sherpa-onnx's
    // C API isn't ABI-stable across releases, so if the managed package and the GPU
    // runtime version drift the downloaded native libs fail to load against the
    // binding. The version is embedded separately in RuntimeVersion, AssetFileName,
    // and DownloadUrl — assert all of them stay in lockstep with the csproj so a
    // partial bump fails the build (mirrors WhisperNetPackageVersions above).
    [Fact]
    public void SherpaOnnxPackageVersion_StaysInLockStepWithCudaRuntimeVersion()
    {
        var csproj = File.ReadAllText(SherpaOnnxCsprojPath());

        var managed = SherpaOnnxVersionRegex().Match(csproj);

        Assert.True(
            managed.Success,
            "Could not find the org.k2fsa.sherpa.onnx <PackageReference> in the csproj.");

        var version = managed.Groups[1].Value;
        // RuntimeVersion is the tag form ("v1.12.23"); the csproj pins the bare version.
        Assert.Equal(
            version,
            SherpaCudaRuntimeInstaller.RuntimeVersion.TrimStart('v'));
        Assert.Contains(
            version,
            SherpaCudaRuntimeInstaller.AssetFileName);
        Assert.Contains(
            version,
            SherpaCudaRuntimeInstaller.DownloadUrl);
    }

    [GeneratedRegex("""<PackageReference\s+Include="org\.k2fsa\.sherpa\.onnx"\s+Version="([^"]+)"\s*/>""")]
    private static partial Regex SherpaOnnxVersionRegex();

    // Resolve the plugin csproj relative to THIS test file (mirrors WhisperCppCsprojPath).
    private static string SherpaOnnxCsprojPath([CallerFilePath] string thisFile = "")
    {
        var testDir = Path.GetDirectoryName(thisFile)!;
        return Path.GetFullPath(
            Path.Join(
                testDir, "..", "..",
                "plugins", "TypeWhisper.Plugin.SherpaOnnx",
                "TypeWhisper.Plugin.SherpaOnnx.csproj"));
    }

    private static IPluginHostServices CreateHost()
    {
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.PluginDataDirectory).Returns(Path.GetTempPath());
        return host.Object;
    }

    private static async Task CompleteBestEffort(Task? task)
    {
        if (task is null)
            return;

        try
        {
            await task.WaitAsync(s_coordinationTimeout);
        }
        catch
        {
            // Cleanup is observation-only and must remain bounded.
        }
    }

    // CI-portable state-machine test mirroring the whisper one: a CUDA load whose backend
    // is switched to CPU mid-provision must abort. The injected provisioner blocks inside
    // EnsureReadyAsync; once the backend is switched to CPU the wiring guard skips
    // ConfigureCudaRuntime entirely (the installer's RuntimeDirectory also points at a
    // non-existent temp dir as a further safeguard against any dlopen). The abort fires on
    // the post-provision re-check, before any recognizer.
    [Fact]
    public async Task LoadModelAsync_BackendSwitchedDuringProvision_AbortsLoad()
    {
        // EnsureCudaRuntimeReadyAsync's Linux-x64 platform gate throws before the fake
        // provisioner runs on unsupported hosts, so `Started` would never complete and the
        // await below would hang. The CI/dev target is Linux x64; skip elsewhere.
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        using var temp = new TempAssetDir();
        var host = CreateHostMock(temp.Path);
        var provisioner = new SherpaBlockingProvisioner();
        var installer = new NoopSherpaInstaller(temp.Path);
        using var loadCts = new CancellationTokenSource();
        Task? loadTask = null;

        try
        {
            var plugin = new SherpaOnnxPlugin();
            plugin.SetCudaDependenciesForTests(provisioner, installer);
            await plugin.ActivateAsync(host.Object);
            WriteParakeetModelFiles(temp.Path);

            plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.NvidiaCuda);
            var runningLoadTask = plugin.LoadModelAsync(
                "parakeet-tdt-0.6b",
                loadCts.Token
            );
            loadTask = runningLoadTask;

            // ReSharper disable once MethodSupportsCancellation -- fixed hang-guard; wiring loadCts.Token here would make the deadline racy with the finally's teardown cancel instead of fixed.
            await provisioner.Started.WaitAsync(s_coordinationTimeout);
            // User switches to CPU while the (blocked) CUDA provision is in flight.
            plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
            provisioner.Release();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                // ReSharper disable once MethodSupportsCancellation -- fixed hang-guard; wiring loadCts.Token here would make the deadline racy with the finally's teardown cancel instead of fixed.
                () => runningLoadTask.WaitAsync(s_coordinationTimeout)
            );
            Assert.Contains("Compute backend changed", ex.Message);
        }
        finally
        {
            provisioner.Release();
            // ReSharper disable once MethodHasAsyncOverload -- synchronous Cancel is the teardown signal; CancelAsync buys nothing in cleanup.
            loadCts.Cancel();
            await CompleteBestEffort(loadTask);
        }
    }

    [Fact]
    public async Task LoadModelAsync_NativeParseFailure_DeletesArtifactsAndMarksModelFetchable()
    {
        using var temp = new TempAssetDir();
        var host = CreateHostMock(temp.Path);
        using var plugin = new SherpaOnnxPlugin();
        plugin.SetHostForTests(host.Object);
        WriteParakeetModelFiles(temp.Path);
        plugin.SetParakeetRecognizerFactoryForTests(
            (_, _) => throw new InvalidOperationException(
                "Failed to load model because protobuf parsing failed."
            )
        );

        Assert.True(plugin.IsModelDownloaded("parakeet-tdt-0.6b"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => plugin.LoadModelAsync("parakeet-tdt-0.6b", CancellationToken.None)
        );

        Assert.Contains("protobuf parsing failed", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(plugin.IsModelDownloaded("parakeet-tdt-0.6b"));
        Assert.Empty(
            Directory.GetFiles(Path.Join(temp.Path, "Models", "parakeet-tdt-0.6b"))
        );
    }

    [Fact]
    public async Task LoadModelAsync_EnvironmentFailure_PreservesDownloadedArtifacts()
    {
        using var temp = new TempAssetDir();
        var host = CreateHostMock(temp.Path);
        using var plugin = new SherpaOnnxPlugin();
        plugin.SetHostForTests(host.Object);
        WriteParakeetModelFiles(temp.Path);
        plugin.SetParakeetRecognizerFactoryForTests(
            (_, _) => throw new InvalidOperationException(
                "CUDA execution provider failed to initialize because libcudnn was unavailable."
            )
        );

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => plugin.LoadModelAsync("parakeet-tdt-0.6b", CancellationToken.None)
        );

        Assert.Contains("CUDA execution provider", ex.Message);
        Assert.True(plugin.IsModelDownloaded("parakeet-tdt-0.6b"));
        Assert.Equal(
            4,
            Directory.GetFiles(Path.Join(temp.Path, "Models", "parakeet-tdt-0.6b")).Length
        );
    }

    [Fact]
    public void ArtifactPreflight_CanaryTokensWithoutBlank_AcceptedButStillStructurallyChecked()
    {
        using var temp = new TempAssetDir();
        var dir = WriteCanaryModelFiles(temp.Path);

        // Canary (attention encoder-decoder) has no blank token; preflight must accept
        // it, or a blank requirement would fail every Canary download and delete caches.
        SherpaOnnxPlugin.RunArtifactPreflightForTests("canary-180m-flash", dir);

        // The blank exemption must not switch off the remaining token checks.
        File.WriteAllText(Path.Join(dir, "tokens.txt"), "<unk> 0\n<pad> not-an-id\n");
        Assert.Throws<InvalidDataException>(
            () => SherpaOnnxPlugin.RunArtifactPreflightForTests("canary-180m-flash", dir)
        );
    }

    private static Mock<IPluginHostServices> CreateHostMock(string assetDir)
    {
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.PluginDataDirectory).Returns(assetDir);
        host.Setup(h => h.PluginAssetDirectory).Returns(assetDir);
        return host;
    }

    private static string WriteCanaryModelFiles(string assetDir)
    {
        var dir = Path.Join(assetDir, "Models", "canary-180m-flash");
        Directory.CreateDirectory(dir);
        foreach (var fileName in new[] { "encoder.int8.onnx", "decoder.int8.onnx" })
            File.WriteAllBytes(Path.Join(dir, fileName), [0x08, 0x09, 0x3a, 0x02, 0x12, 0x00]);

        // Real Canary vocab uses <unk>/<pad>/<|...|> tokens and no transducer blank symbol.
        File.WriteAllText(Path.Join(dir, "tokens.txt"), "<unk> 0\nfoo 1\n");
        return dir;
    }

    private static void WriteParakeetModelFiles(string assetDir)
    {
        var dir = Path.Join(assetDir, "Models", "parakeet-tdt-0.6b");
        Directory.CreateDirectory(dir);
        foreach (var fileName in new[]
                 {
                     "encoder.int8.onnx", "decoder.int8.onnx", "joiner.int8.onnx",
                 })
        {
            // Minimal ONNX protobuf framing (ir_version=9, non-empty graph) for the
            // structural preflight; the injected recognizer factory means these bytes
            // never reach the native loader.
            File.WriteAllBytes(
                Path.Join(dir, fileName),
                [0x08, 0x09, 0x3a, 0x02, 0x12, 0x00]
            );
        }

        File.WriteAllText(Path.Join(dir, "tokens.txt"), "<blk> 0\n");
    }

    private sealed class SherpaBlockingProvisioner : SherpaCuda.CudaRuntimeProvisioner
    {
        private readonly TaskCompletionSource _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SherpaBlockingProvisioner()
            : base(Path.GetTempPath(), new HttpClient()) { }

        public Task Started => _started.Task;

        public void Release() => _release.TrySetResult();

        public override async Task EnsureReadyAsync(
            SherpaCuda.CudaRuntimeProfile profile,
            IProgress<double>? progress,
            CancellationToken ct)
        {
            _started.TrySetResult();
            await _release.Task.WaitAsync(ct);
        }
    }

    private sealed class NoopSherpaInstaller : SherpaCudaRuntimeInstaller
    {
        public NoopSherpaInstaller(string root)
            : base(root, new HttpClient()) { }

        public override Task EnsureInstalledAsync(IProgress<double>? progress, CancellationToken ct)
        {
            progress?.Report(1.0);
            return Task.CompletedTask;
        }
    }

    private sealed class TempAssetDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Join(
            System.IO.Path.GetTempPath(),
            "tw-sherpa-asset-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // best effort
            }
        }
    }
}
