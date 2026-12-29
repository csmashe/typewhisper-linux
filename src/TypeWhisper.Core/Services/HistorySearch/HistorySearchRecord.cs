using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services.HistorySearch;

/// <summary>What the History search index stores about one History record.</summary>
/// <param name="Id">The record's identifier.</param>
/// <param name="RecordedAt">When the record was made.</param>
/// <param name="ContentHash">A hash of everything the index takes from the record.</param>
/// <param name="Passages">The record's passages in order.</param>
public sealed record HistorySearchRecord(
    string Id,
    DateTimeOffset RecordedAt,
    string ContentHash,
    IReadOnlyList<HistoryPassage> Passages
)
{
    // The share of the spoken words a final text must keep to count as the same text after cleanup and corrections.
    private const double SameTextWordShare = 0.7;

    // Records are immutable and History replaces a record when it changes, so a hash computed once per instance stays valid.
    private static readonly ConditionalWeakTable<TranscriptionRecord, string> s_hashes = new();

    /// <summary>Whether the index holds a record. A failed dictation has no text worth searching.</summary>
    public static bool Indexes(TranscriptionRecord record) => record.Status == TranscriptionRecordStatus.Succeeded;

    /// <summary>The record as the index stores it, or null for a record the index does not hold.</summary>
    public static HistorySearchRecord? From(TranscriptionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return Indexes(record)
            ? new HistorySearchRecord(record.Id, RecordedAtOf(record.Timestamp), HashOf(record), PassagesOf(record))
            : null;
    }

    /// <summary>A hash of everything the index takes from a record, cached per record instance.</summary>
    public static string HashOf(TranscriptionRecord record) => s_hashes.GetValue(record, Compute);

    /// <summary>History stores UTC; a timestamp read back without a kind is UTC too.</summary>
    private static DateTimeOffset RecordedAtOf(DateTime timestamp) => timestamp.Kind switch
    {
        DateTimeKind.Local => new DateTimeOffset(timestamp.ToUniversalTime(), TimeSpan.Zero),
        _ => new DateTimeOffset(DateTime.SpecifyKind(timestamp, DateTimeKind.Utc), TimeSpan.Zero),
    };

    private static string Compute(TranscriptionRecord record)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var text in new[]
                 {
                     record.RawText,
                     record.FinalText,
                     RecordedAtOf(record.Timestamp).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                     HistoryPassageChunker.Version.ToString(CultureInfo.InvariantCulture),
                 })
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            // The length keeps neighbouring fields apart.
            hash.AppendData(BitConverter.GetBytes(bytes.LongLength));
            hash.AppendData(bytes);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset().AsSpan(0, 16));
    }

    // What was said, and the final text when it is no longer the spoken one: a translation or a prompt action's result.
    private static IReadOnlyList<HistoryPassage> PassagesOf(TranscriptionRecord record)
    {
        var spoken = record.RawText;
        var visible = record.FinalText;
        return IsSameText(spoken, visible)
            ? HistoryPassageChunker.Passages(visible)
            :
            [
                .. HistoryPassageChunker.Passages(spoken),
                .. HistoryPassageChunker.Passages(visible, HistoryPassageKind.Result),
            ];
    }

    private static bool IsSameText(string spoken, string visible)
    {
        if (spoken == visible)
        {
            return true;
        }

        // Each word of the final text matches one spoken word at most: "go go go" keeps one word of "Go to Berlin".
        var left = HistoryFullTextQuery.Words(visible).CountBy(word => word, StringComparer.Ordinal)
            .ToDictionary(StringComparer.Ordinal);
        var spokenWords = HistoryFullTextQuery.Words(spoken);
        var kept = 0;
        foreach (var word in spokenWords)
        {
            if (left.GetValueOrDefault(word) <= 0)
            {
                continue;
            }

            left[word]--;
            kept++;
        }

        return kept >= SameTextWordShare * spokenWords.Count;
    }
}

/// <summary>A record a search found: its identifier and the content hash the index holds for it.</summary>
public sealed record HistorySearchMatch(string RecordId, string ContentHash);
