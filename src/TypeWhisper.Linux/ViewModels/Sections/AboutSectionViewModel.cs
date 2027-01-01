using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.InteropServices;
using TypeWhisper.Core;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Telemetry;
using TypeWhisper.Linux.Services.UserData;

namespace TypeWhisper.Linux.ViewModels.Sections;

// MVVM Toolkit [ObservableProperty] generates the On<Property>Changed(value) partial hooks; the
// value parameter is part of the generated signature and cannot be dropped even when ignored here.
// ReSharper disable UnusedParameterInPartialMethod
public partial class AboutSectionViewModel : ObservableObject
{
    private readonly IErrorLogService _errorLog;
    private readonly LocalDataExportService _dataExport;
    private readonly LocalDataResetService _dataReset;
    private readonly Func<bool> _requestRestart;
    private readonly SettingsBackupService _settingsBackup;
    private readonly SupportReportService? _supportReport;
    private readonly TimeZoneInfo _timeZone;
    private readonly UpdateCheckService _updateCheck;
    private readonly UrlLauncher _urlLauncher;

    [ObservableProperty]
    private string _backupStatusText = Loc.Instance["About.BackupStatusDefault"];

    [ObservableProperty]
    private bool _isBackupBusy;

    [ObservableProperty]
    private bool _isExportingData;

    [ObservableProperty]
    private bool _includeRecordingsInExport = true;

    private CancellationTokenSource? _dataExportCancellation;

    [ObservableProperty]
    private bool _deleteModelsOnReset;

    [ObservableProperty]
    private bool _isSupportReportBusy;

    [ObservableProperty]
    private string _supportReportStatusText = Loc.Instance["About.SupportReportDescription"];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanCheckForUpdates))]
    private bool _isCheckingForUpdates;

    [ObservableProperty]
    private bool _dailyUpdateChecks;

    [ObservableProperty]
    private string? _latestReleaseUrl;

    [ObservableProperty]
    private bool _updateAvailable;

    [ObservableProperty]
    private string _updateStatusText = Loc.Instance["About.UpdateStatusDefault"];

    // Active error-log category filter; null Key means "All categories".
    [ObservableProperty]
    private CategoryFilterOption? _selectedCategoryFilter;

    // Set while RefreshErrors rebuilds the filter list so reseating the selection
    // doesn't re-run ApplyFilter mid-rebuild (RefreshErrors applies it once at the end).
    private bool _suppressFilter;

    public AboutSectionViewModel(
        IErrorLogService errorLog,
        SettingsBackupService settingsBackup,
        LocalDataExportService dataExport,
        LocalDataResetService dataReset,
        UpdateCheckService updateCheck,
        UrlLauncher urlLauncher,
        SupportReportService supportReport
    )
        : this(
            errorLog,
            settingsBackup,
            updateCheck,
            urlLauncher,
            TimeZoneInfo.Local,
            dataExport,
            supportReport,
            dataReset
        ) { }

    internal AboutSectionViewModel(
        IErrorLogService errorLog,
        SettingsBackupService settingsBackup,
        UpdateCheckService updateCheck,
        TimeZoneInfo timeZone
    )
        : this(
            errorLog,
            settingsBackup,
            updateCheck,
            new UrlLauncher(new ProcessRunner()),
            timeZone
        ) { }

    internal AboutSectionViewModel(
        IErrorLogService errorLog,
        SettingsBackupService settingsBackup,
        UpdateCheckService updateCheck,
        UrlLauncher urlLauncher,
        TimeZoneInfo timeZone,
        LocalDataExportService? dataExport = null,
        SupportReportService? supportReport = null,
        LocalDataResetService? dataReset = null,
        Func<bool>? requestRestart = null
    )
    {
        _errorLog = errorLog;
        _settingsBackup = settingsBackup;
        _dataExport = dataExport ?? new LocalDataExportService();
        _dataReset = dataReset ?? new LocalDataResetService();
        _requestRestart = requestRestart ?? App.RequestRestart;
        _supportReport = supportReport;
        _updateCheck = updateCheck;
        _urlLauncher = urlLauncher;
        _timeZone = timeZone;
        RefreshErrors();
        // EntriesChanged fires synchronously on whichever thread called AddEntry —
        // and producers now log from background threads (transcription, detection,
        // plugin host). Marshal to the UI thread so refreshing the bound collections
        // can't throw a cross-thread mutation back into the producer's failure path.
        _errorLog.EntriesChanged += OnErrorEntriesChanged;

        DailyUpdateChecks = _updateCheck.DailyChecksEnabled;
        _updateCheck.ResultChanged += OnUpdateResultChanged;
        // Reflect any check that already ran (e.g. the startup check).
        ApplyUpdateResult(_updateCheck.LastResult);
        Loc.Instance.LanguageChanged += OnInterfaceLanguageChanged;
    }

    partial void OnDailyUpdateChecksChanged(bool value)
    {
        if (_updateCheck.DailyChecksEnabled == value)
        {
            return;
        }

        try
        {
            _updateCheck.DailyChecksEnabled = value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine($"[About] Could not persist the daily update check: {ex.Message}");

            // Put the switch back. Posted, because its binding ignores a change made while it is writing.
            Dispatcher.UIThread.Post(() => DailyUpdateChecks = _updateCheck.DailyChecksEnabled);
        }
    }

    private string _updateStatusDefault = Loc.Instance["About.UpdateStatusDefault"];

    // The message behind each status line, so a language switch can redraw it. Null once the
    // text is set directly, which then stays as it is.
    private (string Key, object?[] Args)? _backupStatus = ("About.BackupStatusDefault", []);
    private (string Key, object?[] Args)? _supportReportStatus = ("About.SupportReportDescription", []);
    private bool _renderingStatus;

    private void SetBackupStatus(string key, params object?[] args)
    {
        _backupStatus = (key, args);
        RenderStatus(() => BackupStatusText = Loc.Instance.GetString(key, args));
    }

    private void SetSupportReportStatus(string key, params object?[] args)
    {
        _supportReportStatus = (key, args);
        RenderStatus(() => SupportReportStatusText = Loc.Instance.GetString(key, args));
    }

    private void RenderStatus(Action render)
    {
        _renderingStatus = true;
        try
        {
            render();
        }
        finally
        {
            _renderingStatus = false;
        }
    }

    partial void OnBackupStatusTextChanged(string value)
    {
        if (!_renderingStatus)
            _backupStatus = null;
    }

    partial void OnSupportReportStatusTextChanged(string value)
    {
        if (!_renderingStatus)
            _supportReportStatus = null;
    }

    // Status text is computed, not bound to the catalog: redraw each status line and the last
    // update result in the new language.
    private void OnInterfaceLanguageChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(VersionLabel));

        if (_backupStatus is var (backupKey, backupArgs))
            SetBackupStatus(backupKey, backupArgs);
        if (_supportReportStatus is var (supportKey, supportArgs))
            SetSupportReportStatus(supportKey, supportArgs);

        var updateDefault = Loc.Instance["About.UpdateStatusDefault"];
        if (UpdateStatusText == _updateStatusDefault)
            UpdateStatusText = updateDefault;
        _updateStatusDefault = updateDefault;
        if (IsCheckingForUpdates)
            UpdateStatusText = Loc.Instance["About.CheckingForUpdates"];
        else
            ApplyUpdateResult(_updateCheck.LastResult);
        RefreshErrors();
    }

    // Prefers AssemblyInformationalVersion (keeps pre-release suffix, strips +hash).
    // Shared with the update checker so both sides agree on "current".
    // ReSharper disable once ReplaceAutoPropertyWithComputedProperty -- kept as an instance auto-property; the computed form is flagged static (CA1822) on this bindable VM member.
    public string Version { get; } = AppVersion.Display;

    public string VersionLabel => Loc.Instance.GetString("About.VersionLabel", Version);

    // Embedded at build time (Directory.Build.props); shows the upstream/Excel-on-the-Web split in-app.
    // ReSharper disable once ReplaceAutoPropertyWithComputedProperty -- kept as an instance auto-property; the computed form is flagged static (CA1822) on this bindable VM member.
    public string Copyright { get; } = AppVersion.Copyright;

    // ReSharper disable once UnusedMember.Global  public ViewModel property (About-section system-info display); not currently bound in-tree
    public string RuntimeVersion { get; } = Environment.Version.ToString();

    // ReSharper disable once UnusedMember.Global  public ViewModel property (About-section system-info display); not currently bound in-tree
    public string OsDescription { get; } =
        RuntimeInformation.OSDescription;

    // ReSharper disable once UnusedMember.Global  public ViewModel property (About-section system-info display); not currently bound in-tree
    public string Architecture { get; } =
        RuntimeInformation.OSArchitecture.ToString();

    internal const string ProjectUrl = "https://github.com/csmashe/typewhisper-linux";
    internal const string IssuesUrl = ProjectUrl + "/issues";
    internal const string DocsUrl = ProjectUrl + "/wiki";
    internal const string LicenseUrl = ProjectUrl + "/blob/linux/LICENSE";
    internal const string UpstreamUrl = "https://github.com/TypeWhisper/typewhisper-win";

    // ReSharper disable once ReplaceAutoPropertyWithComputedProperty -- kept as an instance auto-property; the computed form is flagged static (CA1822) on this bindable VM member.
    public string InstallLocation { get; } = InstallLocationResolver.Resolve();

    // ReSharper disable once ReplaceAutoPropertyWithComputedProperty -- kept as an instance auto-property; the computed form is flagged static (CA1822) on this bindable VM member.
    public string DataLocation { get; } = TypeWhisperEnvironment.BasePath;

    public bool CanCheckForUpdates => !IsCheckingForUpdates;

    // Full, unfiltered backing list; drives HasErrors and the category options.
    private ObservableCollection<ErrorLogEntryRow> ErrorEntries { get; } = [];

    // The entries actually shown — ErrorEntries narrowed by SelectedCategoryFilter.
    public ObservableCollection<ErrorLogEntryRow> FilteredErrorEntries { get; } = [];

    // "All categories" + one option per category currently present in the log.
    public ObservableCollection<CategoryFilterOption> CategoryFilters { get; } = [];

    public bool HasErrors => ErrorEntries.Count > 0;
    public bool HasVisibleErrors => FilteredErrorEntries.Count > 0;

    // Errors exist, but the active category filter hides all of them.
    public bool ShowEmptyCategoryNotice => HasErrors && !HasVisibleErrors;

    public string ExportDiagnostics()
    {
        return _errorLog.ExportDiagnostics();
    }

    /// <summary>Writes the support report to <paramref name="path" /> and reports the outcome in the status text.</summary>
    public async Task ExportSupportReportAsync(string path)
    {
        if (_supportReport is null || IsSupportReportBusy)
        {
            return;
        }

        IsSupportReportBusy = true;
        try
        {
            var report = await _supportReport.CaptureAsync();
            await Task.Run(() => report.Export(path));
            SetSupportReportStatus(
                report.CollectionErrors.Count == 0 ? "About.SupportReportExported" : "About.SupportReportPartial"
            );
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetSupportReportStatus("About.SupportReportFailed");
        }
        finally
        {
            IsSupportReportBusy = false;
        }
    }

    public async Task<SettingsBackupResult> CreateSettingsBackupAsync(string path)
    {
        if (IsBackupBusy)
        {
            throw new InvalidOperationException("A settings backup or restore is already running.");
        }

        IsBackupBusy = true;
        SetBackupStatus("About.CreatingBackup");
        try
        {
            var result = await Task.Run(() => _settingsBackup.CreateBackup(path));
            SetBackupStatus("About.BackupCreated", result.FileCount);
            return result;
        }
        catch
        {
            SetBackupStatus("About.BackupFailed");
            throw;
        }
        finally
        {
            IsBackupBusy = false;
        }
    }

    public async Task<SettingsBackupResult> RestoreSettingsBackupAsync(string path)
    {
        if (IsBackupBusy)
        {
            throw new InvalidOperationException("A settings backup or restore is already running.");
        }

        IsBackupBusy = true;
        SetBackupStatus("About.RestoringBackup");
        try
        {
            var result = await Task.Run(() => _settingsBackup.StageRestore(path));
            SetBackupStatus("About.BackupStaged", result.FileCount);
            return result;
        }
        catch
        {
            SetBackupStatus("About.RestoreFailed");
            throw;
        }
        finally
        {
            IsBackupBusy = false;
        }
    }

    public async Task<LocalDataExportResult> ExportAllDataAsync(string path)
    {
        if (IsBackupBusy)
        {
            throw new InvalidOperationException("A settings backup or restore is already running.");
        }

        IsBackupBusy = true;
        IsExportingData = true;
        SetBackupStatus("About.ExportingData");
        using var cancellation = new CancellationTokenSource();
        _dataExportCancellation = cancellation;
        // A progress report can arrive after the export finished; it must not replace the outcome.
        var gate = new object();
        var running = true;
        var progress = new Progress<LocalDataExportProgress>(update =>
        {
            lock (gate)
            {
                // ReSharper disable once AccessToModifiedClosure -- intended: Finish clears it under the same lock.
                if (running)
                {
                    SetBackupStatus(
                        "About.ExportingDataProgress",
                        update.FileCount,
                        update.Bytes / (1024.0 * 1024.0)
                    );
                }
            }
        });
        void Finish(string key, params object?[] args)
        {
            lock (gate)
            {
                running = false;
                SetBackupStatus(key, args);
            }
        }

        try
        {
            var result = await _dataExport.ExportAsync(
                path,
                new LocalDataExportOptions(IncludeRecordingsInExport),
                progress,
                cancellation.Token
            );
            Finish("About.DataExported", result.FileCount);
            return result;
        }
        catch (OperationCanceledException)
        {
            Finish("About.DataExportCanceled");
            throw;
        }
        catch
        {
            Finish("About.DataExportFailed");
            throw;
        }
        finally
        {
            _dataExportCancellation = null;
            IsExportingData = false;
            IsBackupBusy = false;
        }
    }

    [RelayCommand]
    private void CancelDataExport() => _dataExportCancellation?.Cancel();

    /// <summary>
    ///     Records the reset and restarts the app, which deletes the data at startup. Nothing is
    ///     deleted when recording it fails.
    /// </summary>
    public async Task ResetAllDataAsync(bool deleteModels)
    {
        if (IsBackupBusy)
        {
            throw new InvalidOperationException("A settings backup or restore is already running.");
        }

        IsBackupBusy = true;
        SetBackupStatus("About.ResettingData");
        try
        {
            await Task.Run(() => _dataReset.RequestReset(new LocalDataResetOptions(deleteModels)));
        }
        catch
        {
            SetBackupStatus("About.ResetFailed");
            IsBackupBusy = false;
            throw;
        }

        // The app stays busy until it exits. When it is already quitting, the reset runs at the next launch.
        if (!_requestRestart())
        {
            SetBackupStatus("About.ResetAtNextLaunch");
        }
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (IsCheckingForUpdates)
        {
            return;
        }

        IsCheckingForUpdates = true;
        UpdateStatusText = Loc.Instance["About.CheckingForUpdates"];
        try
        {
            var result = await _updateCheck.CheckAsync();
            ApplyUpdateResult(result);
        }
        finally
        {
            IsCheckingForUpdates = false;
        }
    }

    [RelayCommand]
    private void OpenReleasePage()
    {
        _urlLauncher.Open(LatestReleaseUrl);
    }

    [RelayCommand]
    private void OpenProject()
    {
        _urlLauncher.Open(ProjectUrl);
    }

    [RelayCommand]
    private void OpenIssues()
    {
        _urlLauncher.Open(IssuesUrl);
    }

    [RelayCommand]
    private void OpenDocs()
    {
        _urlLauncher.Open(DocsUrl);
    }

    [RelayCommand]
    private void OpenLicense()
    {
        _urlLauncher.Open(LicenseUrl);
    }

    [RelayCommand]
    private void OpenUpstream()
    {
        _urlLauncher.Open(UpstreamUrl);
    }

    private void OnUpdateResultChanged(UpdateCheckResult result)
    {
        // The startup check raises this from a background thread.
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyLastResult();
        }
        else
        {
            Dispatcher.UIThread.Post(ApplyLastResult);
        }
    }

    // Reads LastResult because a queued event can arrive after a manual check replaced its result.
    private void ApplyLastResult()
    {
        // A manual check applies its own result when it ends.
        if (!IsCheckingForUpdates)
        {
            ApplyUpdateResult(_updateCheck.LastResult);
        }
    }

    private void ApplyUpdateResult(UpdateCheckResult result)
    {
        if (!result.Checked)
        {
            return;
        }

        if (result.Faulted)
        {
            UpdateAvailable = result.UpdateAvailable;
            LatestReleaseUrl = result.ReleaseUrl;
            UpdateStatusText =
                Loc.Instance["About.UpdateCheckFailed"];
            return;
        }

        if (result.UpdateAvailable)
        {
            UpdateAvailable = true;
            LatestReleaseUrl = result.ReleaseUrl;
            UpdateStatusText =
                Loc.Instance.GetString("About.NewVersionAvailable", result.LatestVersion, result.CurrentVersion);
            return;
        }

        UpdateAvailable = false;
        LatestReleaseUrl = result.ReleaseUrl;

        // Distinguish "on latest" from "ahead of latest" — a dev build shouldn't
        // claim it is the latest published release.
        UpdateStatusText = AppVersion.Compare(result.CurrentVersion, result.LatestVersion) > 0
            ? Loc.Instance.GetString("About.NewerThanLatest", result.CurrentVersion, result.LatestVersion)
            : Loc.Instance.GetString("About.OnLatestVersion", result.CurrentVersion);
    }

    [RelayCommand]
    private void ClearErrors()
    {
        _errorLog.ClearAll();
        RefreshErrors();
    }

    private void OnErrorEntriesChanged()
    {
        // Mirror OnUpdateResultChanged: hop to the UI thread before touching
        // ObservableCollections bound to the About view.
        if (Dispatcher.UIThread.CheckAccess())
        {
            RefreshErrors();
        }
        else
        {
            Dispatcher.UIThread.Post(RefreshErrors);
        }
    }

    private void RefreshErrors()
    {
        ErrorEntries.Clear();
        foreach (var entry in _errorLog.Entries)
        {
            ErrorEntries.Add(
                new ErrorLogEntryRow(
                    entry,
                    PresentationDateTime.ToLocal(entry.Timestamp, _timeZone)
                )
            );
        }

        RebuildCategoryFilters();
        ApplyFilter();
        OnPropertyChanged(nameof(HasErrors));
    }

    private void RebuildCategoryFilters()
    {
        // Distinct categories present, sorted for a stable dropdown order, behind an
        // "All categories" option (null Key) that clears the filter.
        var present = ErrorEntries
            .Select(entry => entry.Category)
            .Distinct()
            .ToList();
        present.Sort(StringComparer.Ordinal);

        var desired = new List<CategoryFilterOption>
        {
            new(null, Loc.Instance["About.ErrorFilterAll"]),
        };
        desired.AddRange(present.Select(c => new CategoryFilterOption(c, FormatCategory(c))));

        // Option set unchanged → keep the current selection object as-is.
        if (CategoryFilters.Select(o => (o.Key, o.Display)).SequenceEqual(desired.Select(o => (o.Key, o.Display))))
        {
            return;
        }

        var previousKey = SelectedCategoryFilter?.Key;

        _suppressFilter = true;
        CategoryFilters.Clear();
        foreach (var option in desired)
        {
            CategoryFilters.Add(option);
        }

        // Preserve the user's selection across refreshes when its category still exists,
        // otherwise fall back to "All categories".
        SelectedCategoryFilter =
            CategoryFilters.FirstOrDefault(o => o.Key == previousKey) ?? CategoryFilters[0];
        _suppressFilter = false;
    }

    private void ApplyFilter()
    {
        var key = SelectedCategoryFilter?.Key;

        FilteredErrorEntries.Clear();
        foreach (var entry in ErrorEntries.Where(entry => key is null || entry.Category == key))
        {
            FilteredErrorEntries.Add(entry);
        }

        OnPropertyChanged(nameof(HasVisibleErrors));
        OnPropertyChanged(nameof(ShowEmptyCategoryNotice));
    }

    partial void OnSelectedCategoryFilterChanged(CategoryFilterOption? value)
    {
        if (_suppressFilter)
        {
            return;
        }

        ApplyFilter();
    }

    private static string FormatCategory(string category)
    {
        return string.IsNullOrEmpty(category)
            ? category
            : CultureInfo.CurrentCulture.TextInfo.ToTitleCase(category);
    }

    /// <summary>A selectable error-log category filter; a null <paramref name="Key" /> matches every entry.</summary>
    public sealed record CategoryFilterOption(string? Key, string Display)
    {
        // ComboBox renders items via ToString when no ItemTemplate is set.
        public override string ToString()
        {
            return Display;
        }
    }
}

public sealed class ErrorLogEntryRow
{
    public ErrorLogEntryRow(ErrorLogEntry record, DateTime localTimestamp)
    {
        Record = record;
        LocalTimestamp = localTimestamp;
    }

    public ErrorLogEntry Record { get; }
    public DateTime LocalTimestamp { get; }
    public string Category => Record.Category;
    public string Message => Record.Message;
}
