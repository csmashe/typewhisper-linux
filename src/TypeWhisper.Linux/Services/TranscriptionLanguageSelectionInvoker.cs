using System.Diagnostics;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     The host's single compatibility boundary between typed language selection and
///     the nullable-string transcription ABI retained for binary plugin compatibility.
/// </summary>
internal static class TranscriptionLanguageSelectionInvoker
{
    // ReSharper disable once ConvertToExtensionBlock -- the repo has no extension blocks yet; classic `this`-parameter extension methods keep this file consistent with the rest of the codebase.
    public static Task<PluginTranscriptionResult> TranscribeAsync(
        this ITranscriptionEngineRole role,
        byte[] wavAudio,
        LanguageSelection languageSelection,
        bool translate,
        string? prompt,
        CancellationToken ct
    )
    {
        var language = role.ToLegacyLanguage(languageSelection);
        return role.SendBatchAsync(
            wavAudio,
            (wav, token) => role.TranscribeAsync(wav, language, translate, prompt, token),
            ct
        );
    }

    // The hints overloads below hand a plugin every usable hint when there is more than one and
    // otherwise make exactly the single-language call the plugin has always received.
    public static Task<PluginTranscriptionResult> TranscribeAsync(
        this ITranscriptionEngineRole role,
        byte[] wavAudio,
        LanguageSelection languageSelection,
        IReadOnlyList<string> languageHints,
        bool translate,
        string? prompt,
        CancellationToken ct
    )
    {
        (languageSelection, languageHints) = role.ResolveEngineLanguage(languageSelection, languageHints);
        var hints = role.ToLanguageHints(languageSelection, languageHints);
        return UseSingleLanguageCall(languageSelection, hints)
            ? role.SendBatchAsync(
                wavAudio,
                (wav, token) => role.TranscribeAsync(wav, hints.Count == 0 ? null : hints[0], translate, prompt, token),
                ct
            )
            : role.SendBatchAsync(
                wavAudio,
                (wav, token) => role.TranscribeWithLanguageHintsAsync(wav, hints, translate, prompt, token),
                ct
            );
    }

    // Where the engine allows it, batch uploads are retried after transient failures and split when
    // rejected as too large; every chunk keeps the language arguments and full prompt.
    // ReSharper disable once ConvertToExtensionBlock -- see the note on the first method above.
    private static async Task<PluginTranscriptionResult> SendBatchAsync(
        this ITranscriptionEngineRole role,
        byte[] wavAudio,
        Func<byte[], CancellationToken, Task<PluginTranscriptionResult>> send,
        CancellationToken ct
    )
    {
        var upload = role.SupportsHostRetry
            ? (wav, token) => TranscriptionRequestRetry.Default.RunAsync(
                role.ProviderId,
                wav.Length,
                attempt => send(wav, attempt),
                token
            )
            : send;
        var result = await (role.SupportsHostSplitting
            ? TranscriptionUploadSplitter.TranscribeAsync(wavAudio, upload, ct)
            : upload(wavAudio, ct)).ConfigureAwait(false);

        // Some providers return only text. Count PCM frames, excluding any extra WAV chunks.
        return result.DurationSeconds == 0 && TranscriptionUploadSplitter.Pcm16Wav.TryParse(wavAudio, out var audio)
            ? result with { DurationSeconds = audio.FrameCount / (double)audio.SampleRate }
            : result;
    }

    public static Task<PluginTranscriptionResult> TranscribeStreamingAsync(
        this ITranscriptionEngineRole role,
        byte[] wavAudio,
        LanguageSelection languageSelection,
        IReadOnlyList<string> languageHints,
        bool translate,
        string? prompt,
        Func<string, bool> onProgress,
        CancellationToken ct
    )
    {
        (languageSelection, languageHints) = role.ResolveEngineLanguage(languageSelection, languageHints);
        var hints = role.ToLanguageHints(languageSelection, languageHints);
        return UseSingleLanguageCall(languageSelection, hints)
            ? role.TranscribeStreamingAsync(
                wavAudio,
                hints.Count == 0 ? null : hints[0],
                translate,
                prompt,
                onProgress,
                ct
            )
            : role.TranscribeStreamingWithLanguageHintsAsync(wavAudio, hints, translate, prompt, onProgress, ct);
    }

    // Only the hints-and-prompt call carries a prompt, so a session with one takes it even for a
    // single explicit language; without a prompt the session opens exactly as before.
    public static Task<IStreamingSession> StartStreamingAsync(
        this ITranscriptionEngineRole role,
        LanguageSelection languageSelection,
        IReadOnlyList<string> languageHints,
        string? prompt,
        CancellationToken ct
    )
    {
        (languageSelection, languageHints) = role.ResolveEngineLanguage(languageSelection, languageHints);
        var hints = role.ToLanguageHints(languageSelection, languageHints);
        if (prompt is not null)
        {
            return role.StartStreamingWithLanguageHintsAndPromptAsync(hints, prompt, ct);
        }

        return UseSingleLanguageCall(languageSelection, hints)
            ? role.StartStreamingAsync(hints.Count == 0 ? null : hints[0], ct)
            : role.StartStreamingWithLanguageHintsAsync(hints, ct);
    }

    /// <summary>
    ///     Whether the hints overloads give the engine several languages to choose from. False when
    ///     it takes only one, or when unsupported hints and variants such as en-US leave just one.
    /// </summary>
    // ReSharper disable once ConvertToExtensionBlock -- see the note on the first method above.
    public static bool SendsSeveralLanguages(
        this ITranscriptionEngineRole role,
        LanguageSelection languageSelection,
        IReadOnlyList<string> languageHints
    )
    {
        if (!role.SupportsLanguageHints)
        {
            return false;
        }

        (_, languageHints) = role.ResolveEngineLanguage(languageSelection, languageHints);
        return role.HasSeveralLanguages(languageHints);
    }

    /// <summary>Whether the engine supports more than one of the languages, counting variants such as en-US once.</summary>
    // ReSharper disable once ConvertToExtensionBlock -- see the note on the first method above.
    public static bool HasSeveralLanguages(this ITranscriptionEngineRole role, IEnumerable<string?> languages) =>
        languages.OfType<string>().Select(role.ResolveHint).OfType<string>()
            .Select(TranslationLanguageCode.ToBase).Distinct().Count() > 1;

    // An advisory hint under automatic detection must reach the engine as a hint, never as the
    // single-language argument, which would force it.
    private static bool UseSingleLanguageCall(LanguageSelection languageSelection, List<string> hints) =>
        hints.Count == 0 || (hints.Count == 1 && !languageSelection.IsAutomatic);

    // ReSharper disable once ConvertToExtensionBlock -- see the note on the first method above.
    private static List<string> ToLanguageHints(
        this ITranscriptionEngineRole role,
        LanguageSelection languageSelection,
        IReadOnlyList<string> languageHints
    )
    {
        var primary = role.ToLegacyLanguage(languageSelection);
        // Advisory hints under automatic detection only go to engines that take them as hints.
        if (primary is null && !role.SupportsLanguageHints)
        {
            return [];
        }

        var hints = primary is null ? [] : new List<string> { primary };
        // Only the primary is a hard requirement (validated above); extras are best-effort, so an
        // unparsable, duplicate or unsupported extra is dropped rather than failing the run.
        foreach (var hint in languageHints)
        {
            var resolved = role.ResolveHint(hint);
            if (resolved is not null && !hints.Contains(resolved, StringComparer.OrdinalIgnoreCase))
            {
                hints.Add(resolved);
            }
        }

        return hints;
    }

    // ReSharper disable once ConvertToExtensionBlock -- see the note on the first method above.
    private static string? ResolveHint(this ITranscriptionEngineRole role, string hint) =>
        LanguageSelection.TryParse(hint, out var selection) && !selection.IsAutomatic
            ? ResolveSupportedTag(role.SupportedLanguages, selection.LanguageTag!)
            : null;

    /// <summary>
    ///     The selection the engine actually runs with: a model that can only auto-detect
    ///     (Parakeet TDT v3, Cloudflare ASR) cannot be told a language but detects the saved
    ///     one anyway, so an explicit selection degrades to automatic instead of failing every
    ///     run after a model switch.
    /// </summary>
    // ReSharper disable once ConvertToExtensionBlock -- see the note on the first method above.
    public static LanguageSelection ResolveEffectiveSelection(
        this ITranscriptionEngineRole role,
        LanguageSelection languageSelection
    )
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(languageSelection);

        if (
            languageSelection.IsAutomatic
            || role is not ITranscriptionLanguageSelectionCapabilities
            {
                ExplicitSelectionSupport: LanguageSelectionSupport.Unsupported,
                AutomaticDetectionSupport: not LanguageSelectionSupport.Unsupported,
            }
        )
        {
            return languageSelection;
        }

        Trace.WriteLine(
            $"[LanguageSelection] Provider '{role.ProviderId}' model "
                + $"'{role.SelectedModelId ?? "<unknown>"}' only auto-detects; "
                + $"ignoring the explicit selection '{languageSelection.LanguageTag}'."
        );
        return LanguageSelection.Automatic;
    }

    /// <summary>
    ///     The selection and hints text processing uses. A model that detects the language and
    ///     lists none (Parakeet) keeps an explicit choice for spoken commands and number words,
    ///     while its engine calls still run automatic (<see cref="ResolveEngineLanguage" />).
    ///     Any other model that ignores the choice drops it, as under a saved Auto.
    /// </summary>
    // ReSharper disable once ConvertToExtensionBlock -- see the note on the first method above.
    public static (LanguageSelection Selection, IReadOnlyList<string> Hints) ResolveEffectiveLanguage(
        this ITranscriptionEngineRole role,
        LanguageSelection languageSelection,
        IReadOnlyList<string> languageHints
    )
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(languageSelection);
        ArgumentNullException.ThrowIfNull(languageHints);

        return KeepsTextLanguage(role)
            ? (languageSelection, languageHints)
            : role.ResolveEngineLanguage(languageSelection, languageHints);
    }

    /// <summary>Whether a model that ignores an explicit language still takes it for text processing.</summary>
    // A null list (older plugin builds, loose mocks) means "any language", like the SDK's empty default.
    internal static bool KeepsTextLanguage(ITranscriptionEngineRole role) =>
        role is ITranscriptionLanguageSelectionCapabilities
        {
            ExplicitSelectionSupport: LanguageSelectionSupport.Unsupported,
            AutomaticDetectionSupport: not LanguageSelectionSupport.Unsupported,
        }
        && role.SupportedLanguages is not { Count: > 0 };

    /// <summary>
    ///     <see cref="ResolveEffectiveSelection" /> with its hint list: when the selection
    ///     degrades to automatic, the ignored tag leaves the hints too.
    /// </summary>
    // ReSharper disable once ConvertToExtensionBlock -- see the note on the first method above.
    private static (LanguageSelection Selection, IReadOnlyList<string> Hints) ResolveEngineLanguage(
        this ITranscriptionEngineRole role,
        LanguageSelection languageSelection,
        IReadOnlyList<string> languageHints
    )
    {
        var effective = role.ResolveEffectiveSelection(languageSelection);
        if (ReferenceEquals(effective, languageSelection))
        {
            return (languageSelection, languageHints);
        }

        var hints = languageHints
            .Where(hint =>
                !LanguageSelection.TryParse(hint, out var parsed)
                || !string.Equals(parsed.LanguageTag, languageSelection.LanguageTag, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return (effective, hints);
    }

    internal static string? ToLegacyLanguage(
        this ITranscriptionEngineRole role,
        LanguageSelection languageSelection
    )
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(languageSelection);

        languageSelection = role.ResolveEffectiveSelection(languageSelection);
        var capabilities = role as ITranscriptionLanguageSelectionCapabilities;
        var support = languageSelection.IsAutomatic
            ? capabilities?.AutomaticDetectionSupport ?? LanguageSelectionSupport.Unknown
            : capabilities?.ExplicitSelectionSupport ?? LanguageSelectionSupport.Unknown;

        // ReSharper disable once ConvertIfStatementToSwitchStatement -- only the two actionable support values are handled; a switch would need its own missing-enum-cases suppression.
        if (support == LanguageSelectionSupport.Unsupported)
        {
            throw new LanguageSelectionNotSupportedException(
                role.ProviderId,
                role.SelectedModelId,
                languageSelection
            );
        }

        if (support == LanguageSelectionSupport.Unknown)
        {
            Trace.WriteLine(
                $"[LanguageSelection] Provider '{role.ProviderId}' model "
                    + $"'{role.SelectedModelId ?? "<unknown>"}' did not advertise "
                    + $"{(languageSelection.IsAutomatic ? "automatic-detection" : "explicit-selection")} support; preserving the legacy ABI behavior."
            );
        }

        if (languageSelection.IsAutomatic)
        {
            return null;
        }

        var resolved = ResolveSupportedTag(role.SupportedLanguages, languageSelection.LanguageTag!);
        if (resolved is null)
        {
            throw new TranscriptionLanguageNotSupportedException(
                role.ProviderId,
                role.SelectedModelId,
                languageSelection,
                // ReSharper disable once NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract -- older plugin builds and loose mocks return null despite the annotation.
                role.SupportedLanguages ?? []
            );
        }

        return resolved;
    }

    /// <summary>Providers that only list base codes get the base; any regional variant keeps the list strict.</summary>
    // A null list (older plugin builds, loose mocks) means "any language", like the SDK's empty default.
    internal static string? ResolveSupportedTag(IReadOnlyList<string>? supportedLanguages, string languageTag)
    {
        if (supportedLanguages is not { Count: > 0 }
            || supportedLanguages.Contains(languageTag, StringComparer.OrdinalIgnoreCase))
        {
            return languageTag;
        }

        var separator = languageTag.IndexOf('-');
        if (separator < 0)
        {
            return null;
        }

        var baseTag = languageTag[..separator];
        return supportedLanguages.Contains(baseTag, StringComparer.OrdinalIgnoreCase)
            && !supportedLanguages.Any(tag => tag.Contains('-'))
                ? baseTag
                : null;
    }
}

internal sealed class TranscriptionLanguageNotSupportedException : NotSupportedException
{
    public TranscriptionLanguageNotSupportedException(
        string providerId,
        string? modelId,
        LanguageSelection selection,
        IReadOnlyList<string> supportedLanguages
    )
        : base(
            $"Transcription provider '{providerId}' model '{modelId ?? "<unknown>"}' "
                + $"does not support language '{selection.LanguageTag}'. Supported languages: "
                + $"{string.Join(", ", supportedLanguages)}."
        )
    {
        ProviderId = providerId;
        ModelId = modelId;
        Selection = selection;
        SupportedLanguages = [.. supportedLanguages];
    }

    public string ProviderId { get; }
    public string? ModelId { get; }
    public LanguageSelection Selection { get; }
    public IReadOnlyList<string> SupportedLanguages { get; }
}

internal static class LanguageSelectionResolver
{
    /// <summary>Ordered hints for a run: the profile's view of the global hints, or the global hints alone.</summary>
    public static IReadOnlyList<string> ResolveHints(Profile? profile, AppSettings settings) =>
        profile?.GetLanguageHints(settings.GetLanguageHints()) ?? settings.GetLanguageHints();

    /// <summary>The primary selection for an ordered hint list: its first entry, or automatic when empty.</summary>
    public static LanguageSelection ResolvePrimary(IReadOnlyList<string> languageHints) =>
        Resolve(languageHints.Count == 0 ? null : languageHints[0]);

    /// <summary>
    ///     Resolves raw values in precedence order. Blank values mean "no override";
    ///     if every value is blank, automatic selection is used.
    /// </summary>
    public static LanguageSelection Resolve(params string?[] values)
    {
        var rawValue = values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (rawValue is null)
        {
            return LanguageSelection.Automatic;
        }

        return LanguageSelection.TryParse(rawValue, out var selection)
            ? selection
            : throw new InvalidLanguageSelectionException(rawValue);
    }

    /// <summary>
    ///     <see cref="Resolve" /> for bookkeeping paths that must not fail on an
    ///     unparsable value; an invalid value degrades to automatic selection.
    /// </summary>
    public static LanguageSelection ResolveOrAutomatic(params string?[] values)
    {
        try
        {
            return Resolve(values);
        }
        catch (InvalidLanguageSelectionException)
        {
            return LanguageSelection.Automatic;
        }
    }
}

internal sealed class InvalidLanguageSelectionException(string rawValue)
    : FormatException($"Invalid transcription language selection '{rawValue.Trim()}'. Use 'auto' or a valid BCP-47 tag.")
{
    public string RawValue { get; } = rawValue;
}

internal static class LanguageSelectionUiMessage
{
    private const int MaxListedLanguages = 12;

    public static string From(Exception exception) =>
        exception switch
        {
            InvalidLanguageSelectionException invalid =>
                Loc.Instance.GetString(
                    "LanguageSelection.Invalid",
                    invalid.RawValue.Trim()
                ),
            LanguageSelectionNotSupportedException { Selection.IsAutomatic: true } unsupported =>
                Loc.Instance.GetString(
                    "LanguageSelection.AutomaticNotSupported",
                    unsupported.ProviderId
                ),
            LanguageSelectionNotSupportedException unsupported =>
                Loc.Instance.GetString(
                    "LanguageSelection.ExplicitNotSupported",
                    unsupported.ProviderId
                ),
            TranscriptionLanguageNotSupportedException unsupported =>
                Loc.Instance.GetString(
                    "LanguageSelection.LanguageNotSupported",
                    unsupported.ProviderId,
                    unsupported.Selection.LanguageTag ?? string.Empty,
                    FormatSupportedLanguages(unsupported.SupportedLanguages)
                ),
            _ => exception.Message,
        };

    private static string FormatSupportedLanguages(IReadOnlyList<string> languages)
    {
        var listed = string.Join(", ", languages.Take(MaxListedLanguages));
        return languages.Count > MaxListedLanguages ? listed + ", …" : listed;
    }
}
