using System.Diagnostics;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.Linux.Services;

public sealed partial class DictationOrchestrator
{
    /// <summary>
    ///     Streams the dictation to the model that will transcribe it. While that model is unknown or
    ///     not selected yet, the audio is held in memory and the stream opens in the background.
    /// </summary>
    private void StartLiveStream(
        DictationLiveTarget target,
        int sessionId,
        int sessionVersion,
        AudioRecordingService.AudioCaptureSession captureSession,
        AppSettings settings
    )
    {
        if (settings is not { LiveTranscriptionEnabled: true, LiveTranscriptionStreamingEnabled: true })
        {
            return;
        }

        if (_models.ResolveCurrentModelId(target.ModelId) is { } modelId)
        {
            if (_models.IsActiveAndSelected(modelId, out _))
            {
                OpenLiveStream(target, modelId, sessionId, sessionVersion, captureSession, settings, null);
                return;
            }

            if (!CanSelectForLiveStream(modelId))
            {
                return;
            }
        }

        var hold = new LiveStreamAudioHold();
        AttachLiveFrameSink(captureSession, samples => hold.Accept(samples, _audio.CaptureSampleRate));
        _ = Task.Run(() =>
            OpenHeldLiveStreamAsync(target, sessionId, sessionVersion, captureSession, settings, hold));
    }

    private async Task OpenHeldLiveStreamAsync(
        DictationLiveTarget target,
        int sessionId,
        int sessionVersion,
        AudioRecordingService.AudioCaptureSession captureSession,
        AppSettings settings,
        LiveStreamAudioHold hold
    )
    {
        try
        {
            if (
                _models.ResolveCurrentModelId(await target.Decided.ConfigureAwait(false)) is { } modelId
                && !DictationLiveTarget.Translates(target.Profile, settings)
                && _audio.IsRecordingOwnedBy(captureSession)
                && await EnsureSelectedForLiveStreamAsync(modelId).ConfigureAwait(false)
                && OpenLiveStream(target, modelId, sessionId, sessionVersion, captureSession, settings, hold)
            )
            {
                return;
            }
        }
        catch (Exception ex)
        {
            // Only the live preview is lost; the recording is transcribed after the stop.
            Trace.WriteLine(
                $"[Dictation] Live stream not opened: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}"
            );
        }

        hold.Drop();
    }

    private bool OpenLiveStream(
        DictationLiveTarget target,
        string modelId,
        int sessionId,
        int sessionVersion,
        AudioRecordingService.AudioCaptureSession captureSession,
        AppSettings settings,
        LiveStreamAudioHold? hold
    )
    {
        var profile = target.Profile;
        var selectionChanges = _models.GetEngineSelectionChanges(modelId);
        if (
            DictationLiveTarget.Translates(profile, settings)
            || _models.GetTranscriptionPlugin(modelId) is not { } plugin
            || !_models.IsActiveAndSelected(modelId, out var engineModelId)
        )
        {
            return false;
        }

        var prompt = TranscriptionPromptComposer.ForDictation(plugin, _dictionary.GetEnabledTerms());
        var mode = LinuxLiveTranscriptionStartupPolicy.Select(settings, plugin, prompt);
        if (mode is not (LiveTranscriptionMode.Streaming or LiveTranscriptionMode.StreamingPreview))
        {
            return false;
        }

        var hints = LanguageSelectionResolver.ResolveHints(profile, settings);
        var (languageSelection, languageHints) =
            plugin.ResolveEffectiveLanguage(LanguageSelectionResolver.ResolvePrimary(hints), hints);
        var isPreviewOnly = mode == LiveTranscriptionMode.StreamingPreview;
        return StartStreamingTranscriptionSession(
            plugin,
            engineModelId,
            languageSelection,
            languageHints,
            sessionId,
            sessionVersion,
            captureSession,
            isPreviewOnly ? null : prompt,
            isPreviewOnly,
            MayStream,
            hold
        );

        // The engine reads its selected model itself, so even a switch and back while it connects counts.
        bool MayStream() =>
            _models.ResolveCurrentModelId(target.ModelId) == modelId
            && !DictationLiveTarget.Translates(target.Profile, _settings.Current)
            && plugin.SelectedModelId == engineModelId
            && _models.GetEngineSelectionChanges(modelId) == selectionChanges;
    }

    private void AttachLiveFrameSink(
        AudioRecordingService.AudioCaptureSession captureSession,
        Action<float[]> sink
    )
    {
        if (!_audio.TrySetLiveFrameSink(captureSession, sink))
        {
            throw new InvalidOperationException("Audio capture ended before streaming setup.");
        }
    }

    /// <summary>Stops live audio at once; the teardown after the stop can take seconds to get there.</summary>
    private void RevokeLiveStream(DictationLiveTarget? onlyFor = null)
    {
        lock (_recordingSessionLock)
        {
            // A newer recording keeps its stream when an older dictation is cancelled.
            if (onlyFor is not null && !ReferenceEquals(onlyFor, _liveTarget))
            {
                return;
            }

            _liveTarget?.Revoke();
            try
            {
                _ = _streamingStartupCts?.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                /* already torn down */
            }
        }
    }

    // Under the lock, so a held stream that opens meanwhile is either seen here or not published.
    private (StreamingTranscriptionCoordinator?, CancellationTokenSource?) DetachLiveStream()
    {
        lock (_recordingSessionLock)
        {
            var detached = (_streamingCoordinator, _streamingStartupCts);
            _streamingCoordinator = null;
            _streamingStartupCts = null;
            _streamingProviderId = null;
            _streamingModelId = null;
            _streamingLanguageSelection = LanguageSelection.Automatic;
            _streamingLanguageHints = [];
            return detached;
        }
    }

    // Selecting a cloud model is instant. A local one would load for seconds just for the preview.
    private bool CanSelectForLiveStream(string modelId) =>
        _models.GetTranscriptionPlugin(modelId) is { SupportsModelDownload: false, IsConfigured: true };

    private async Task<bool> EnsureSelectedForLiveStreamAsync(string modelId) =>
        _models.IsActiveAndSelected(modelId, out _)
        || (CanSelectForLiveStream(modelId)
            && await _models.TryLoadModelAsync(modelId, CancellationToken.None).ConfigureAwait(false));
}
