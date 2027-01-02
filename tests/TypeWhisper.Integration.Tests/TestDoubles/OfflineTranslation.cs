using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Plugins;

namespace TypeWhisper.Integration.Tests.TestDoubles;

/// <summary>The real service, except that a known language is translated without a local model.</summary>
internal sealed class OfflineTranslation(PluginManager plugins) : ITranslationService, IDisposable
{
    private readonly TranslationService _real = new(plugins);

    public bool NeedsSourceLanguage(string targetLang) => _real.NeedsSourceLanguage(targetLang);

    public void EnsureCanTranslate(string? sourceLang, string targetLang) =>
        _real.EnsureCanTranslate(sourceLang, targetLang);

    public Task<string> TranslateAsync(string text, string sourceLang, string targetLang,
        LlmCallCapture? capture = null, CancellationToken ct = default) =>
        sourceLang == "auto" || sourceLang == targetLang
            ? _real.TranslateAsync(text, sourceLang, targetLang, capture, ct)
            : Task.FromResult($"[{sourceLang}>{targetLang}] {text}");

    public Task<IReadOnlyList<string?>> TranslateSegmentsAsync(IReadOnlyList<string> texts, string sourceLang,
        string targetLang, LlmCallCapture? capture = null, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public void Dispose() => _real.Dispose();
}
