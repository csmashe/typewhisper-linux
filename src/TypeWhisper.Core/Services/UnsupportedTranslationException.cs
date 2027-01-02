namespace TypeWhisper.Core.Services;

/// <summary>Neither a local model nor an LLM provider can translate this language pair.</summary>
public sealed class UnsupportedTranslationException(string message) : InvalidOperationException(message);
