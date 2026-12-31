using Moq;
using System.Reflection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;
// ReSharper disable PropertyCanBeMadeInitOnly.Local

namespace TypeWhisper.PluginSystem.Tests;

public class ModelManagerServiceTests
{
    private readonly Mock<IActiveWindowService> _activeWindow = new();
    private readonly PluginEventBus _eventBus = new();
    private readonly PluginLoader _loader = new(
        TestPaths.NewTempPath("TypeWhisper.ModelManagerServiceTests.PluginData")
    );
    private readonly Mock<IProfileService> _profiles = new();
    private readonly Mock<ISettingsService> _settings = new();

    public ModelManagerServiceTests()
    {
        _profiles.Setup(p => p.Profiles).Returns([]);
    }

    [Fact]
    public void Engine_WithoutActiveModel_DoesNotFallbackToArbitraryConfiguredPlugin()
    {
        _settings
            .Setup(s => s.Current)
            .Returns(
                new AppSettings
                {
                    SelectedModelId = ModelManagerService.GetPluginModelId(
                        "com.typewhisper.sherpa-onnx",
                        "parakeet"
                    ),
                }
            );

        var pluginManager = CreatePluginManager(
            new FakeTranscriptionPlugin(
                "com.typewhisper.openai-compatible",
                true,
                "whisper"
            ),
            new FakeTranscriptionPlugin(
                "com.typewhisper.sherpa-onnx",
                true,
                null
            )
        );

        var sut = new ModelManagerService(pluginManager, _settings.Object);

        Assert.IsType<NoOpTranscriptionEngine>(sut.Engine);
        Assert.False(sut.Engine.IsModelLoaded);
    }

    [Fact]
    public async Task EnsureModelLoadedAsync_LoadsSelectedModel_WhenNoActiveModelExists()
    {
        const string pluginId = "com.typewhisper.sherpa-onnx";
        const string modelId = "parakeet";
        var fullModelId = ModelManagerService.GetPluginModelId(pluginId, modelId);

        _settings.Setup(s => s.Current).Returns(new AppSettings { SelectedModelId = fullModelId });

        var plugin = new FakeTranscriptionPlugin(
            pluginId,
            true,
            null,
            true
        );
        var pluginManager = CreatePluginManager(plugin);
        var sut = new ModelManagerService(pluginManager, _settings.Object);

        var loaded = await sut.EnsureModelLoadedAsync();

        Assert.True(loaded);
        Assert.Equal(fullModelId, sut.ActiveModelId);
        Assert.Equal(modelId, plugin.SelectedModelId);
        Assert.Equal(modelId, plugin.LastLoadedModelId);
        Assert.True(sut.Engine.IsModelLoaded);
    }

    [Fact]
    public async Task AcquireTranscriptionAsync_WithAFormerModelId_LoadsTheCurrentModel()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var formerModelId = ModelManagerService.GetPluginModelId("com.typewhisper.sherpa-onnx", "parakeet-retired");

        await using (var lease = await sut.AcquireTranscriptionAsync(formerModelId))
        {
            Assert.Same(plugin, lease.Plugin);
        }

        Assert.Equal(fullModelId, sut.ActiveModelId);
        Assert.Equal("parakeet", plugin.SelectedModelId);
        Assert.Equal("parakeet", ((FakeTranscriptionPlugin)plugin).LastLoadedModelId);
        // The live preview's no-load acquire matches the loaded model under either ID.
        await using var preview = await sut.TryAcquireTranscriptionAsync(formerModelId);
        Assert.NotNull(preview);
    }

    [Fact]
    public async Task EnsureModelLoadedAsync_WithAFormerGlobalSelection_LoadsTheCurrentModel()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        _settings.Setup(s => s.Current).Returns(new AppSettings
        {
            SelectedModelId = ModelManagerService.GetPluginModelId("com.typewhisper.sherpa-onnx", "parakeet-retired"),
        });

        Assert.True(await sut.EnsureModelLoadedAsync());

        Assert.Equal(fullModelId, sut.ActiveModelId);
        Assert.Equal("parakeet", plugin.SelectedModelId);
    }

    [Theory]
    [InlineData("plugin:com.typewhisper.sherpa-onnx:parakeet-retired", "plugin:com.typewhisper.sherpa-onnx:parakeet")]
    [InlineData("plugin:com.typewhisper.sherpa-onnx:parakeet", "plugin:com.typewhisper.sherpa-onnx:parakeet")]
    [InlineData("plugin:com.typewhisper.sherpa-onnx:unknown", "plugin:com.typewhisper.sherpa-onnx:unknown")]
    [InlineData("plugin:com.typewhisper.missing:parakeet-retired", "plugin:com.typewhisper.missing:parakeet-retired")]
    [InlineData("plugin:malformed", "plugin:malformed")]
    [InlineData("parakeet-retired", "parakeet-retired")]
    [InlineData(null, null)]
    public void ResolveCurrentModelId_MapsOnlyAFormerIdOfAKnownModel(string? modelId, string? expected)
    {
        using var sut = CreateServiceWithLoadableModel(out _, out _);

        Assert.Equal(expected, sut.ResolveCurrentModelId(modelId));
    }

    [Fact]
    public void FindTranscriptionModel_PrefersAModelsCurrentIdOverAnotherModelsFormerId()
    {
        PluginModelInfo[] models =
        [
            new("v2", "Version 2") { FormerIds = ["v1"] },
            new("v1", "Version 1, still offered"),
        ];

        Assert.Same(models[1], ModelManagerService.FindTranscriptionModel(models, "v1"));
        Assert.Same(models[0], ModelManagerService.FindTranscriptionModel(models, "v2"));
        Assert.Null(ModelManagerService.FindTranscriptionModel(models, "v0"));
    }

    [Fact]
    public async Task AcquireTranscriptionAsync_ReturnsLease_PinningLoadedPlugin()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);

        await using var lease = await sut.AcquireTranscriptionAsync(fullModelId);

        Assert.Same(plugin, lease.Plugin);
        Assert.Equal(fullModelId, sut.ActiveModelId);
    }

    [Fact]
    public async Task AcquireTranscriptionAsync_WhileLeaseHeld_DoesNotArmAutoUnload()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out _,
            modelAutoUnloadSeconds: 60
        );

        await using var lease = await sut.AcquireTranscriptionAsync(fullModelId);

        Assert.False(sut.IsAutoUnloadArmed);
    }

    [Fact]
    public async Task AcquireTranscriptionAsync_LeaseDisposed_ArmsAutoUnload()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out _,
            modelAutoUnloadSeconds: 60
        );

        var lease = await sut.AcquireTranscriptionAsync(fullModelId);
        await lease.DisposeAsync();

        Assert.True(sut.IsAutoUnloadArmed);
    }

    [Fact]
    public async Task AcquireTranscriptionAsync_CallerThrows_PropagatesAndArmsAutoUnload()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out _,
            modelAutoUnloadSeconds: 60
        );

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var lease = await sut.AcquireTranscriptionAsync(fullModelId);
            throw new InvalidOperationException("caller failed");
        });

        Assert.Equal("caller failed", exception.Message);
        Assert.True(sut.IsAutoUnloadArmed);
    }

    [Fact]
    public async Task AcquireTranscriptionAsync_CallerCanceled_PropagatesAndArmsAutoUnload()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out _,
            modelAutoUnloadSeconds: 60
        );
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            // ReSharper disable once MethodSupportsCancellation -- passing the already-canceled
            // token here would make the acquire throw before arming auto-unload, defeating the
            // point of this test: the cancellation must come from the caller's own work below.
            await using var lease = await sut.AcquireTranscriptionAsync(fullModelId);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation.Token);
        });

        Assert.True(sut.IsAutoUnloadArmed);
    }

    [Fact]
    public async Task AcquireTranscriptionAsync_KeepModelWarm_DoesNotArmAutoUnloadAfterDisposal()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out _,
            modelAutoUnloadSeconds: 60
        );

        var lease = await sut.AcquireTranscriptionAsync(fullModelId, keepModelWarm: true);
        await lease.DisposeAsync();

        Assert.False(sut.IsAutoUnloadArmed);
    }

    [Fact]
    public async Task AcquireTranscriptionAsync_BlocksSecondAcquire_UntilLeaseDisposed()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out _);

        var lease1 = await sut.AcquireTranscriptionAsync(fullModelId);

        var secondAcquire = sut.AcquireTranscriptionAsync(fullModelId);
        Assert.False(secondAcquire.IsCompleted);

        await lease1.DisposeAsync();

        var lease2 = await secondAcquire.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(lease2);
        await lease2.DisposeAsync();
    }

    [Fact]
    public async Task TryAcquireTranscriptionAsync_ReturnsNull_WhileLeaseHeld()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out _);

        await using var lease = await sut.AcquireTranscriptionAsync(fullModelId);

        var attempt = await sut.TryAcquireTranscriptionAsync(fullModelId);

        Assert.Null(attempt);
    }

    [Fact]
    public async Task TranscriptionLease_DoubleDispose_ReleasesLockOnlyOnce()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out _);

        var lease = await sut.AcquireTranscriptionAsync(fullModelId);
        await lease.DisposeAsync();
        await lease.DisposeAsync(); // must not over-release (SemaphoreFullException) the (1,1) lock

        // The lock was released exactly once: one acquire succeeds, a second is blocked.
        var leaseA = await sut.AcquireTranscriptionAsync(fullModelId);
        var blocked = await sut.TryAcquireTranscriptionAsync(fullModelId);
        Assert.Null(blocked);
        await leaseA.DisposeAsync();
    }

    [Fact]
    public async Task AcquireTranscriptionAsync_FailedLoad_DoesNotLeakLock()
    {
        var sut = CreateServiceWithLoadableModel(out var goodModelId, out var plugin);

        var unknownModelId = ModelManagerService.GetPluginModelId(
            "com.typewhisper.nonexistent",
            "ghost"
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            sut.AcquireTranscriptionAsync(unknownModelId)
        );

        // The failed acquire released the lock — a subsequent valid acquire still succeeds.
        await using var lease = await sut.AcquireTranscriptionAsync(goodModelId);
        Assert.Same(plugin, lease.Plugin);
    }

    [Fact]
    public async Task DownloadAndLoadModelAsync_DependencyFaultOce_RecordsFailedNotReady()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out var plugin
        );
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        // A bare TaskCanceledException with the caller's token NOT requested is a
        // dependency fault per the SDK cancellation-origin contract (e.g. a stalled
        // third-party download); it must record Failed, never clear toward Ready.
        fake.DownloadFault = new TaskCanceledException();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.DownloadAndLoadModelAsync(fullModelId, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)
        );

        Assert.Equal(ModelStatusType.Error, sut.GetStatus(fullModelId).Type);
        Assert.Equal(0, fake.LoadCallCount);
    }

    [Fact]
    public async Task LoadModelAsync_DependencyFaultOce_RecordsFailedNotReady()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out var plugin
        );
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.LoadFault = new TaskCanceledException();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.LoadModelAsync(fullModelId)
                .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)
        );

        Assert.Equal(ModelStatusType.Error, sut.GetStatus(fullModelId).Type);
        Assert.Null(sut.ActiveModelId);
    }

    [Fact]
    public async Task LoadModelAsync_BlockedWhileLeaseHeld_UntilLeaseDisposed()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out _);

        var lease = await sut.AcquireTranscriptionAsync(fullModelId);

        var load = sut.LoadModelAsync(fullModelId);
        Assert.False(load.IsCompleted);

        await lease.DisposeAsync();

        await load.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task DeleteModelAsync_BlockedWhileLeaseHeld_UntilLeaseDisposed()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out _);

        var lease = await sut.AcquireTranscriptionAsync(fullModelId);

        var delete = sut.DeleteModelAsync(fullModelId);
        Assert.False(delete.IsCompleted);

        await lease.DisposeAsync();

        await delete.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task EnsureModelLoadedAsync_BlockedWhileLeaseHeld_UntilLeaseDisposed()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out _);

        var lease = await sut.AcquireTranscriptionAsync(fullModelId);

        var ensure = sut.EnsureModelLoadedAsync(fullModelId);
        Assert.False(ensure.IsCompleted);

        await lease.DisposeAsync();

        Assert.True(await ensure.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task AcquireTranscriptionAsync_BlocksWhileLoadModelInFlight()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.LoadGate = new TaskCompletionSource();

        // The load grabs _modelLock and parks inside plugin.LoadModelAsync.
        var load = sut.LoadModelAsync(fullModelId);
        await fake.LoadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var acquire = sut.AcquireTranscriptionAsync(fullModelId);
        Assert.False(acquire.IsCompleted);

        fake.LoadGate.SetResult();
        await load.WaitAsync(TimeSpan.FromSeconds(5));

        var lease = await acquire.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(lease);
        await lease.DisposeAsync();
    }

    [Fact]
    public async Task TryAcquireTranscriptionAsync_ReturnsNull_AndDoesNotLoad_WhenModelNotActive()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;

        // No model loaded yet — a best-effort try-acquire must never initiate a load.
        var attempt = await sut.TryAcquireTranscriptionAsync(fullModelId);

        Assert.Null(attempt);
        Assert.Null(sut.ActiveModelId);
        Assert.Null(fake.LastLoadedModelId);
    }

    [Fact]
    public async Task TryAcquireTranscriptionAsync_Succeeds_WhenRequestedModelAlreadyActive()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        await using (await sut.AcquireTranscriptionAsync(fullModelId)) { }

        await using var attempt = await sut.TryAcquireTranscriptionAsync(fullModelId);

        Assert.NotNull(attempt);
        Assert.Same(plugin, attempt.Plugin);
    }

    // A plugin settings save can change the engine's own selection behind the active model.
    [Fact]
    public async Task AcquireTranscriptionAsync_ReselectsActiveModel_WhenEngineSelectionChanged()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        await using (await sut.AcquireTranscriptionAsync(fullModelId)) { }

        fake.SelectModel("other-model");
        await using var lease = await sut.AcquireTranscriptionAsync(fullModelId);

        Assert.Equal("parakeet", fake.SelectedModelId);
        Assert.Equal(fullModelId, sut.ActiveModelId);
    }

    [Fact]
    public async Task AcquireTranscriptionAsync_ReusesActiveModel_WhenEngineSelectionUnchanged()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        await using (await sut.AcquireTranscriptionAsync(fullModelId)) { }
        var loads = fake.LoadCallCount;

        await using var lease = await sut.AcquireTranscriptionAsync(fullModelId);

        Assert.Equal(loads, fake.LoadCallCount);
    }

    [Fact]
    public async Task TryAcquireTranscriptionAsync_ReturnsNull_WhenEngineSelectionChanged()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        await using (await sut.AcquireTranscriptionAsync(fullModelId)) { }

        fake.SelectModel("other-model");
        var attempt = await sut.TryAcquireTranscriptionAsync(fullModelId);

        Assert.Null(attempt);
        Assert.Equal("other-model", fake.SelectedModelId);
    }

    // A save that lands between the load's select and its read of the selection.
    [Fact]
    public async Task AcquireTranscriptionAsync_KeepsRequestedModel_WhenSelectionChangesDuringLoad()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.SelectionSavedAfterNextSelect = "other-model";

        await using (await sut.AcquireTranscriptionAsync(fullModelId)) { }
        await using var lease = await sut.AcquireTranscriptionAsync(fullModelId);

        Assert.Equal("parakeet", fake.SelectedModelId);
    }

    [Fact]
    public async Task TryAcquireTranscriptionAsync_LeaseDisposed_ArmsAutoUnload()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out _,
            modelAutoUnloadSeconds: 60
        );
        await sut.LoadModelAsync(fullModelId);

        var lease = await sut.TryAcquireTranscriptionAsync(fullModelId);
        Assert.NotNull(lease);
        Assert.False(sut.IsAutoUnloadArmed);

        await lease.DisposeAsync();

        Assert.True(sut.IsAutoUnloadArmed);
    }

    [Fact]
    public async Task LoadModelAsync_LoadSucceeds_ArmsAutoUnload()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out _,
            modelAutoUnloadSeconds: 60
        );

        await sut.LoadModelAsync(fullModelId);

        Assert.True(sut.IsAutoUnloadArmed);
    }

    [Fact]
    public async Task DownloadAndLoadModelAsync_LoadSucceeds_ArmsAutoUnload()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out _,
            modelAutoUnloadSeconds: 60
        );

        await sut.DownloadAndLoadModelAsync(fullModelId);

        Assert.True(sut.IsAutoUnloadArmed);
    }

    [Fact]
    public async Task DownloadAndLoadModelAsync_ExternalCancellationMidDownload_ResetsStatusAndPropagates()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out var plugin
        );
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.DownloadGate = new TaskCompletionSource();
        using var cancellation = new CancellationTokenSource();

        var operation = sut.DownloadAndLoadModelAsync(fullModelId, cancellation.Token);
        await fake.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await cancellation.CancelAsync();
        fake.DownloadGate.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            operation.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)
        );
        Assert.Equal(ModelStatusType.NotDownloaded, sut.GetStatus(fullModelId).Type);
        Assert.Equal(0, fake.LoadCallCount);

        await sut.DownloadAndLoadModelAsync(fullModelId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(2, fake.DownloadCallCount);
        Assert.Equal(1, fake.LoadCallCount);
        Assert.Equal(fullModelId, sut.ActiveModelId);
    }

    [Fact]
    public async Task AcquireTranscriptionAsync_CancellationIgnoringDownloadCommit_StopsBeforeLoadAndPreservesArtifact()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out var plugin
        );
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.DownloadObservesCancellation = false;
        fake.DownloadGate = new TaskCompletionSource();
        using var cancellation = new CancellationTokenSource();

        var acquire = sut.AcquireTranscriptionAsync(
            fullModelId,
            cancellationToken: cancellation.Token
        );
        await fake.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await cancellation.CancelAsync();
        Assert.False(acquire.IsCompleted);
        fake.DownloadGate.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => acquire);
        Assert.True(fake.ModelDownloaded);
        Assert.Equal(0, fake.LoadCallCount);
        Assert.Equal(0, fake.SelectModelCallCount);
        Assert.Null(sut.ActiveModelId);
        Assert.Equal(ModelStatusType.Ready, sut.GetStatus(fullModelId).Type);
    }

    [Fact]
    public async Task DownloadAndLoadModelAsync_CancellationIgnoringLoad_DoesNotCommitActiveState()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out var plugin
        );
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.LoadObservesCancellation = false;
        fake.LoadGate = new TaskCompletionSource();
        using var cancellation = new CancellationTokenSource();

        var operation = sut.DownloadAndLoadModelAsync(fullModelId, cancellation.Token);
        await fake.LoadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await cancellation.CancelAsync();
        Assert.False(operation.IsCompleted);
        fake.LoadGate.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            operation.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)
        );
        Assert.Equal(0, fake.DownloadCallCount);
        Assert.Equal(1, fake.LoadCallCount);
        Assert.Equal(0, fake.SelectModelCallCount);
        Assert.Equal(1, fake.UnloadCount);
        Assert.Null(sut.ActiveModelId);
        Assert.Equal(ModelStatusType.Ready, sut.GetStatus(fullModelId).Type);
    }

    [Fact]
    public async Task DownloadAndLoadModelAsync_StragglerProgressAfterCancelClear_DoesNotReinsertStatus()
    {
        // Off a SynchronizationContext, Progress<T> posts callbacks via the ThreadPool,
        // so a callback that passed a plain in-progress pre-check can run AFTER the cancel
        // path's ClearStatus and re-insert DownloadingModel(p) — a permanent phantom
        // "downloading" with no operation in flight. The callback core is
        // SetStatusFromProgress; invoking it with the generation the canceled download's
        // progress scope captured simulates that straggler deterministically.
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.DownloadGate = new TaskCompletionSource();
        using var cancellation = new CancellationTokenSource();

        var operation = sut.DownloadAndLoadModelAsync(fullModelId, cancellation.Token);
        await fake.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        // The generation the in-flight download's progress callbacks captured.
        var staleGeneration = sut.CurrentStatusGeneration;
        await cancellation.CancelAsync();
        fake.DownloadGate.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            operation.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)
        );
        Assert.Equal(ModelStatusType.NotDownloaded, sut.GetStatus(fullModelId).Type);

        // The straggler: a progress callback past its gate check, landing after ClearStatus.
        sut.SetStatusFromProgress(fullModelId, staleGeneration, ModelStatus.DownloadingModel(0.42));

        Assert.Equal(ModelStatusType.NotDownloaded, sut.GetStatus(fullModelId).Type);
    }

    [Fact]
    public async Task LoadModelAsync_StragglerProgressAfterReady_DoesNotClobberReadyStatus()
    {
        // Same TOCTOU as the cancel case, against the Ready terminal transition: a late
        // load-progress callback must not overwrite Ready with a stale Downloading status.
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.LoadGate = new TaskCompletionSource();

        var load = sut.LoadModelAsync(fullModelId);
        await fake.LoadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var staleGeneration = sut.CurrentStatusGeneration;
        fake.LoadGate.SetResult();
        await load.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ModelStatusType.Ready, sut.GetStatus(fullModelId).Type);

        sut.SetStatusFromProgress(fullModelId, staleGeneration, ModelStatus.DownloadingModel(0.9));

        Assert.Equal(ModelStatusType.Ready, sut.GetStatus(fullModelId).Type);
        Assert.Equal(fullModelId, sut.ActiveModelId);
    }

    [Fact]
    public async Task DownloadAndLoadModelAsync_ProgressReportedMidDownload_UpdatesStatus()
    {
        // The generation gate must retire only stragglers — reports from the operation
        // still in flight have to keep flowing into the status dictionary.
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.DownloadGate = new TaskCompletionSource();

        var operation = sut.DownloadAndLoadModelAsync(fullModelId);
        await fake.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fake.LastDownloadProgress!.Report(0.5);

        // Progress<T> posts to the ThreadPool here (no SynchronizationContext), so poll.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (
            sut.GetStatus(fullModelId) is not { Type: ModelStatusType.Downloading, Progress: 0.5 }
            && DateTime.UtcNow < deadline
        )
        {
            await Task.Delay(10);
        }

        Assert.Equal(ModelStatusType.Downloading, sut.GetStatus(fullModelId).Type);
        Assert.Equal(0.5, sut.GetStatus(fullModelId).Progress);

        fake.DownloadGate.SetResult();
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ModelStatusType.Ready, sut.GetStatus(fullModelId).Type);
    }

    [Fact]
    public async Task EnsureModelLoadedAsync_ColdLoadAndActiveFastPath_ArmAutoUnload()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out _,
            modelAutoUnloadSeconds: 60
        );

        Assert.True(await sut.EnsureModelLoadedAsync(fullModelId));
        Assert.True(sut.IsAutoUnloadArmed);

        Assert.True(await sut.EnsureModelLoadedAsync(fullModelId));
        Assert.True(sut.IsAutoUnloadArmed);
    }

    [Fact]
    public async Task IdleEngines_ManualUnloadReleasesEachLocalOnceAndSkipsUnusedOrCloudEngines()
    {
        var first = new FakeTranscriptionPlugin("first", true, null, true);
        var second = new FakeTranscriptionPlugin("second", true, null, true);
        var unused = new FakeTranscriptionPlugin("unused", true, null, true);
        var cloud = new FakeTranscriptionPlugin("cloud", true, null);
        _settings.SetupGet(s => s.Current).Returns(new AppSettings { ModelAutoUnloadSeconds = 0 });
        using var sut = new ModelManagerService(CreatePluginManager(first, second, unused, cloud), _settings.Object);
        sut.CudaRuntimePreflight = () => (false, "test");

        await sut.LoadModelAsync("plugin:first:whisper");
        await sut.LoadModelAsync("plugin:cloud:whisper");
        await sut.LoadModelAsync("plugin:second:whisper");
        await sut.LoadModelAsync("plugin:first:parakeet");
        Assert.False(sut.IsAutoUnloadArmed);
        Assert.Equal(0, first.UnloadCount);
        Assert.Equal(0, second.UnloadCount);

        await sut.UnloadModelAsync();
        Assert.Equal(1, first.UnloadCount);
        Assert.Equal(1, second.UnloadCount);
        Assert.Equal(0, unused.UnloadCount);
        Assert.Equal(0, cloud.UnloadCount);
        Assert.Null(sut.ActiveModelId);
        Assert.Equal(ModelUnloadOutcome.NothingLoaded, (await sut.TryUnloadModelAsync()).Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdleEngines_TargetedUnloadOnlyReleasesTheNamedEngine(bool targetActive)
    {
        using var sut = CreateServiceForModelSwitch(out var firstId, out var secondId, out var second);
        var first = Assert.IsType<FakeTranscriptionPlugin>(sut.GetTranscriptionPlugin(firstId));
        await sut.LoadModelAsync(firstId);
        await sut.LoadModelAsync(secondId);
        var result = await sut.TryUnloadModelAsync(targetActive ? second : first);

        Assert.Equal(ModelUnloadOutcome.Unloaded, result.Outcome);
        Assert.Equal(targetActive ? secondId : firstId, result.ModelId);
        Assert.Equal(targetActive ? null : secondId, sut.ActiveModelId);
        Assert.Equal(targetActive ? 0 : 1, first.UnloadCount);
        Assert.Equal(targetActive ? 1 : 0, second.UnloadCount);
        Assert.True(sut.IsAutoUnloadArmed);
        Assert.Equal(ModelUnloadOutcome.Unloaded, (await sut.TryUnloadModelAsync()).Outcome);
        Assert.Equal(1, first.UnloadCount);
        Assert.Equal(1, second.UnloadCount);
    }

    [Fact]
    public async Task IdleEngines_TeardownFailureIsRetryableAndDoesNotSkipTheOtherEngine()
    {
        using var sut = CreateServiceForModelSwitch(out var firstId, out var secondId, out var second);
        var first = Assert.IsType<FakeTranscriptionPlugin>(sut.GetTranscriptionPlugin(firstId));
        await sut.LoadModelAsync(firstId);
        await sut.LoadModelAsync(secondId);
        first.UnloadGate = new TaskCompletionSource();
        first.UnloadGate.SetException(new InvalidOperationException("still busy"));

        Assert.Equal(ModelUnloadOutcome.Failed, (await sut.TryUnloadModelAsync()).Outcome);
        Assert.Null(sut.ActiveModelId);
        Assert.Equal(1, second.UnloadCount);
        first.UnloadGate = null;
        Assert.Equal((ModelUnloadOutcome.Unloaded, firstId), await sut.TryUnloadModelAsync());
        Assert.Equal(2, first.UnloadCount);
        Assert.Equal(1, second.UnloadCount);
    }

    [Fact]
    public async Task IdleEngines_KeepWarmLeaseProtectsOnlyItsEngine()
    {
        using var sut = CreateServiceForModelSwitch(out var firstId, out var secondId, out var second);
        var first = Assert.IsType<FakeTranscriptionPlugin>(sut.GetTranscriptionPlugin(firstId));
        _settings.SetupGet(s => s.Current).Returns(new AppSettings { ModelAutoUnloadSeconds = 1 });
        await sut.LoadModelAsync(firstId);
        await using (await sut.AcquireTranscriptionAsync(secondId, keepModelWarm: true))
        {
            Assert.Equal(ModelUnloadOutcome.Busy, (await sut.TryUnloadModelAsync()).Outcome);
            Assert.Equal(0, first.UnloadCount);
        }

        await first.UnloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(secondId, sut.ActiveModelId);
        Assert.Equal(0, second.UnloadCount);
    }

    [Fact]
    public async Task IdleEngines_ReplacingAPluginDoesNotUnloadItsReplacement()
    {
        using var sut = CreateServiceForModelSwitch(out var firstId, out var secondId, out var second);
        var first = Assert.IsType<FakeTranscriptionPlugin>(sut.GetTranscriptionPlugin(firstId));
        await sut.LoadModelAsync(firstId);
        await sut.LoadModelAsync(secondId);
        var replacement = new FakeTranscriptionPlugin(first.PluginId, true, null, true);
        SetPrivateField(sut.PluginManager, "_transcriptionEngines", new List<ITranscriptionEngineRole> { replacement, second });

        await sut.UnloadModelAsync();

        Assert.Equal(0, replacement.UnloadCount);
        Assert.Equal(1, second.UnloadCount);
    }

    [Fact]
    public async Task IdleEngines_ReactivatedSelectionNeedsItsOwnLoadAndTeardown()
    {
        using var sut = CreateServiceWithLoadableModel(out var id, out var original);
        await sut.LoadModelAsync(id);
        var replacement = new FakeTranscriptionPlugin(original.PluginId, true, original.SelectedModelId, true);
        SetPrivateField(sut.PluginManager, "_transcriptionEngines", new List<ITranscriptionEngineRole> { replacement });

        await using (var preview = await sut.TryAcquireTranscriptionAsync(id))
        {
            Assert.Null(preview);
        }
        Assert.False(sut.ActiveEngineSelectionIsCurrent);
        Assert.Equal(0, replacement.LoadCallCount);
        await using (var lease = await sut.AcquireTranscriptionAsync(id))
        {
            Assert.Same(replacement, lease.Plugin);
            Assert.Equal(1, replacement.LoadCallCount);
        }

        Assert.Equal(ModelUnloadOutcome.Unloaded, (await sut.TryUnloadModelAsync(replacement)).Outcome);
        Assert.Equal(1, replacement.UnloadCount);
        Assert.Equal(0, ((FakeTranscriptionPlugin)original).UnloadCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdleEngines_CancelledReplacementLoadReleasesOnlyTheNewWorker(bool switchModel)
    {
        using var sut = CreateServiceWithLoadableModel(out var id, out var original);
        await sut.LoadModelAsync(id);
        var replacement = new FakeTranscriptionPlugin(original.PluginId, true, original.SelectedModelId, true)
        {
            LoadObservesCancellation = false,
            LoadGate = new TaskCompletionSource(),
        };
        SetPrivateField(sut.PluginManager, "_transcriptionEngines", new List<ITranscriptionEngineRole> { replacement });
        using var cancellation = new CancellationTokenSource();
        var target = switchModel ? ModelManagerService.GetPluginModelId(original.PluginId, "whisper") : id;
        var load = sut.LoadModelAsync(target, cancellation.Token);
        await replacement.LoadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await cancellation.CancelAsync();
        replacement.LoadGate.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load);

        Assert.Equal(1, replacement.UnloadCount);
        Assert.Equal(0, ((FakeTranscriptionPlugin)original).UnloadCount);
        Assert.Null(sut.ActiveModelId);
        Assert.Equal(ModelUnloadOutcome.NothingLoaded, (await sut.TryUnloadModelAsync()).Outcome);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    [InlineData(false, 60)]
    public async Task IdleEngines_RecheckPolicyAfterAwaitingAnUnload(bool dispose, int seconds)
    {
        using var sut = CreateServiceForModelSwitch(out var firstId, out var secondId, out var second, modelAutoUnloadSeconds: 1);
        var first = Assert.IsType<FakeTranscriptionPlugin>(sut.GetTranscriptionPlugin(firstId));
        first.UnloadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await sut.LoadModelAsync(firstId);
        await sut.LoadModelAsync(secondId);
        // Both deadlines must have passed before the first unload completes.
        await Task.WhenAll(first.UnloadStarted.Task, Task.Delay(TimeSpan.FromSeconds(1)))
            .WaitAsync(TimeSpan.FromSeconds(5));
        if (dispose)
        {
            // ReSharper disable once DisposeOnUsingVariable -- exercise disposal while the first unload is pending.
            sut.Dispose();
        }
        else
        {
            ChangeAutoUnload(seconds);
        }

        // Queue behind the timer to observe the completed sweep without starting another load.
        var barrier = sut.EnsureModelLoadedAsync(secondId);
        first.UnloadGate.SetResult();
        await barrier.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, second.UnloadCount);
        Assert.Equal(1, second.LoadCallCount);
        Assert.Equal(!dispose && seconds > 0, sut.IsAutoUnloadArmed);
    }

    [Fact]
    public async Task IdleEngines_CudaCleanupAbortsBeforeRemovingAnyFilesWhenIdleTeardownFails()
    {
        using var sut = CreateServiceForModelSwitch(out var firstId, out var secondId, out var second);
        var first = Assert.IsType<FakeTranscriptionPlugin>(sut.GetTranscriptionPlugin(firstId));
        first.ProvisionsCudaRuntimeOnDemand = second.ProvisionsCudaRuntimeOnDemand = true;
        await sut.LoadModelAsync(firstId);
        await sut.LoadModelAsync(secondId);
        first.UnloadGate = new TaskCompletionSource();
        first.UnloadGate.SetException(new InvalidOperationException("still busy"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ClearCudaRuntimeCacheAsync());
        Assert.False(first.ClearCudaRuntimeCalled);
        Assert.False(second.ClearCudaRuntimeCalled);
        Assert.Equal(1, second.UnloadCount);
    }

    [Fact]
    public async Task IdleEngines_DeletingIdleModelForgetsItWithoutDisturbingTheActiveEngine()
    {
        using var sut = CreateServiceForModelSwitch(out var firstId, out var secondId, out var second);
        var first = Assert.IsType<FakeTranscriptionPlugin>(sut.GetTranscriptionPlugin(firstId));
        await sut.LoadModelAsync(firstId);
        await sut.LoadModelAsync(secondId);
        Assert.Equal(ModelDeleteOutcome.Loaded, await sut.TryDeleteModelAsync(firstId, CancellationToken.None));
        Assert.Equal(0, first.UnloadCount);
        await sut.DeleteModelAsync(firstId);

        Assert.Equal(1, first.UnloadCount);
        Assert.Equal(secondId, sut.ActiveModelId);
        Assert.Equal(0, second.UnloadCount);
        await sut.UnloadModelAsync();
        Assert.Equal(1, first.UnloadCount);
        Assert.Equal(1, second.UnloadCount);
    }

    [Fact]
    public async Task IdleEngines_EnablingAutoUnloadReachesAlreadyWarmEngines()
    {
        using var sut = CreateServiceForModelSwitch(out var firstId, out var secondId, out var second, modelAutoUnloadSeconds: 0);
        var first = Assert.IsType<FakeTranscriptionPlugin>(sut.GetTranscriptionPlugin(firstId));
        await sut.LoadModelAsync(firstId);
        await sut.LoadModelAsync(secondId);
        ChangeAutoUnload(1);

        await Task.WhenAll(first.UnloadStarted.Task, second.UnloadStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task LoadModelAsync_FailedModelSwitch_RearmsAutoUnloadForSurvivingModel()
    {
        using var sut = CreateServiceForModelSwitch(
            out var oldModelId,
            out var newModelId,
            out var newPlugin
        );
        await sut.LoadModelAsync(oldModelId);
        newPlugin.LoadGate = new TaskCompletionSource();

        var switchModel = sut.LoadModelAsync(newModelId);
        await newPlugin.LoadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        newPlugin.LoadGate.SetException(new InvalidOperationException("switch failed"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => switchModel);

        Assert.Equal("switch failed", exception.Message);
        Assert.Equal(oldModelId, sut.ActiveModelId);
        Assert.True(sut.IsAutoUnloadArmed);
    }

    [Fact]
    public async Task AcquireTranscriptionAsync_FailedModelSwitch_RearmsAutoUnloadAndPropagates()
    {
        using var sut = CreateServiceForModelSwitch(
            out var oldModelId,
            out var newModelId,
            out var newPlugin
        );
        await sut.LoadModelAsync(oldModelId);
        newPlugin.LoadGate = new TaskCompletionSource();

        var acquire = sut.AcquireTranscriptionAsync(newModelId);
        await newPlugin.LoadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        newPlugin.LoadGate.SetException(new InvalidOperationException("switch failed"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => acquire);

        Assert.Equal("switch failed", exception.Message);
        Assert.Equal(oldModelId, sut.ActiveModelId);
        Assert.True(sut.IsAutoUnloadArmed);
    }

    [Fact]
    public async Task EnsureModelLoadedAsync_CancelledModelSwitch_RearmsAutoUnloadForSurvivingModel()
    {
        using var sut = CreateServiceForModelSwitch(
            out var oldModelId,
            out var newModelId,
            out var newPlugin
        );
        using var cancellation = new CancellationTokenSource();
        // ReSharper disable once MethodSupportsCancellation -- setup load must complete; the
        // token is reserved for canceling the model switch below, not this precondition.
        await sut.LoadModelAsync(oldModelId);
        newPlugin.LoadGate = new TaskCompletionSource();

        var switchModel = sut.EnsureModelLoadedAsync(newModelId, cancellation.Token);
        // ReSharper disable once MethodSupportsCancellation -- deliberately a time-bounded wait
        // for load-start; coupling it to the switch's token would mask the cancellation we test.
        await newPlugin.LoadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => switchModel);
        Assert.Equal(oldModelId, sut.ActiveModelId);
        Assert.True(sut.IsAutoUnloadArmed);
    }

    [Fact]
    public async Task DownloadAndLoadModelAsync_ColdLoadFails_DoesNotArmAutoUnload()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out var plugin,
            modelAutoUnloadSeconds: 60
        );
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.LoadGate = new TaskCompletionSource();

        var load = sut.DownloadAndLoadModelAsync(fullModelId);
        await fake.LoadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fake.LoadGate.SetException(new InvalidOperationException("cold load failed"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => load);
        Assert.Null(sut.ActiveModelId);
        Assert.False(sut.IsAutoUnloadArmed);
    }

    [Fact]
    public async Task TryAcquireTranscriptionAsync_NoLeaseExit_RearmsAutoUnloadForActiveModel()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out _,
            modelAutoUnloadSeconds: 60
        );
        await sut.LoadModelAsync(fullModelId);
        var lease = await sut.AcquireTranscriptionAsync(fullModelId, keepModelWarm: true);
        await lease.DisposeAsync();
        Assert.False(sut.IsAutoUnloadArmed);

        var otherModelId = ModelManagerService.GetPluginModelId(
            "com.typewhisper.sherpa-onnx",
            "whisper"
        );
        var attempt = await sut.TryAcquireTranscriptionAsync(otherModelId);

        Assert.Null(attempt);
        Assert.Equal(fullModelId, sut.ActiveModelId);
        Assert.True(sut.IsAutoUnloadArmed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task AutoUnloadDisabled_AllLoadAndLeasePaths_LeaveTimerDisarmed(
        int modelAutoUnloadSeconds
    )
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out _,
            modelAutoUnloadSeconds
        );

        var lease = await sut.AcquireTranscriptionAsync(fullModelId);
        Assert.False(sut.IsAutoUnloadArmed);
        await lease.DisposeAsync();
        Assert.False(sut.IsAutoUnloadArmed);

        var tryLease = await sut.TryAcquireTranscriptionAsync(fullModelId);
        Assert.NotNull(tryLease);
        Assert.False(sut.IsAutoUnloadArmed);
        await tryLease.DisposeAsync();
        Assert.False(sut.IsAutoUnloadArmed);

        await sut.LoadModelAsync(fullModelId);
        Assert.False(sut.IsAutoUnloadArmed);

        await sut.DownloadAndLoadModelAsync(fullModelId);
        Assert.False(sut.IsAutoUnloadArmed);

        Assert.True(await sut.EnsureModelLoadedAsync(fullModelId));
        Assert.False(sut.IsAutoUnloadArmed);
    }

    [Fact]
    public async Task AcquireTranscriptionAsync_LeaseDisposed_AutoUnloadTimerFires()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out var plugin,
            modelAutoUnloadSeconds: 1
        );
        var fake = (FakeTranscriptionPlugin)plugin;

        var lease = await sut.AcquireTranscriptionAsync(fullModelId);
        await lease.DisposeAsync();

        // Arming state is covered by ..._ArmsAutoUnload; asserting it here races the 1 s timer,
        // which may already have fired and disarmed. The unload signal is the subject.
        await fake.UnloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AcquireTranscriptionAsync_WhileIdleAutoUnloadInFlight_WaitsAndReloadsModel()
    {
        using var sut = CreateServiceWithLoadableModel(
            out var fullModelId,
            out var plugin,
            modelAutoUnloadSeconds: 1
        );
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.UnloadGate = new TaskCompletionSource();

        var initialLease = await sut.AcquireTranscriptionAsync(fullModelId);
        await initialLease.DisposeAsync();
        await fake.UnloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var acquire = sut.AcquireTranscriptionAsync(fullModelId);
        Assert.False(acquire.IsCompleted);

        fake.UnloadGate.SetResult();

        await using var lease = await acquire.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(plugin, lease.Plugin);
        Assert.Equal(fullModelId, sut.ActiveModelId);
    }

    [Fact]
    public async Task TryAcquireTranscriptionAsync_ReturnsNull_WhenDifferentModelActive()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        await using (await sut.AcquireTranscriptionAsync(fullModelId)) { }

        var fake = (FakeTranscriptionPlugin)plugin;

        var otherModelId = ModelManagerService.GetPluginModelId(
            "com.typewhisper.sherpa-onnx",
            "whisper"
        );
        var attempt = await sut.TryAcquireTranscriptionAsync(otherModelId);

        // A different requested model must skip silently, never swap the active model.
        Assert.Null(attempt);
        Assert.Equal(fullModelId, sut.ActiveModelId);
        Assert.Equal("parakeet", fake.LastLoadedModelId);
    }

    [Fact]
    public async Task UnloadModelAsync_HoldsModelLock_UntilPluginUnloadCompletes()
    {
        var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        await using (await sut.AcquireTranscriptionAsync(fullModelId)) { }

        fake.UnloadGate = new TaskCompletionSource();
        var unload = sut.UnloadModelAsync();
        await fake.UnloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Native teardown is still in flight — the model lock must stay held.
        var acquire = sut.AcquireTranscriptionAsync(fullModelId);
        Assert.False(acquire.IsCompleted);

        fake.UnloadGate.SetResult();
        await unload.WaitAsync(TimeSpan.FromSeconds(5));

        await using var lease = await acquire.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(lease);
    }

    [Fact]
    public async Task UnloadModelAsync_AfterDispose_DoesNotThrowObjectDisposedException()
    {
        var sut = CreateServiceWithLoadableModel(out _, out _);

        sut.Dispose();

        // A fire-and-forget unload may still race teardown — it must not throw
        // ObjectDisposedException because the model lock was disposed.
        var exception = await Record.ExceptionAsync(sut.UnloadModelAsync);

        Assert.IsNotType<ObjectDisposedException>(exception);
    }

    [Theory]
    [InlineData(
        AppSettings.LocalModelAccelerationCpu,
        TranscriptionAccelerationPreference.Cpu
    )]
    [InlineData(
        AppSettings.LocalModelAccelerationAuto,
        TranscriptionAccelerationPreference.Cpu // Auto resolves to Cpu when CUDA preflight fails.
    )]
    [InlineData(
        AppSettings.LocalModelAccelerationNvidiaCuda,
        TranscriptionAccelerationPreference.NvidiaCuda
    )]
    [InlineData(AppSettings.LocalModelAccelerationVulkan, TranscriptionAccelerationPreference.Vulkan)]
    public async Task LoadModelAsync_AppliesSavedAccelerationPreferenceBeforeLoading(
        string savedPreference,
        TranscriptionAccelerationPreference expectedPlugin)
    {
        const string pluginId = "com.typewhisper.sherpa-onnx";
        var fullModelId = ModelManagerService.GetPluginModelId(pluginId, "parakeet");
        _settings
            .Setup(s => s.Current)
            .Returns(new AppSettings
            {
                SelectedModelId = fullModelId,
                LocalModelAcceleration = savedPreference,
            });

        var fake = new FakeTranscriptionPlugin(pluginId, true, null, true);
        var sut = new ModelManagerService(CreatePluginManager(fake), _settings.Object)
        {
            // NvidiaCuda preference needs the preflight to succeed; Cpu/Auto don't care
            // about the success path. Set it to succeed so the explicit-NvidiaCuda case
            // doesn't throw, then verify the plugin saw the right resolved value.
            CudaRuntimePreflight = () => savedPreference == AppSettings.LocalModelAccelerationNvidiaCuda
                ? (true, "preflight ok")
                : (false, "no cuda"),
        };

        await sut.LoadModelAsync(fullModelId);

        Assert.Equal(expectedPlugin, fake.AccelerationPreferenceAtLoad);
    }

    [Fact]
    public async Task LoadModelAsync_AutoPreferenceWithoutGpu_ResolvesToCpu_EvenWhenCudaLibsLoad()
    {
        // Regression: pre-fix, `TryPreloadCuda12RuntimeLibraries` succeeding was the
        // sole signal for Auto → NvidiaCuda. On a machine with the CUDA 12 runtime
        // installed but no NVIDIA GPU, that produced a whisper.cpp UseGpu=true load
        // that failed at runtime. The default preflight now gates on GPU presence
        // first; the test seam asserts the resolver respects a "no GPU" preflight.
        const string pluginId = "com.typewhisper.sherpa-onnx";
        var fullModelId = ModelManagerService.GetPluginModelId(pluginId, "parakeet");
        _settings
            .Setup(s => s.Current)
            .Returns(new AppSettings
            {
                SelectedModelId = fullModelId,
                LocalModelAcceleration = AppSettings.LocalModelAccelerationAuto,
            });

        var fake = new FakeTranscriptionPlugin(pluginId, true, null, true);
        var sut = new ModelManagerService(CreatePluginManager(fake), _settings.Object)
        {
            // Simulates "CUDA libs present, GPU absent" — preflight reports failure.
            CudaRuntimePreflight = () => (false, "No NVIDIA GPU/driver detected."),
        };

        await sut.LoadModelAsync(fullModelId);

        Assert.Equal(
            TranscriptionAccelerationPreference.Cpu,
            fake.AccelerationPreferenceAtLoad);
    }

    [Fact]
    public async Task LoadModelAsync_AutoPreferenceResolvesViaPreflight_PluginSeesResolvedBackend()
    {
        const string pluginId = "com.typewhisper.sherpa-onnx";
        var fullModelId = ModelManagerService.GetPluginModelId(pluginId, "parakeet");
        _settings
            .Setup(s => s.Current)
            .Returns(new AppSettings
            {
                SelectedModelId = fullModelId,
                LocalModelAcceleration = AppSettings.LocalModelAccelerationAuto,
            });

        var fake = new FakeTranscriptionPlugin(pluginId, true, null, true);
        var sut = new ModelManagerService(CreatePluginManager(fake), _settings.Object)
        {
            CudaRuntimePreflight = () => (true, "preflight ok"),
        };

        await sut.LoadModelAsync(fullModelId);

        // Auto must resolve to a concrete backend before the plugin sees it.
        Assert.Equal(
            TranscriptionAccelerationPreference.NvidiaCuda,
            fake.AccelerationPreferenceAtLoad);
        Assert.NotEqual(
            TranscriptionAccelerationPreference.Auto,
            fake.AccelerationPreferenceAtLoad);
    }

    [Fact]
    public async Task LoadModelAsync_NvidiaCudaPreferenceWithoutCuda_Throws()
    {
        const string pluginId = "com.typewhisper.sherpa-onnx";
        var fullModelId = ModelManagerService.GetPluginModelId(pluginId, "parakeet");
        _settings
            .Setup(s => s.Current)
            .Returns(new AppSettings
            {
                SelectedModelId = fullModelId,
                LocalModelAcceleration = AppSettings.LocalModelAccelerationNvidiaCuda,
            });

        var fake = new FakeTranscriptionPlugin(pluginId, true, null, true);
        var sut = new ModelManagerService(CreatePluginManager(fake), _settings.Object)
        {
            CudaRuntimePreflight = () => (false, "CUDA 12 runtime libraries are not installed."),
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.LoadModelAsync(fullModelId));
        Assert.Contains("CUDA", ex.Message);
        // Plugin must not have been told to load with NvidiaCuda — the throw happens first.
        Assert.Null(fake.AccelerationPreferenceAtLoad);
    }

    [Fact]
    public async Task LoadModelAsync_NvidiaCudaPreference_SelfProvisioningPlugin_NoSystemCuda_LoadsWithCuda()
    {
        // A plugin that downloads + preloads its own CUDA runtime on demand must NOT be
        // hard-failed just because the host has no system CUDA install — that's exactly
        // the case its on-demand provisioner exists to handle. The host skips the
        // preflight entirely and lets the plugin provision (and fall back to CPU itself
        // if needed) during the load.
        const string pluginId = "com.typewhisper.sherpa-onnx";
        var fullModelId = ModelManagerService.GetPluginModelId(pluginId, "parakeet");
        _settings
            .Setup(s => s.Current)
            .Returns(new AppSettings
            {
                SelectedModelId = fullModelId,
                LocalModelAcceleration = AppSettings.LocalModelAccelerationNvidiaCuda,
            });

        var fake = new FakeTranscriptionPlugin(pluginId, true, null, true)
        {
            ProvisionsCudaRuntimeOnDemand = true,
        };
        var preflightCalls = 0;
        var sut = new ModelManagerService(CreatePluginManager(fake), _settings.Object)
        {
            CudaRuntimePreflight = () =>
            {
                preflightCalls++;
                return (false, "CUDA 12 runtime libraries are not installed.");
            },
        };

        await sut.LoadModelAsync(fullModelId);

        // No preflight gate for self-provisioning plugins; the plugin receives the
        // explicit NvidiaCuda preference and handles provisioning/fallback itself.
        Assert.Equal(0, preflightCalls);
        Assert.Equal(
            TranscriptionAccelerationPreference.NvidiaCuda,
            fake.AccelerationPreferenceAtLoad);
    }

    [Fact]
    public async Task LoadModelAsync_AutoPreference_SelfProvisioningPlugin_NoSystemCuda_ResolvesToCpu()
    {
        // Auto stays conservative even for self-provisioning plugins: when no CUDA
        // runtime is already present, Auto resolves to CPU rather than silently kicking
        // off a large on-demand download. The big download only happens on an explicit
        // NvidiaCuda choice.
        const string pluginId = "com.typewhisper.sherpa-onnx";
        var fullModelId = ModelManagerService.GetPluginModelId(pluginId, "parakeet");
        _settings
            .Setup(s => s.Current)
            .Returns(new AppSettings
            {
                SelectedModelId = fullModelId,
                LocalModelAcceleration = AppSettings.LocalModelAccelerationAuto,
            });

        var fake = new FakeTranscriptionPlugin(pluginId, true, null, true)
        {
            ProvisionsCudaRuntimeOnDemand = true,
        };
        var sut = new ModelManagerService(CreatePluginManager(fake), _settings.Object)
        {
            CudaRuntimePreflight = () => (false, "CUDA 12 runtime libraries are not installed."),
        };

        await sut.LoadModelAsync(fullModelId);

        Assert.Equal(
            TranscriptionAccelerationPreference.Cpu,
            fake.AccelerationPreferenceAtLoad);
    }

    [Fact]
    public async Task LoadModelAsync_AutoPreferenceOnCpuOnlyPlugin_ResolvesToCpu_NoPreflight()
    {
        // SDK contract: plugins must never see TranscriptionAccelerationPreference.Auto.
        // For CPU-only plugins, the host resolves Auto → Cpu directly (no preflight
        // since there's no CUDA path to consider for this plugin).
        const string pluginId = "com.typewhisper.sherpa-onnx";
        var fullModelId = ModelManagerService.GetPluginModelId(pluginId, "parakeet");
        _settings
            .Setup(s => s.Current)
            .Returns(new AppSettings
            {
                SelectedModelId = fullModelId,
                LocalModelAcceleration = AppSettings.LocalModelAccelerationAuto,
            });

        var fake = new FakeTranscriptionPlugin(pluginId, true, null, true)
        {
            SupportedAccelerationBackends = [TranscriptionAccelerationBackend.Cpu],
        };
        var preflightCalls = 0;
        var sut = new ModelManagerService(CreatePluginManager(fake), _settings.Object)
        {
            CudaRuntimePreflight = () =>
            {
                preflightCalls++;
                return (false, "should not be called");
            },
        };

        await sut.LoadModelAsync(fullModelId);

        Assert.Equal(0, preflightCalls);
        Assert.Equal(
            TranscriptionAccelerationPreference.Cpu,
            fake.AccelerationPreferenceAtLoad);
    }

    [Fact]
    public async Task LoadModelAsync_NvidiaCudaPreferenceOnCpuOnlyPlugin_LoadsWithCpu_NoPreflightThrow()
    {
        // SherpaOnnx / Granite report SupportedAccelerationBackends = [Cpu] only.
        // When the saved preference is NvidiaCuda (e.g. migrated from the legacy
        // computeBackend setting or shared across machines), the host must not
        // run the CUDA preflight + hard-error path — the plugin's own
        // SetAccelerationPreference already warns and falls back to CPU.
        const string pluginId = "com.typewhisper.sherpa-onnx";
        var fullModelId = ModelManagerService.GetPluginModelId(pluginId, "parakeet");
        _settings
            .Setup(s => s.Current)
            .Returns(new AppSettings
            {
                SelectedModelId = fullModelId,
                LocalModelAcceleration = AppSettings.LocalModelAccelerationNvidiaCuda,
            });

        var fake = new FakeTranscriptionPlugin(pluginId, true, null, true)
        {
            SupportedAccelerationBackends = [TranscriptionAccelerationBackend.Cpu],
        };
        var preflightCalls = 0;
        var sut = new ModelManagerService(CreatePluginManager(fake), _settings.Object)
        {
            CudaRuntimePreflight = () =>
            {
                preflightCalls++;
                return (false, "should not be called");
            },
        };

        await sut.LoadModelAsync(fullModelId);

        Assert.Equal(0, preflightCalls);
        // Plugin sees the user's NvidiaCuda preference unchanged; its own
        // SetAccelerationPreference implementation is what falls back to CPU.
        Assert.Equal(
            TranscriptionAccelerationPreference.NvidiaCuda,
            fake.AccelerationPreferenceAtLoad);
    }

    [Fact]
    public async Task EnsureModelLoadedAsync_PreferenceChange_TriggersReload()
    {
        const string pluginId = "com.typewhisper.sherpa-onnx";
        var fullModelId = ModelManagerService.GetPluginModelId(pluginId, "parakeet");

        var currentSettings = new AppSettings
        {
            SelectedModelId = fullModelId,
            LocalModelAcceleration = AppSettings.LocalModelAccelerationCpu,
        };
        // currentSettings is reassigned below to simulate a preference change; the
        // Setup lambda intentionally reads the latest value each time s.Current is read.
        // ReSharper disable once AccessToModifiedClosure
        _settings.Setup(s => s.Current).Returns(() => currentSettings);

        var fake = new FakeTranscriptionPlugin(pluginId, true, null, true);
        var sut = new ModelManagerService(CreatePluginManager(fake), _settings.Object)
        {
            // Make the preflight always succeed so the explicit-NvidiaCuda case
            // can take the load path (rather than throwing).
            CudaRuntimePreflight = () => (true, "ok"),
        };

        await sut.EnsureModelLoadedAsync(fullModelId);
        Assert.Equal(
            TranscriptionAccelerationPreference.Cpu,
            fake.AccelerationPreferenceAtLoad);

        currentSettings = currentSettings with
        {
            LocalModelAcceleration = AppSettings.LocalModelAccelerationNvidiaCuda,
        };

        await sut.EnsureModelLoadedAsync(fullModelId);

        // The reload re-applied the new preference.
        Assert.Equal(
            TranscriptionAccelerationPreference.NvidiaCuda,
            fake.AccelerationPreferenceAtLoad);
    }

    [Fact]
    public async Task EnsureModelLoadedAsync_PreferenceUnchanged_DoesNotReload()
    {
        const string pluginId = "com.typewhisper.sherpa-onnx";
        var fullModelId = ModelManagerService.GetPluginModelId(pluginId, "parakeet");
        _settings
            .Setup(s => s.Current)
            .Returns(new AppSettings
            {
                SelectedModelId = fullModelId,
                LocalModelAcceleration = AppSettings.LocalModelAccelerationCpu,
            });

        var fake = new FakeTranscriptionPlugin(pluginId, true, null, true);
        var sut = new ModelManagerService(CreatePluginManager(fake), _settings.Object)
        {
            CudaRuntimePreflight = () => (false, "no cuda"),
        };

        await sut.EnsureModelLoadedAsync(fullModelId);
        var firstLoadCallCount = fake.SetAccelerationPreferenceCount;

        // Second EnsureModelLoadedAsync with no preference change: fast path.
        await sut.EnsureModelLoadedAsync(fullModelId);

        Assert.Equal(firstLoadCallCount, fake.SetAccelerationPreferenceCount);
    }

    [Fact]
    public async Task ClearCudaRuntimeCacheAsync_ClearsEveryProvisioningEngine_AndSkipsOthers()
    {
        _settings.Setup(s => s.Current).Returns(new AppSettings());

        var sherpa = new FakeTranscriptionPlugin("com.typewhisper.sherpa-onnx", true, null)
        {
            ProvisionsCudaRuntimeOnDemand = true,
        };
        var whisper = new FakeTranscriptionPlugin("com.typewhisper.whisper-cpp", true, null)
        {
            ProvisionsCudaRuntimeOnDemand = true,
        };
        var cloud = new FakeTranscriptionPlugin("com.typewhisper.openai", true, null)
        {
            ProvisionsCudaRuntimeOnDemand = false,
        };
        var sut = new ModelManagerService(
            CreatePluginManager(sherpa, whisper, cloud),
            _settings.Object
        );

        await sut.ClearCudaRuntimeCacheAsync();

        Assert.True(sherpa.ClearCudaRuntimeCalled);
        Assert.True(whisper.ClearCudaRuntimeCalled);
        // A non-provisioning engine has nothing to clear and must be left alone.
        Assert.False(cloud.ClearCudaRuntimeCalled);
    }

    [Fact]
    public async Task ClearCudaRuntimeCacheAsync_AttemptsAllEngines_ThenThrowsAggregate_OnFailure()
    {
        // A swallowed delete failure would tell the user the corrupt runtime was cleared
        // when it is still on disk. Every engine is still attempted, but the failure is
        // surfaced so the UI reports failure instead of a false success.
        _settings.Setup(s => s.Current).Returns(new AppSettings());

        var failing = new FakeTranscriptionPlugin("com.typewhisper.sherpa-onnx", true, null)
        {
            ProvisionsCudaRuntimeOnDemand = true,
            ClearCudaRuntimeError = "permission denied",
        };
        var succeeding = new FakeTranscriptionPlugin("com.typewhisper.whisper-cpp", true, null)
        {
            ProvisionsCudaRuntimeOnDemand = true,
        };
        var sut = new ModelManagerService(
            CreatePluginManager(failing, succeeding),
            _settings.Object
        );

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.ClearCudaRuntimeCacheAsync()
        );

        // The other engine was still attempted (failure of one doesn't abort the rest)...
        Assert.True(succeeding.ClearCudaRuntimeCalled);
        // ...and the failure is reported with the offending provider + reason.
        Assert.Contains("com.typewhisper.sherpa-onnx", ex.Message);
        Assert.Contains("permission denied", ex.Message);
    }

    [Fact]
    public async Task DownloadModelAsync_WhileLeaseHeld_DownloadsWithoutLoading()
    {
        using var sut = CreateServiceForModelSwitch(out var oldModelId, out var newModelId, out var newPlugin);
        newPlugin.ModelDownloaded = false;
        await using var lease = await sut.AcquireTranscriptionAsync(oldModelId);

        await sut.DownloadModelAsync(newModelId).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(newPlugin.ModelDownloaded);
        Assert.Equal(0, newPlugin.LoadCallCount);
        Assert.Equal(oldModelId, sut.ActiveModelId);
        Assert.Null(sut.GetTrackedStatus(newModelId));
        Assert.Equal(ModelStatusType.Ready, sut.GetStatus(newModelId).Type);
        Assert.False(sut.IsDownloading(newModelId));
    }

    [Fact]
    public async Task CancelDownload_StopsDownloadAndClearsStatus()
    {
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.DownloadGate = new TaskCompletionSource();

        var download = sut.DownloadModelAsync(fullModelId);
        await fake.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sut.IsDownloading(fullModelId));
        Assert.Equal(ModelStatusType.Downloading, sut.GetStatus(fullModelId).Type);

        Assert.True(sut.CancelDownload(fullModelId));

        await Assert.ThrowsAsync<ModelDownloadCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(sut.IsDownloading(fullModelId));
        Assert.False(sut.CancelDownload(fullModelId));
        Assert.Equal(ModelStatusType.NotDownloaded, sut.GetStatus(fullModelId).Type);
    }

    [Fact]
    public async Task CancelDownload_DuringDownloadAndLoad_ClearsStatusInsteadOfFailing()
    {
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.DownloadGate = new TaskCompletionSource();

        var operation = sut.DownloadAndLoadModelAsync(fullModelId);
        await fake.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sut.CancelDownload(fullModelId));

        await Assert.ThrowsAsync<ModelDownloadCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, fake.LoadCallCount);
        Assert.Null(sut.ActiveModelId);
        Assert.Equal(ModelStatusType.NotDownloaded, sut.GetStatus(fullModelId).Type);
    }

    [Fact]
    public async Task DownloadAndLoadModelAsync_WaitsForRunningDownloadInsteadOfStartingAnother()
    {
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.DownloadGate = new TaskCompletionSource();

        var download = sut.DownloadModelAsync(fullModelId);
        await fake.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var load = sut.DownloadAndLoadModelAsync(fullModelId);
        Assert.False(load.IsCompleted);

        fake.DownloadGate.SetResult();
        await download.WaitAsync(TimeSpan.FromSeconds(5));
        await load.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, fake.DownloadCallCount);
        Assert.Equal(1, fake.LoadCallCount);
        Assert.Equal(fullModelId, sut.ActiveModelId);
    }

    [Fact]
    public async Task CancelDownload_AlsoStopsLoadWaitingForIt()
    {
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.DownloadGate = new TaskCompletionSource();

        var download = sut.DownloadModelAsync(fullModelId);
        await fake.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var load = sut.DownloadAndLoadModelAsync(fullModelId);
        sut.CancelDownload(fullModelId);

        await Assert.ThrowsAsync<ModelDownloadCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<ModelDownloadCanceledException>(() => load.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, fake.DownloadCallCount);
        Assert.Equal(0, fake.LoadCallCount);
        Assert.Equal(ModelStatusType.NotDownloaded, sut.GetStatus(fullModelId).Type);
    }

    [Fact]
    public async Task CanceledDownloadThatEndsInANetworkError_IsNotPassedToAWaiter()
    {
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.DownloadObservesCancellation = false;
        fake.DownloadGate = new TaskCompletionSource();
        fake.DownloadFault = new HttpRequestException("connection closed");
        using var owner = new CancellationTokenSource();

        var download = sut.DownloadModelAsync(fullModelId, owner.Token);
        await fake.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        var waiter = sut.DownloadModelAsync(fullModelId, CancellationToken.None);
        await owner.CancelAsync();
        fake.DownloadGate.SetResult();

        await Assert.ThrowsAsync<HttpRequestException>(() => download);
        await Assert.ThrowsAsync<HttpRequestException>(() => waiter);
        // The waiter's error comes from its own attempt.
        Assert.Equal(2, fake.DownloadCallCount);
    }

    [Fact]
    public async Task CanceledLoadWaitingOnDownload_LeavesTheDownloadsStatus()
    {
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.DownloadGate = new TaskCompletionSource();
        using var selection = new CancellationTokenSource();

        var download = sut.DownloadModelAsync(fullModelId, CancellationToken.None);
        await fake.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        var load = sut.DownloadAndLoadModelAsync(fullModelId, selection.Token);
        await selection.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            load.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));

        Assert.True(sut.IsDownloading(fullModelId));
        Assert.True(sut.IsAnyModelDownloading);
        Assert.Equal(ModelStatusType.Downloading, sut.GetStatus(fullModelId).Type);
        fake.LastDownloadProgress!.Report(0.5);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (sut.GetStatus(fullModelId) is not { Progress: 0.5 } && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, CancellationToken.None);
        }

        Assert.Equal(0.5, sut.GetStatus(fullModelId).Progress);
        fake.DownloadGate.SetResult();
        await download.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.False(sut.IsAnyModelDownloading);
        Assert.Null(sut.GetTrackedStatus(fullModelId));
    }

    [Fact]
    public async Task LoadModelAsync_WhileDownloading_WaitsAndKeepsTheDownloadsStatus()
    {
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.DownloadGate = new TaskCompletionSource();

        var download = sut.DownloadModelAsync(fullModelId, CancellationToken.None);
        await fake.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        var load = sut.LoadModelAsync(fullModelId, CancellationToken.None);

        Assert.False(load.IsCompleted);
        Assert.Equal(ModelStatusType.Downloading, sut.GetStatus(fullModelId).Type);
        Assert.Equal(0, fake.LoadCallCount);

        fake.DownloadGate.SetResult();
        await download.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await load.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(1, fake.LoadCallCount);
        Assert.Equal(fullModelId, sut.ActiveModelId);
    }

    [Fact]
    public async Task LoadModelAsync_WaitingOnDownload_LeavesTheLoadedModelUsable()
    {
        using var sut = CreateServiceForModelSwitch(out var oldModelId, out var newModelId, out var newPlugin);
        await sut.LoadModelAsync(oldModelId, CancellationToken.None);
        newPlugin.ModelDownloaded = false;
        newPlugin.DownloadGate = new TaskCompletionSource();

        var download = sut.DownloadModelAsync(newModelId, CancellationToken.None);
        await newPlugin.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        var load = sut.LoadModelAsync(newModelId, CancellationToken.None);

        await using (var lease = await sut.AcquireTranscriptionAsync(oldModelId, cancellationToken: CancellationToken.None)
                         .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
        {
            Assert.Equal(oldModelId, sut.ActiveModelId);
            Assert.NotNull(lease.Plugin);
        }

        Assert.False(load.IsCompleted);
        newPlugin.DownloadGate.SetResult();
        await download.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await load.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(newModelId, sut.ActiveModelId);
    }

    [Fact]
    public async Task LoadModelAsync_WaitingOnCanceledDownload_StopsWithoutLoading()
    {
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.DownloadGate = new TaskCompletionSource();

        var download = sut.DownloadModelAsync(fullModelId, CancellationToken.None);
        await fake.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        var load = sut.LoadModelAsync(fullModelId, CancellationToken.None);
        sut.CancelDownload(fullModelId);

        await Assert.ThrowsAsync<ModelDownloadCanceledException>(() =>
            download.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        await Assert.ThrowsAsync<ModelDownloadCanceledException>(() =>
            load.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Equal(0, fake.LoadCallCount);
        Assert.Equal(ModelStatusType.NotDownloaded, sut.GetStatus(fullModelId).Type);
    }

    [Fact]
    public async Task FailedDownload_StopsWaitingLoadsWithItsError()
    {
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.DownloadGate = new TaskCompletionSource();
        fake.DownloadFault = new IOException("connection reset");

        var download = sut.DownloadModelAsync(fullModelId, CancellationToken.None);
        await fake.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        var load = sut.LoadModelAsync(fullModelId, CancellationToken.None);
        var downloadAndLoad = sut.DownloadAndLoadModelAsync(fullModelId, CancellationToken.None);
        fake.DownloadGate.SetResult();

        await Assert.ThrowsAsync<IOException>(() => download.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        var loadError = await Assert.ThrowsAsync<IOException>(() =>
            load.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(() =>
            downloadAndLoad.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Equal("connection reset", loadError.Message);
        Assert.Equal(1, fake.DownloadCallCount);
        Assert.Equal(0, fake.LoadCallCount);
        Assert.Equal("connection reset", sut.GetStatus(fullModelId).ErrorMessage);
    }

    [Fact]
    public async Task DownloadModelAsync_QueuedBehindFinishedDownload_DoesNotDownloadAgain()
    {
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.DownloadGate = new TaskCompletionSource();

        var first = sut.DownloadModelAsync(fullModelId, CancellationToken.None);
        await fake.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        var second = sut.DownloadModelAsync(fullModelId, CancellationToken.None);
        fake.DownloadGate.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await second.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(1, fake.DownloadCallCount);
        Assert.False(sut.IsDownloading(fullModelId));
        Assert.Null(sut.GetTrackedStatus(fullModelId));
    }

    [Fact]
    public async Task DownloadAndLoadModelAsync_Downloading_LeavesTheLoadedModelUsable()
    {
        using var sut = CreateServiceForModelSwitch(out var oldModelId, out var newModelId, out var newPlugin);
        await sut.LoadModelAsync(oldModelId, CancellationToken.None);
        newPlugin.ModelDownloaded = false;
        newPlugin.DownloadGate = new TaskCompletionSource();

        var switching = sut.DownloadAndLoadModelAsync(newModelId, CancellationToken.None);
        await newPlugin.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

        await using (await sut.AcquireTranscriptionAsync(oldModelId, cancellationToken: CancellationToken.None)
                         .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
        {
            Assert.Equal(oldModelId, sut.ActiveModelId);
        }

        Assert.True(await sut.TryLoadModelAsync(oldModelId, CancellationToken.None));
        newPlugin.DownloadGate.SetResult();
        await switching.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(newModelId, sut.ActiveModelId);
    }

    [Fact]
    public async Task DownloadModelAsync_StorageCheckFails_ReleasesTheModelForARetry()
    {
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.StorageFault = new IOException("storage unavailable");

        await Assert.ThrowsAsync<IOException>(() => sut.DownloadModelAsync(fullModelId, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.False(sut.IsDownloading(fullModelId));
        Assert.False(sut.IsAnyModelDownloading);

        fake.StorageFault = null;
        await sut.DownloadModelAsync(fullModelId, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.True(fake.ModelDownloaded);
    }

    [Fact]
    public async Task AcquireTranscriptionAsync_LoadedModel_WorksWhenItsStorageIsGone()
    {
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        await sut.LoadModelAsync(fullModelId, CancellationToken.None);
        fake.StorageFault = new IOException("storage unavailable");

        await using (await sut.AcquireTranscriptionAsync(fullModelId, cancellationToken: CancellationToken.None)
                         .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
        {
            Assert.Equal(fullModelId, sut.ActiveModelId);
        }

        Assert.True(await sut.EnsureModelLoadedAsync(fullModelId, CancellationToken.None));
    }

    [Fact]
    public async Task LoadModelAsync_DownloadStartedWhileWaitingForLock_DoesNotHoldTheLock()
    {
        using var sut = CreateServiceForModelSwitch(out var oldModelId, out var newModelId, out var newPlugin);
        await sut.LoadModelAsync(oldModelId, CancellationToken.None);
        newPlugin.ModelDownloaded = false;
        newPlugin.DownloadGate = new TaskCompletionSource();

        var lease = await sut.AcquireTranscriptionAsync(oldModelId, cancellationToken: CancellationToken.None);
        var load = sut.LoadModelAsync(newModelId, CancellationToken.None);
        var download = sut.DownloadModelAsync(newModelId, CancellationToken.None);
        await newPlugin.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await lease.DisposeAsync();

        Assert.False(await sut.TryLoadModelAsync(newModelId, CancellationToken.None));
        await using (await sut.AcquireTranscriptionAsync(oldModelId, cancellationToken: CancellationToken.None)
                         .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
        {
            Assert.Equal(oldModelId, sut.ActiveModelId);
        }

        Assert.False(load.IsCompleted);
        newPlugin.DownloadGate.SetResult();
        await download.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await load.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(newModelId, sut.ActiveModelId);
    }

    [Fact]
    public async Task TryLoadModelAsync_WhileDownloading_ReportsBusy()
    {
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.DownloadGate = new TaskCompletionSource();

        var download = sut.DownloadModelAsync(fullModelId, CancellationToken.None);
        await fake.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.False(await sut.TryLoadModelAsync(fullModelId, CancellationToken.None));
        Assert.False(await sut.TryDownloadAndLoadModelAsync(fullModelId, CancellationToken.None));
        Assert.Equal(ModelStatusType.Downloading, sut.GetStatus(fullModelId).Type);

        fake.DownloadGate.SetResult();
        await download.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
    }

    [Fact]
    public async Task DeleteModel_WhileDownloading_IsRefused()
    {
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.DownloadGate = new TaskCompletionSource();

        var download = sut.DownloadModelAsync(fullModelId);
        await fake.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ModelDeleteOutcome.Busy, await sut.TryDeleteModelAsync(fullModelId, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.DeleteModelAsync(fullModelId));
        Assert.Equal(ModelStatusType.Downloading, sut.GetStatus(fullModelId).Type);

        fake.DownloadGate.SetResult();
        await download.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(fake.ModelDownloaded);
    }

    [Fact]
    public async Task DownloadModelAsync_Failure_RecordsFailed()
    {
        using var sut = CreateServiceWithLoadableModel(out var fullModelId, out var plugin);
        var fake = (FakeTranscriptionPlugin)plugin;
        fake.ModelDownloaded = false;
        fake.DownloadFault = new IOException("disk full");

        await Assert.ThrowsAsync<IOException>(() => sut.DownloadModelAsync(fullModelId));

        var status = sut.GetStatus(fullModelId);
        Assert.Equal(ModelStatusType.Error, status.Type);
        Assert.Equal("disk full", status.ErrorMessage);
        Assert.False(sut.IsDownloading(fullModelId));
    }

    [Fact]
    public async Task DownloadProgress_SurvivesAnotherModelsStatusChange()
    {
        using var sut = CreateServiceForModelSwitch(out var oldModelId, out var newModelId, out var newPlugin);
        newPlugin.ModelDownloaded = false;
        newPlugin.DownloadGate = new TaskCompletionSource();

        var download = sut.DownloadModelAsync(newModelId);
        await newPlugin.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var generation = sut.CurrentStatusGeneration;
        await sut.LoadModelAsync(oldModelId).WaitAsync(TimeSpan.FromSeconds(5));

        sut.SetStatusFromProgress(newModelId, generation, ModelStatus.DownloadingModel(0.5));

        Assert.Equal(0.5, sut.GetStatus(newModelId).Progress);
        newPlugin.DownloadGate.SetResult();
        await download.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private ModelManagerService CreateServiceWithLoadableModel(
        out string fullModelId,
        out ITranscriptionEnginePlugin plugin,
        int modelAutoUnloadSeconds = 0
    )
    {
        const string pluginId = "com.typewhisper.sherpa-onnx";
        fullModelId = ModelManagerService.GetPluginModelId(pluginId, "parakeet");
        _settings
            .Setup(s => s.Current)
            .Returns(new AppSettings
            {
                SelectedModelId = fullModelId,
                ModelAutoUnloadSeconds = modelAutoUnloadSeconds,
            });

        var fake = new FakeTranscriptionPlugin(
            pluginId,
            true,
            null,
            true
        );
        plugin = fake;
        var service = new ModelManagerService(CreatePluginManager(fake), _settings.Object);
        // Default to no CUDA so tests don't depend on the host having CUDA installed.
        service.CudaRuntimePreflight = () => (false, "CUDA not available in test");
        return service;
    }

    private void ChangeAutoUnload(int seconds)
    {
        var settings = _settings.Object.Current with { ModelAutoUnloadSeconds = seconds };
        _settings.SetupGet(s => s.Current).Returns(settings);
        _settings.Raise(s => s.SettingsChanged += null, settings);
    }

    private ModelManagerService CreateServiceForModelSwitch(
        out string oldModelId,
        out string newModelId,
        out FakeTranscriptionPlugin newPlugin,
        int modelAutoUnloadSeconds = 60
    )
    {
        const string oldPluginId = "com.typewhisper.old";
        const string newPluginId = "com.typewhisper.new";
        oldModelId = ModelManagerService.GetPluginModelId(oldPluginId, "parakeet");
        newModelId = ModelManagerService.GetPluginModelId(newPluginId, "whisper");
        _settings
            .Setup(s => s.Current)
            .Returns(new AppSettings
            {
                SelectedModelId = oldModelId,
                ModelAutoUnloadSeconds = modelAutoUnloadSeconds,
            });

        var oldPlugin = new FakeTranscriptionPlugin(oldPluginId, true, null, true);
        newPlugin = new FakeTranscriptionPlugin(newPluginId, true, null, true);
        var service = new ModelManagerService(
            CreatePluginManager(oldPlugin, newPlugin),
            _settings.Object
        )
        {
            CudaRuntimePreflight = () => (false, "CUDA not available in test"),
        };
        return service;
    }

    private PluginManager CreatePluginManager(
        params ITranscriptionEngineRole[] transcriptionEngines
    )
    {
        var pluginManager = new PluginManager(
            _loader,
            _eventBus,
            _activeWindow.Object,
            _profiles.Object,
            _settings.Object,
            []
        );

        SetPrivateField(pluginManager, "_transcriptionEngines", transcriptionEngines.ToList());
        return pluginManager;
    }

    private (ModelManagerService Sut, string GpuModel, string OtherModel) CreateAccelerationDownload(
        FakeTranscriptionPlugin gpu, string acceleration = AppSettings.LocalModelAccelerationNvidiaCuda)
    {
        var other = new FakeTranscriptionPlugin("com.test.other", true, null, true)
        {
            SupportedAccelerationBackends = [TranscriptionAccelerationBackend.Cpu],
        };
        var gpuModel = ModelManagerService.GetPluginModelId(gpu.PluginId, "whisper");
        var current = new AppSettings { SelectedModelId = gpuModel, LocalModelAcceleration = acceleration };
        _settings.Setup(s => s.Current).Returns(() => current);
        _settings.Setup(s => s.Update(It.IsAny<Func<AppSettings, AppSettings>>()))
            .Returns((Func<AppSettings, AppSettings> mutate) => current = mutate(current));
        var sut = new ModelManagerService(CreatePluginManager(gpu, other), _settings.Object)
        {
            CudaRuntimePreflight = () => (false, "no system CUDA"),
        };
        return (sut, gpuModel, ModelManagerService.GetPluginModelId(other.PluginId, "parakeet"));
    }

    private static FakeTranscriptionPlugin MissingGpuFiles(
        TranscriptionAccelerationPreference preference = TranscriptionAccelerationPreference.NvidiaCuda,
        bool gated = false, bool staysMissing = false) =>
        new("com.test.gpu", true, null, true)
        {
            ProvisionsCudaRuntimeOnDemand = true,
            SupportedAccelerationBackends =
            [
                TranscriptionAccelerationBackend.Cpu, TranscriptionAccelerationBackend.NvidiaCuda,
                TranscriptionAccelerationBackend.Vulkan,
            ],
            MissingAcceleration = preference,
            AccelerationDownloadGate = gated ? new TaskCompletionSource() : null,
            AccelerationDownloadLeavesFilesMissing = staysMissing,
        };

    [Theory]
    [InlineData(AppSettings.LocalModelAccelerationNvidiaCuda, TranscriptionAccelerationPreference.NvidiaCuda)]
    [InlineData(AppSettings.LocalModelAccelerationVulkan, TranscriptionAccelerationPreference.Vulkan)]
    public async Task GpuFileDownload_LeavesOtherModelsUsable(string setting, TranscriptionAccelerationPreference preference)
    {
        var gpu = MissingGpuFiles(preference, gated: true);
        var (sut, gpuModel, otherModel) = CreateAccelerationDownload(gpu, setting);
        using var _ = sut;

        var load = sut.LoadModelAsync(gpuModel);
        await gpu.AccelerationDownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(sut.IsDownloading(gpuModel));
        Assert.Equal(ModelStatusType.Downloading, sut.GetStatus(gpuModel).Type);
        await using (await sut.AcquireTranscriptionAsync(otherModel).WaitAsync(TimeSpan.FromSeconds(10)))
        {
            Assert.Equal(otherModel, sut.ActiveModelId);
        }

        Assert.Equal(0, gpu.LoadCallCount);
        gpu.AccelerationDownloadGate!.SetResult();
        await load.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(gpuModel, sut.ActiveModelId);
        Assert.Equal(ModelStatusType.Ready, sut.GetStatus(gpuModel).Type);
        Assert.Null(gpu.AccelerationFailureAtLoad);
    }

    [Fact]
    public async Task GpuFileDownload_KeepsItsProgressWhenTheModelIsUnloaded()
    {
        var gpu = MissingGpuFiles(gated: true);
        var (sut, gpuModel, _) = CreateAccelerationDownload(gpu, AppSettings.LocalModelAccelerationCpu);
        using var disposed = sut;
        await sut.LoadModelAsync(gpuModel);
        _settings.Setup(s => s.Current).Returns(new AppSettings
        {
            SelectedModelId = gpuModel, LocalModelAcceleration = AppSettings.LocalModelAccelerationNvidiaCuda,
        });
        var reload = sut.EnsureModelLoadedAsync(gpuModel);
        await gpu.AccelerationDownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // As the idle timer does.
        await sut.UnloadModelAsync();

        Assert.Null(sut.ActiveModelId);
        Assert.Equal(ModelStatusType.Downloading, sut.GetTrackedStatus(gpuModel)?.Type);
        gpu.AccelerationDownloadGate!.SetResult();
        Assert.True(await reload.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task GpuFileDownload_ThatIsCanceledKeepsTheModelOnTheCpuUntilTheUserTriesAgain()
    {
        var gpu = MissingGpuFiles(gated: true);
        var (sut, gpuModel, _) = CreateAccelerationDownload(gpu);
        using var disposed = sut;
        var load = sut.DownloadAndLoadModelAsync(gpuModel);
        await gpu.AccelerationDownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(sut.GetTrackedStatus(gpuModel)?.IsAccelerationDownload);
        var dictation = sut.AcquireTranscriptionAsync(gpuModel);

        Assert.True(sut.CancelDownload(gpuModel));

        // The dictation that waited for the download runs too.
        await (await dictation.WaitAsync(TimeSpan.FromSeconds(10))).DisposeAsync();
        await load.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(gpu.AccelerationFailureAtLoad);
        Assert.True(sut.IsAccelerationDownloadCanceled(gpuModel));

        // As the idle timer does.
        await sut.UnloadModelAsync();
        await (await sut.AcquireTranscriptionAsync(gpuModel).WaitAsync(TimeSpan.FromSeconds(10))).DisposeAsync();
        using (var restarted = new ModelManagerService(CreatePluginManager(gpu), _settings.Object))
        {
            await restarted.LoadModelAsync(gpuModel).WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(1, gpu.AccelerationDownloadCount);
        Assert.NotNull(gpu.AccelerationFailureAtLoad);

        gpu.AccelerationDownloadGate!.SetResult();
        sut.AllowAccelerationDownload(gpuModel);
        await sut.DownloadAndLoadModelAsync(gpuModel).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(2, gpu.AccelerationDownloadCount);
        Assert.Null(gpu.AccelerationFailureAtLoad);
        Assert.False(sut.IsAccelerationDownloadCanceled(gpuModel));
    }

    [Theory]
    [InlineData(true)] // the last file was complete when the user clicked
    [InlineData(false)] // the files came later, such as with another model
    public async Task GpuFilesThatArrivedDespiteACancel_AreUsed(bool beforeTheCancel)
    {
        var gpu = MissingGpuFiles(gated: true);
        var (sut, gpuModel, _) = CreateAccelerationDownload(gpu);
        using var disposed = sut;
        var load = sut.DownloadAndLoadModelAsync(gpuModel);
        await gpu.AccelerationDownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (beforeTheCancel)
            gpu.MissingAcceleration = null;

        Assert.True(sut.CancelDownload(gpuModel));
        await load.WaitAsync(TimeSpan.FromSeconds(10));
        if (!beforeTheCancel)
        {
            Assert.NotNull(gpu.AccelerationFailureAtLoad);
            gpu.MissingAcceleration = null;
            await sut.LoadModelAsync(gpuModel).WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Null(gpu.AccelerationFailureAtLoad);
        Assert.False(sut.IsAccelerationDownloadCanceled(gpuModel));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // Cancel, then another model chosen while the download still winds down
    public async Task GpuFileDownload_StoppedByItsCallerRemembersOnlyTheUsersCancel(bool userCanceled)
    {
        var gpu = MissingGpuFiles(gated: true);
        gpu.AccelerationDownloadStop = new TaskCompletionSource();
        var (sut, gpuModel, _) = CreateAccelerationDownload(gpu);
        using var disposed = sut;
        using var cts = new CancellationTokenSource();
        var load = sut.DownloadAndLoadModelAsync(gpuModel, cts.Token);
        await gpu.AccelerationDownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

        if (userCanceled)
            Assert.True(sut.CancelDownload(gpuModel));
        await cts.CancelAsync();
        gpu.AccelerationDownloadStop.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None));
        Assert.Equal(0, gpu.LoadCallCount);
        Assert.Null(sut.GetTrackedStatus(gpuModel));
        Assert.Equal(userCanceled, sut.IsAccelerationDownloadCanceled(gpuModel));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GpuFileDownload_ThatFailsLoadsOnceWithTheReasonAndIsRetriedByTheNextLoad(bool staysMissing)
    {
        var gpu = MissingGpuFiles(staysMissing: staysMissing);
        gpu.AccelerationDownloadFault = staysMissing ? null : new HttpRequestException("offline");
        var (sut, gpuModel, _) = CreateAccelerationDownload(gpu);
        using var disposed = sut;

        Assert.True(await sut.EnsureModelLoadedAsync(gpuModel).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains(staysMissing ? "incomplete" : "offline", gpu.AccelerationFailureAtLoad);

        // The loaded model is used as it is, so a dictation doesn't wait for another attempt.
        await using (await sut.AcquireTranscriptionAsync(gpuModel).WaitAsync(TimeSpan.FromSeconds(10)))
        {
            Assert.Equal(1, gpu.AccelerationDownloadCount);
        }

        gpu.AccelerationDownloadFault = null;
        await sut.LoadModelAsync(gpuModel).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, gpu.AccelerationDownloadCount);
        Assert.Equal(staysMissing, gpu.AccelerationFailureAtLoad is not null);
    }

    [Theory]
    [InlineData(AppSettings.LocalModelAccelerationCpu)]
    [InlineData(AppSettings.LocalModelAccelerationAuto)]
    public async Task GpuFiles_AreNotDownloadedForALoadOnTheCpu(string acceleration)
    {
        var gpu = MissingGpuFiles();
        var (sut, gpuModel, _) = CreateAccelerationDownload(gpu, acceleration);
        using var disposed = sut;

        await sut.LoadModelAsync(gpuModel);

        Assert.Equal(0, gpu.AccelerationDownloadCount);
        Assert.Equal(TranscriptionAccelerationPreference.Cpu, gpu.AccelerationPreferenceAtLoad);
    }

    private static void SetPrivateField(object target, string fieldName, object value)
    {
        var field =
            target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(target.GetType().FullName, fieldName);
        field.SetValue(target, value);
    }

    private sealed class FakeTranscriptionPlugin : ITranscriptionEnginePlugin
    {
        public FakeTranscriptionPlugin(
            string pluginId,
            bool configured,
            string? selectedModelId,
            bool supportsModelDownload = false
        )
        {
            PluginId = pluginId;
            IsConfigured = configured;
            SelectedModelId = selectedModelId;
            SupportsModelDownload = supportsModelDownload;
            TranscriptionModels =
            [
                new PluginModelInfo("parakeet", "Parakeet") { FormerIds = ["parakeet-retired"] },
                new PluginModelInfo("whisper", "Whisper"),
            ];
        }

        public string? LastLoadedModelId { get; private set; }

        public bool ModelDownloaded { get; set; } = true;

        public int DownloadCallCount { get; private set; }

        /// <summary>Completes once <see cref="DownloadModelAsync" /> has begun.</summary>
        public TaskCompletionSource DownloadStarted { get; } = new();

        /// <summary>When set, <see cref="DownloadModelAsync" /> parks until it completes.</summary>
        public TaskCompletionSource? DownloadGate { get; set; }

        /// <summary>The progress sink the host passed to <see cref="DownloadModelAsync" />.</summary>
        public IProgress<double>? LastDownloadProgress { get; private set; }
        public Exception? DownloadFault { get; set; }
        public Exception? LoadFault { get; set; }

        public bool DownloadObservesCancellation { get; set; } = true;

        public int LoadCallCount { get; private set; }

        /// <summary>Completes once <see cref="LoadModelAsync" /> has begun.</summary>
        public TaskCompletionSource LoadStarted { get; } = new();

        /// <summary>When set, <see cref="LoadModelAsync" /> parks until it completes.</summary>
        public TaskCompletionSource? LoadGate { get; set; }

        public bool LoadObservesCancellation { get; set; } = true;

        public int SelectModelCallCount { get; private set; }

        /// <summary>Completes once <see cref="UnloadModelAsync" /> has begun.</summary>
        public TaskCompletionSource UnloadStarted { get; } = new();

        /// <summary>When set, <see cref="UnloadModelAsync" /> parks until it completes.</summary>
        public TaskCompletionSource? UnloadGate { get; set; }

        public string PluginId { get; }
        public string PluginName => PluginId;
        public string PluginVersion => "1.0.0";
        public string ProviderId => PluginId;
        public string ProviderDisplayName => PluginId;
        public bool IsConfigured { get; }
        public bool SupportsModelDownload { get; }
        public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; }
        public string? SelectedModelId { get; private set; }
        public bool SupportsTranslation => false;

        public IReadOnlyList<TranscriptionAccelerationBackend> SupportedAccelerationBackends { get; set; } =
            [TranscriptionAccelerationBackend.Cpu, TranscriptionAccelerationBackend.NvidiaCuda];

        public bool ProvisionsCudaRuntimeOnDemand { get; set; }

        /// <summary>The preference whose GPU files are missing.</summary>
        public TranscriptionAccelerationPreference? MissingAcceleration { get; set; }

        public bool AccelerationDownloadLeavesFilesMissing { get; init; }
        public int AccelerationDownloadCount { get; private set; }
        public TaskCompletionSource AccelerationDownloadStarted { get; } = new();
        public TaskCompletionSource? AccelerationDownloadGate { get; init; }

        /// <summary>When set, a canceled download ends only once it completes.</summary>
        public TaskCompletionSource? AccelerationDownloadStop { get; set; }

        public Exception? AccelerationDownloadFault { get; set; }
        public string? AccelerationFailureAtLoad { get; private set; }
        private string? _accelerationFailure;

        public bool NeedsAccelerationDownload(string modelId, TranscriptionAccelerationPreference preference) =>
            MissingAcceleration == preference;

        public async Task DownloadAccelerationFilesAsync(
            string modelId, TranscriptionAccelerationPreference preference, IProgress<double>? progress, CancellationToken ct)
        {
            AccelerationDownloadCount++;
            progress?.Report(0.5);
            AccelerationDownloadStarted.TrySetResult();
            if (AccelerationDownloadGate is not null)
            {
                try
                {
                    await AccelerationDownloadGate.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException) when (AccelerationDownloadStop is not null)
                {
                    await AccelerationDownloadStop.Task;
                    throw;
                }
            }

            if (AccelerationDownloadFault is not null)
                throw AccelerationDownloadFault;
            if (!AccelerationDownloadLeavesFilesMissing)
                MissingAcceleration = null;
        }

        public void SetAccelerationDownloadFailure(string? reason) => _accelerationFailure = reason;

        /// <summary>Last preference passed to <see cref="SetAccelerationPreference" />.</summary>
        private TranscriptionAccelerationPreference? LastAccelerationPreference { get; set; }

        /// <summary>Preference observed at the moment <see cref="LoadModelAsync" /> ran.</summary>
        public TranscriptionAccelerationPreference? AccelerationPreferenceAtLoad { get; private set; }

        public int SetAccelerationPreferenceCount { get; private set; }

        public void SetAccelerationPreference(TranscriptionAccelerationPreference preference)
        {
            LastAccelerationPreference = preference;
            SetAccelerationPreferenceCount++;
        }

        public Task ActivateAsync(IPluginHostServices host)
        {
            return Task.CompletedTask;
        }

        public Task DeactivateAsync()
        {
            return Task.CompletedTask;
        }

        /// <summary>Replaces the selection once, right after the next <see cref="SelectModel" />.</summary>
        public string? SelectionSavedAfterNextSelect { get; set; }

        public void SelectModel(string modelId)
        {
            SelectModelCallCount++;
            SelectedModelId = SelectionSavedAfterNextSelect ?? modelId;
            SelectionSavedAfterNextSelect = null;
        }

        /// <summary>When set, <see cref="IsModelDownloaded" /> throws it, like unavailable storage.</summary>
        public Exception? StorageFault { get; set; }

        public bool IsModelDownloaded(string modelId)
        {
            return StorageFault is null ? ModelDownloaded : throw StorageFault;
        }

        public async Task DownloadModelAsync(
            string modelId,
            IProgress<double>? progress,
            CancellationToken ct
        )
        {
            DownloadCallCount++;
            LastDownloadProgress = progress;
            DownloadStarted.TrySetResult();
            if (DownloadGate is not null)
            {
                if (DownloadObservesCancellation)
                {
                    await DownloadGate.Task.WaitAsync(ct);
                }
                else
                {
                    await DownloadGate.Task;
                }
            }
            else if (DownloadObservesCancellation)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (DownloadFault is not null)
            {
                throw DownloadFault;
            }

            ModelDownloaded = true;
        }

        public async Task LoadModelAsync(string modelId, CancellationToken ct)
        {
            LoadCallCount++;
            LoadStarted.TrySetResult();
            if (LoadGate is not null)
            {
                if (LoadObservesCancellation)
                {
                    await LoadGate.Task.WaitAsync(ct);
                }
                else
                {
                    await LoadGate.Task;
                }
            }
            else if (LoadObservesCancellation)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (LoadFault is not null)
            {
                throw LoadFault;
            }

            LastLoadedModelId = modelId;
            SelectedModelId = modelId;
            AccelerationPreferenceAtLoad = LastAccelerationPreference;
            AccelerationFailureAtLoad = _accelerationFailure;
        }

        public int UnloadCount { get; private set; }

        public async Task UnloadModelAsync()
        {
            UnloadCount++;
            UnloadStarted.TrySetResult();
            if (UnloadGate is not null)
            {
                await UnloadGate.Task;
            }

            SelectedModelId = null;
        }

        /// <summary>When set, <see cref="ClearCudaRuntimeAsync" /> throws this message.</summary>
        public string? ClearCudaRuntimeError { get; set; }

        /// <summary>Whether <see cref="ClearCudaRuntimeAsync" /> was invoked.</summary>
        public bool ClearCudaRuntimeCalled { get; private set; }

        public Task ClearCudaRuntimeAsync(CancellationToken ct)
        {
            ClearCudaRuntimeCalled = true;
            return ClearCudaRuntimeError is not null 
                ? throw new InvalidOperationException(ClearCudaRuntimeError) : Task.CompletedTask;
        }

        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio,
            string? language,
            bool translate,
            string? prompt,
            CancellationToken ct
        )
        {
            return Task.FromResult(new PluginTranscriptionResult("ok", language ?? "en", 1));
        }

        public void Dispose() { }
    }
}
