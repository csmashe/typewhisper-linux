// Public plugin-SDK surface. The per-item `disable once` directives below mark members
// ReSharper/Qodana cannot see used from this project (they are consumed by external plugins/
// the host). Per-item, not file-level, so a genuinely-unused member added later still surfaces.
namespace TypeWhisper.PluginSDK.Models;

/// <summary>
///     Context information passed to post-processing plugins.
/// </summary>
// ReSharper disable once UnusedType.Global
public sealed record PostProcessingContext
{
    /// <summary>Detected or configured source language (ISO code), or null.</summary>
    // ReSharper disable once UnusedMember.Global
    // ReSharper disable once UnusedAutoPropertyAccessor.Global
    // ReSharper disable once AutoPropertyCanBeMadeGetOnly.Global
    public string? SourceLanguage { get; init; }

    /// <summary>Display name of the active foreground application, or null.</summary>
    // ReSharper disable once UnusedMember.Global
    // ReSharper disable once UnusedAutoPropertyAccessor.Global
    // ReSharper disable once AutoPropertyCanBeMadeGetOnly.Global
    public string? ActiveAppName { get; init; }

    /// <summary>Process name of the active foreground application, or null.</summary>
    // ReSharper disable once UnusedMember.Global
    // ReSharper disable once UnusedAutoPropertyAccessor.Global
    // ReSharper disable once AutoPropertyCanBeMadeGetOnly.Global
    public string? ActiveAppProcessName { get; init; }

    /// <summary>Name of the active dictation profile, or null.</summary>
    // ReSharper disable once UnusedMember.Global
    // ReSharper disable once UnusedAutoPropertyAccessor.Global
    // ReSharper disable once AutoPropertyCanBeMadeGetOnly.Global
    public string? ProfileName { get; init; }

    /// <summary>Duration of the source audio in seconds.</summary>
    // ReSharper disable once UnusedMember.Global
    // ReSharper disable once UnusedAutoPropertyAccessor.Global
    // ReSharper disable once AutoPropertyCanBeMadeGetOnly.Global
    public double AudioDurationSeconds { get; init; }

    /// <summary>
    ///     Reports a short reason when part of the work failed but the returned text is usable; null when the
    ///     host doesn't listen. The host keeps the text, counts the step as failed and shows the reason to the
    ///     user, so keep it localized and free of dictated text. Call it before
    ///     <see cref="IPostProcessorPlugin.ProcessAsync" /> returns. A plugin that uses it needs a
    ///     <c>minHostVersion</c> of the first release that ships it, since older hosts lack it.
    /// </summary>
    // ReSharper disable once UnusedMember.Global
    // ReSharper disable once UnusedAutoPropertyAccessor.Global
    // ReSharper disable once AutoPropertyCanBeMadeGetOnly.Global
    public Action<string>? ReportFailure { get; init; }
}
