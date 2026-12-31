// ReSharper disable UnusedMember.Global
// ReSharper disable MemberCanBePrivate.Global
// ReSharper disable AutoPropertyCanBeMadeGetOnly.Global
// ReSharper disable PropertyCanBeMadeInitOnly.Global
// ReSharper disable UnusedAutoPropertyAccessor.Global
// Linked into TypeWhisper.UiTests, which wires the platform but only the integration tests set its options and read its recordings.
using TypeWhisper.Linux.Services;

namespace TypeWhisper.Integration.Tests.TestDoubles;

internal sealed class RecordingTextInsertionPlatform : ITextInsertionPlatform
{
    private readonly Lock _gate = new();
    private readonly List<string> _typed = [];
    private readonly List<string> _clipboardWrites = [];
    private readonly Queue<(bool Succeeds, bool DeliveredPartial)> _scriptedTyping = new();
    private readonly Queue<bool> _scriptedPaste = new();
    private string? _clipboard;
    private bool _lastTypingDeliveredPartialText;
    private int _pasteAttemptCount;
    private int _enterCount;
    private InsertionFailureReason _lastFailureReason = InsertionFailureReason.None;

    public bool IsClipboardSetAvailable => true;
    public int MaxDirectTypingLength { get; set; } = int.MaxValue;
    public bool IsPasteAvailable => true;
    public bool IsKdePlasma => false;
    public bool PrefersDirectTypingForUnknownTarget => true;
    // Exercise the real backend selection with an in-memory process runner and clipboard.
    internal ITextInsertionPlatform? TypingBackend { get; set; }
    public bool CanTypeNonAscii { get => TypingBackend?.CanTypeNonAscii ?? field; set; } = true;
    public bool HasAsciiOnlyTypingBackend => TypingBackend?.HasAsciiOnlyTypingBackend ?? !CanTypeNonAscii;

    public InsertionFailureReason LastFailureReason
    {
        get
        {
            lock (_gate)
            {
                return _lastFailureReason;
            }
        }
    }

    // Scripts the structural diagnosis the platform reports for failed paste/type attempts.
    internal void SetFailureReason(InsertionFailureReason reason)
    {
        lock (_gate)
        {
            _lastFailureReason = reason;
        }
    }

    public bool LastTypingDeliveredPartialText
    {
        get
        {
            lock (_gate)
            {
                return _lastTypingDeliveredPartialText;
            }
        }
    }

    internal IReadOnlyList<string> Typed
    {
        get
        {
            lock (_gate)
            {
                return _typed.ToArray();
            }
        }
    }

    internal IReadOnlyList<string> ClipboardWrites
    {
        get
        {
            lock (_gate)
            {
                return _clipboardWrites.ToArray();
            }
        }
    }

    internal string? Clipboard
    {
        get
        {
            lock (_gate)
            {
                return _clipboard;
            }
        }
    }

    internal int PasteAttemptCount
    {
        get
        {
            lock (_gate)
            {
                return _pasteAttemptCount;
            }
        }
    }

    internal int EnterCount
    {
        get
        {
            lock (_gate)
            {
                return _enterCount;
            }
        }
    }

    public Task<string?> TryGetClipboardTextAsync()
    {
        lock (_gate)
        {
            return Task.FromResult(_clipboard);
        }
    }

    // Invoked as text is staged on the clipboard, so tests can move focus just before the paste key.
    internal Action<string>? OnClipboardWrite { get; set; }

    internal Action? OnPasting { get; set; }

    internal bool ClipboardWritesFail { get; set; }

    public Task<bool> SetClipboardTextAsync(string text)
    {
        OnClipboardWrite?.Invoke(text);
        if (ClipboardWritesFail)
        {
            return Task.FromResult(false);
        }

        lock (_gate)
        {
            _clipboardWrites.Add(text);
            _clipboard = text;
        }

        return Task.FromResult(true);
    }

    internal int ClipboardContextReads { get; private set; }

    public Task<string?> TryGetClipboardTextAsync(int maxChars, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ClipboardContextReads++;
            return Task.FromResult(_clipboard is { } text && text.Length > maxChars ? text[..maxChars] : _clipboard);
        }
    }

    public Task<bool> ClipboardHasNonTextFormatsAsync()
    {
        return Task.FromResult(false);
    }

    public Task DelayAsync(TimeSpan delay)
    {
        return Task.CompletedTask;
    }

    public string? GetActiveWindowId()
    {
        return null;
    }

    public Task<bool> ActivateWindowAsync(string windowId)
    {
        return Task.FromResult(true);
    }

    public Task<bool> SendPasteAsync(bool useTerminalShortcut = false)
    {
        OnPasting?.Invoke();
        lock (_gate)
        {
            _pasteAttemptCount++;
            return Task.FromResult(_scriptedPaste.Count == 0 || _scriptedPaste.Dequeue());
        }
    }

    internal void EnqueuePasteOutcome(bool succeeds)
    {
        lock (_gate)
        {
            _scriptedPaste.Enqueue(succeeds);
        }
    }

    // Scripts the outcome of one upcoming TypeTextAsync call, in enqueue order. Calls past the
    // scripted ones (and every call when nothing is scripted) succeed and deliver nothing partial.
    internal void EnqueueTypingOutcome(bool succeeds, bool deliveredPartial)
    {
        lock (_gate)
        {
            _scriptedTyping.Enqueue((succeeds, deliveredPartial));
        }
    }

    // Invoked as text is typed, so tests can observe state while delivery is in progress.
    internal Action<string>? OnTyping { get; set; }

    // With CanTypeNonAscii false this models a ydotool-only chain, which unicode-only typing skips.
    public Task<bool> TypeTextAsync(string text, bool unicodeBackendsOnly)
    {
        if (TypingBackend is { } backend)
            return backend.TypeTextAsync(text, unicodeBackendsOnly);

        if (!unicodeBackendsOnly || CanTypeNonAscii)
        {
            return TypeTextAsync(text);
        }

        lock (_gate)
        {
            _lastFailureReason = InsertionFailureReason.NoWaylandTypingTool;
            _lastTypingDeliveredPartialText = false;
        }

        return Task.FromResult(false);
    }

    public Task<bool> TypeTextAsync(string text)
    {
        OnTyping?.Invoke(text);
        lock (_gate)
        {
            _typed.Add(text);
            var outcome = _scriptedTyping.Count > 0
                ? _scriptedTyping.Dequeue()
                : (Succeeds: true, DeliveredPartial: false);
            _lastTypingDeliveredPartialText = outcome.DeliveredPartial;
            return Task.FromResult(outcome.Succeeds);
        }
    }

    internal Action? OnCopy { get; set; }

    public Task<bool> SendCopyAsync(bool useTerminalShortcut)
    {
        OnCopy?.Invoke();
        return Task.FromResult(true);
    }

    public Task<bool> SendEnterAsync()
    {
        lock (_gate)
        {
            _enterCount++;
        }

        return Task.FromResult(true);
    }
}
