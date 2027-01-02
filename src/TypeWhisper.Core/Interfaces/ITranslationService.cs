using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Interfaces;

/// <summary>
///     Translates transcribed text between languages, downloading and loading the
///     required model on demand (or delegating to a configured LLM provider).
/// </summary>
public interface ITranslationService
{
    /// <summary>
    ///     True when translating to <paramref name="targetLang" /> works only from a known language:
    ///     no default LLM is set, no LLM provider is available, and the target does not require one.
    /// </summary>
    bool NeedsSourceLanguage(string targetLang);

    /// <summary>
    ///     Throws what <see cref="TranslateAsync" /> would when it is already certain to fail.
    ///     A null <paramref name="sourceLang" /> means not known yet, so only the default LLM is checked.
    /// </summary>
    void EnsureCanTranslate(string? sourceLang, string targetLang);

    /// <summary>
    ///     Translates <paramref name="text" /> from <paramref name="sourceLang" /> to
    ///     <paramref name="targetLang" />. Returns the input unchanged when the languages
    ///     match or the text is blank. When the configured provider is an LLM (cloud or
    ///     local), the call is recorded to <paramref name="capture" /> so the history
    ///     Inspect panel can show what left the machine.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     The default LLM is set but cannot serve a request, or the LLM failed or answered with nothing.
    /// </exception>
    /// <exception cref="TypeWhisper.Core.Services.UnsupportedTranslationException">
    ///     No local model covers the languages and no LLM provider is available.
    /// </exception>
    /// <exception cref="TypeWhisper.Core.Services.UnusableTranslationException">
    ///     The local model gave no usable translation.
    /// </exception>
    Task<string> TranslateAsync(
        string text,
        string sourceLang,
        string targetLang,
        LlmCallCapture? capture = null,
        CancellationToken ct = default
    );

    /// <summary>
    ///     Translates each text independently with neighbouring context, preserving count
    ///     and order. Returns the input when the languages match. An entry is null when the
    ///     local model gave no usable translation for that text.
    /// </summary>
    /// <exception cref="TypeWhisper.Core.Services.SegmentTranslationMismatchException">
    ///     An LLM reply cannot be aligned with the input segments.
    /// </exception>
    Task<IReadOnlyList<string?>> TranslateSegmentsAsync(
        IReadOnlyList<string> texts,
        string sourceLang,
        string targetLang,
        LlmCallCapture? capture = null,
        CancellationToken ct = default
    );
}
