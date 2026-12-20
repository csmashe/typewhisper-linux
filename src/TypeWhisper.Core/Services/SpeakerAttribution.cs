using System.Text;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services;

/// <summary>A stretch of audio a diarizer attributes to one voice.</summary>
/// <param name="Speaker">The diarizer's label for the voice.</param>
/// <param name="Start">Start in seconds.</param>
/// <param name="End">End in seconds.</param>
public sealed record SpeakerTurn(string Speaker, double Start, double End);

/// <summary>One speaker's consecutive segments, joined; <paramref name="Speaker" /> is null for unlabelled ones.</summary>
public sealed record SpeakerParagraph(string? Speaker, string Text);

/// <summary>Puts diarized speaker turns onto timestamped transcript segments.</summary>
public static class SpeakerAttribution
{
    /// <summary>
    ///     Labels each segment with the voice whose turns overlap it longest, or with the nearest
    ///     turn's voice when none overlaps. Voices are numbered 1, 2, … in the order they first
    ///     speak in the transcript, so a voice the transcript never reaches takes no number.
    ///     Without turns the segments come back unchanged.
    /// </summary>
    /// <param name="segments">The transcript's segments, in any order.</param>
    /// <param name="turns">The diarizer's turns.</param>
    /// <param name="label">Turns a speaker number into its display label.</param>
    public static IReadOnlyList<TranscriptionSegment> Label(
        IReadOnlyList<TranscriptionSegment> segments,
        IReadOnlyList<SpeakerTurn> turns,
        Func<int, string> label
    )
    {
        var valid = turns.Where(turn => turn.End > turn.Start).ToArray();
        if (valid.Length == 0)
        {
            return segments;
        }

        var voices = segments.Select(segment => VoiceOf(segment, valid)).ToArray();
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var index in Enumerable.Range(0, segments.Count).OrderBy(index => segments[index].Start))
        {
            numbers.TryAdd(voices[index], numbers.Count + 1);
        }

        return segments
            .Select((segment, index) => segment with { Speaker = label(numbers[voices[index]]) })
            .ToArray();
    }

    /// <summary>Joins consecutive segments of the same speaker into paragraphs, in time order.</summary>
    public static IReadOnlyList<SpeakerParagraph> Paragraphs(IReadOnlyList<TranscriptionSegment> segments)
    {
        var paragraphs = new List<(string? Speaker, List<string> Parts)>();
        foreach (var segment in segments.OrderBy(segment => segment.Start))
        {
            var text = segment.Text.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (paragraphs.Count > 0 && paragraphs[^1].Speaker == segment.Speaker)
            {
                paragraphs[^1].Parts.Add(text);
            }
            else
            {
                paragraphs.Add((segment.Speaker, [text]));
            }
        }

        return paragraphs.Select(paragraph => new SpeakerParagraph(paragraph.Speaker, Join(paragraph.Parts))).ToArray();
    }

    // Chinese and Japanese text has no spaces between words.
    private static string Join(List<string> parts)
    {
        var text = new StringBuilder(parts[0]);
        foreach (var part in parts.Skip(1))
        {
            if (!IsUnspaced(text[^1]) && !IsUnspaced(part[0]))
            {
                text.Append(' ');
            }

            text.Append(part);
        }

        return text.ToString();
    }

    private static bool IsUnspaced(char character) =>
        character is >= '\u3000' and <= '\u30FF' // CJK punctuation, Hiragana, Katakana
            or >= '\u3400' and <= '\u4DBF' // CJK Extension A
            or >= '\u4E00' and <= '\u9FFF' // CJK Unified Ideographs
            or >= '\uFF00' and <= '\uFFEF'; // Fullwidth forms

    /// <summary>
    ///     Joins timed subword tokens into timed words, for engines that return token timings but
    ///     no segments. A token that starts with a space or the SentencePiece marker (U+2581)
    ///     starts a word, as does the token after a whitespace-only one.
    /// </summary>
    public static IReadOnlyList<TranscriptionSegment> Words(IReadOnlyList<TranscriptionSegment> tokens)
    {
        var words = new List<TranscriptionSegment>();
        var boundary = true;
        foreach (var token in tokens)
        {
            var text = token.Text.Replace('\u2581', ' ');
            if (text.Trim().Length == 0)
            {
                boundary |= text.Length > 0;
                continue;
            }

            if (boundary || char.IsWhiteSpace(text[0]))
            {
                words.Add(new TranscriptionSegment(text.Trim(), token.Start, token.End));
                boundary = false;
            }
            else
            {
                words[^1] = words[^1] with { Text = words[^1].Text + text.TrimEnd(), End = Math.Max(words[^1].End, token.End) };
            }
        }

        return words;
    }

    /// <summary>
    ///     Whether the timed pieces, in time order, spell <paramref name="text" /> apart from
    ///     whitespace. A transcript rebuilt from pieces that fail this would lose words the engine
    ///     left untimed, or the full text's punctuation and case.
    /// </summary>
    public static bool Covers(IReadOnlyList<TranscriptionSegment> timed, string text) =>
        Compact(string.Concat(timed.OrderBy(piece => piece.Start).Select(piece => piece.Text))) == Compact(text);

    private static string Compact(string text) => string.Concat(text.Where(character => !char.IsWhiteSpace(character)));

    /// <summary>
    ///     Applies text replacements, given in <paramref name="text" /> coordinates, to the timed
    ///     words of that text. A replacement takes the time of the words it covers and the first
    ///     covered word's speaker; the speakers left are renumbered without gaps. Returns null
    ///     when the words cannot be found in order in the text.
    /// </summary>
    public static IReadOnlyList<TranscriptionSegment>? Replace(
        IReadOnlyList<TranscriptionSegment> words,
        string text,
        IReadOnlyList<(int Start, int Length, string Term)> replacements
    )
    {
        var offsets = new int[words.Count];
        var result = new List<TranscriptionSegment>(words.Count);
        var cursor = 0;
        for (var index = 0; index < words.Count; index++)
        {
            // Like the rescorer's own alignment, case does not matter; the transcript's spelling wins.
            offsets[index] = text.IndexOf(words[index].Text, cursor, StringComparison.OrdinalIgnoreCase);
            if (offsets[index] < 0)
            {
                return null;
            }

            cursor = offsets[index] + words[index].Text.Length;
            result.Add(words[index] with { Text = text[offsets[index]..cursor] });
        }

        var starts = offsets.ToList();
        foreach (var (start, length, term) in replacements.OrderByDescending(replacement => replacement.Start))
        {
            var first = Enumerable.Range(0, result.Count).FirstOrDefault(index => starts[index] + result[index].Text.Length > start, -1);
            var last = starts.FindLastIndex(offset => offset < start + length);
            if (first < 0 || last < first)
            {
                return null;
            }

            var head = result[first].Text[..Math.Max(0, start - starts[first])];
            var tail = result[last].Text[Math.Min(result[last].Text.Length, start + length - starts[last])..];
            var merged = result[first] with { Text = head + term + tail, End = result[last].End };
            result.RemoveRange(first, last - first + 1);
            starts.RemoveRange(first, last - first + 1);
            result.Insert(first, merged);
            starts.Insert(first, start - head.Length);
        }

        var labels = FirstSpeakers(words);
        var renumbered = FirstSpeakers(result)
            .Select((speaker, index) => (Speaker: speaker, Label: labels[index]))
            .ToDictionary(pair => pair.Speaker, pair => pair.Label, StringComparer.Ordinal);
        return result.Select(word => word.Speaker is null ? word : word with { Speaker = renumbered[word.Speaker] }).ToArray();
    }

    // Speakers in the order they first speak.
    private static List<string> FirstSpeakers(IEnumerable<TranscriptionSegment> segments)
    {
        var speakers = new List<string>();
        foreach (var segment in segments.OrderBy(segment => segment.Start))
        {
            if (segment.Speaker is not null && !speakers.Contains(segment.Speaker))
            {
                speakers.Add(segment.Speaker);
            }
        }

        return speakers;
    }

    private static string VoiceOf(TranscriptionSegment segment, SpeakerTurn[] turns)
    {
        var overlaps = turns
            .GroupBy(turn => turn.Speaker, StringComparer.Ordinal)
            .Select(group => (
                Speaker: group.Key,
                Overlap: group.Sum(turn => Math.Max(0, Math.Min(turn.End, segment.End) - Math.Max(turn.Start, segment.Start)))
            ))
            .Where(candidate => candidate.Overlap > 0)
            .OrderByDescending(candidate => candidate.Overlap)
            .ToArray();
        if (overlaps.Length > 0)
        {
            return overlaps[0].Speaker;
        }

        // A short utterance the diarizer dropped belongs to whoever spoke closest to it.
        return turns
            .OrderBy(turn => turn.End <= segment.Start ? segment.Start - turn.End : Math.Max(0, turn.Start - segment.End))
            .ThenBy(turn => turn.Start)
            .First()
            .Speaker;
    }
}
