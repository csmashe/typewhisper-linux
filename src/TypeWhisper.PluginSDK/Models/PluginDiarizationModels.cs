// ReSharper disable UnusedMember.Global
// ReSharper disable UnusedAutoPropertyAccessor.Global
// PluginSDK contract members are set by plugins and read by the host (or the reverse); the
// analyzer sees only one side in this solution, so these .Global inspections misfire.

namespace TypeWhisper.PluginSDK.Models;

/// <summary>
///     Audio handed to a diarization provider: mono PCM in [-1, 1] at <see cref="SampleRate" />
///     (16 kHz in this host). The samples stay valid until the call returns.
/// </summary>
/// <param name="Samples">Mono PCM samples in [-1, 1].</param>
/// <param name="SampleRate">Samples per second of <paramref name="Samples" />.</param>
public sealed record PluginDiarizationRequest(ReadOnlyMemory<float> Samples, int SampleRate = 16000)
{
    /// <summary>The spoken language as an ISO code, or null when unknown. Providers may ignore it.</summary>
    public string? Language { get; init; }

    /// <summary>The length of the audio in seconds.</summary>
    public double DurationSeconds => SampleRate > 0 ? Samples.Length / (double)SampleRate : 0;
}

/// <summary>A stretch of audio that a diarization provider attributes to one speaker.</summary>
/// <param name="SpeakerLabel">
///     Provider-local label, stable within one result, such as <c>S1</c>. Labels name voices, not
///     people; the host renumbers them.
/// </param>
/// <param name="Start">Where the turn starts, in seconds from the start of the audio.</param>
/// <param name="End">Where the turn ends, in seconds from the start of the audio; after <paramref name="Start" />.</param>
public sealed record PluginSpeakerTurn(string SpeakerLabel, double Start, double End)
{
    /// <summary>How sure the provider is about this turn, from 0 to 1, or null when it does not say.</summary>
    public double? Confidence { get; init; }
}

/// <summary>What a diarization provider found in one recording.</summary>
/// <param name="Turns">
///     The speaker turns in any order; turns of different speakers may overlap. Empty without speech.
/// </param>
/// <param name="Engine">A stable identifier of the engine, such as <c>nemotron3-onnx</c>, not a display name.</param>
public sealed record PluginDiarizationResult(IReadOnlyList<PluginSpeakerTurn> Turns, string Engine)
{
    /// <summary>The model version or revision that produced the result, or null.</summary>
    public string? ModelVersion { get; init; }
}

/// <summary>Why a diarization request failed.</summary>
public enum PluginDiarizationFailureKind
{
    /// <summary>The failure could not be classified.</summary>
    Unknown = 0,

    /// <summary>The models are not installed.</summary>
    ModelsNotInstalled,

    /// <summary>The audio's sample rate or length is not supported by the provider.</summary>
    UnsupportedAudio,

    /// <summary>The provider is not configured or not active.</summary>
    Configuration,

    /// <summary>Inference failed.</summary>
    ProcessingFailed,
}

/// <summary>A classified diarization failure. The message is safe to show and names no secrets.</summary>
public class PluginDiarizationException(
    string message,
    PluginDiarizationFailureKind failureKind,
    Exception? innerException = null
) : InvalidOperationException(message, innerException)
{
    /// <summary>Why the request failed.</summary>
    public PluginDiarizationFailureKind FailureKind { get; } = failureKind;
}
