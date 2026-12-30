using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Globalization;
using TypeWhisper.PluginSDK;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;

// ReSharper disable UnusedParameterInPartialMethod

namespace TypeWhisper.Linux.ViewModels.Sections;

public partial class FileTranscriptionSectionViewModel : ObservableObject
{
    private const string DefaultSelectionId = "__default__";
    private readonly AudioFileService _audioFiles;

    private readonly ModelManagerService _models;
    private readonly IFileTranscriptionProcessor _processor;
    private readonly PluginManager _pluginManager;
    private readonly Action<Action> _postStatus;
    private readonly ISettingsService _settings;

    // One concurrent transcription at a time — shared between manual queue
    // and the watch folder so they don't race over the model.
    private readonly SemaphoreSlim _transcriptionGate = new(1, 1);
    private readonly WatchFolderService _watchFolder;

    [ObservableProperty]
    private string? _currentlyProcessingWatchFile;

    [ObservableProperty]
    private string? _detectedLanguage;

    [ObservableProperty]
    private string? _filePath;

    [ObservableProperty]
    private string? _fileTranscriptionEngineOverride;

    [ObservableProperty]
    private string? _fileTranscriptionModelOverride;

    [ObservableProperty]
    private bool _hasResult;

    [ObservableProperty]
    private bool _isDragOver;

    // Suppresses the SaveXxx callbacks while RefreshFromSettings applies bulk
    // values — prevents saving half-written settings mid-load.
    private bool _isLoadingSettings;

    [ObservableProperty]
    private bool _isProcessing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggleLabelSpeakers))]
    private bool _labelSpeakers;

    private bool _isProcessingQueue;

    [ObservableProperty]
    private bool _isWatchFolderRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WatchFolderStatusText))]
    private string? _watchFolderStartError;

    [ObservableProperty]
    private string _resultText = "";

    [ObservableProperty]
    private FileTranscriptionQueueItemViewModel? _selectedItem;

    [ObservableProperty]
    private string _statusText = Loc.Instance["FileTranscription.DragOrSelectFiles"];

    [ObservableProperty]
    private bool _watchFolderAutoStart;

    [ObservableProperty]
    private bool _watchFolderDeleteSource;

    [ObservableProperty]
    private string _watchFolderLanguage = "auto";

    [ObservableProperty]
    private string _watchFolderOutputFormat = "md";

    [ObservableProperty]
    private string? _watchFolderOutputPath;

    [ObservableProperty]
    private string? _watchFolderPath;

    // What the path boxes show. A half-typed path can name a real folder whose recordings would be
    // transcribed and deleted, so it only reaches the properties above through an Apply method.
    [ObservableProperty]
    private string? _watchFolderOutputPathInput;

    [ObservableProperty]
    private string? _watchFolderPathInput;

    public FileTranscriptionSectionViewModel(
        IFileTranscriptionProcessor processor,
        ISettingsService settings,
        AudioFileService audioFiles,
        WatchFolderService watchFolder,
        ModelManagerService models,
        PluginManager pluginManager,
        Action<Action>? postStatus = null
    )
    {
        _postStatus = postStatus ?? (action => Dispatcher.UIThread.Post(action));
        _processor = processor;
        _settings = settings;
        _audioFiles = audioFiles;
        _watchFolder = watchFolder;
        _models = models;
        _pluginManager = pluginManager;

        Items.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasItems));
            RefreshStatusText();
        };

        RefreshWatchLanguages();
        RefreshFromSettings(settings.Current);
        SyncWatchFolderState();
        _settings.SettingsChanged += settingsValue =>
            Dispatcher.UIThread.Post(() => RefreshFromSettings(settingsValue));
        _watchFolder.StateChanged += (_, _) => Dispatcher.UIThread.Post(SyncWatchFolderState);
        // A model download or a plugin toggle changes whether speakers can be labelled.
        _pluginManager.PluginStateChanged += (_, _) => Dispatcher.UIThread.Post(RefreshSpeakerDiarizationState);
        // Item status texts and the queue summary are resolved into stored strings,
        // so re-resolve them when the user switches UI language at runtime.
        Loc.Instance.LanguageChanged += (_, _) => OnLanguageChanged();
    }

    public ObservableCollection<FileTranscriptionQueueItemViewModel> Items { get; } = [];

    public bool IsSpeakerDiarizationReady =>
        _pluginManager.DiarizationProviders.Any(provider => provider.AreDiarizationModelsInstalled);

    // Without a model the switch only turns off, so a saved choice can still be cleared.
    public bool CanToggleLabelSpeakers => IsSpeakerDiarizationReady || LabelSpeakers;

    public ObservableCollection<WatchFolderHistoryItem> WatchFolderHistory { get; } = [];

    public bool HasItems => Items.Count > 0;

    // Items in a terminal state (finished/failed/cancelled/unsupported) can be cleared
    // in bulk; active or queued items are left untouched.
    public bool HasClearableItems => Items.Any(item => IsClearableStatus(item.Status));
    public bool CanImportFiles => _audioFiles.IsImporterAvailable;
    public bool ShowImporterUnavailableReason => !CanImportFiles;

    // ReSharper disable once MemberCanBeMadeStatic.Global
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML binding surface; ViewModel properties must be instance members for compiled bindings")]
    public string ImporterUnavailableReason =>
        Loc.Instance["FileTranscription.ImporterUnavailableReason"];

    public bool HasWatchFolderPath => !string.IsNullOrWhiteSpace(WatchFolderPath);
    public bool HasWatchFolderOutputPath => !string.IsNullOrWhiteSpace(WatchFolderOutputPath);
    public bool HasWatchFolderHistory => WatchFolderHistory.Count > 0;
    public bool IsWatchFolderStopped => !IsWatchFolderRunning;

    public IReadOnlyList<WatchFormatOption> WatchFormats { get; } =
        Enum.GetValues<WatchFolderOutputFormat>().Select(format => new WatchFormatOption(format)).ToArray();

    public WatchFormatOption? SelectedWatchFormat
    {
        get => WatchFormats.FirstOrDefault(option => option.Format == WatchFolderOutputFormats.Parse(WatchFolderOutputFormat));
        set
        {
            if (value is not null)
                WatchFolderOutputFormat = WatchFolderOutputFormats.ToStoredValue(value.Format);
        }
    }

    public IReadOnlyList<SpokenLanguageOption> WatchLanguages { get; private set; } = [];

    public SpokenLanguageOption? SelectedWatchLanguage
    {
        get => WatchLanguages.FirstOrDefault(option =>
            string.Equals(option.Code, WatchFolderLanguage.Trim(), StringComparison.OrdinalIgnoreCase));
        set
        {
            if (value is not null)
                WatchFolderLanguage = value.Code;
        }
    }

    private void RefreshWatchLanguages()
    {
        var codes = CultureInfo.GetCultures(CultureTypes.AllCultures)
            .Select(culture => culture.Name).Where(code => LanguageSelection.TryParse(code, out _));
        var choices = DictationSectionViewModel.CreateLanguageChoices(codes);
        // Preserve a valid regional or provider-specific tag from an earlier version.
        if (LanguageSelection.TryParse(WatchFolderLanguage, out var selection)
            && !choices.Any(option => option.Code.Equals(selection.ToString(), StringComparison.OrdinalIgnoreCase)))
        {
            var tag = selection.ToString();
            choices = [.. choices, new SpokenLanguageOption(tag, DictationSectionViewModel.GetLanguageDisplayName(tag) ?? tag)];
        }

        WatchLanguages = choices;
        OnPropertyChanged(nameof(WatchLanguages));
        OnPropertyChanged(nameof(SelectedWatchLanguage));
    }

    private string? WatchSettingError =>
        SelectedWatchFormat is null
            ? $"{Loc.Instance["FileTranscription.UnsupportedFormat"]}: {WatchFolderOutputFormat}"
            : !LanguageSelection.TryParse(WatchFolderLanguage, out _)
                ? Loc.Instance.GetString("LanguageSelection.Invalid", WatchFolderLanguage)
                : null;

    internal void TryAutoStartWatchFolder()
    {
        if (WatchFolderAutoStart && HasWatchFolderPath)
        {
            TryStartWatchFolder();
        }
    }

    public string WatchFolderOutputPathDisplay =>
        HasWatchFolderOutputPath
            ? WatchFolderOutputPath!
            : Loc.Instance["FileTranscription.SameAsWatchFolder"];

    public string WatchFolderStatusText
    {
        get
        {
            if (WatchSettingError is { } error)
                return error;

            if (IsWatchFolderRunning && !string.IsNullOrWhiteSpace(CurrentlyProcessingWatchFile))
            {
                return Loc.Instance.GetString(
                    "FileTranscription.ProcessingFile",
                    CurrentlyProcessingWatchFile
                );
            }

            if (!IsWatchFolderRunning && WatchFolderStartError is not null)
            {
                return Loc.Instance.GetString(
                    "FileTranscription.WatchFolderStartFailed",
                    WatchFolderStartError
                );
            }

            return IsWatchFolderRunning
                ? Loc.Instance["FileTranscription.WatchingForNewFiles"]
                : Loc.Instance["FileTranscription.Stopped"];
        }
    }

    public void HandleFileDrop(IReadOnlyList<string> files)
    {
        AddFiles(files);
    }

    public string BuildExportText()
    {
        return SelectedItem?.ResultText ?? ResultText;
    }

    public static string BuildExportText(FileTranscriptionQueueItemViewModel item)
    {
        return item.ResultText;
    }

    public string? GetExportBaseName(FileTranscriptionQueueItemViewModel? item = null)
    {
        var filePath = item?.FilePath ?? SelectedItem?.FilePath ?? FilePath;
        return string.IsNullOrWhiteSpace(filePath)
            ? null
            : Path.GetFileNameWithoutExtension(filePath);
    }

    public static string? BuildSubtitleExport(FileTranscriptionQueueItemViewModel item, string extension)
    {
        if (item.RawResult?.Segments is not { Count: > 0 } segments)
        {
            return null;
        }

        return extension == "srt"
            ? SubtitleExporter.ToSrt(segments)
            : SubtitleExporter.ToWebVtt(segments);
    }

    public void SetWatchFolderPath(string path)
    {
        WatchFolderPathInput = path;
        ApplyWatchFolderPath();
    }

    public void SetWatchFolderOutputPath(string? path)
    {
        WatchFolderOutputPathInput = path;
        ApplyWatchFolderOutputPath();
    }

    [RelayCommand]
    internal void ApplyWatchFolderPath()
    {
        WatchFolderPath = WatchFolderPathInput = CleanSettingValue(WatchFolderPathInput);
    }

    [RelayCommand]
    internal void ApplyWatchFolderOutputPath()
    {
        WatchFolderOutputPath = WatchFolderOutputPathInput = CleanSettingValue(WatchFolderOutputPathInput);
    }

    [RelayCommand]
    private void AddFiles(IEnumerable<string>? paths)
    {
        if (paths is null)
        {
            return;
        }

        var addedSupported = false;
        foreach (
            var path in paths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.Ordinal)
        )
        {
            var status = AudioFileService.IsSupported(path)
                ? FileTranscriptionQueueItemStatus.Queued
                : FileTranscriptionQueueItemStatus.Unsupported;
            var item = new FileTranscriptionQueueItemViewModel(path, status);
            Items.Add(item);
            SelectedItem ??= item;
            addedSupported |= status == FileTranscriptionQueueItemStatus.Queued;
        }

        if (addedSupported)
        {
            _ = ProcessQueueAsync();
        }
    }

    [RelayCommand]
    private void TranscribeFile(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            AddFiles([path]);
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        // Last to first: cancelling the running file can start the next one before this loop gets there.
        foreach (var item in Items.Where(item => item.CanCancel).Reverse().ToList())
        {
            CancelItem(item);
        }
    }

    [RelayCommand]
    private void CancelItem(FileTranscriptionQueueItemViewModel? item)
    {
        if (item is null || !item.CanCancel)
        {
            return;
        }

        if (item.Status == FileTranscriptionQueueItemStatus.Queued)
        {
            // The new status is posted, so the queue could still pick this file up before it lands.
            item.ProcessingAttempted = true;
            SetStatus(
                item,
                FileTranscriptionQueueItemStatus.Cancelled,
                Loc.Instance["FileTranscription.Cancelled"]
            );
            RefreshStatusText();
        }

        // Also set while the file still reads as Queued but waits for the watch folder.
        item.Cancellation?.Cancel();
    }

    [RelayCommand]
    private void RemoveItem(FileTranscriptionQueueItemViewModel? item)
    {
        if (item is null || item.IsProcessing)
        {
            return;
        }

        Items.Remove(item);
        item.Cancellation?.Cancel();
        if (SelectedItem == item)
        {
            SelectedItem = Items.FirstOrDefault();
        }

        RefreshSelectedItemResult();
    }

    [RelayCommand]
    private void ClearQueue()
    {
        // Remove only terminal items; leave queued/loading/transcribing work running.
        foreach (var item in Items.Where(item => IsClearableStatus(item.Status)).ToList())
        {
            Items.Remove(item);
        }

        if (SelectedItem is null || !Items.Contains(SelectedItem))
        {
            SelectedItem = Items.FirstOrDefault();
        }

        RefreshSelectedItemResult();
    }

    private static bool IsClearableStatus(FileTranscriptionQueueItemStatus status) =>
        status is FileTranscriptionQueueItemStatus.Completed
            or FileTranscriptionQueueItemStatus.Cancelled
            or FileTranscriptionQueueItemStatus.Error
            or FileTranscriptionQueueItemStatus.Unsupported;

    private async Task ProcessQueueAsync()
    {
        if (_isProcessingQueue)
        {
            return;
        }

        _isProcessingQueue = true;
        IsProcessing = true;

        try
        {
            while (
                Items.FirstOrDefault(i =>
                    i is
                    {
                        Status: FileTranscriptionQueueItemStatus.Queued,
                        ProcessingAttempted: false,
                    }
                )
                is { } item
            )
            {
                item.ProcessingAttempted = true;
                SelectedItem = item;
                item.Cancellation = new CancellationTokenSource();
                var gateHeld = false;

                try
                {
                    await _transcriptionGate.WaitAsync(item.Cancellation.Token);
                    gateHeld = true;
                    // A cancel can land after the gate opened but before this continuation runs.
                    item.Cancellation.Token.ThrowIfCancellationRequested();

                    var result = await _processor.ProcessAsync(
                        item.FilePath,
                        progress => SetStatus(item, progress.Status, progress.StatusText),
                        BuildFileTranscriptionOptions(),
                        item.Cancellation.Token
                    );
                    item.RawResult = result.RawResult;
                    item.ResultText = result.ProcessedText;
                    item.DetectedLanguage = result.RawResult.DetectedLanguage;
                    item.ProcessingTime = result.RawResult.ProcessingTime;
                    item.AudioDuration = result.RawResult.Duration;
                    item.SpeakerLabelWarning = result.SpeakerLabelWarning;
                    item.RefreshExportState();
                    SetStatus(item, FileTranscriptionQueueItemStatus.Completed, item.CompletedStatusText());
                }
                catch (Exception) when (
                    item.Cancellation.Token.IsCancellationRequested
                )
                {
                    SetStatus(
                        item,
                        FileTranscriptionQueueItemStatus.Cancelled,
                        Loc.Instance["FileTranscription.Cancelled"]
                    );
                }
                catch (Exception ex)
                {
                    var message = LanguageSelectionUiMessage.From(ex);
                    item.ErrorText = message;
                    SetStatus(item, FileTranscriptionQueueItemStatus.Error, message);
                }
                finally
                {
                    if (gateHeld)
                    {
                        _transcriptionGate.Release();
                    }

                    item.Cancellation?.Dispose();
                    item.Cancellation = null;
                    RefreshSelectedItemResult();
                }
            }
        }
        finally
        {
            // Set directly — SetStatus posts Completed asynchronously, so the
            // last item still reads as Transcribing if we check item.IsProcessing.
            _isProcessingQueue = false;
            IsProcessing = false;
            RefreshStatusText();
        }
    }

    private FileTranscriptionProcessOptions BuildFileTranscriptionOptions()
    {
        var s = _settings.Current;
        var task =
            s.TranscriptionTask == "translate"
                ? TranscriptionTask.Translate
                : TranscriptionTask.Transcribe;

        // The global ordered hints, not just the primary language, so a queued file gets the
        // same engine hints as dictation.
        return new FileTranscriptionProcessOptions(
            CleanSettingValue(FileTranscriptionEngineOverride),
            CleanSettingValue(FileTranscriptionModelOverride),
            Language: null,
            task,
            s.GetLanguageHints(),
            s.FileTranscriptionLabelSpeakers
        );
    }

    private void SetStatus(
        FileTranscriptionQueueItemViewModel item,
        FileTranscriptionQueueItemStatus status,
        string statusText
    )
    {
        _postStatus(() =>
        {
            item.Status = status;
            item.StatusText = statusText;
            RefreshStatusText();
            if (SelectedItem == item)
            {
                RefreshSelectedItemResult();
            }
        });
    }

    private void OnLanguageChanged()
    {
        RefreshWatchLanguages();
        foreach (var item in Items)
        {
            item.RefreshLocalizedText();
        }

        // Also re-resolves the section-level summary / "drag or select files" text.
        RefreshStatusText();

        // The remaining localized labels are computed getters bound via {Binding},
        // so nudge them to re-read from Loc in the new language.
        OnPropertyChanged(nameof(ImporterUnavailableReason));
        OnPropertyChanged(nameof(WatchFolderOutputPathDisplay));
        OnPropertyChanged(nameof(WatchFolderStatusText));
    }

    private void RefreshStatusText()
    {
        // Re-evaluated here because every add/remove (CollectionChanged) and every
        // status transition (SetStatus) routes through this method.
        OnPropertyChanged(nameof(HasClearableItems));

        var total = Items.Count;
        if (total == 0)
        {
            StatusText = Loc.Instance["FileTranscription.DragOrSelectFiles"];
            return;
        }

        var completed = Items.Count(item =>
            item.Status == FileTranscriptionQueueItemStatus.Completed
        );
        var failed = Items.Count(item =>
            item.Status
                is FileTranscriptionQueueItemStatus.Error
                or FileTranscriptionQueueItemStatus.Unsupported
        );
        var cancelled = Items.Count(item =>
            item.Status == FileTranscriptionQueueItemStatus.Cancelled
        );
        var queued = Items.Count(item => item.Status == FileTranscriptionQueueItemStatus.Queued);
        StatusText = Loc.Instance.GetString(
            "FileTranscription.QueueSummary",
            completed,
            failed,
            cancelled,
            queued,
            total
        );
    }

    partial void OnSelectedItemChanged(FileTranscriptionQueueItemViewModel? value)
    {
        RefreshSelectedItemResult();
    }

    private void RefreshSelectedItemResult()
    {
        var item = SelectedItem;
        FilePath = item?.FilePath;
        ResultText = item?.ResultText ?? "";
        DetectedLanguage = item?.DetectedLanguage;
        HasResult = item?.HasResult == true;
    }

    [RelayCommand]
    private void ClearWatchFolderOutputPath()
    {
        SetWatchFolderOutputPath(null);
    }

    [RelayCommand]
    private void StartWatchFolder()
    {
        ApplyWatchFolderPath();
        ApplyWatchFolderOutputPath();
        if (string.IsNullOrWhiteSpace(WatchFolderPath))
        {
            return;
        }

        TryStartWatchFolder();
    }

    [RelayCommand]
    private void StopWatchFolder()
    {
        _watchFolder.Stop();
        WatchFolderStartError = null;
        SyncWatchFolderState();
    }

    [RelayCommand]
    private void ClearWatchFolderHistory()
    {
        _watchFolder.ClearHistory();
        SyncWatchFolderState();
    }

    private async Task<WatchFolderTranscriptionResult> TranscribeWatchFolderFileAsync(
        WatchFolderTranscriptionRequest request,
        CancellationToken ct
    )
    {
        var options = BuildWatchFolderProcessOptions();
        ThrowIfWatchFolderNotReady(options);

        await _transcriptionGate.WaitAsync(ct);
        try
        {
            var result = await _processor.ProcessAsync(
                request.FilePath,
                _ => { },
                options,
                ct
            );

            return new WatchFolderTranscriptionResult(
                result.ProcessedText,
                result.RawResult.DetectedLanguage,
                result.RawResult.Duration,
                result.RawResult.ProcessingTime,
                result.RawResult.Segments,
                CleanSettingValue(_settings.Current.WatchFolderEngineOverride),
                CleanSettingValue(_settings.Current.WatchFolderModelOverride),
                result.SpeakerLabelWarning?.Text
            );
        }
        finally
        {
            _transcriptionGate.Release();
        }
    }

    private void ThrowIfWatchFolderNotReady(FileTranscriptionProcessOptions options)
    {
        var engines = _pluginManager.TranscriptionEngines;
        if (engines.Count == 0)
        {
            throw new WatchFolderNotReadyException(
                "Transcription engines are not ready."
            );
        }

        // Not-ready means "retry later can succeed": only a plugin-qualified
        // selection whose engine has not loaded yet qualifies. A blank or
        // non-plugin selection can never become ready by waiting, so it falls
        // through to the processor's immediate invalid-model error instead of
        // an endless retry loop.
        var selectedModelId = _settings.Current.SelectedModelId;
        if (
            string.IsNullOrWhiteSpace(options.EngineId)
            && !string.IsNullOrWhiteSpace(selectedModelId)
            && ModelManagerService.IsPluginModel(selectedModelId)
            && _models.GetTranscriptionPlugin(selectedModelId) is null
        )
        {
            throw new WatchFolderNotReadyException(
                "Transcription engines are not ready."
            );
        }

        if (
            !string.IsNullOrWhiteSpace(options.EngineId)
            && engines.All(engine =>
                !string.Equals(
                    engine.ProviderId,
                    options.EngineId,
                    StringComparison.OrdinalIgnoreCase
                )
                && !string.Equals(
                    engine.PluginId,
                    options.EngineId,
                    StringComparison.OrdinalIgnoreCase
                )
            )
        )
        {
            throw new WatchFolderNotReadyException(
                $"Transcription engine '{options.EngineId}' is not ready."
            );
        }
    }

    private FileTranscriptionProcessOptions BuildWatchFolderProcessOptions()
    {
        var s = _settings.Current;
        return new FileTranscriptionProcessOptions(
            CleanSettingValue(s.WatchFolderEngineOverride),
            CleanSettingValue(s.WatchFolderModelOverride),
            s.WatchFolderLanguage,
            TranscriptionTask.Transcribe,
            LabelSpeakers: s.FileTranscriptionLabelSpeakers
        );
    }

    private WatchFolderOptions BuildWatchFolderOptions()
    {
        return new WatchFolderOptions(
            WatchFolderPath!,
            CleanSettingValue(WatchFolderOutputPath),
            SelectedWatchFormat!.Format,
            WatchFolderDeleteSource
        );
    }

    private void TryStartWatchFolder()
    {
        if (WatchSettingError is not null)
        {
            StopWatchFolder();
            return;
        }

        try
        {
            _watchFolder.Start(BuildWatchFolderOptions(), TranscribeWatchFolderFileAsync);
            WatchFolderStartError = null;
        }
        catch (Exception ex)
        {
            // Stale mount, revoked access, invalid path, or dir replaced by a file —
            // leave the watcher stopped and surface a repairable status.
            WatchFolderStartError = ex.Message;
        }
        finally
        {
            SyncWatchFolderState();
        }
    }

    private void RestartWatchFolderIfRunning()
    {
        if (!_watchFolder.IsRunning)
        {
            return;
        }

        // A cleared path must retire the old watcher, not leave it processing the previous folder.
        if (string.IsNullOrWhiteSpace(WatchFolderPath))
        {
            StopWatchFolder();
            return;
        }

        TryStartWatchFolder();
    }

    private void RefreshFromSettings(AppSettings settings)
    {
        _isLoadingSettings = true;
        FileTranscriptionEngineOverride = settings.FileTranscriptionEngineOverride;
        FileTranscriptionModelOverride = settings.FileTranscriptionModelOverride;
        LabelSpeakers = settings.FileTranscriptionLabelSpeakers;
        WatchFolderPath = settings.WatchFolderPath;
        WatchFolderOutputPath = settings.WatchFolderOutputPath;
        WatchFolderOutputFormat = string.IsNullOrWhiteSpace(settings.WatchFolderOutputFormat)
            ? "md"
            : settings.WatchFolderOutputFormat;
        WatchFolderAutoStart = settings.WatchFolderAutoStart;
        WatchFolderDeleteSource = settings.WatchFolderDeleteSource;
        WatchFolderLanguage = string.IsNullOrWhiteSpace(settings.WatchFolderLanguage)
            ? "auto"
            : settings.WatchFolderLanguage;
        _isLoadingSettings = false;

        OnPropertyChanged(nameof(HasWatchFolderPath));
        OnPropertyChanged(nameof(HasWatchFolderOutputPath));
        OnPropertyChanged(nameof(WatchFolderOutputPathDisplay));
    }

    partial void OnFileTranscriptionEngineOverrideChanged(string? value)
    {
        SaveFileTranscriptionSettings();
    }

    partial void OnFileTranscriptionModelOverrideChanged(string? value)
    {
        SaveFileTranscriptionSettings();
    }

    partial void OnLabelSpeakersChanged(bool value)
    {
        SaveFileTranscriptionSettings();
    }

    private void RefreshSpeakerDiarizationState()
    {
        OnPropertyChanged(nameof(IsSpeakerDiarizationReady));
        OnPropertyChanged(nameof(CanToggleLabelSpeakers));
    }

    partial void OnWatchFolderPathChanged(string? value)
    {
        WatchFolderPathInput = value;
        WatchFolderStartError = null;
        OnPropertyChanged(nameof(HasWatchFolderPath));
        SaveWatchFolderSettings(true);
    }

    partial void OnWatchFolderOutputPathChanged(string? value)
    {
        WatchFolderOutputPathInput = value;
        OnPropertyChanged(nameof(HasWatchFolderOutputPath));
        OnPropertyChanged(nameof(WatchFolderOutputPathDisplay));
        SaveWatchFolderSettings(true);
    }

    partial void OnWatchFolderOutputFormatChanged(string value)
    {
        OnPropertyChanged(nameof(SelectedWatchFormat));
        OnPropertyChanged(nameof(WatchFolderStatusText));
        SaveWatchFolderSettings(true);
    }

    partial void OnWatchFolderAutoStartChanged(bool value)
    {
        SaveWatchFolderSettings(false);
    }

    partial void OnWatchFolderDeleteSourceChanged(bool value)
    {
        SaveWatchFolderSettings(true);
    }

    partial void OnWatchFolderLanguageChanged(string value)
    {
        if (SelectedWatchLanguage is null)
            RefreshWatchLanguages();
        else
            OnPropertyChanged(nameof(SelectedWatchLanguage));
        OnPropertyChanged(nameof(WatchFolderStatusText));
        SaveWatchFolderSettings(false);
    }

    partial void OnIsWatchFolderRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(IsWatchFolderStopped));
        OnPropertyChanged(nameof(WatchFolderStatusText));
    }

    private void SaveFileTranscriptionSettings()
    {
        if (_isLoadingSettings)
        {
            return;
        }

        _settings.Update(current =>
            current with
            {
                FileTranscriptionEngineOverride = CleanSettingValue(
                    FileTranscriptionEngineOverride
                ),
                FileTranscriptionModelOverride = CleanSettingValue(FileTranscriptionModelOverride),
                FileTranscriptionLabelSpeakers = LabelSpeakers,
            }
        );
    }

    private void SaveWatchFolderSettings(bool restartIfRunning)
    {
        if (_isLoadingSettings)
        {
            return;
        }

        _settings.Update(current =>
            current with
            {
                WatchFolderPath = CleanSettingValue(WatchFolderPath),
                WatchFolderOutputPath = CleanSettingValue(WatchFolderOutputPath),
                WatchFolderOutputFormat = string.IsNullOrWhiteSpace(WatchFolderOutputFormat)
                    ? "md"
                    : WatchFolderOutputFormat,
                WatchFolderAutoStart = WatchFolderAutoStart,
                WatchFolderDeleteSource = WatchFolderDeleteSource,
                WatchFolderLanguage = string.IsNullOrWhiteSpace(WatchFolderLanguage)
                    ? "auto"
                    : WatchFolderLanguage,
            }
        );

        if (restartIfRunning)
        {
            RestartWatchFolderIfRunning();
        }
    }

    private void SyncWatchFolderState()
    {
        IsWatchFolderRunning = _watchFolder.IsRunning;
        CurrentlyProcessingWatchFile = _watchFolder.CurrentlyProcessing;
        WatchFolderHistory.Clear();
        foreach (var item in _watchFolder.History)
        {
            WatchFolderHistory.Add(item);
        }

        OnPropertyChanged(nameof(WatchFolderStatusText));
        OnPropertyChanged(nameof(HasWatchFolderHistory));
    }

    // Normalises ComboBox placeholder values ("__default__" and whitespace)
    // to null so they're never persisted as a real engine/model override.
    private static string? CleanSettingValue(string? value)
    {
        var cleaned = value?.Trim();
        return string.IsNullOrWhiteSpace(cleaned) || cleaned == DefaultSelectionId ? null : cleaned;
    }
}


public sealed record WatchFormatOption(WatchFolderOutputFormat Format)
{
    public override string ToString() => Format == WatchFolderOutputFormat.Markdown
        ? "Markdown"
        : WatchFolderOutputFormats.ToStoredValue(Format).ToUpperInvariant();
}
