// ReSharper disable UnusedMemberInSuper.Global
// PluginSDK contract members are implemented by out-of-solution plugin projects and invoked by
// the host; the analyzer sees no in-solution caller, so these .Global inspections misfire.
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSDK;

/// <summary>
///     Optional plugin capability that tells who spoke when in a recording (speaker diarization).
///     It separates voices; it does not identify people.
/// </summary>
/// <remarks>
///     The host owns the audio, its decoding and the alignment with transcription timing; the
///     provider owns its models and the inference, including how the user downloads them. The host
///     serializes calls into one plugin.
/// </remarks>
// ReSharper disable once UnusedType.Global
public interface IAudioDiarizationProvider : ITypeWhisperPlugin
{
    /// <summary>A stable identifier, unique among diarization providers, such as the plugin ID.</summary>
    string DiarizationProviderId { get; }

    /// <summary>The provider's name for the UI.</summary>
    // ReSharper disable once UnusedMember.Global -- part of the plugin contract.
    string DiarizationProviderDisplayName { get; }

    /// <summary>Whether the provider can run apart from its models, for example with its API key set.</summary>
    bool IsDiarizationConfigured => true;

    /// <summary>True when <see cref="DiarizeAsync" /> can run without downloading anything.</summary>
    bool AreDiarizationModelsInstalled { get; }

    /// <summary>
    ///     Finds the speaker turns of one recording. Throws <see cref="OperationCanceledException" />
    ///     when cancelled and <see cref="PluginDiarizationException" /> for a classified failure.
    /// </summary>
    /// <param name="request">The audio and its optional hints.</param>
    /// <param name="progress">Receives the completed fraction between 0 and 1.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    Task<PluginDiarizationResult> DiarizeAsync(
        PluginDiarizationRequest request,
        IProgress<double>? progress,
        CancellationToken cancellationToken
    );
}
