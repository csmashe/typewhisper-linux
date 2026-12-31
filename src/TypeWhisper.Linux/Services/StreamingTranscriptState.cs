namespace TypeWhisper.Linux.Services;

/// <summary>
///     Accumulates and stabilizes partial transcription results during a live
///     dictation session. Each call to <see cref="StartSession" /> bumps a
///     version counter so in-flight writers from the previous session can
///     detect the staleness and discard their results without corrupting the
///     next session's text.
/// </summary>
internal sealed class StreamingTranscriptState
{
    // Keep corrector work outside this lock: correctors can take their own locks and do
    // non-trivial list/regex work, so a full-method lock would make StartSession and
    // StopSession wait behind them and introduce nested-lock ordering. Instead, snapshot
    // under this lock and compare-and-commit under it after correction/stabilization.
    private readonly Lock _lock = new();
    private string _confirmedText = "";
    private string _lastDisplayedText = "";
    private int _sessionVersion;
    // Bumped on every _confirmedText commit. A value compare cannot tell "nobody committed" from
    // "someone committed and stabilization landed back on the same string" — the ABA that would
    // let a stale poll overwrite a newer result.
    private int _commitRevision;

    public int StartSession()
    {
        lock (_lock)
        {
            _sessionVersion++;
            _confirmedText = "";
            _lastDisplayedText = "";
            return _sessionVersion;
        }
    }

    public string StopSession()
    {
        lock (_lock)
        {
            var finalText = !string.IsNullOrWhiteSpace(_lastDisplayedText)
                ? _lastDisplayedText
                : _confirmedText;
            _sessionVersion++;
            _confirmedText = "";
            _lastDisplayedText = "";
            return finalText;
        }
    }

    public bool TryApplyPolling(
        int sessionVersion,
        string rawText,
        Func<string, string> corrector,
        out string displayText
    )
    {
        displayText = "";
        string confirmedSnapshot;
        int revisionSnapshot;
        lock (_lock)
        {
            if (sessionVersion != _sessionVersion)
            {
                return false;
            }

            confirmedSnapshot = _confirmedText;
            revisionSnapshot = _commitRevision;
        }

        var text = rawText.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        // Deliberately outside the lock; see the trade-off note on _lock.
        text = corrector(text);
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var stable = StabilizeText(confirmedSnapshot, text);

        lock (_lock)
        {
            // A version check alone cannot detect another poll committing within this same
            // session; the revision compare discards this stale result instead of clobbering it.
            if (sessionVersion != _sessionVersion || _commitRevision != revisionSnapshot)
            {
                return false;
            }

            _commitRevision++;
            _confirmedText = stable;
            _lastDisplayedText = stable;
            displayText = stable;
            return true;
        }
    }

    /// <summary>
    ///     Picks the live text to show. Every source sends its complete current hypothesis, so
    ///     newText replaces the shown text, except when it is empty or only a shorter version of
    ///     the shown text: keeping that one avoids flicker.
    /// </summary>
    internal static string StabilizeText(string confirmed, string newText)
    {
        newText = newText.Trim();
        return confirmed.StartsWith(newText, StringComparison.Ordinal) ? confirmed : newText;
    }
}
