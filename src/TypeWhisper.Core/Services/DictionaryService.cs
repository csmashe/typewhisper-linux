using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services.AppImport;

namespace TypeWhisper.Core.Services;

/// <summary>
///     File-backed <see cref="IDictionaryService" />: persists terms and corrections as JSON,
///     lazily loaded and cached, with atomic writes that refuse to overwrite a file that failed
///     to load so a transient IO error can't discard the user's dictionary.
/// </summary>
public sealed partial class DictionaryService : IDictionaryService
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private static readonly TimeSpan s_correctionRegexTimeout = TimeSpan.FromMilliseconds(250);

    // Shared by all corrections of one text.
    private static readonly TimeSpan s_correctionBudget = TimeSpan.FromSeconds(1);

    // A correction may grow the text to 4x plus this, enough for one full-length replacement in a short dictation.
    private const int CorrectionGrowthAllowance = 16_384;

    private const int MaxCachedCorrectionPatterns = 512;

    private readonly AtomicJsonStore<ImmutableArray<DictionaryEntry>> _store;

    // A correction's pattern is a pure function of its original text, case sensitivity, regex mode,
    // and layout-command punctuation handling, so edits that affect the pattern map to a new key.
    // Reusing the instances keeps the dictation path off Regex's static cache, which holds only
    // 15 patterns and thrashes once a user has more corrections than that.
    private readonly ConcurrentDictionary<(string Original, bool CaseSensitive, bool IsRegex, bool SwallowCommandPunctuation), Regex>
        _correctionPatterns = new();

    // Timed-out patterns, skipped until the dictionary changes so later dictations don't pay the timeout again.
    private readonly ConcurrentDictionary<(string Original, bool CaseSensitive, bool IsRegex, bool SwallowCommandPunctuation), byte>
        _suspendedPatterns = new();

    internal int SuspendedCorrectionCount => _suspendedPatterns.Count;

    public DictionaryService(string filePath) : this(filePath, AtomicFileWrite.WriteAllText)
    {
    }

    /// <param name="filePath">The dictionary JSON file.</param>
    /// <param name="atomicWrite">Test seam replacing the atomic file write.</param>
    internal DictionaryService(string filePath, Action<string, string> atomicWrite)
    {
        _store = new AtomicJsonStore<ImmutableArray<DictionaryEntry>>(
            filePath,
            static () => [],
            new AtomicJsonStoreOptions<ImmutableArray<DictionaryEntry>>
            {
                JsonOptions = s_jsonOptions,
                CorruptFilePolicy = AtomicJsonCorruptFilePolicy.PreserveAndReset,
                Deserialize = json =>
                {
                    var entries = JsonSerializer.Deserialize<ImmutableArray<DictionaryEntry>>(
                        json,
                        s_jsonOptions
                    );
                    return entries.IsDefault
                        ? throw new JsonException("Dictionary JSON deserialized to null.")
                        : [.. entries.Select(SanitizeEntry)];
                },
                Diagnostic = diagnostic =>
                    Trace.WriteLine(
                        $"[DictionaryService] {diagnostic.Kind} at '{diagnostic.Path}': "
                        + (diagnostic.Exception?.Message ?? "invalid JSON")
                    ),
            },
            atomicWrite
        );
    }

    public IReadOnlyList<DictionaryEntry> Entries => ReadEntries().ToArray();

    public bool TryGetEntries(out IReadOnlyList<DictionaryEntry> entries)
    {
        var available = ReadEntries(out var read, out var reset);
        entries = read.ToArray();
        return available && !reset;
    }

    /// <summary>
    ///     A read failure must not break dictation, so it degrades to empty — same contract as
    ///     <c>HistoryService.ReadRecords</c> and <c>ErrorLogService.ReadEntries</c>. Writes still
    ///     go through the store, which refuses to overwrite an unreadable primary.
    /// </summary>
    private ImmutableArray<DictionaryEntry> ReadEntries()
    {
        ReadEntries(out var entries, out _);
        return entries;
    }

    private bool ReadEntries(out ImmutableArray<DictionaryEntry> entries, out bool resetAfterCorruption)
    {
        resetAfterCorruption = false;
        try
        {
            entries = _store.GetCurrent(out resetAfterCorruption);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.WriteLine($"[DictionaryService] Could not load the dictionary: {ex.Message}");
            entries = [];
            return false;
        }
    }

    public event Action? EntriesChanged;
    public event Action? UsageChanged;

    private static DictionaryEntry SanitizeEntry(DictionaryEntry entry) =>
        entry with
        {
            CtcMinSimilarity = DictionaryEntry.SanitizeCtcSimilarity(entry.CtcMinSimilarity),
        };

    public void AddEntry(DictionaryEntry entry)
    {
        Commit(entries =>
        {
            entries.Add(SanitizeEntry(entry));
            return true;
        });
    }

    public void AddEntries(IEnumerable<DictionaryEntry> entries)
    {
        var additions = entries.Select(SanitizeEntry).ToList();
        if (additions.Count == 0)
        {
            return;
        }

        Commit(current =>
        {
            current.AddRange(additions);
            return true;
        });
    }

    public DictionaryImportCommitResult CommitReviewedImport(DictionaryImportReview review)
    {
        if (review.Additions.Count == 0)
        {
            return DictionaryImportCommitResult.NothingToImport;
        }

        var stale = false;
        try
        {
            Commit(current =>
            {
                if (!DictionaryImportReview.MatchesBaseline(current, review.Baseline))
                {
                    stale = true;
                    return false;
                }

                current.AddRange(review.Additions.Select(SanitizeEntry));
                return true;
            });
        }
        catch (AtomicFileWriteIndeterminateCommitException)
        {
            // The entries are in the published file the store now reloads; only crash durability is unknown.
            OnEntriesChanged();
            return DictionaryImportCommitResult.ImportedNotDurable;
        }

        return stale ? DictionaryImportCommitResult.Stale : DictionaryImportCommitResult.Imported;
    }

    /// <summary>Plans inside the store update so a concurrent edit cannot slip between check and write.</summary>
    public DictionaryAliasSavePlan SaveSuggestedAliases(string term, IReadOnlyList<string> aliases)
    {
        if (!TryGetEntries(out _))
        {
            return new DictionaryAliasSavePlan(DictionaryAliasSaveStatus.StoreUnavailable, null, []);
        }

        var plan = new DictionaryAliasSavePlan(DictionaryAliasSaveStatus.StoreUnavailable, null, []);
        try
        {
            Commit(entries =>
            {
                plan = DictionaryAliasSuggestions.PlanSave(entries, term, aliases);
                if (plan.Status != DictionaryAliasSaveStatus.Saved || plan.Additions.Count == 0)
                {
                    return false;
                }

                entries.AddRange(plan.Additions);
                return true;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.WriteLine($"[DictionaryService] Could not save suggested aliases: {ex.Message}");
            return new DictionaryAliasSavePlan(DictionaryAliasSaveStatus.StoreUnavailable, null, []);
        }

        return plan;
    }

    public void UpdateEntry(DictionaryEntry entry)
    {
        Commit(entries =>
        {
            var idx = entries.FindIndex(e => e.Id == entry.Id);
            if (idx < 0)
            {
                return false;
            }

            var prior = entries[idx];
            if (prior.Source == DictionaryEntrySource.AutoLearned && entry.Source == prior.Source
                && (prior.Original != entry.Original || prior.Replacement != entry.Replacement
                    || prior.IsRegex != entry.IsRegex || prior.CaseSensitive != entry.CaseSensitive
                    || prior.ExpandEscapes != entry.ExpandEscapes))
            {
                entry = entry with { Source = DictionaryEntrySource.Manual };
            }

            // A page can keep its copy open through several dictations.
            entries[idx] = WithUsage(SanitizeEntry(entry), prior);
            return true;
        });
    }

    public void DeleteEntry(string id)
    {
        Commit(entries =>
        {
            return entries.RemoveAll(e => e.Id == id) > 0;
        });
    }

    public void DeleteEntries(IEnumerable<string> ids)
    {
        var idSet = ids.ToHashSet();
        Commit(entries =>
        {
            return entries.RemoveAll(e => idSet.Contains(e.Id)) > 0;
        });
    }

    public string ApplyCorrections(string text)
    {
        return ApplyCorrectionsCore(text, recordUsage: true);
    }

    /// <summary>
    ///     Side-effect-free variant of <see cref="ApplyCorrections(string)" />: never records usage
    ///     counts or writes the dictionary file (audit §2 M3).
    /// </summary>
    public string PreviewCorrections(string text)
    {
        return ApplyCorrectionsCore(text, recordUsage: false);
    }

    public IReadOnlyList<string> PreviewSegmentCorrections(IReadOnlyList<string> segments)
    {
        var texts = segments.ToArray();
        ApplyCorrectionsCore(texts, recordUsage: false);
        return texts;
    }

    public string ApplyCorrections(string text, DictionaryCorrectionTrace trace) =>
        ApplyCorrectionsCore(text, recordUsage: true, trace);

    public string PreviewCorrections(string text, DictionaryCorrectionTrace trace) =>
        ApplyCorrectionsCore(text, recordUsage: false, trace);

    private string ApplyCorrectionsCore(string text, bool recordUsage, DictionaryCorrectionTrace trace)
    {
        string[] texts = [text];
        ApplyCorrectionsCore(texts, recordUsage, trace);
        trace.Complete(texts[0]);
        return texts[0];
    }

    private string ApplyCorrectionsCore(string text, bool recordUsage)
    {
        string[] texts = [text];
        ApplyCorrectionsCore(texts, recordUsage);
        return texts[0];
    }

    private void ApplyCorrectionsCore(string[] texts, bool recordUsage, DictionaryCorrectionTrace? trace = null)
    {
        var corrections = ReadEntries()
                .Where(e =>
                    e is { IsEnabled: true, EntryType: DictionaryEntryType.Correction }
                    && !string.IsNullOrEmpty(e.Original)
                    && e.Replacement is not null
                )
                .OrderByDescending(e => e.Priority)
                .ThenByDescending(e => e.IsStarred)
                .ThenByDescending(e => e.Original.Length)
                .ToList();

        // Accumulate usage increments and persist once at the end to avoid N file writes per dictation.
        var usedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var lengthLimits = Array.ConvertAll(texts, text => 4L * text.Length + CorrectionGrowthAllowance);
        var clock = Stopwatch.StartNew();

        // Rule by rule, so a spent budget drops the lowest-priority rules rather than the last texts.
        foreach (var entry in corrections)
        {
            for (var index = 0; index < texts.Length && clock.Elapsed < s_correctionBudget; index++)
            {
                if (!TryApplyCorrection(entry, ref texts[index], lengthLimits[index], recordUsage, usedCounts, trace))
                {
                    break;
                }
            }
        }

        if (recordUsage && usedCounts.Count > 0)
        {
            IncrementUsageCounts(usedCounts);
        }
    }

    /// <returns><c>false</c> when the rule must not run on further texts.</returns>
    private bool TryApplyCorrection(
        DictionaryEntry entry,
        ref string text,
        long lengthLimit,
        bool recordUsage,
        Dictionary<string, int> usedCounts,
        DictionaryCorrectionTrace? trace
    )
    {
        var comparison = entry.CaseSensitive
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        // Regex patterns need not appear literally in the input.
        if (!entry.IsRegex && !text.Contains(entry.Original, comparison))
        {
            return true;
        }

        // MatchEvaluator overload: prevents "$1"/"$&" in user replacements from being
        // interpreted as regex substitution tokens; also counts each match individually.
        var replacement = entry.ExpandEscapes ? ExpandReplacementEscapes(entry.Replacement!) : entry.Replacement!;
        var swallowCommandPunctuation = !entry.IsRegex
            && replacement.Length > 0
            && (replacement.Contains('\r') || replacement.Contains('\n'))
            && replacement.All(char.IsWhiteSpace);
        var patternKey = (entry.Original, entry.CaseSensitive, entry.IsRegex, swallowCommandPunctuation);
        if (_suspendedPatterns.ContainsKey(patternKey))
        {
            return false;
        }

        var matchCount = 0;
        var growth = 0L;
        string replaced;
        // A broken or slow rule must not prevent the remaining corrections from running.
        try
        {
            replaced = GetCorrectionRegex(patternKey).Replace(
                text,
                match =>
                {
                    // The output so far only grows, so this stops early, e.g. for a pattern matching between every character.
                    if (match.Index + growth + replacement.Length > lengthLimit)
                    {
                        throw new CorrectionTooLongException();
                    }

                    growth += replacement.Length - match.Length;

                    matchCount++;
                    return replacement;
                }
            );
        }
        catch (ArgumentException) when (entry.IsRegex)
        {
            return false;
        }
        catch (RegexMatchTimeoutException)
        {
            // A live preview's provisional text doesn't set the rule aside for the final one.
            if (recordUsage)
            {
                _suspendedPatterns.TryAdd(patternKey, 0);
            }

            return false;
        }
        catch (CorrectionTooLongException)
        {
            // The text keeps its state from before this rule.
            return true;
        }
        if (matchCount == 0 || replaced.Length > lengthLimit || string.Equals(replaced, text, StringComparison.Ordinal))
        {
            return true;
        }

        trace?.Record(entry, replacement, matchCount, replaced);

        text = replaced;
        usedCounts[entry.Id] = usedCounts.TryGetValue(entry.Id, out var prior)
            ? prior + matchCount
            : matchCount;
        return true;
    }

    // Expansion is apply-time only so stored/exported values stay literal.
    private static string ExpandReplacementEscapes(string replacement)
    {
        if (!replacement.Contains('\\', StringComparison.Ordinal))
            return replacement;

        var builder = new StringBuilder(replacement.Length);
        for (var index = 0; index < replacement.Length; index++)
        {
            var character = replacement[index];
            if (character != '\\' || index + 1 >= replacement.Length)
            {
                builder.Append(character);
                continue;
            }

            var escaped = replacement[index + 1];
            switch (escaped)
            {
                case 's':
                    builder.Append(' ');
                    index++;
                    break;
                case 'n':
                    builder.Append('\n');
                    index++;
                    break;
                case 'r':
                    builder.Append('\r');
                    index++;
                    break;
                case 't':
                    builder.Append('\t');
                    index++;
                    break;
                case '\\':
                    builder.Append('\\');
                    index++;
                    break;
                default:
                    builder.Append('\\');
                    break;
            }
        }

        return builder.ToString();
    }

    private Regex GetCorrectionRegex(
        (string Original, bool CaseSensitive, bool IsRegex, bool SwallowCommandPunctuation) patternKey
    )
    {
        // Bounded only against a pathological session that edits thousands of distinct originals;
        // a clear costs nothing but a rebuild on next use.
        if (_correctionPatterns.Count > MaxCachedCorrectionPatterns)
        {
            _correctionPatterns.Clear();
        }

        return _correctionPatterns.GetOrAdd(
            patternKey,
            static key =>
            {
                var (text, isCaseSensitive, useRegex, swallowPunctuation) = key;
                if (useRegex)
                {
                    return new Regex(
                        text,
                        RegexOptions.CultureInvariant | (isCaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase),
                        s_correctionRegexTimeout
                    );
                }

                // \b silently fails for originals like "C#" or ".NET" whose ends are non-word
                // chars. Anchor each side based on what the original starts/ends with: \b on
                // word-chars, lookaround on symbol-chars.
                var prefix = char.IsLetterOrDigit(text[0]) || text[0] == '_'
                    ? @"\b"
                    : @"(?<=\W|^)";
                var lastChar = text[^1];
                var suffix = char.IsLetterOrDigit(lastChar) || lastChar == '_'
                    ? @"\b"
                    : @"(?=\W|$)";
                // ASR punctuates spoken layout commands; the mark belongs to the command, not the new line.
                // A mark attached to the next token (".NET", "!important") is not the command's.
                var optionalPunctuationGroup = swallowPunctuation ? @"(?:[ \t]*[.,;:!?](?=\s|\z)[ \t]*)?" : string.Empty;
                // CultureInvariant to match the culture-free OrdinalIgnoreCase pre-filter, and
                // because a cached instance would otherwise pin the culture current when it was
                // built (Turkish dotless-i being the classic divergence).
                return new Regex(
                    prefix + Regex.Escape(text) + suffix + optionalPunctuationGroup,
                    isCaseSensitive
                        ? RegexOptions.None
                        : RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    s_correctionRegexTimeout
                );
            }
        );
    }

    public string? GetTermsForPrompt()
    {
        var terms = GetEnabledTerms();

        return terms.Count == 0 ? null : string.Join(", ", terms);
    }

    public IReadOnlyList<string> GetEnabledTerms()
    {
        return NormalizeTerms(
            ReadEntries()
                .Where(e => e is { IsEnabled: true, EntryType: DictionaryEntryType.Term })
                .Select(e => e.Original)
        );
    }

    public void SetTerms(IEnumerable<string> terms, bool replaceExisting)
    {
        var normalized = NormalizeTerms(terms);
        Commit(newCache =>
        {
            var desiredByKey = normalized.ToDictionary(TermKey, term => term);
            var existingTerms = newCache.Where(e => e.EntryType == DictionaryEntryType.Term).ToList();
            var changed = false;

            foreach (var entry in existingTerms)
            {
                var key = TermKey(entry.Original);
                if (desiredByKey.ContainsKey(key))
                {
                    var idx = newCache.FindIndex(e => e.Id == entry.Id);
                    if (idx < 0 || entry.IsEnabled)
                    {
                        continue;
                    }

                    newCache[idx] = entry with { IsEnabled = true };
                    changed = true;
                }
                else if (replaceExisting)
                {
                    newCache.Remove(entry);
                    changed = true;
                }
            }

            var existingKeys = existingTerms
                .Select(e => TermKey(e.Original))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            // ReSharper disable once LoopCanBeConvertedToQuery
            foreach (var term in normalized.Where(term => !existingKeys.Contains(TermKey(term))))
            {
                newCache.Add(
                    new DictionaryEntry
                    {
                        Id = Guid.NewGuid().ToString(), EntryType = DictionaryEntryType.Term, Original = term,
                    }
                );
                changed = true;
            }

            return changed;
        });
    }

    public void RemoveAllTerms()
    {
        Commit(entries =>
        {
            return entries.RemoveAll(e => e.EntryType == DictionaryEntryType.Term) > 0;
        });
    }

    public bool DeleteTerm(string term)
    {
        if (string.IsNullOrWhiteSpace(term))
        {
            return false;
        }

        var removed = Commit(entries =>
        {
            return entries.RemoveAll(e =>
                    e.EntryType == DictionaryEntryType.Term
                    && e.Original.Trim().Equals(term.Trim(), StringComparison.OrdinalIgnoreCase)
                )
                > 0;
        });

        return removed;
    }

    public IReadOnlyList<DictionaryCorrection> GetCorrections()
    {
        return ReadEntries()
            .Where(e =>
                e is { IsEnabled: true, EntryType: DictionaryEntryType.Correction, Replacement: not null }
            )
            .Select(e => new DictionaryCorrection(e.Original, e.Replacement!, e.CaseSensitive, e.IsRegex))
            .ToList();
    }

    public DictionaryCorrection UpsertCorrection(
        string original,
        string replacement,
        bool caseSensitive
    )
    {
        if (string.IsNullOrWhiteSpace(original))
        {
            throw new ArgumentException("Original must not be empty.", nameof(original));
        }

        ArgumentNullException.ThrowIfNull(replacement);

        Commit(newCache =>
        {
            // Regex rules are a separate identity: literal writers never select, overwrite or delete them.
            var existing = newCache.FirstOrDefault(e =>
                e is { EntryType: DictionaryEntryType.Correction, IsRegex: false }
                && e.Original.Equals(original, StringComparison.OrdinalIgnoreCase)
            );

            if (existing is not null)
            {
                // Re-upserting an unchanged correction is a no-op: the store already skips the
                // write, and reporting it as a change would still fire EntriesChanged.
                if (
                    existing is { IsEnabled: true, ExpandEscapes: false }
                    && existing.CaseSensitive == caseSensitive
                    && string.Equals(existing.Replacement, replacement, StringComparison.Ordinal)
                )
                {
                    return false;
                }

                var idx = newCache.FindIndex(e => e.Id == existing.Id);
                if (idx < 0)
                {
                    return false;
                }

                newCache[idx] = existing with
                {
                    Replacement = replacement,
                    CaseSensitive = caseSensitive,
                    IsEnabled = true,
                    Source = existing.Source == DictionaryEntrySource.AutoLearned
                        ? DictionaryEntrySource.Manual : existing.Source,
                    // Upserted text is literal: never inherit expansion from a UI-created entry.
                    ExpandEscapes = false,
                };
            }
            else
            {
                newCache.Add(
                    new DictionaryEntry
                    {
                        Id = Guid.NewGuid().ToString(),
                        EntryType = DictionaryEntryType.Correction,
                        Original = original,
                        Replacement = replacement,
                        CaseSensitive = caseSensitive,
                        Source = DictionaryEntrySource.Manual,
                    }
                );
            }

            return true;
        });
        return new DictionaryCorrection(original, replacement, caseSensitive);
    }

    public bool DeleteCorrection(string original)
    {
        if (string.IsNullOrWhiteSpace(original))
        {
            return false;
        }

        var removed = Commit(entries =>
        {
            return entries.RemoveAll(e =>
                    e is { EntryType: DictionaryEntryType.Correction, IsRegex: false }
                    && e.Original.Equals(original, StringComparison.OrdinalIgnoreCase)
                )
                > 0;
        });

        return removed;
    }

    public void LearnCorrection(string original, string replacement)
    {
        Commit(newCache =>
        {
            var existing = newCache.FirstOrDefault(e =>
                e is { EntryType: DictionaryEntryType.Correction, IsRegex: false }
                && e.Original.Equals(original, StringComparison.OrdinalIgnoreCase)
            );

            if (existing is not null)
            {
                // A user-authored or imported mapping always wins over silent auto-learning:
                // overwriting it would turn one observed edit into a replacement the user
                // explicitly configured differently, with no notice.
                if (existing.Source is DictionaryEntrySource.Manual or DictionaryEntrySource.Import)
                {
                    return false;
                }

                var idx = newCache.FindIndex(e => e.Id == existing.Id);
                if (idx >= 0)
                {
                    newCache[idx] = existing with
                    {
                        Replacement = replacement,
                        Source = DictionaryEntrySource.CorrectionSuggestion,
                        UsageCount = existing.UsageCount + 1,
                        TimesCorrected = existing.TimesCorrected + 1,
                        LastCorrectedAt = DateTime.UtcNow,
                    };
                }
            }
            else
            {
                newCache.Add(
                    new DictionaryEntry
                    {
                        Id = Guid.NewGuid().ToString(),
                        EntryType = DictionaryEntryType.Correction,
                        Original = original,
                        Replacement = replacement,
                        TimesCorrected = 1,
                        LastCorrectedAt = DateTime.UtcNow,
                        Source = DictionaryEntrySource.CorrectionSuggestion,
                    }
                );
            }

            return true;
        });
    }

    public IReadOnlyList<LearnedDictionaryCorrection> LearnCorrections(
        IEnumerable<CorrectionSuggestion> suggestions,
        IReadOnlySet<string>? replaceableEntryIds = null
    ) => LearnCorrectionsCore(suggestions, replaceableEntryIds, null, null);

    public IReadOnlyList<LearnedDictionaryCorrection> LearnObservedCorrections(
        IEnumerable<CorrectionSuggestion> suggestions,
        DictionaryCorrectionTrace? trace,
        IReadOnlyDictionary<string, LearnedDictionaryCorrection> previous
    ) => LearnCorrectionsCore(suggestions, null, trace, previous);

    private List<LearnedDictionaryCorrection> LearnCorrectionsCore(
        IEnumerable<CorrectionSuggestion> suggestions,
        IReadOnlySet<string>? replaceableEntryIds,
        DictionaryCorrectionTrace? trace,
        IReadOnlyDictionary<string, LearnedDictionaryCorrection>? previous
    )
    {
        var suggestionList = suggestions.ToList();
        var learned = new List<LearnedDictionaryCorrection>();
        Commit(newCache =>
        {
            learned = [];
            var changed = false;

            // First occurrence of an original within one batch wins; later ones are dropped.
            var seenOriginals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var suggestion in suggestionList)
            {
                var original = suggestion.Original.Trim();
                var replacement = suggestion.Replacement.Trim();

                if (original.Length == 0
                    || replacement.Length == 0
                    || string.Equals(original, replacement, StringComparison.OrdinalIgnoreCase)
                    || !IsSafeAutomaticallyLearnedToken(original)
                    || !IsSafeAutomaticallyLearnedToken(replacement)
                    || !seenOriginals.Add(original))
                {
                    continue;
                }

                var prior = previous?.GetValueOrDefault(original);
                DictionaryEntry? applied = null;
                if (trace is not null && trace.TryGetSource(original, out applied) && applied is null)
                    continue;

                // A later edit is expressed relative to the visible text. Only the
                // actual dictionary pass can identify the original rule behind it.
                var expected = prior is null ? applied : prior.Current;
                var key = expected?.Original ?? prior?.Previous?.Original ?? original;
                var idx = newCache.FindIndex(e => IsLiteralCorrection(e, key));
                var existing = idx < 0 ? null : newCache[idx];
                if (expected is not null && !Unchanged(existing, expected))
                    continue;

                if (prior is { Removed: true, Previous: { } removed })
                {
                    // The user changed their mind again after removing the applied rule.
                    if (existing is not null || newCache.Any(e => e.Id == removed.Id))
                        continue;
                    existing = removed;
                }
                else if (existing is not null &&
                         (existing.Source != DictionaryEntrySource.AutoLearned
                          || expected is null && replaceableEntryIds?.Contains(existing.Id) != true))
                {
                    continue;
                }

                if (existing is not null)
                {
                    var before = prior is null ? applied : prior.Previous;
                    DictionaryEntry? updated = null;
                    if (string.Equals(key, replacement, StringComparison.OrdinalIgnoreCase))
                    {
                        if (idx < 0)
                            continue;
                        newCache.RemoveAt(idx);
                    }
                    else
                    {
                        updated = existing with
                        {
                            Replacement = replacement,
                            TimesCorrected = existing.TimesCorrected + 1,
                            LastCorrectedAt = DateTime.UtcNow,
                        };
                        if (idx < 0)
                            newCache.Add(updated);
                        else
                            newCache[idx] = updated;
                    }

                    learned.Add(new LearnedDictionaryCorrection(existing.Id, original, replacement)
                    {
                        Previous = before,
                        Current = updated,
                    });
                    changed = true;
                    continue;
                }

                // Without evidence of an applied rule, never guess an owner from
                // its replacement or learn a competing inverse for a literal word.
                if (newCache.Any(e => e.IsEnabled && IsLiteralCorrection(e, replacement)
                    && string.Equals(e.Replacement, original, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var entry = new DictionaryEntry
                {
                    Id = Guid.NewGuid().ToString(),
                    EntryType = DictionaryEntryType.Correction,
                    Original = original,
                    Replacement = replacement,
                    TimesCorrected = 1,
                    LastCorrectedAt = DateTime.UtcNow,
                    Source = DictionaryEntrySource.AutoLearned,
                };
                newCache.Add(entry);
                learned.Add(new LearnedDictionaryCorrection(entry.Id, entry.Original, replacement) { Current = entry });
                changed = true;
            }

            return changed;
        });

        return learned;
    }

    public void UndoLearnedCorrections(IEnumerable<LearnedDictionaryCorrection> learnedCorrections)
    {
        var changes = learnedCorrections.ToList();
        if (changes.Count == 0)
            return;

        Commit(entries =>
        {
            var changed = false;
            foreach (var change in changes)
            {
                var index = entries.FindIndex(e => e.Id == change.Id);
                if (change is { Removed: true, Previous: { } removed })
                {
                    if (index < 0 && !entries.Any(e => IsLiteralCorrection(e, removed.Original)))
                    {
                        entries.Add(removed);
                        changed = true;
                    }
                    continue;
                }

                if (index < 0 || change.Current is not { } expected || !Unchanged(entries[index], expected))
                    continue;

                if (change.Previous is { } previous)
                    entries[index] = WithUsage(previous, entries[index]);
                else
                    entries.RemoveAt(index);
                changed = true;
            }
            return changed;
        });
    }

    private static bool IsLiteralCorrection(DictionaryEntry entry, string original) =>
        entry is { EntryType: DictionaryEntryType.Correction, IsRegex: false }
        && entry.Original.Equals(original, StringComparison.OrdinalIgnoreCase);

    // Applying a rule changes usage counters. Any other change invalidates the receipt.
    private static bool Unchanged(DictionaryEntry? current, DictionaryEntry expected) =>
        current is { Source: DictionaryEntrySource.AutoLearned, IsEnabled: true }
        && current == WithUsage(expected, current);

    private static DictionaryEntry WithUsage(DictionaryEntry entry, DictionaryEntry current) => entry with
    {
        UsageCount = current.UsageCount,
        TimesApplied = current.TimesApplied,
        LastUsedAt = current.LastUsedAt,
    };

    // Guards silent auto-learning against picking up punctuation-fenced or multi-word fragments:
    // the first and last chars must be alphanumeric and the interior only letters/digits/hyphen/apostrophe.
    internal static bool IsSafeAutomaticallyLearnedToken(string token)
    {
        if (token.Length == 0
            || !char.IsLetterOrDigit(token[0])
            || !char.IsLetterOrDigit(token[^1]))
        {
            return false;
        }

        return token.All(static c =>
            char.IsLetterOrDigit(c) || c == '-' || c == '\'');
    }

    public void ActivatePack(TermPack pack)
    {
        Commit(entries =>
        {
            // Deterministic IDs "pack:<packId>:<term>" enable duplicate detection and clean removal in DeactivatePack.
            var existingPackIds = entries
                .Where(e => e.EntryType == DictionaryEntryType.Term)
                .Select(e => e.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var newEntries = pack
                .Terms.Where(t => !existingPackIds.Contains($"pack:{pack.Id}:{t}"))
                .Select(t => new DictionaryEntry
                {
                    Id = $"pack:{pack.Id}:{t}", EntryType = DictionaryEntryType.Term, Original = t,
                })
                .ToList();

            if (newEntries.Count == 0)
            {
                return false;
            }

            entries.AddRange(newEntries);
            return true;
        });
    }

    public void DeactivatePack(string packId)
    {
        Commit(entries =>
        {
            var prefix = $"pack:{packId}:";
            return entries.RemoveAll(e => e.Id.StartsWith(prefix, StringComparison.Ordinal)) > 0;
        });
    }

    public void ApplyIndustryPreset(string presetId)
    {
        var preset = IndustryPreset.All.FirstOrDefault(p =>
            string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase)
        );
        if (preset?.TermPackId is not { } packId)
        {
            return;
        }

        var pack = TermPack.FindById(packId);
        if (pack is not null)
        {
            ActivatePack(pack);
        }
    }

    private void IncrementUsageCounts(Dictionary<string, int> deltas)
    {
        try
        {
            var updated = Commit(
                entries =>
                {
                    var now = DateTime.UtcNow;
                    var changed = false;
                    foreach (var (id, delta) in deltas)
                    {
                        if (delta <= 0)
                        {
                            continue;
                        }

                        var idx = entries.FindIndex(e => e.Id == id);
                        if (idx < 0)
                        {
                            continue;
                        }

                        entries[idx] = entries[idx] with
                        {
                            UsageCount = entries[idx].UsageCount + delta,
                            TimesApplied = entries[idx].TimesApplied + delta,
                            LastUsedAt = now,
                        };
                        changed = true;
                    }

                    return changed;
                },
                raiseEvent: false
            );
            if (updated)
                UsageChanged?.Invoke();
        }
        catch (Exception ex)
        {
            // Usage tracking is best-effort — the corrected text is already produced.
            // The store publishes only after commit, so failure retains prior counters.
            Trace.WriteLine(
                $"[DictionaryService] Could not persist usage counts for {deltas.Count} entries: {ex.Message}"
            );
        }
    }

    private bool Commit(
        Func<List<DictionaryEntry>, bool> update,
        bool raiseEvent = true
    )
    {
        var changed = false;
        try
        {
            _store.Update(
                current =>
                {
                    var next = current.ToList();
                    changed = update(next);
                    return changed ? [.. next] : current;
                }
            );
        }
        catch (AtomicFileWriteIndeterminateCommitException ex)
            when (changed && raiseEvent && ex.PublishedPath == _store.FilePath)
        {
            // The edit is published and reloaded; only its durability is unknown.
            _suspendedPatterns.Clear();
            throw;
        }

        if (changed && raiseEvent)
        {
            OnEntriesChanged();
        }

        return changed;
    }

    private void OnEntriesChanged()
    {
        _suspendedPatterns.Clear();
        EntriesChanged?.Invoke();
    }

    private sealed class CorrectionTooLongException : Exception;

    private static List<string> NormalizeTerms(IEnumerable<string> terms)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<string>();

        // ReSharper disable once LoopCanBeConvertedToQuery
        foreach (var rawTerm in terms)
        {
            var term = rawTerm.Trim();
            if (term.Length == 0)
            {
                continue;
            }

            if (seen.Add(TermKey(term)))
            {
                normalized.Add(term);
            }
        }

        return normalized;
    }

    private static string TermKey(string term)
    {
        return term.Trim().ToUpperInvariant();
    }
}
