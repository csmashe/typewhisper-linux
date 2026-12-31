using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Plugins.Shared.Transcription;

namespace TypeWhisper.Plugin.AssemblyAi;

/// <summary>Reads the timed words of an async or Sync answer and groups them into subtitle cues.</summary>
internal static class AssemblyAiSubtitles
{
    internal static (List<PluginTranscriptionSegment> Cues, List<VocabularyTokenTiming> Timings) Build(JsonElement root) =>
        WordCues.Build(ReadWords(root), AssemblyAiPlugin.OptionalString(root, "text") ?? "");

    private static List<WordCues.Word> ReadWords(JsonElement root)
    {
        var result = new List<WordCues.Word>();
        if (!root.TryGetProperty("words", out var words) || words.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var word in words.EnumerateArray())
        {
            // AssemblyAI times words in milliseconds.
            if (AssemblyAiPlugin.OptionalString(word, "text")?.Trim() is { Length: > 0 } text)
                result.Add(new WordCues.Word(text, AssemblyAiPlugin.Number(word, "start"), AssemblyAiPlugin.Number(word, "end")));
        }

        return result;
    }
}
