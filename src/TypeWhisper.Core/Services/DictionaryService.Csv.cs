using System.Globalization;
using System.Text;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services;

// CSV import/export for the dictionary. Kept separate from the core entry-management
// logic in DictionaryService.cs because it is a self-contained serialization concern.
public sealed partial class DictionaryService
{
    private const string CsvHeader =
        "EntryType,Original,Replacement,CaseSensitive,IsEnabled,IsStarred,Priority,Source,ExpandEscapes,IsRegex,CtcMinSimilarity";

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
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public int ImportFromCsv(string csv) => ImportCsv(csv).Imported;

    public DictionaryCsvImportResult ImportCsv(string csv)
    {
        var skipped = new Dictionary<DictionaryCsvSkip, int>();
        if (string.IsNullOrWhiteSpace(csv) || csv.Any(ch => char.IsControl(ch) && ch is not ('\t' or '\r' or '\n')))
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
            var existingKeys = newCache
                .Where(entry => entry.EntryType != DictionaryEntryType.Correction)
                .Select(DictionaryEntryKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Corrections merge by case-insensitive Original — the same identity
            // UpsertCorrection uses — so an import can never create a conflicting
            // duplicate; later rows (in-file or vs. cache) win.
            var correctionIndexes = new Dictionary<string, int>(
                StringComparer.OrdinalIgnoreCase
            );
            // Regex rules are distinct by exact pattern, so `\s+` and `\S+` never collapse.
            var regexCorrectionIndexes = new Dictionary<string, int>(StringComparer.Ordinal);

            for (var i = 0; i < newCache.Count; i++)
            {
                var existing = newCache[i];
                if (existing.EntryType == DictionaryEntryType.Correction)
                {
                    (existing.IsRegex ? regexCorrectionIndexes : correctionIndexes).TryAdd(existing.Original, i);
                }
            }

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

                var isRegex = entryType == DictionaryEntryType.Correction && regex;
                // Leading and trailing whitespace is significant in a pattern.
                var original = isRegex ? row[1] : row[1].Trim();
                if (string.IsNullOrWhiteSpace(original))
                {
                    Skip(DictionaryCsvSkip.Original);
                    continue;
                }

                var replacement =
                    row.Count > 2 && !string.IsNullOrWhiteSpace(row[2]) ? row[2].Trim() : null;

                if (
                    entryType == DictionaryEntryType.Correction
                    && string.IsNullOrWhiteSpace(replacement)
                )
                {
                    Skip(DictionaryCsvSkip.Replacement);
                    continue;
                }

                // Term rows must not carry a Replacement: a stray value would break
                // DictionaryEntryKey-based de-duplication on re-import.
                if (entryType != DictionaryEntryType.Correction)
                {
                    replacement = null;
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

                if (entryType == DictionaryEntryType.Correction)
                {
                    var indexes = entry.IsRegex ? regexCorrectionIndexes : correctionIndexes;
                    if (indexes.TryGetValue(original, out var existingIndex))
                    {
                        var existing = newCache[existingIndex];
                        if (HasSameCsvFields(existing, entry))
                        {
                            Skip(DictionaryCsvSkip.Duplicate);
                            continue;
                        }

                        newCache[existingIndex] = existing with
                        {
                            Replacement = entry.Replacement,
                            CaseSensitive = entry.CaseSensitive,
                            IsEnabled = entry.IsEnabled,
                            IsStarred = entry.IsStarred,
                            Priority = entry.Priority,
                            Source = entry.Source,
                            ExpandEscapes = entry.ExpandEscapes,
                            IsRegex = entry.IsRegex,
                        };
                        imported++;
                        continue;
                    }

                    indexes.Add(original, newCache.Count);
                    newCache.Add(entry);
                    imported++;
                    continue;
                }

                // Re-importing a term preserves its existing threshold.
                if (!existingKeys.Add(DictionaryEntryKey(entry)))
                {
                    Skip(DictionaryCsvSkip.Duplicate);
                    continue;
                }

                newCache.Add(entry);
                imported++;
            }

            return imported > 0;
        });

        return new DictionaryCsvImportResult(imported, skipped);

        void Skip(DictionaryCsvSkip reason) => skipped[reason] = skipped.GetValueOrDefault(reason) + 1;
    }

    private static bool HasSameCsvFields(DictionaryEntry existing, DictionaryEntry incoming)
    {
        return existing.Replacement == incoming.Replacement
               && existing.CaseSensitive == incoming.CaseSensitive
               && existing.IsEnabled == incoming.IsEnabled
               && existing.IsStarred == incoming.IsStarred
               && existing.Priority == incoming.Priority
               && existing.Source == incoming.Source
               && existing.ExpandEscapes == incoming.ExpandEscapes
               && existing.IsRegex == incoming.IsRegex;
    }

    private static string DictionaryEntryKey(DictionaryEntry entry)
    {
        return $"{entry.EntryType}|{entry.Original.Trim()}|{entry.Replacement?.Trim()}";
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
