using System.Globalization;
using System.Text;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services;

// CSV import/export for the dictionary. Kept separate from the core entry-management
// logic in DictionaryService.cs because it is a self-contained serialization concern.
public sealed partial class DictionaryService
{
    private const string CsvHeader =
        "EntryType,Original,Replacement,CaseSensitive,IsEnabled,IsStarred,Priority,Source,ExpandEscapes,IsRegex,CtcMinSimilarity,ExactText";

    // Every export's header starts with these columns.
    private const string OldestCsvHeader =
        "EntryType,Original,Replacement,CaseSensitive,IsEnabled,IsStarred,Priority,Source";

    // Rows to read as written: "True" keeps outer spaces, "Empty" also means a replacement that deletes the phrase.
    private const int ExactTextColumn = 11;
    private const string ExactTextEmptyReplacement = "Empty";

    public string ExportToCsv()
    {
        var sb = new StringBuilder();
        sb.AppendLine(CsvHeader);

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

    public int ImportFromCsv(string csv) => ImportCsv(csv).Imported;

    public DictionaryCsvImportResult ImportCsv(string csv)
    {
        var skipped = new Dictionary<DictionaryCsvSkip, int>();
        // Exported entries can hold control characters; without an export's header they mean binary data.
        if (string.IsNullOrWhiteSpace(csv)
            || !csv.TrimStart('\uFEFF').StartsWith(OldestCsvHeader, StringComparison.OrdinalIgnoreCase)
            && csv.Any(ch => char.IsControl(ch) && ch is not ('\t' or '\r' or '\n')))
            return new DictionaryCsvImportResult(0, skipped, DictionaryCsvError.NotDictionary);

        // Validate quoting throughout the file before applying even the first correction.
        var rows = ParseCsv(csv.TrimStart('\uFEFF'));
        if (rows is null)
            return new DictionaryCsvImportResult(0, skipped, DictionaryCsvError.InvalidQuotes);
        if (rows.Count == 0)
            return new DictionaryCsvImportResult(0, skipped, DictionaryCsvError.NotDictionary);

        var columns = CsvHeader.Split(',');
        var hasHeader = rows[0][0].Trim().Equals("EntryType", StringComparison.OrdinalIgnoreCase);
        if (hasHeader)
        {
            // Older exports may omit trailing columns. Never guess the meaning of
            // a reordered field, which could reverse a correction.
            var header = rows[0];
            if (header.Count > columns.Length)
                return new DictionaryCsvImportResult(0, skipped, DictionaryCsvError.NotDictionary);

            for (var i = 1; i < Math.Max(2, header.Count); i++)
            {
                var name = header.ElementAtOrDefault(i)?.Trim();
                if (string.Equals(name, columns[i], StringComparison.OrdinalIgnoreCase)
                    || i == 4 && string.Equals(name, "Enabled", StringComparison.OrdinalIgnoreCase))
                    continue;

                return new DictionaryCsvImportResult(0, skipped, DictionaryCsvError.InvalidHeader, i + 1, columns[i]);
            }
        }
        else if (EntryTypeOf(rows[0][0]) is null)
        {
            return new DictionaryCsvImportResult(0, skipped, DictionaryCsvError.NotDictionary);
        }

        var maxColumns = hasHeader ? rows[0].Count : columns.Length;
        var imported = 0;

        Commit(newCache =>
        {
            imported = 0;
            skipped.Clear();
            var startIndex = hasHeader ? 1 : 0;
            var hasExactText = hasHeader && rows[0].Count > ExactTextColumn;
            var incoming = new List<DictionaryEntry>();
            var incomingIndexes = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

            for (var i = startIndex; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row.Count < 2 || row.Count > maxColumns)
                {
                    Skip(DictionaryCsvSkip.Columns);
                    continue;
                }

                if (EntryTypeOf(row[0]) is not { } entryType)
                {
                    Skip(DictionaryCsvSkip.EntryType);
                    continue;
                }

                if (ReadBool(row, 3) is not { } caseSensitive
                    || ReadBool(row, 4, defaultValue: true) is not { } enabled
                    || ReadBool(row, 5) is not { } starred
                    || ReadBool(row, 8) is not { } expandEscapes
                    || ReadBool(row, 9) is not { } regex)
                {
                    Skip(DictionaryCsvSkip.Boolean);
                    continue;
                }

                if (ReadPriority(row) is not { } priority || ReadSource(row) is not { } source)
                {
                    Skip(DictionaryCsvSkip.Metadata);
                    continue;
                }

                var exactText = hasExactText && row.Count > ExactTextColumn ? row[ExactTextColumn].Trim() : string.Empty;
                // Every exported row has a value here and is an entry of its own. Among other rows for the
                // same text, the first term and the last correction win.
                var isExportedRow = exactText.Length > 0;
                var emptyReplacement = exactText.Equals(ExactTextEmptyReplacement, StringComparison.OrdinalIgnoreCase);
                var isExact = emptyReplacement || exactText.Equals(bool.TrueString, StringComparison.OrdinalIgnoreCase);

                var isRegex = entryType == DictionaryEntryType.Correction && regex;
                // Leading and trailing whitespace is significant in a pattern.
                var original = isRegex || isExact ? row[1] : row[1].Trim();
                if (string.IsNullOrWhiteSpace(original))
                {
                    Skip(DictionaryCsvSkip.Original);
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
                        Skip(DictionaryCsvSkip.Replacement);
                        continue;
                    }
                }

                var entry = new DictionaryEntry
                {
                    Id = Guid.NewGuid().ToString(),
                    EntryType = entryType,
                    Original = original,
                    Replacement = replacement,
                    CaseSensitive = caseSensitive,
                    IsEnabled = enabled,
                    IsStarred = starred,
                    Priority = priority,
                    Source = source,
                    ExpandEscapes = entryType == DictionaryEntryType.Correction && expandEscapes,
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

                        Skip(DictionaryCsvSkip.Duplicate);
                        continue;
                    }
                }

                indexes.Add(incoming.Count);
                incoming.Add(entry);
            }

            imported = Merge(newCache, incoming);
            // The rest are already in the dictionary.
            Skip(DictionaryCsvSkip.Duplicate, incoming.Count - imported);
            return imported > 0;
        });

        return new DictionaryCsvImportResult(imported, skipped);

        void Skip(DictionaryCsvSkip reason, int count = 1)
        {
            if (count > 0)
                skipped[reason] = skipped.GetValueOrDefault(reason) + count;
        }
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

    private static DictionaryEntryType? EntryTypeOf(string text) => text.Trim().ToLowerInvariant() switch
    {
        "term" => DictionaryEntryType.Term,
        "correction" => DictionaryEntryType.Correction,
        _ => null,
    };

    private static bool? ReadBool(List<string> row, int index, bool defaultValue = false) =>
        row.ElementAtOrDefault(index)?.Trim().ToLowerInvariant() switch
        {
            null or "" => defaultValue,
            "true" or "yes" or "1" => true,
            "false" or "no" or "0" => false,
            _ => null,
        };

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

    private static int? ReadPriority(List<string> row)
    {
        var text = row.ElementAtOrDefault(6);
        if (string.IsNullOrWhiteSpace(text))
            return 0;
        return int.TryParse(text, out var value) ? Math.Clamp(value, 0, 999) : null;
    }

    private static DictionaryEntrySource? ReadSource(List<string> row)
    {
        var text = row.ElementAtOrDefault(7)?.Trim();
        if (string.IsNullOrEmpty(text))
            return DictionaryEntrySource.Import;
        return Enum.TryParse<DictionaryEntrySource>(text, true, out var source)
            && text.Equals(source.ToString(), StringComparison.OrdinalIgnoreCase) && Enum.IsDefined(source)
                ? source : null;
    }

    private static List<List<string>>? ParseCsv(string csv)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var afterQuote = false;

        for (var i = 0; i < csv.Length; i++)
        {
            var ch = csv[i];
            if (inQuotes)
            {
                if (ch != '"')
                    field.Append(ch);
                else if (i + 1 < csv.Length && csv[i + 1] == '"')
                {
                    field.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = false;
                    afterQuote = true;
                }
                continue;
            }

            if (afterQuote && ch is not (',' or '\r' or '\n'))
                return null;
            switch (ch)
            {
                case '"':
                    if (field.Length != 0)
                        return null;
                    inQuotes = true;
                    break;
                case ',':
                    FinishField();
                    break;
                case '\r':
                case '\n':
                    FinishRow();
                    if (ch == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n')
                        i++;
                    break;
                default:
                    field.Append(ch);
                    break;
            }
        }

        if (inQuotes)
            return null;
        FinishRow();
        return rows;

        void FinishField()
        {
            row.Add(field.ToString());
            field.Clear();
            afterQuote = false;
        }

        void FinishRow()
        {
            FinishField();
            if (row.Count > 1 || !string.IsNullOrWhiteSpace(row[0]))
                rows.Add(row);
            row = [];
        }
    }
}
