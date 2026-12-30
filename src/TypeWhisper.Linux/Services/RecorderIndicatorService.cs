using Avalonia.Threading;
using TypeWhisper.Linux.Services.Localization;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Marks the tray while the Recorder captures audio, and announces a recording another app
///     started through the local API, since nothing on screen asked for it.
/// </summary>
public sealed class RecorderIndicatorService : IDisposable
{
    private readonly Action<Action> _postToUiThread;
    private readonly RecorderService _recorder;
    private readonly IProcessRunner _runner;
    private readonly TrayIconService _tray;
    private readonly Lock _gate = new();
    private Task<DesktopNotification.Handle?>? _apiNotice;
    private Task _pendingCloses = Task.CompletedTask;
    private bool _initialized;

    public RecorderIndicatorService(RecorderService recorder, TrayIconService tray, IProcessRunner runner)
        : this(recorder, tray, runner, action => Dispatcher.UIThread.Post(action))
    {
    }

    internal RecorderIndicatorService(
        RecorderService recorder,
        TrayIconService tray,
        IProcessRunner runner,
        Action<Action> postToUiThread
    )
    {
        _recorder = recorder;
        _tray = tray;
        _runner = runner;
        _postToUiThread = postToUiThread;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (!_initialized)
                return;

            _initialized = false;
            _recorder.Changed -= OnRecorderChanged;
            _recorder.RecordingStarted -= OnRecordingStarted;
            DismissNoticeLocked();
        }
    }

    public void Initialize()
    {
        lock (_gate)
        {
            if (_initialized)
                return;

            _initialized = true;
            _recorder.Changed += OnRecorderChanged;
            _recorder.RecordingStarted += OnRecordingStarted;
        }

        OnRecorderChanged();
    }

    private void OnRecorderChanged()
    {
        // Observe the transition before posting. A pause and resume can both happen before
        // the UI thread runs, and the notice belongs only to the initial capture.
        lock (_gate)
        {
            if (_recorder.State != RecorderState.Recording)
                DismissNoticeLocked();
        }

        // The tray always reflects the current state, even when posts arrive out of order.
        _postToUiThread(() => _tray.SetRecorderRecording(_recorder.State == RecorderState.Recording));
    }

    private void OnRecordingStarted(RecorderStartedEventArgs args)
    {
        if (args.Source != RecorderStartSource.Api)
            return;

        lock (_gate)
        {
            if (!_initialized)
                return;

            _apiNotice = DesktopNotification.SendTrackedAsync(
                _runner,
                Loc.Instance["Recorder.ApiStartedTitle"],
                Loc.Instance["Recorder.ApiStartedBody"],
                "RecorderIndicator"
            );
        }
    }

    private void DismissNoticeLocked()
    {
        if (_apiNotice is not { } notice)
            return;

        // Detach before awaiting its ID. A late reply can only close its own notice,
        // even if another API recording has already started.
        _apiNotice = null;
        var close = CloseWhenReadyAsync(notice);
        _pendingCloses = _pendingCloses.IsCompleted ? close : Task.WhenAll(_pendingCloses, close);
    }

    private async Task CloseWhenReadyAsync(Task<DesktopNotification.Handle?> notice)
    {
        if (await notice.ConfigureAwait(false) is { } handle)
            await DesktopNotification.CloseAsync(_runner, handle.Id, handle.Owner).ConfigureAwait(false);
    }

    internal Task PendingCloses
    {
        get
        {
            lock (_gate)
                return _pendingCloses;
        }
    }
}
