using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.Services.Vocabulary;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Linux.Services;

public interface ISpeakerLabelingService
{
    /// <summary>Whether an enabled diarization plugin has its models installed.</summary>
    bool IsAvailable { get; }

    /// <summary>
    ///     Returns <paramref name="segments" /> with <see cref="TranscriptionSegment.Speaker" /> set
    ///     when the recording has more than one voice, or unchanged otherwise.
    /// </summary>
    Task<IReadOnlyList<TranscriptionSegment>> LabelAsync(
        byte[] wav,
        IReadOnlyList<TranscriptionSegment> segments,
        string? audioPath,
        string? language,
        CancellationToken cancellationToken
    );
}

/// <summary>Labels transcript segments with the speakers a diarization plugin finds.</summary>
public sealed class SpeakerLabelingService : ISpeakerLabelingService
{
    // How far a segment that overlaps no turn may lie from the nearest one and still take its speaker.
    private const double NearestTurnSeconds = 1.0;

    private readonly Func<IReadOnlyList<IAudioDiarizationProvider>> _providers;
    private readonly Func<int, string> _speakerName;

    // The SDK lets a provider rely on the host serializing calls into it.
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SpeakerLabelingService(PluginManager plugins)
        : this(
            () => plugins.DiarizationProviders,
            number => Loc.Instance.GetString("FileTranscription.SpeakerLabel", number)
        ) { }

    internal SpeakerLabelingService(
        Func<IReadOnlyList<IAudioDiarizationProvider>> providers,
        Func<int, string> speakerName
    )
    {
        _providers = providers;
        _speakerName = speakerName;
    }

    public bool IsAvailable => ReadyProvider() is not null;

    public async Task<IReadOnlyList<TranscriptionSegment>> LabelAsync(
        byte[] wav,
        IReadOnlyList<TranscriptionSegment> segments,
        string? audioPath,
        string? language,
        CancellationToken cancellationToken
    )
    {
        if (segments.Count == 0)
        {
            return segments;
        }

        var provider =
            ReadyProvider()
            ?? throw new PluginDiarizationException(
                "No speaker diarization plugin is ready.",
                PluginDiarizationFailureKind.ModelsNotInstalled
            );
        var samples = PcmWav.ToMonoSamples16K(wav);
        if (samples.Length == 0)
        {
            return segments;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        PluginDiarizationResult result;
        try
        {
            result = await provider
                .DiarizeAsync(
                    new PluginDiarizationRequest(samples)
                    {
                        AudioPath = audioPath,
                        Language = language,
                    },
                    null,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        return Assign(segments, result.Turns, _speakerName);
    }

    /// <summary>
    ///     Gives each segment the speaker it overlaps longest, or the nearest one within a second,
    ///     and numbers speakers in the order they first speak. Leaves the segments unchanged when
    ///     fewer than two speakers remain.
    /// </summary>
    internal static IReadOnlyList<TranscriptionSegment> Assign(
        IReadOnlyList<TranscriptionSegment> segments,
        IReadOnlyList<PluginSpeakerTurn> turns,
        Func<int, string> speakerName
    )
    {
        var valid = turns.Where(turn => turn.End > turn.Start).ToArray();
        if (valid.Length == 0)
        {
            return segments;
        }

        var labels = segments.Select(segment => SpeakerOf(segment, valid)).ToArray();
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var index in Enumerable.Range(0, segments.Count).OrderBy(index => segments[index].Start))
        {
            if (labels[index] is { } label && !numbers.ContainsKey(label))
            {
                numbers[label] = numbers.Count + 1;
            }
        }

        if (numbers.Count < 2)
        {
            return segments;
        }

        return segments
            .Select((segment, index) =>
                labels[index] is { } label ? segment with { Speaker = speakerName(numbers[label]) } : segment
            )
            .ToArray();
    }

    private static string? SpeakerOf(TranscriptionSegment segment, PluginSpeakerTurn[] turns)
    {
        var overlap = turns
            .GroupBy(turn => turn.SpeakerLabel, StringComparer.Ordinal)
            .Select(group => (
                Label: group.Key,
                Seconds: group.Sum(turn =>
                    Math.Max(0, Math.Min(segment.End, turn.End) - Math.Max(segment.Start, turn.Start))
                ),
                First: group.Min(turn => turn.Start)
            ))
            .Where(candidate => candidate.Seconds > 0)
            .OrderByDescending(candidate => candidate.Seconds)
            .ThenBy(candidate => candidate.First)
            .FirstOrDefault();
        if (overlap.Label is not null)
        {
            return overlap.Label;
        }

        var nearest = turns
            .Select(turn => (turn.SpeakerLabel, Gap: Math.Max(turn.Start - segment.End, segment.Start - turn.End)))
            .OrderBy(candidate => candidate.Gap)
            .First();
        return nearest.Gap <= NearestTurnSeconds ? nearest.SpeakerLabel : null;
    }

    private IAudioDiarizationProvider? ReadyProvider()
    {
        foreach (var provider in _providers())
        {
            try
            {
                if (provider is { IsDiarizationConfigured: true, AreDiarizationModelsInstalled: true })
                {
                    return provider;
                }
            }
            catch (Exception)
            {
                // A provider whose state cannot be read is skipped like one that is not ready.
            }
        }

        return null;
    }
}
