using TypeWhisper.Core.Services;

namespace TypeWhisper.Core.Models;

/// <summary>Evidence from one final dictionary pass, held only for the insertion it produced.</summary>
public sealed class DictionaryCorrectionTrace
{
    // A null source marks a protected or ambiguous output. It must not acquire
    // a second rule in the opposite direction.
    private readonly Dictionary<string, DictionaryEntry?> _sources = new(StringComparer.OrdinalIgnoreCase);
    private string? _output;
    private bool _complexRewrite;

    internal void Record(DictionaryEntry entry, string replacement, int count, string output)
    {
        // A regex or phrase can consume one occurrence and leave another at
        // a different position. The surviving token alone cannot prove ownership.
        var singleToken = DictionaryService.IsSafeAutomaticallyLearnedToken(replacement);
        if (entry.IsRegex || !singleToken || !DictionaryService.IsSafeAutomaticallyLearnedToken(entry.Original))
            _complexRewrite = true;
        if (!singleToken)
            return;

        // A chained rule or a shared output does not prove which word was edited.
        // Check uniqueness now as well as at insertion. A later case-sensitive
        // rule can consume our match and leave an unrelated spelling behind.
        var unique = count == 1 && !_sources.ContainsKey(replacement)
            && !_sources.ContainsKey(entry.Original) && IsUnique(output, replacement);
        _sources[replacement] = unique && entry is
            { Source: DictionaryEntrySource.AutoLearned, IsRegex: false, ExpandEscapes: false }
            ? entry : null;
    }

    private static bool IsUnique(string text, string token)
    {
        var first = text.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        return first >= 0 && first == text.LastIndexOf(token, StringComparison.OrdinalIgnoreCase);
    }

    internal void Complete(string text) => _output = text;

    /// <summary>Bind the evidence to the actual delivered text, allowing only the insertion pad.</summary>
    public void ConfirmInsertion(string text)
    {
        if (_output is null)
            return;

        var sameOutput = text.TrimEnd().Equals(_output.TrimEnd(), StringComparison.Ordinal);
        foreach (var token in _sources.Keys.Where(token => _complexRewrite || !sameOutput || !IsUnique(text, token)))
            _sources[token] = null;
        _output = null;
    }

    internal bool TryGetSource(string token, out DictionaryEntry? source)
    {
        var known = _sources.TryGetValue(token, out source);
        if (_output is not null)
            source = null;
        return known;
    }
}
