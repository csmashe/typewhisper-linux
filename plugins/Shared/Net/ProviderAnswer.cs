using System.Text.Json;
using System.Text.RegularExpressions;
using TypeWhisper.PluginSDK;

// File-linked so older hosts need no new SDK types.
// ReSharper disable once CheckNamespace
namespace TypeWhisper.Plugins.Shared.Net;

/// <summary>Reads what a provider answered without passing on raw JSON, HTML or request content.</summary>
internal static class ProviderAnswer
{
    private const int MaxSentenceLength = 250;

    /// <summary>The provider's own sentence from a JSON object, or null when there is none to show.</summary>
    /// <param name="body">The answer's body.</param>
    /// <param name="read">Picks the sentence from the root object.</param>
    /// <param name="sent">Keys, dictionary terms and other request values the provider may echo.</param>
    internal static string? Sentence(
        string body, Func<JsonElement, string?> read, IEnumerable<string>? sent = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? Clean(read(doc.RootElement), sent) : null;
        }
        // JsonElement throws InvalidOperationException for text that is not valid Unicode.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static string? Clean(string? sentence, IEnumerable<string>? sent = null)
    {
        if (string.IsNullOrWhiteSpace(sentence)
            || sentence.AsSpan().ContainsAny('{', '<')
            || sentence.Contains("request_id", StringComparison.OrdinalIgnoreCase))
            return null;

        // Longest first, so a term inside a longer one doesn't leave the rest of it readable.
        var values = (sent ?? [])
            .Select(static value => value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(static words => words.Length > 0)
            .OrderByDescending(static words => words.Sum(static word => word.Length))
            .Select(static words =>
            {
                var pattern = string.Join(@"\s+", words.Select(Regex.Escape));
                // Only a short term can be part of an ordinary word; a key is redacted wherever it stands.
                return pattern.Length >= 16 ? pattern : $"(?<![A-Za-z0-9]){pattern}(?![A-Za-z0-9])";
            })
            .ToList();
        if (values.Count > 0)
        {
            sentence = Regex.Replace(
                sentence,
                string.Join('|', values),
                "[redacted]",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        sentence = string.Join(' ', sentence.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (sentence.Length <= MaxSentenceLength)
            return sentence;

        var end = MaxSentenceLength - 1;
        return sentence[..(char.IsHighSurrogate(sentence[end - 1]) ? end - 1 : end)] + "…";
    }

    /// <summary>A string property, or null when it is missing, no string or not valid Unicode.</summary>
    internal static string? Text(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.String)
            return null;

        try
        {
            return property.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    internal static PluginRequestException Invalid(string provider) =>
        new($"{provider} returned an invalid or incomplete response.", PluginRequestFailureKind.OutputIncomplete);
}
