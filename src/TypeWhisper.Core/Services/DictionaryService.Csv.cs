using System.Globalization;
using System.Text;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services;

// CSV import/export for the dictionary. Kept separate from the core entry-management
// logic in DictionaryService.cs because it is a self-contained serialization concern.
public sealed partial class DictionaryService
{
    // Rows to read as written: "True" keeps outer spaces, "Empty" also means a replacement that deletes the phrase.
    private const int ExactTextColumn = 11;
    private const string ExactTextHeader = "ExactText";
    private const string ExactTextEmptyReplacement = "Empty";

    public string ExportToCsv()
    {
        var sb = new StringBuilder();
        sb.AppendLine(
            "EntryType,Original,Replacement,CaseSensitive,IsEnabled,IsStarred,Priority,Source,ExpandEscapes,IsRegex,CtcMinSimilarity,"
                + ExactTextHeader
        );

        var entries = _store.Current
            .OrderBy(e => e.EntryType)
            .ThenBy(e => e.Original, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var entry in entries)
        {
            sb.Append(Csv.Escape(entry.EntryType.ToString()));
            sb.Append(',');
            sb.Append(Csv.Escape(entry.Original));
            sb.Append(',');
            sb.Append(Csv.Escape(entry.Replacement ?? string.Empty));
            sb.Append(',');
            sb.Append(Csv.Escape(entry.CaseSensitive.ToString()));
            sb.Append(',');
            sb.Append(Csv.Escape(entry.IsEnabled.ToString()));
            sb.Append(',');
            sb.Append(Csv.Escape(entry.IsStarred.ToString()));
            sb.Append(',');
            sb.Append(Csv.Escape(entry.Priority.ToString()));
            sb.Append(',');
            sb.Append(Csv.Escape(entry.Source.ToString()));
            sb.Append(',');
            sb.Append(Csv.Escape(entry.ExpandEscapes.ToString()));
            sb.Append(',');
            sb.Append(Csv.Escape(entry.IsRegex.ToString()));
            sb.Append(',');
            sb.Append(
                Csv.Escape(
                    entry.CtcMinSimilarity?.ToString(CultureInfo.InvariantCulture) ?? string.Empty
                )
            );
            sb.Append(',');
            sb.Append(DescribeExactText(entry));
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public int ImportFromCsv(string csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
        {
            return 0;
        }

        var rows = ParseCsv(csv);
        if (rows.Count == 0)
        {
            return 0;
        }

        var imported = 0;

        Commit(newCache =>
        {
            imported = 0;
            var startIndex = LooksLikeHeader(rows[0]) ? 1 : 0;
            var hasExactText = startIndex == 1
                               && rows[0].Count > ExactTextColumn
                               && rows[0][ExactTextColumn].Equals(ExactTextHeader, StringComparison.OrdinalIgnoreCase);
            var incoming = new List<DictionaryEntry>();
            var incomingIndexes = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

            for (var i = startIndex; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row.Count < 2)
                {
                    continue;
                }

                if (
                    !Enum.TryParse<DictionaryEntryType>(row[0], true, out var entryType)
                )
                {
                    continue;
                }

                var exactText = hasExactText && row.Count > ExactTextColumn ? row[ExactTextColumn] : string.Empty;
                // Every exported row has a value here and is an entry of its own. Among other rows for the
                // same text, the first term and the last correction win.
                var isExportedRow = !string.IsNullOrWhiteSpace(exactText);
                var emptyReplacement = exactText.Equals(ExactTextEmptyReplacement, StringComparison.OrdinalIgnoreCase);
                var isExact = emptyReplacement || exactText.Equals(bool.TrueString, StringComparison.OrdinalIgnoreCase);

                var isRegex = entryType == DictionaryEntryType.Correction && ReadBool(row, 9);
                // Leading and trailing whitespace is significant in a pattern.
                var original = isRegex || isExact ? row[1] : row[1].Trim();
                if (string.IsNullOrWhiteSpace(original))
                {
                    continue;
                }

                // An empty replacement deletes the phrase from every text, so a blank cell alone means "none".
                var cell = row.Count > 2 ? row[2] : string.Empty;
                var text = isExact ? cell : cell.Trim();
                var replacement = text.Length > 0 || emptyReplacement ? text : null;

                if (!isExportedRow)
                {
                    if (entryType != DictionaryEntryType.Correction)
                    {
                        replacement = null;
                    }
                    else if (replacement is null)
                    {
                        continue;
                    }
                }

                var entry = new DictionaryEntry
                {
                    Id = Guid.NewGuid().ToString(),
                    EntryType = entryType,
                    Original = original,
                    Replacement = replacement,
                    CaseSensitive = ReadBool(row, 3),
                    IsEnabled = row.Count <= 4 || ReadBool(row, 4),
                    IsStarred = ReadBool(row, 5),
                    Priority = ReadInt(row, 6),
                    Source = ReadSource(row, 7),
                    ExpandEscapes = entryType == DictionaryEntryType.Correction && ReadBool(row, 8),
                    IsRegex = isRegex,
                    CtcMinSimilarity = DictionaryEntry.SanitizeCtcSimilarity(ReadFloat(row, 10)),
                };

                if (!incomingIndexes.TryGetValue(original, out var indexes))
                {
                    incomingIndexes[original] = indexes = [];
                }

                if (!isExportedRow)
                {
                    var duplicate = indexes
                        .Where(index => IsSameEntry(incoming[index], entry))
                        .OrderByDescending(index => incoming[index].Original == original)
                        .FirstOrDefault(-1);
                    if (duplicate >= 0)
                    {
                        if (entryType == DictionaryEntryType.Correction)
                        {
                            incoming[duplicate] = entry;
                        }

                        continue;
                    }
                }

                indexes.Add(incoming.Count);
                incoming.Add(entry);
            }

            imported = Merge(newCache, incoming);
            return imported > 0;
        });

        return imported;
    }

    // Gives each incoming entry at most one existing entry, unchanged ones first, and adds the rest.
    private static int Merge(List<DictionaryEntry> entries, List<DictionaryEntry> incoming)
    {
        var free = Enumerable
            .Range(0, entries.Count)
            .GroupBy(index => entries[index].Original, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);
        var changed = 0;

        // Reserve exact spellings across the whole export before a case-insensitive row
        // can claim the only remaining spelling of another row.
        var pending = incoming.Where(entry => Take(entry, (existing, row) =>
            existing.Original == row.Original && IsUnchanged(existing, row)) is null).ToList();
        var reservations = pending.Select(entry => (Entry: entry, Index: Take(entry, SameSpelling))).ToList();
        foreach (var (entry, exact) in reservations)
        {
            if (exact is null && Take(entry, IsUnchanged) is not null)
            {
                continue;
            }

            var match = exact ?? Take(entry, IsSameEntry);
            if (match is not { } index)
            {
                entries.Add(entry);
            }
            else if (entry is { EntryType: DictionaryEntryType.Correction, Replacement: not null })
            {
                entries[index] = entries[index] with
                {
                    Original = entry.CaseSensitive ? entry.Original : entries[index].Original,
                    Replacement = entry.Replacement,
                    CaseSensitive = entry.CaseSensitive,
                    IsEnabled = entry.IsEnabled,
                    IsStarred = entry.IsStarred,
                    Priority = entry.Priority,
                    Source = entry.Source,
                    ExpandEscapes = entry.ExpandEscapes,
                    CtcMinSimilarity = entry.CtcMinSimilarity,
                };
            }
            else
            {
                // Re-importing a term keeps its threshold, and a row without a replacement has nothing to apply.
                continue;
            }

            changed++;
        }

        return changed;

        int? Take(DictionaryEntry entry, Func<DictionaryEntry, DictionaryEntry, bool> matches)
        {
            if (!free.TryGetValue(entry.Original, out var indexes))
            {
                return null;
            }

            var position = indexes.FindIndex(index => matches(entries[index], entry));
            if (position < 0)
            {
                return null;
            }

            var index = indexes[position];
            indexes.RemoveAt(position);
            return index;
        }
    }

    /// <summary>Same text ignoring case, except that two case-sensitive corrections or two regex patterns must match exactly.</summary>
    private static bool IsSameEntry(DictionaryEntry a, DictionaryEntry b)
    {
        var exact = a.EntryType == DictionaryEntryType.Correction && (a.IsRegex || (a.CaseSensitive && b.CaseSensitive));
        return a.EntryType == b.EntryType
               && a.IsRegex == b.IsRegex
               && a.Original.Equals(b.Original, exact ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameSpelling(DictionaryEntry existing, DictionaryEntry incoming) =>
        existing.Original == incoming.Original && IsSameEntry(existing, incoming);

    private static bool IsUnchanged(DictionaryEntry existing, DictionaryEntry incoming)
    {
        return IsSameEntry(existing, incoming)
               && (existing.EntryType == DictionaryEntryType.Correction || existing.Original == incoming.Original)
               && existing.Replacement == incoming.Replacement
               && existing.CaseSensitive == incoming.CaseSensitive
               && existing.IsEnabled == incoming.IsEnabled
               && existing.IsStarred == incoming.IsStarred
               && existing.Priority == incoming.Priority
               && existing.Source == incoming.Source
               && existing.ExpandEscapes == incoming.ExpandEscapes
               && existing.CtcMinSimilarity.Equals(incoming.CtcMinSimilarity);
    }

    private static string DescribeExactText(DictionaryEntry entry)
    {
        if (entry.Replacement is { Length: 0 })
        {
            return ExactTextEmptyReplacement;
        }

        var isTrimmed = entry.Replacement == entry.Replacement?.Trim()
                        && (entry.IsRegex || entry.Original == entry.Original.Trim());
        return (!isTrimmed).ToString();
    }

    private static bool LooksLikeHeader(List<string> row)
    {
        return row.Count > 0 && string.Equals(row[0], "EntryType", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ReadBool(List<string> row, int index)
    {
        return row.Count > index && bool.TryParse(row[index], out var value) && value;
    }

    private static float? ReadFloat(List<string> row, int index) =>
        row.Count > index
        && float.TryParse(
            row[index],
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out var value
        )
            ? value
            : null;

    private static int ReadInt(List<string> row, int index)
    {
        return row.Count > index && int.TryParse(row[index], out var value)
            ? Math.Clamp(value, 0, 999)
            : 0;
    }

    private static DictionaryEntrySource ReadSource(List<string> row, int index)
    {
        return row.Count > index
               && Enum.TryParse<DictionaryEntrySource>(row[index], true, out var source)
            ? source
            : DictionaryEntrySource.Import;
    }

    private static List<List<string>> ParseCsv(string csv)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < csv.Length; i++)
        {
            var ch = csv[i];
            if (inQuotes)
            {
                switch (ch)
                {
                    case '"' when i + 1 < csv.Length && csv[i + 1] == '"':
                        field.Append('"');
                        i++;
                        break;
                    case '"':
                        inQuotes = false;
                        break;
                    default:
                        field.Append(ch);
                        break;
                }

                continue;
            }

            switch (ch)
            {
                case '"':
                    inQuotes = true;
                    break;
                case ',':
                    row.Add(field.ToString());
                    field.Clear();
                    break;
                case '\r':
                    break;
                case '\n':
                    row.Add(field.ToString());
                    field.Clear();
                    if (row.Any(value => value.Length > 0))
                    {
                        rows.Add(row);
                    }

                    row = [];
                    break;
                default:
                    field.Append(ch);
                    break;
            }
        }

        row.Add(field.ToString());
        if (row.Any(value => value.Length > 0))
        {
            rows.Add(row);
        }

        return rows;
    }
}
