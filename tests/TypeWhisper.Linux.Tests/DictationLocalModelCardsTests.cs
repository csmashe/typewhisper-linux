using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

// ReSharper disable AccessToDisposedClosure -- every lambda has run before its test disposes the context.
public sealed class DictationLocalModelCardsTests
{
    [Fact]
    public void Cards_ListOnlyDownloadableModelsWithSizeAndState()
    {
        var local = new DownloadableEngine();
        local.Downloaded.Add("small");
        using var context = new CardsTestContext(local, new CloudEngine());

        Assert.Equal(["Small", "Large", "Medium"], context.Sut.LocalModelCards.Select(card => card.DisplayName));
        var small = context.Card("small");
        var large = context.Card("large");
        Assert.Equal("~200 MB · Local engine", small.DetailText);
        Assert.Equal(Loc.Instance["Dictation.ModelCardDownloaded"], small.BadgeText);
        Assert.True(small is { ShowUse: true, CanUse: true, ShowRemove: true, ShowDownload: false });
        Assert.Equal(Loc.Instance["Dictation.ModelCardRecommended"], large.BadgeText);
        Assert.True(large is { ShowDownload: true, CanDownload: true, ShowUse: false, ShowRemove: false });
        Assert.True(context.Sut.HasLocalModelCards);
    }

    [Fact]
    public void Toggle_ListsModelsThatAreNeitherDownloadedNorRecommended()
    {
        var local = new DownloadableEngine();
        local.Downloaded.Add("small");
        using var context = new CardsTestContext(local);

        Assert.True(context.Card("small").IsListed);
        Assert.True(context.Card("large").IsListed);
        Assert.False(context.Card("medium").IsListed);
        Assert.True(context.Sut.ShowLocalModelsToggle);
        Assert.Equal(Loc.Instance.GetString("Dictation.ShowAllLocalModels", 3), context.Sut.LocalModelsToggleText);

        context.Sut.ToggleLocalModelsCommand.Execute(null);

        Assert.True(context.Card("medium").IsListed);
        Assert.Equal(Loc.Instance["Dictation.ShowFewerLocalModels"], context.Sut.LocalModelsToggleText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedDownloadRemainsVisibleInShortList(bool collapseBeforeFailure)
    {
        var local = new DownloadableEngine { DownloadGate = new TaskCompletionSource() };
        using var context = new CardsTestContext(local);
        context.Sut.ToggleLocalModelsCommand.Execute(null);
        var card = context.Card("medium");
        var download = context.Sut.DownloadLocalModelCommand.ExecuteAsync(card);
        await local.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (collapseBeforeFailure)
            context.Sut.ToggleLocalModelsCommand.Execute(null);

        local.DownloadGate.SetException(new IOException("Connection lost"));
        await download.WaitAsync(TimeSpan.FromSeconds(5));
        if (!collapseBeforeFailure)
            context.Sut.ToggleLocalModelsCommand.Execute(null);

        Assert.True(card.IsListed);
        Assert.True(card.IsFailed);
        Assert.Contains("Connection lost", card.StateText);
        Assert.True(card is { ShowDownload: true, CanDownload: true });
    }

    [Theory]
    [InlineData(true, "Dictation.GpuRuntimeCleared")]
    [InlineData(false, "Dictation.CudaDownloadingShort")]
    public async Task CudaGuidanceDoesNotSuggestHiddenDownload(bool cleared, string expected)
    {
        var local = new DownloadableEngine { ProvisionsCudaRuntimeOnDemand = true };
        local.Downloaded.Add("small");
        using var context = new CardsTestContext(local);
        context.Commands.RaiseSnapshotChangedForTests(context.Commands.GetSnapshot() with
        {
            HasCudaGpu = true, HasCudaRuntimeLibraries = true,
        });
        context.OnUi(() => context.Sut.UseLocalModelCommand.Execute(context.Card("small")));
        await context.WaitUntilAsync(() => context.Card("small").IsActive);
        if (cleared)
            await context.OnUiAsync(() => context.Sut.ClearGpuRuntimeCommand.ExecuteAsync(null));
        else
            context.Sut.IsDownloadingCudaRuntime = true;

        context.OnUi(() => context.Sut.LocalModelAcceleration = AppSettings.LocalModelAccelerationNvidiaCuda);
        await context.WaitUntilAsync(() => context.Sut.LocalModelAcceleration == AppSettings.LocalModelAccelerationCpu);
        Assert.False(context.Sut.ShowDownloadCudaRuntimeAction);
        Assert.Equal(Loc.Instance[expected], context.Sut.CudaSetupStatus);
    }

    [Fact]
    public async Task EngineThatProvidesCudaOffersDownloadEvenWithASystemToolkit()
    {
        var local = new DownloadableEngine { ProvisionsCudaRuntimeOnDemand = true };
        local.Downloaded.Add("small");
        using var context = new CardsTestContext(local);
        context.Commands.RaiseSnapshotChangedForTests(context.Commands.GetSnapshot() with
        {
            HasCudaGpu = true, HasCudaRuntimeLibraries = true,
        });
        context.OnUi(() => context.Sut.UseLocalModelCommand.Execute(context.Card("small")));
        await context.WaitUntilAsync(() => context.Card("small").IsActive);
        context.OnUi(() => context.Sut.LocalModelAcceleration = AppSettings.LocalModelAccelerationNvidiaCuda);
        await context.WaitUntilAsync(() => context.Sut.LocalModelAcceleration == AppSettings.LocalModelAccelerationCpu);

        Assert.True(context.Sut.ShowDownloadCudaRuntimeAction);
        Assert.False(context.Sut.ShowCudaLibraryPathAction);
        Assert.Equal(Loc.Instance["Dictation.CudaRuntimeMissing"], context.Sut.CudaSetupStatus);
    }

    [Fact]
    public async Task CanceledGpuFileDownload_IsNotShownAsActiveAndCanBeTriedAgain()
    {
        var local = new DownloadableEngine { DownloadGate = new TaskCompletionSource(), GpuFilesMissing = true };
        local.Downloaded.Add("small");
        using var context = new CardsTestContext(local);
        context.Settings.Object.Update(s => s with { LocalModelAcceleration = AppSettings.LocalModelAccelerationVulkan });
        var small = context.Card("small");
        context.OnUi(() => context.Sut.UseLocalModelCommand.Execute(small));
        await context.WaitUntilAsync(() => local.DownloadStarted.Task.IsCompleted && small.ShowCancel);
        Assert.Equal(Loc.Instance["Dictation.ModelCardStateDownloadingGpu"], small.StateText);

        context.OnUi(() => context.Sut.CancelLocalModelDownloadCommand.Execute(small));
        await context.WaitUntilAsync(() => local.LoadCount == 1 && !small.ShowProgress);

        Assert.False(small.IsActive);
        Assert.Equal(Loc.Instance["Dictation.ModelCardGpuCanceled"], small.BadgeText);
        Assert.Equal(Loc.Instance["Dictation.ModelCardStateGpuCanceled"], small.StateText);
        Assert.Equal(Loc.Instance["Dictation.ModelCardRetry"], small.UseText);
        Assert.True(small is { ShowUse: true, CanUse: true });

        // Without a graphics card in use there is nothing to try again.
        context.OnUi(() => context.Sut.LocalModelAcceleration = AppSettings.LocalModelAccelerationCpu);
        await context.WaitUntilAsync(() => small is { IsActive: true, CanUse: false });
        context.Settings.Object.Update(s => s with { LocalModelAcceleration = AppSettings.LocalModelAccelerationVulkan });

        local.DownloadGate.SetResult();
        await context.Models.EnsureModelLoadedAsync(small.ModelId);
        await context.WaitUntilAsync(() => small is { IsActive: false, CanUse: true });
        Assert.True(local.GpuFilesMissing);
        context.OnUi(() => context.Sut.UseLocalModelCommand.Execute(small));
        await context.WaitUntilAsync(() => !local.GpuFilesMissing && small is { IsActive: true, CanUse: false });
    }

    [Fact]
    public async Task DownloadCudaRuntime_AlsoMovesAModelWhoseOwnDownloadWasCanceled()
    {
        var local = new DownloadableEngine
        {
            ProvisionsCudaRuntimeOnDemand = true, IsCudaRuntimeProvisioned = true, DownloadGate = new TaskCompletionSource(),
        };
        local.Downloaded.Add("small");
        using var context = new CardsTestContext(local);
        context.Commands.RaiseSnapshotChangedForTests(context.Commands.GetSnapshot() with { HasCudaGpu = true });
        var small = context.Card("small");
        context.OnUi(() => context.Sut.UseLocalModelCommand.Execute(small));
        await context.WaitUntilAsync(() => context.Models.ActiveTranscriptionPlugin is not null && context.Sut.CanUseCuda);
        context.OnUi(() => context.Sut.LocalModelAcceleration = AppSettings.LocalModelAccelerationNvidiaCuda);
        await context.WaitUntilAsync(() => local.LoadCount == 2 && small.IsActive);

        local.GpuFilesMissing = true;
        local.IsCudaRuntimeProvisioned = false;
        var reload = context.Models.DownloadAndLoadModelAsync(small.ModelId);
        await context.WaitUntilAsync(() => local.DownloadStarted.Task.IsCompleted && small.ShowCancel);
        context.OnUi(() => context.Sut.CancelLocalModelDownloadCommand.Execute(small));
        await reload.WaitAsync(TimeSpan.FromSeconds(5));
        await context.WaitUntilAsync(() => local.LoadCount == 3 && small is { IsActive: false, CanUse: true });

        context.OnUi(() => context.Sut.DownloadCudaRuntimeCommand.Execute(null));
        await context.WaitUntilAsync(() => local.LoadCount == 4 && small.IsActive);
    }

    [Fact]
    public async Task Download_ShowsProgressAndCancelThenLeavesSelectionAlone()
    {
        var local = new DownloadableEngine { DownloadGate = new TaskCompletionSource() };
        local.Downloaded.Add("small");
        using var context = new CardsTestContext(local);
        var large = context.Card("large");

        var download = context.Sut.DownloadLocalModelCommand.ExecuteAsync(large);
        await local.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        local.LastProgress!.Report(0.25);
        await context.WaitUntilAsync(() => large.PercentText == "25%");

        Assert.Equal(Loc.Instance["Dictation.ModelCardDownloading"], large.BadgeText);
        Assert.True(large is { ShowProgress: true, IsProgressIndeterminate: false, ShowCancel: true, ShowDownload: false });
        Assert.False(context.Card("small").CanDownload);
        Assert.False(context.Card("small").CanRemove);
        Assert.False(context.Sut.CanChangeModelStorage);

        local.DownloadGate.SetResult();
        await download.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(Loc.Instance["Dictation.ModelCardDownloaded"], large.BadgeText);
        Assert.True(large is { ShowProgress: false, ShowCancel: false, ShowUse: true, ShowRemove: true });
        Assert.True(context.Sut.CanChangeModelStorage);
        Assert.Null(context.Sut.SelectedModel);
        Assert.Equal(0, local.LoadCount);
        Assert.Equal(Loc.Instance.GetString("Dictation.ModelDownloaded", "Large"), context.Sut.StatusText);
    }

    [Fact]
    public async Task Cancel_StopsDownloadAndRestoresCard()
    {
        var local = new DownloadableEngine { DownloadGate = new TaskCompletionSource() };
        using var context = new CardsTestContext(local);
        var large = context.Card("large");

        var download = context.Sut.DownloadLocalModelCommand.ExecuteAsync(large);
        await local.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await context.WaitUntilAsync(() => large.ShowCancel);
        context.Sut.CancelLocalModelDownloadCommand.Execute(large);
        await download.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(Loc.Instance["Dictation.ModelCardRecommended"], large.BadgeText);
        Assert.True(large is { ShowDownload: true, CanDownload: true, ShowProgress: false, ShowCancel: false });
        Assert.DoesNotContain("large", local.Downloaded);
        Assert.Equal(Loc.Instance.GetString("Dictation.ModelDownloadCanceled", "Large"), context.Sut.StatusText);
    }

    [Fact]
    public async Task Use_SelectsAndLoadsTheModel()
    {
        var local = new DownloadableEngine();
        local.Downloaded.Add("small");
        using var context = new CardsTestContext(local);
        var small = context.Card("small");

        context.OnUi(() => context.Sut.UseLocalModelCommand.Execute(small));
        await context.WaitUntilAsync(() => local.LoadCount == 1 && small.IsActive);

        Assert.Equal(small.ModelId, context.Sut.SelectedModel?.ModelId);
        Assert.Equal(small.ModelId, context.Settings.Object.Current.SelectedModelId);
        Assert.Equal(Loc.Instance["Dictation.ModelCardActive"], small.BadgeText);
        Assert.Equal(Loc.Instance["Dictation.ModelCardInUse"], small.UseText);
        Assert.False(small.CanUse);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedDeleteReturnsVisibleErrorAndPreservesDefault(bool fromCard)
    {
        var local = new DownloadableEngine { DenyDelete = true };
        local.Downloaded.Add("small");
        using var context = new CardsTestContext(local);
        var card = context.Card("small");
        context.OnUi(() => context.Sut.UseLocalModelCommand.Execute(card));
        await context.WaitUntilAsync(() => card.IsActive);

        string? message = null;
        await context.OnUiAsync(async () => message = fromCard
            ? await context.Sut.DeleteLocalModelAsync(card)
            : await context.Sut.DeleteModelAsync(context.Sut.SelectedModel!));

        Assert.Equal(Loc.Instance.GetString("Dictation.ModelDeleteFailed", "Read-only folder"), message);
        Assert.Equal(card.ModelId, context.Sut.SelectedModel?.ModelId);
        Assert.Equal(card.ModelId, context.Settings.Object.Current.SelectedModelId);
        Assert.True(card.ShowRemove);
        Assert.Equal(ModelDeleteOutcome.Failed, await context.Models.TryDeleteModelAsync(card.ModelId, CancellationToken.None));
    }

    [Fact]
    public async Task Remove_DeletesAnotherModelAndKeepsTheSelection()
    {
        var local = new DownloadableEngine();
        local.Downloaded.UnionWith(["small", "large"]);
        using var context = new CardsTestContext(local);
        context.OnUi(() => context.Sut.UseLocalModelCommand.Execute(context.Card("small")));
        await context.WaitUntilAsync(() => context.Card("small").IsActive);
        var large = context.Card("large");

        await context.OnUiAsync(() => context.Sut.DeleteLocalModelAsync(large));

        Assert.DoesNotContain("large", local.Downloaded);
        Assert.True(large.ShowDownload);
        Assert.Equal(context.Card("small").ModelId, context.Sut.SelectedModel?.ModelId);
    }

    [Fact]
    public async Task DeleteModel_DeletesTheNamedModelAfterAnotherWasSelected()
    {
        var local = new DownloadableEngine();
        local.Downloaded.UnionWith(["small", "large"]);
        using var context = new CardsTestContext(local);
        context.OnUi(() => context.Sut.UseLocalModelCommand.Execute(context.Card("small")));
        await context.WaitUntilAsync(() => context.Card("small").IsActive);
        var named = context.Sut.SelectedModel!;
        context.OnUi(() => context.Sut.UseLocalModelCommand.Execute(context.Card("large")));
        await context.WaitUntilAsync(() => context.Card("large").IsActive);

        await context.OnUiAsync(() => context.Sut.DeleteModelAsync(named));

        Assert.Equal(["large"], local.Downloaded);
        Assert.Equal(context.Card("large").ModelId, context.Sut.SelectedModel?.ModelId);
    }

    [Fact]
    public async Task DeleteModel_DeletesTheNamedModelAfterItWasRenamed()
    {
        var local = new DownloadableEngine { TranscriptionModels = [new PluginModelInfo("small-v1", "Small")] };
        local.Downloaded.Add("small-v1");
        using var context = new CardsTestContext(FormerSmall, local);
        var named = context.Sut.SelectedModel!;
        local.Downloaded.Remove("small-v1");
        local.Downloaded.Add("small");
        local.TranscriptionModels = [new PluginModelInfo("small", "Small") { FormerIds = ["small-v1"] }];
        RefreshModelList();
        Assert.Equal(context.Card("small").ModelId, context.Sut.SelectedModel?.ModelId);

        await context.OnUiAsync(() => context.Sut.DeleteModelAsync(named));

        Assert.Empty(local.Downloaded);
        Assert.Null(context.Settings.Object.Current.SelectedModelId);
        Assert.Null(context.Sut.SelectedModel);
    }

    [Fact]
    public async Task Download_OfTheSelectedModel_AlsoLoadsIt()
    {
        var local = new DownloadableEngine { DownloadGate = new TaskCompletionSource() };
        using var context = new CardsTestContext(local);
        var large = context.Card("large");
        context.OnUi(() => context.Sut.SelectedModel = context.Sut.ModelOptions.Single(option => option.ModelId == large.ModelId));
        await context.WaitUntilAsync(() => local.DownloadStarted.Task.IsCompleted && large.ShowCancel);
        context.OnUi(() => context.Sut.CancelLocalModelDownloadCommand.Execute(large));
        await context.WaitUntilAsync(() => large.ShowDownload);
        local.DownloadGate.SetResult();

        await context.OnUiAsync(() => context.Sut.DownloadLocalModelCommand.ExecuteAsync(large));
        await context.WaitUntilAsync(() => large.IsActive);

        Assert.Equal(1, local.LoadCount);
        Assert.Equal(large.ModelId, context.Models.ActiveModelId);
    }

    [Fact]
    public void UnavailableStorage_ShowsCardsAsNotDownloaded()
    {
        var local = new DownloadableEngine { StorageUnavailable = true };
        local.Downloaded.Add("small");
        using var context = new CardsTestContext(local);

        Assert.True(context.Card("small").ShowDownload);
        Assert.False(context.Card("small").ShowRemove);
    }

    [Fact]
    public async Task DeleteOutsideTheViewModel_UpdatesTheCard()
    {
        var local = new DownloadableEngine();
        local.Downloaded.Add("small");
        using var context = new CardsTestContext(local);
        var small = context.Card("small");
        Assert.True(small.ShowRemove);

        Assert.Equal(ModelDeleteOutcome.Deleted, await context.Models.TryDeleteModelAsync(small.ModelId, CancellationToken.None));
        await context.WaitUntilAsync(() => small.ShowDownload);

        Assert.False(small.ShowRemove);
        Assert.Equal(Loc.Instance["Dictation.ModelCardNotDownloaded"], small.BadgeText);
    }

    [Fact]
    public async Task DefaultSavedUnderAFormerId_ShowsTheCurrentModelActiveWithoutSavingOrLoadingIt()
    {
        var local = new DownloadableEngine();
        local.Downloaded.Add("small");
        using var context = new CardsTestContext(FormerSmall, local);
        var small = context.Card("small");

        Assert.Equal(small.ModelId, context.Sut.SelectedModel?.ModelId);
        Assert.Equal("Local engine", context.Sut.EngineName);
        Assert.Equal(Loc.Instance["Dictation.StatusReady"], context.Sut.ModelStatusText);
        Assert.True(small.IsActive);
        Assert.Equal(Loc.Instance["Dictation.ModelCardActive"], small.BadgeText);
        Assert.False(small.CanUse);

        await Task.Delay(50);
        Assert.Equal(FormerSmall, context.Settings.Object.Current.SelectedModelId);
        Assert.Equal(0, local.LoadCount);
    }

    [Fact]
    public void ModelRenamedWhileShown_StaysSelectedAfterTheListRefresh()
    {
        var local = new DownloadableEngine { TranscriptionModels = [new PluginModelInfo("small-v1", "Small")] };
        local.Downloaded.UnionWith(["small-v1", "small"]);
        using var context = new CardsTestContext(FormerSmall, local);
        Assert.Equal(FormerSmall, context.Sut.SelectedModel?.ModelId);

        local.TranscriptionModels = [new PluginModelInfo("small", "Small") { FormerIds = ["small-v1"] }];
        RefreshModelList();

        Assert.Equal(context.Card("small").ModelId, context.Sut.SelectedModel?.ModelId);
        Assert.True(context.Card("small").IsActive);
    }

    // A language change rebuilds the model list.
    private static void RefreshModelList()
    {
        var language = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = language == "de" ? "en" : "de";
        }
        finally
        {
            Loc.Instance.CurrentLanguage = language;
        }
    }

    [Fact]
    public async Task Remove_OfADefaultSavedUnderAFormerId_ClearsTheSelection()
    {
        var local = new DownloadableEngine();
        local.Downloaded.Add("small");
        using var context = new CardsTestContext(FormerSmall, local);

        await context.Sut.DeleteLocalModelAsync(context.Card("small"));

        Assert.DoesNotContain("small", local.Downloaded);
        Assert.Null(context.Settings.Object.Current.SelectedModelId);
        Assert.Null(context.Sut.SelectedModel);
    }

    private const string FormerSmall = "plugin:com.test.local:small-v1";

    private sealed class CardsTestContext : IDisposable
    {
        private readonly ConcurrentQueue<Action> _pending = new();
        private readonly AudioRecordingService _audio;
        private readonly PluginManager _pluginManager;

        public CardsTestContext(params ITranscriptionEngineRole[] engines)
            : this(null, engines) { }

        public CardsTestContext(string? savedModelId, params ITranscriptionEngineRole[] engines)
        {
            Settings = TestPluginManagerFactory.CreateSettings(AppSettings.Default with { SelectedModelId = savedModelId });
            _pluginManager = TestPluginManagerFactory.Create();
            PluginManagerTestAccess.SetTranscriptionEngines(_pluginManager, engines);
            var commands = Commands = new SystemCommandAvailabilityService(new FakeProcessRunner());
            Models = new ModelManagerService(_pluginManager, Settings.Object, commands)
            {
                CudaRuntimePreflight = () => (false, "CUDA not available in test"),
            };
            var devices = new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true));
            _audio = new AudioRecordingService(
                devices.GetDevices, static _ => { }, static () => 0, static () => { },
                postToUiThread: static _ => { });
            // ReSharper disable once InconsistentNaming -- "a11y" is the standard numeronym for accessibility.
            var a11yBus = new Mock<IAccessibilityBusActivation>();
            a11yBus.Setup(bus => bus.IsActivatedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
            Sut = new DictationSectionViewModel(
                (DictationOrchestrator)RuntimeHelpers.GetUninitializedObject(typeof(DictationOrchestrator)),
                Models,
                _audio,
                Settings.Object,
                _pluginManager,
                commands,
                new CudaLibraryPathSetupService(
                    new TypeWhisper.Linux.Services.ManagedArtifacts.ManagedFileTransaction(),
                    () => "", () => null, () => null, () => "/usr/local/cuda/lib64"),
                a11yBus.Object,
                devices.GetDevices,
                dispatchNotification: _pending.Enqueue);
        }

        public SystemCommandAvailabilityService Commands { get; }
        public DictationSectionViewModel Sut { get; }
        public ModelManagerService Models { get; }
        public Mock<ISettingsService> Settings { get; }

        public LocalModelCard Card(string modelId) =>
            Sut.LocalModelCards.Single(card => card.ModelId.EndsWith(":" + modelId, StringComparison.Ordinal));

        /// <summary>Runs like a click: what the view model awaits here resumes only in <see cref="WaitUntilAsync" />.</summary>
        public void OnUi(Action action)
        {
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new QueueContext(_pending));
            try
            {
                action();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }

        public async Task OnUiAsync(Func<Task> action)
        {
            var task = Task.CompletedTask;
            OnUi(() => task = action());
            await WaitUntilAsync(() => task.IsCompleted);
            await task;
        }

        public async Task WaitUntilAsync(Func<bool> predicate)
        {
            for (var attempt = 0; attempt < 500; attempt++)
            {
                var reached = false;
                OnUi(() =>
                {
                    while (_pending.TryDequeue(out var job))
                    {
                        job();
                    }

                    reached = predicate();
                });
                if (reached)
                {
                    return;
                }

                await Task.Delay(10);
            }

            Assert.True(predicate(), "Condition was not reached before the test deadline.");
        }

        public void Dispose()
        {
            _audio.Dispose();
            Models.Dispose();
            _pluginManager.Dispose();
        }
    }

    private sealed class QueueContext(ConcurrentQueue<Action> queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => queue.Enqueue(() => d(state));
    }

    private sealed class DownloadableEngine : ITranscriptionEngineRole
    {
        public HashSet<string> Downloaded { get; } = [];
        public TaskCompletionSource? DownloadGate { get; init; }
        public TaskCompletionSource DownloadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IProgress<double>? LastProgress { get; private set; }
        public int LoadCount { get; private set; }

        public string PluginId => "com.test.local";
        public string ProviderId => "local";
        public string ProviderDisplayName => "Local engine";
        public bool IsConfigured => true;
        public bool SupportsModelDownload => true;
        public bool ProvisionsCudaRuntimeOnDemand { get; init; }
        public Task ClearCudaRuntimeAsync(CancellationToken ct) => Task.CompletedTask;
        public bool SupportsTranslation => false;
        public string? SelectedModelId { get; private set; }

        public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; set; } =
        [
            new("small", "Small") { SizeDescription = "~200 MB", FormerIds = ["small-v1"] },
            new("large", "Large") { IsRecommended = true },
            new("medium", "Medium"),
        ];

        public bool StorageUnavailable { get; init; }

        public bool IsModelDownloaded(string modelId)
        {
            if (StorageUnavailable)
            {
                throw new IOException("The model folder is not available.");
            }

            lock (Downloaded)
            {
                return Downloaded.Contains(modelId);
            }
        }

        public async Task DownloadModelAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
        {
            LastProgress = progress;
            DownloadStarted.TrySetResult();
            if (DownloadGate is not null)
            {
                await DownloadGate.Task.WaitAsync(ct);
            }

            lock (Downloaded)
            {
                Downloaded.Add(modelId);
            }
        }

        public bool GpuFilesMissing { get; set; }

        public IReadOnlyList<TranscriptionAccelerationBackend> SupportedAccelerationBackends { get; } =
        [
            TranscriptionAccelerationBackend.Cpu, TranscriptionAccelerationBackend.NvidiaCuda,
            TranscriptionAccelerationBackend.Vulkan,
        ];

        public bool NeedsAccelerationDownload(string modelId, TranscriptionAccelerationPreference preference) =>
            GpuFilesMissing;

        public async Task DownloadAccelerationFilesAsync(
            string modelId, TranscriptionAccelerationPreference preference, IProgress<double>? progress, CancellationToken ct)
        {
            DownloadStarted.TrySetResult();
            await DownloadGate!.Task.WaitAsync(ct);
            GpuFilesMissing = false;
        }

        public Task EnsureCudaRuntimeReadyAsync(IProgress<double>? progress, CancellationToken ct)
        {
            GpuFilesMissing = false;
            IsCudaRuntimeProvisioned = true;
            return Task.CompletedTask;
        }

        public bool IsCudaRuntimeProvisioned { get; set; }

        public bool DenyDelete { get; init; }

        public Task DeleteModelAsync(string modelId, CancellationToken ct)
        {
            if (DenyDelete)
                throw new UnauthorizedAccessException("Read-only folder");

            lock (Downloaded)
            {
                Downloaded.Remove(modelId);
            }

            return Task.CompletedTask;
        }

        public Task LoadModelAsync(string modelId, CancellationToken ct)
        {
            LoadCount++;
            SelectedModelId = modelId;
            return Task.CompletedTask;
        }

        public void SelectModel(string modelId) => SelectedModelId = modelId;

        public Task UnloadModelAsync() => Task.CompletedTask;

        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class CloudEngine : ITranscriptionEngineRole
    {
        public string PluginId => "com.test.cloud";
        public string ProviderId => "cloud";
        public string ProviderDisplayName => "Cloud engine";
        public bool IsConfigured => true;
        public bool SupportsTranslation => false;
        public string? SelectedModelId => null;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; } = [new("cloud-1", "Cloud one")];

        public void SelectModel(string modelId) { }

        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
