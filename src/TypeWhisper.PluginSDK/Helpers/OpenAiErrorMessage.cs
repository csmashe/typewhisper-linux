using System.Text.RegularExpressions;

namespace TypeWhisper.PluginSDK.Helpers;

// Also compiled into both Responses clients so they work with hosts shipping an older SDK.
internal static class OpenAiErrorMessage
{
    internal static string Redact(string message, HttpRequestMessage request, HttpClient? client = null)
    {
        var headers = client is null ? request.Headers : request.Headers.Concat(client.DefaultRequestHeaders);
        // ReSharper disable once LoopCanBeConvertedToQuery -- explicit loop kept; the Aggregate form reads worse for a rolling string rewrite.
        foreach (var header in headers)
        {
            if (!header.Key.Contains("key", StringComparison.OrdinalIgnoreCase)
                && !header.Key.Contains("token", StringComparison.OrdinalIgnoreCase)
                && !header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                continue;

            // ReSharper disable once LoopCanBeConvertedToQuery -- explicit loop kept; the Aggregate form reads worse for a rolling string rewrite.
            foreach (var value in header.Value)
            {
                var secret = value.Contains(' ') ? value[(value.IndexOf(' ') + 1)..] : value;
                if (!string.IsNullOrEmpty(secret))
                    message = Redact(message, secret);
            }
        }

        // ReSharper disable once InvertIf -- inverting would duplicate the return below; kept nested for clarity.
        if (request.RequestUri is { } uri)
        {
            // ReSharper disable once LoopCanBeConvertedToQuery -- explicit loop kept; the Aggregate form reads worse for a rolling string rewrite.
            foreach (var part in uri.Query.TrimStart('?').Split('&'))
            {
                var pair = part.Split('=', 2);
                if (pair.Length != 2
                    || (!pair[0].Contains("key", StringComparison.OrdinalIgnoreCase)
                        && !pair[0].Contains("token", StringComparison.OrdinalIgnoreCase)))
                    continue;

                var secret = Uri.UnescapeDataString(pair[1]);
                if (pair[1].Length > 0 && !string.Equals(pair[1], secret, StringComparison.Ordinal))
                    message = Redact(message, pair[1]);
                if (secret.Length > 0)
                    message = Redact(message, secret);
            }
        }

        return message;
    }

    private static string Redact(string message, string secret)
    {
        message = message.Replace(secret, "[redacted]", StringComparison.Ordinal);
        if (!message.Contains('\\'))
            return message;

        // A raw JSON body can hold any character of the secret escaped.
        var pattern = string.Concat(secret.Select(
            character => $@"(?:\\?{Regex.Escape(character.ToString())}|(?i:\\u{(int)character:x4}))"));
        return Regex.Replace(message, pattern, "[redacted]", RegexOptions.CultureInvariant);
    }

    internal static string Summarize(string message, HttpRequestMessage? request = null, HttpClient? client = null)
    {
        // Redact decoded credentials before truncating, even when a key crosses the cutoff.
        if (request is not null)
            message = Redact(message, request, client);

        message = string.Join(' ', message.Split(default(char[]), StringSplitOptions.RemoveEmptyEntries));
        if (message.Length <= 300)
            return message;

        return message[..(char.IsHighSurrogate(message[298]) ? 298 : 299)] + "…";
    }
}
