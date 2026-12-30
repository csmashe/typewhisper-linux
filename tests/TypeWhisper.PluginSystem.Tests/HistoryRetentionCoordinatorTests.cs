using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;

namespace TypeWhisper.PluginSystem.Tests;

public class HistoryRetentionCoordinatorTests
{
    [Fact]
    public void Initialize_DurationModePurgesOnStartup()
    {
        var history = new FakeHistoryService();
        var settings = new FakeSettingsService(
            AppSettings.Default with
            {
                HistoryRetentionMode = HistoryRetentionMode.Duration,
                HistoryRetentionMinutes = 60,
            }
        );

        using var sut = new HistoryRetentionCoordinator(history, settings);
        sut.Initialize();

        Assert.Equal(1, history.PurgeCallCount);
        Assert.Equal(TimeSpan.FromHours(1), history.LastPurgeRetention);
    }

    [Fact]
    public void SettingsChange_DurationModePurgesImmediately()
    {
        var history = new FakeHistoryService();
        var settings = new FakeSettingsService(
            AppSettings.Default with
            {
                HistoryRetentionMode = HistoryRetentionMode.Duration,
                HistoryRetentionMinutes = 60,
            }
        );

        using var sut = new HistoryRetentionCoordinator(history, settings);
        sut.Initialize();
        history.ResetCounters();

        settings.Save(settings.Current with { HistoryRetentionMinutes = 24 * 60 });

        Assert.Equal(1, history.PurgeCallCount);
        Assert.Equal(TimeSpan.FromDays(1), history.LastPurgeRetention);
    }

    [Fact]
    public void RecordsChanged_DurationModePurgesAfterHistoryWrite()
    {
        var history = new FakeHistoryService();
        var settings = new FakeSettingsService(
            AppSettings.Default with
            {
                HistoryRetentionMode = HistoryRetentionMode.Duration,
                HistoryRetentionMinutes = 60,
            }
        );

        using var sut = new HistoryRetentionCoordinator(history, settings);
        sut.Initialize();
        history.ResetCounters();

        history.RaiseRecordsChanged();

        Assert.Equal(1, history.PurgeCallCount);
    }

    [Fact]
    public void ForeverMode_DoesNotPurgeOnStartupOrEvents()
    {
        var history = new FakeHistoryService();
        var settings = new FakeSettingsService(
            AppSettings.Default with
            {
                HistoryRetentionMode = HistoryRetentionMode.Forever,
            }
        );

        using var sut = new HistoryRetentionCoordinator(history, settings);
        sut.Initialize();
        history.RaiseRecordsChanged();
        settings.Save(settings.Current with { HistoryRetentionMinutes = 60 });

        Assert.Equal(0, history.PurgeCallCount);
    }

    [Fact]
    public void UntilAppCloses_DoesNotClearImmediatelyWhenSelected()
    {
        var history = new FakeHistoryService();
        var settings = new FakeSettingsService(
            AppSettings.Default with
            {
                HistoryRetentionMode = HistoryRetentionMode.Duration,
                HistoryRetentionMinutes = 60,
            }
        );

        using var sut = new HistoryRetentionCoordinator(history, settings);
        sut.Initialize();
        history.ResetCounters();

        settings.Save(
            settings.Current with
            {
                HistoryRetentionMode = HistoryRetentionMode.UntilAppCloses,
            }
        );

        Assert.Equal(0, history.ClearAllCallCount);
        Assert.Equal(0, history.PurgeCallCount);
    }

    [Fact]
    public void HandleShutdown_UntilAppCloses_ClearsHistory()
    {
        var history = new FakeHistoryService();
        var settings = new FakeSettingsService(
            AppSettings.Default with
            {
                HistoryRetentionMode = HistoryRetentionMode.UntilAppCloses,
            }
        );

        using var sut = new HistoryRetentionCoordinator(history, settings);
        sut.Initialize();
        history.ResetCounters();

        sut.HandleShutdown();

        Assert.Equal(1, history.ClearAllCallCount);
    }

    [Theory]
    [InlineData(HistoryRetentionMode.Forever)]
    [InlineData(HistoryRetentionMode.Duration)]
    public void HandleShutdown_KeepsHistoryInOtherModes(HistoryRetentionMode mode)
    {
        var history = new FakeHistoryService();
        var settings = new FakeSettingsService(
            AppSettings.Default with { HistoryRetentionMode = mode }
        );

        using var sut = new HistoryRetentionCoordinator(history, settings);
        sut.Initialize();

        sut.HandleShutdown();

        Assert.Equal(0, history.ClearAllCallCount);
    }

    [Fact]
    public async Task HandleShutdown_WaitsForARunOnAnotherThread_ThenClears()
    {
        using var purging = new ManualResetEventSlim();
        using var finishPurge = new ManualResetEventSlim();
        var history = new FakeHistoryService();
        var settings = new FakeSettingsService(
            AppSettings.Default with { HistoryRetentionMode = HistoryRetentionMode.Forever }
        );
        using var sut = new HistoryRetentionCoordinator(history, settings);
        sut.Initialize();
        // ReSharper disable AccessToDisposedClosure -- the purge has ended before the test disposes the events.
        history.OnPurge = () =>
        {
            purging.Set();
            finishPurge.Wait(TimeSpan.FromSeconds(10));
        };
        // ReSharper restore AccessToDisposedClosure
        var purge = Task.Run(() => settings.Save(
            settings.Current with { HistoryRetentionMode = HistoryRetentionMode.Duration }
        ));
        Assert.True(purging.Wait(TimeSpan.FromSeconds(10)));
        settings.Replace(settings.Current with { HistoryRetentionMode = HistoryRetentionMode.UntilAppCloses });

        // Each shutdown attempt reads the settings once, and the blocked purge no longer does.
        var readsBefore = settings.CurrentReadCount;
        var shutdown = Task.Run(sut.HandleShutdown);
        var retried = SpinWait.SpinUntil(() => settings.CurrentReadCount >= readsBefore + 2, TimeSpan.FromSeconds(10));
        finishPurge.Set();
        await Task.WhenAll(purge, shutdown);

        Assert.True(retried);
        Assert.Equal(1, history.ClearAllCallCount);
    }

    [Fact]
    public void Initialize_UntilAppCloses_ClearsHistoryForCrashRecovery()
    {
        var history = new FakeHistoryService();
        var settings = new FakeSettingsService(
            AppSettings.Default with
            {
                HistoryRetentionMode = HistoryRetentionMode.UntilAppCloses,
            }
        );

        using var sut = new HistoryRetentionCoordinator(history, settings);
        sut.Initialize();

        Assert.Equal(1, history.ClearAllCallCount);
    }

    [Fact]
    public void SelfTriggeredRecordsChanged_DoesNotReenterPurge()
    {
        var history = new FakeHistoryService { RaiseRecordsChangedOnPurge = true };
        var settings = new FakeSettingsService(
            AppSettings.Default with
            {
                HistoryRetentionMode = HistoryRetentionMode.Duration,
                HistoryRetentionMinutes = 60,
            }
        );

        using var sut = new HistoryRetentionCoordinator(history, settings);
        sut.Initialize();

        Assert.Equal(1, history.PurgeCallCount);
    }

    private sealed class FakeSettingsService(AppSettings initialSettings) : ISettingsService
    {
        // ISettingsService.Update must read and persist under the same gate as Save.
        private readonly Lock _gate = new();

        private int _currentReadCount;

        public int CurrentReadCount => Volatile.Read(ref _currentReadCount);

        public AppSettings Current
        {
            get
            {
                Interlocked.Increment(ref _currentReadCount);
                return field;
            }
            private set;
        } = initialSettings;

        public event Action<AppSettings>? SettingsChanged;

        // Changes the settings without the lock or the event, while a Save is still running.
        public void Replace(AppSettings settings) => Current = settings;

        public AppSettings Load()
        {
            return Current;
        }

        public void Save(AppSettings settings)
        {
            lock (_gate)
            {
                Current = settings;
                SettingsChanged?.Invoke(settings);
            }
        }

        public AppSettings Update(Func<AppSettings, AppSettings> mutate)
        {
            lock (_gate)
            {
                var updated = mutate(Current);
                Save(updated);
                return updated;
            }
        }
    }

    private sealed class FakeHistoryService : IHistoryService
    {
        public int PurgeCallCount { get; private set; }
        public int ClearAllCallCount { get; private set; }
        public TimeSpan? LastPurgeRetention { get; private set; }
        public bool RaiseRecordsChangedOnPurge { get; init; }
        public Action? OnPurge { get; set; }
        public IReadOnlyList<TranscriptionRecord> Records => [];
        public event Action? RecordsChanged;
        public int TotalRecords => 0;
        public int TotalWords => 0;
        public double TotalDuration => 0;

        public void AddRecord(TranscriptionRecord record)
        {
            RecordsChanged?.Invoke();
        }

        public void UpdateRecord(string id, string finalText) { }

        public void SetPendingCorrectionSuggestions(
            string id,
            IReadOnlyList<CorrectionSuggestion> suggestions
        )
        {
        }

        public void DeleteRecord(string id)
        {
            RecordsChanged?.Invoke();
        }

        public void ClearAll()
        {
            ClearAllCallCount++;
            RecordsChanged?.Invoke();
        }

        public (IReadOnlyList<TranscriptionRecord> Records, HistoryFileProblem? Problem) SearchWithStatus(string query) =>
            ([], null);

        public void PurgeOldRecords(TimeSpan? retention)
        {
            PurgeCallCount++;
            LastPurgeRetention = retention;
            OnPurge?.Invoke();
            if (RaiseRecordsChangedOnPurge)
            {
                RecordsChanged?.Invoke();
            }
        }

        public Task EnsureLoadedAsync()
        {
            return Task.CompletedTask;
        }

        public IReadOnlyList<string> GetDistinctApps()
        {
            return [];
        }

        public string ExportToText(
            IReadOnlyList<TranscriptionRecord> records,
            ExportLabels? labels = null
        )
        {
            return string.Empty;
        }

        public string ExportToCsv(
            IReadOnlyList<TranscriptionRecord> records,
            ExportLabels? labels = null
        )
        {
            return string.Empty;
        }

        public string ExportToMarkdown(
            IReadOnlyList<TranscriptionRecord> records,
            ExportLabels? labels = null
        )
        {
            return string.Empty;
        }

        public string ExportToJson(IReadOnlyList<TranscriptionRecord> records)
        {
            return "[]";
        }

        public void RaiseRecordsChanged()
        {
            RecordsChanged?.Invoke();
        }

        public void ResetCounters()
        {
            PurgeCallCount = 0;
            ClearAllCallCount = 0;
            LastPurgeRetention = null;
        }
    }
}