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
        if (!_initialized)
        {
            return;
        }

        _initialized = false;
        _recorder.Changed -= OnRecorderChanged;
        _recorder.RecordingStarted -= OnRecordingStarted;
    }

    public void Initialize()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        _recorder.Changed += OnRecorderChanged;
        _recorder.RecordingStarted += OnRecordingStarted;
        OnRecorderChanged();
    }

    // The state is read on the UI thread, so posts that arrive out of order still settle on the current one.
    private void OnRecorderChanged()
    {
        _postToUiThread(() => _tray.SetRecorderRecording(_recorder.State == RecorderState.Recording));
    }

    private void OnRecordingStarted(RecorderStartedEventArgs args)
    {
        if (args.Source != RecorderStartSource.Api)
        {
            return;
        }

        _ = DesktopNotification.SendAsync(
            _runner,
            Loc.Instance["Recorder.ApiStartedTitle"],
            Loc.Instance["Recorder.ApiStartedBody"],
            "RecorderIndicator"
        );
    }
}
