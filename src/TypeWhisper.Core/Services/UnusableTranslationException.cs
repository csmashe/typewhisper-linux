namespace TypeWhisper.Core.Services;

/// <summary>The local model ran but gave no usable translation. The source text is unaffected.</summary>
public sealed class UnusableTranslationException(string sourceLang, string targetLang)
    : InvalidOperationException(
        $"The local model could not translate this text from {sourceLang} to {targetLang}.");
