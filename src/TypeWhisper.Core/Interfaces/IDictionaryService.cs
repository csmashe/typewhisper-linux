using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.AppImport;

namespace TypeWhisper.Core.Interfaces;

/// <summary>
///     Stores the user's dictionary — spoken-form term boosts and find/replace
///     corrections — and applies them to transcribed text. Backed by a single
///     production implementation; consumers depend on this contract so the store
///     can be faked in tests.
/// </summary>
public interface IDictionaryService
{
    IReadOnlyList<DictionaryEntry> Entries { get; }

    /// <summary>Why earlier entries are missing from <see cref="Entries" />, or <c>null</c> when nothing is known to be missing.</summary>
    DictionaryFileProblem? FileProblem => null;

    /// <summary>Reads the entries and reports whether the read succeeded; an unreadable store yields none.</summary>
    /// <returns><c>false</c> when the store was unreadable or reset after corruption, not merely empty.</returns>
    bool TryGetEntries(out IReadOnlyList<DictionaryEntry> entries)
    {
        entries = Entries;
        return true;
    }

    void AddEntry(DictionaryEntry entry);
    // ReSharper disable once UnusedMemberInSuper.Global
    void AddEntries(IEnumerable<DictionaryEntry> entries);
    /// <summary>Adds a reviewed import's terms in one write, or nothing when the dictionary changed since the review.</summary>
    DictionaryImportCommitResult CommitReviewedImport(DictionaryImportReview review);

    void UpdateEntry(DictionaryEntry entry);
    void DeleteEntry(string id);
    // ReSharper disable once UnusedMemberInSuper.Global
    void DeleteEntries(IEnumerable<string> ids);

    /// <summary>Applies the enabled corrections to <paramref name="text" /> and returns the rewritten text.</summary>
    string ApplyCorrections(string text);

    /// <summary>Records only the rules actually applied during this insertion.</summary>
    string ApplyCorrections(string text, DictionaryCorrectionTrace trace) => ApplyCorrections(text);

    /// <summary>
    ///     Like <see cref="ApplyCorrections(string)" /> but never records usage counts or persists
    ///     to disk. For the live dictation preview, which can run many times per second on
    ///     text that may still change or never be inserted (audit §2 M3).
    /// </summary>
    string PreviewCorrections(string text);

    /// <summary>Like <see cref="PreviewCorrections(string)" />, and records the rules it applied.</summary>
    string PreviewCorrections(string text, DictionaryCorrectionTrace trace) => PreviewCorrections(text);

    /// <summary>
    ///     Like <see cref="PreviewCorrections(string)" /> for the segments of one transcription, which share
    ///     one time budget. A rule that times out is skipped for the remaining segments.
    /// </summary>
    IReadOnlyList<string> PreviewSegmentCorrections(IReadOnlyList<string> segments);

    /// <summary>Comma-separated enabled terms for seeding an STT/LLM prompt, or <c>null</c> when there are none.</summary>
    // ReSharper disable once UnusedMemberInSuper.Global -- callers hold the concrete service today; kept so every implementer honors the prompt-seeding contract.
    string? GetTermsForPrompt();

    /// <summary>Original strings of all enabled term entries (corrections excluded).</summary>
    IReadOnlyList<string> GetEnabledTerms()
    {
        return Entries
            .Where(e => e is { IsEnabled: true, EntryType: DictionaryEntryType.Term })
            .Select(e => e.Original)
            .ToList();
    }

    /// <summary>
    ///     Replaces the enabled term set. When <paramref name="replaceExisting" /> is <c>false</c>,
    ///     existing terms are kept and the new ones merged in.
    /// </summary>
    void SetTerms(IEnumerable<string> terms, bool replaceExisting);

    /// <summary>Removes every term entry, leaving corrections untouched.</summary>
    // ReSharper disable once UnusedMemberInSuper.Global
    void RemoveAllTerms();

    /// <summary>Removes a single term by its original string; returns <c>true</c> if a term was removed.</summary>
    bool DeleteTerm(string term);

    /// <summary>All correction (find/replace) entries.</summary>
    IReadOnlyList<DictionaryCorrection> GetCorrections();

    /// <summary>Adds or updates a correction keyed by <paramref name="original" />, returning the stored entry.</summary>
    DictionaryCorrection UpsertCorrection(string original, string replacement, bool caseSensitive);

    /// <summary>Removes a correction by its original string; returns <c>true</c> if one was removed.</summary>
    bool DeleteCorrection(string original);

    /// <summary>Records a user-confirmed correction so the same mistake is auto-fixed next time.</summary>
    void LearnCorrection(string original, string replacement);

    /// <summary>
    ///     Silently learns a batch of corrections. New, safe originals are added; an existing
    ///     entry is only ever updated when its id is listed in <paramref name="replaceableEntryIds" />
    ///     (session-created entries the caller is self-healing) — every other existing entry is left
    ///     untouched regardless of source. Returns the entries added or updated so they can be undone.
    /// </summary>
    IReadOnlyList<LearnedDictionaryCorrection> LearnCorrections(
        IEnumerable<CorrectionSuggestion> suggestions,
        IReadOnlySet<string>? replaceableEntryIds = null
    );

    /// <summary>Revises only proven automatic rules that still match their observed versions.</summary>
    IReadOnlyList<LearnedDictionaryCorrection> LearnObservedCorrections(
        IEnumerable<CorrectionSuggestion> suggestions,
        DictionaryCorrectionTrace? trace,
        IReadOnlyDictionary<string, LearnedDictionaryCorrection> previous
    ) => LearnCorrections(suggestions);

    /// <summary>Reverses a learned batch without changing subsequent edits.</summary>
    void UndoLearnedCorrections(IEnumerable<LearnedDictionaryCorrection> learnedCorrections);

    /// <summary>
    ///     Saves reviewed aliases as corrections to <paramref name="term" /> (and the term itself when
    ///     missing) in one write, or writes nothing. See <see cref="DictionaryAliasSuggestions.PlanSave" />.
    /// </summary>
    DictionaryAliasSavePlan SaveSuggestedAliases(string term, IReadOnlyList<string> aliases)
    {
        if (!TryGetEntries(out var entries))
        {
            return new DictionaryAliasSavePlan(DictionaryAliasSaveStatus.StoreUnavailable, null, []);
        }

        var plan = DictionaryAliasSuggestions.PlanSave(entries, term, aliases);
        if (plan.Status == DictionaryAliasSaveStatus.Saved)
        {
            AddEntries(plan.Additions);
        }

        return plan;
    }

    /// <summary>Adds the term pack's entries; idempotent, so re-activating an active pack is a no-op.</summary>
    void ActivatePack(TermPack pack);

    /// <summary>Removes all entries that belong to the given term pack.</summary>
    void DeactivatePack(string packId);

    /// <summary>Activates the term pack mapped to an industry preset; a no-op when the preset or its pack is unknown.</summary>
    void ApplyIndustryPreset(string presetId);

    /// <summary>Serializes all entries to CSV.</summary>
    string ExportToCsv();

    /// <summary>Imports a dictionary CSV and reports skipped rows and file errors.</summary>
    DictionaryCsvImportResult ImportCsv(string csv);

    /// <summary>Imports entries from CSV, returning the number of rows added or updated.</summary>
    int ImportFromCsv(string csv);

    event Action? EntriesChanged;

    /// <summary>Correction usage changed without an edit to the rules or vocabulary.</summary>
    event Action? UsageChanged;
}
