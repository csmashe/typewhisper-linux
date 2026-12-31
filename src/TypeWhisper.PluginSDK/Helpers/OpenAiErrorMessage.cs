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
                    message = message.Replace(secret, "[redacted]", StringComparison.Ordinal);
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
                    message = message.Replace(pair[1], "[redacted]", StringComparison.Ordinal);
                if (secret.Length > 0)
                    message = message.Replace(secret, "[redacted]", StringComparison.Ordinal);
            }
        }

        return message;
    }

    internal static string Summarize(string message, HttpRequestMessage? request = null, HttpClient? client = null)
    {
        // Redact decoded credentials before truncating, even when a key crosses the cutoff.
        if (request is not null)
            message = Redact(message, request, client);

        message = string.Join(' ', message.Split(default(char[]), StringSplitOptions.RemoveEmptyEntries));
        return message.Length > 300 ? message[..299] + "…" : message;
    }
}
