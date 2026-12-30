using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Applies the configured history retention policy on startup, shutdown,
///     and whenever settings or history changes. Lives outside IHistoryService
///     to keep policy logic separate from the data layer; "clear on close" mode
///     runs a wipe at both startup (last-session leftovers) and shutdown.
/// </summary>
public sealed class HistoryRetentionCoordinator : IDisposable
{
    private static readonly TimeSpan s_shutdownWait = TimeSpan.FromSeconds(2);

    private readonly IHistoryService _history;
    private readonly ISettingsService _settings;
    private int _applyInProgress;
    private bool _initialized;

    public HistoryRetentionCoordinator(IHistoryService history, ISettingsService settings)
    {
        _history = history;
        _settings = settings;
    }

    public void Dispose()
    {
        if (!_initialized)
        {
            return;
        }

        _settings.SettingsChanged -= OnSettingsChanged;
        _history.RecordsChanged -= OnRecordsChanged;
        _initialized = false;
    }

    public void Initialize()
    {
        if (_initialized)
        {
            return;
        }

        _settings.SettingsChanged += OnSettingsChanged;
        _history.RecordsChanged += OnRecordsChanged;
        _initialized = true;

        TryApplyRetention(_settings.Current, HistoryRetentionTrigger.Startup);
    }

    public void HandleShutdown()
    {
        if (!_initialized)
        {
            return;
        }

        // Only this run clears History kept until the app closes, so it waits for one on another thread.
        SpinWait.SpinUntil(
            () => TryApplyRetention(_settings.Current, HistoryRetentionTrigger.Shutdown),
            s_shutdownWait
        );
    }

    private void OnSettingsChanged(AppSettings settings)
    {
        if (!_initialized)
        {
            return;
        }

        TryApplyRetention(settings, HistoryRetentionTrigger.SettingsChanged);
    }

    private void OnRecordsChanged()
    {
        // RecordsChanged fires from within history mutations, so guard against
        // re-entrant calls while a previous apply is still running.
        if (!_initialized || Volatile.Read(ref _applyInProgress) != 0)
        {
            return;
        }

        TryApplyRetention(_settings.Current, HistoryRetentionTrigger.HistoryChanged);
    }

    /// <summary>Returns false without applying anything while another run is in progress.</summary>
    private bool TryApplyRetention(AppSettings settings, HistoryRetentionTrigger trigger)
    {
        if (Interlocked.Exchange(ref _applyInProgress, 1) != 0)
        {
            return false;
        }

        try
        {
            // Forever retains everything; UntilAppCloses outside startup/shutdown is a no-op.
            // ReSharper disable once SwitchStatementMissingSomeEnumCasesNoDefault -- only the actionable cases are handled; remaining enum values are deliberate no-ops.
            switch (settings.HistoryRetentionMode)
            {
                case HistoryRetentionMode.Duration:
                    _history.PurgeOldRecords(
                        TimeSpan.FromMinutes(settings.HistoryRetentionMinutes)
                    );
                    break;
                case HistoryRetentionMode.UntilAppCloses
                    when trigger
                        is HistoryRetentionTrigger.Startup
                        or HistoryRetentionTrigger.Shutdown:
                    _history.ClearAll();
                    break;
            }

            return true;
        }
        finally
        {
            Volatile.Write(ref _applyInProgress, 0);
        }
    }

    private enum HistoryRetentionTrigger
    {
        Startup,
        SettingsChanged,
        HistoryChanged,
        Shutdown,
    }
}