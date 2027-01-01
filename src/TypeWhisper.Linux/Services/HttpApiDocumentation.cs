namespace TypeWhisper.Linux.Services;

internal static class HttpApiDocumentation
{
    public static string Html(int port) => Template
        .Replace("{{PORT}}", port.ToString(System.Globalization.CultureInfo.InvariantCulture))
        .Replace("{{MAX_WORK}}", HttpApiService.MaxConcurrentRequests.ToString(System.Globalization.CultureInfo.InvariantCulture))
        .Replace("{{MAX_SHORT}}", HttpApiService.MaxConcurrentShortRequests.ToString(System.Globalization.CultureInfo.InvariantCulture))
        .Replace("{{ENDPOINTS}}", string.Join("\n", HttpApiRoutes.Descriptions.Select(route =>
            $"<tr><td>{route.Method}</td><td><code>{route.Path}</code></td><td>{System.Net.WebUtility.HtmlEncode(route.Description)}</td></tr>")));

    private const string Template = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>TypeWhisper HTTP API</title>
        <style>
        :root { color-scheme: light dark; font-family: system-ui, sans-serif; }
        body { max-width: 65rem; margin: 2rem auto; padding: 0 1rem; line-height: 1.5; }
        table { border-collapse: collapse; width: 100%; } th, td { text-align: left; padding: .4rem; border: 1px solid #888; }
        pre { overflow-x: auto; padding: 1rem; border: 1px solid #888; } code { overflow-wrap: anywhere; }
        </style>
        </head>
        <body>
        <h1>TypeWhisper HTTP API</h1>
        <p>Base address: <code>http://127.0.0.1:{{PORT}}</code>. Requests must use a loopback host and an allowed origin.</p>
        <h2>Authentication and quick start</h2>
        <p>Enable the API and find its port and token in Settings → General → Services. Send <code>Authorization: Bearer &lt;token&gt;</code>.
        Header names are case-insensitive, so <code>authorization: Bearer &lt;token&gt;</code> also works; the Bearer prefix is case-sensitive.
        Only GET /docs and GET /docs/ are public; API routes including /v1/status require authentication.</p>
        <p>Set the TOKEN environment variable to your token, then run:</p>
        <pre><code>curl -H "Authorization: Bearer $TOKEN" http://127.0.0.1:{{PORT}}/v1/status
        curl -H "Authorization: Bearer $TOKEN" -F file=@clip.wav \
          -F response_format=json http://127.0.0.1:{{PORT}}/v1/transcribe</code></pre>
        <h2>CLI</h2>
        <p>The command-line client is the separate <code>typewhisper-cli</code> executable, not the <code>typewhisper</code> app.</p>
        <pre><code>typewhisper-cli status
        typewhisper-cli models
        typewhisper-cli transcribe &lt;file&gt;
        typewhisper-cli --help</code></pre>
        <h2>Endpoints</h2>
        <p>Recorder sessions save a WAV file and do not transcribe it automatically. If the file cannot be written,
        POST /v1/recorder/stop returns 500 with <code>reason</code> no_permission, disk_full or other. While TypeWhisper
        keeps the audio, GET /v1/recorder/status reports state idle and <code>unsaved_recording</code> true. The next
        POST /v1/recorder/start first tries to save it again, which sets that session to completed. If that fails too, it
        returns 409 and records nothing until the recording is saved or discarded on the Recorder page.</p>
        <table><thead><tr><th>Method</th><th>Path</th><th>Description</th></tr></thead><tbody>
        {{ENDPOINTS}}
        </tbody></table>
        <p>OPTIONS is available for CORS preflight. A known path with an unsupported method returns 405 with an Allow header.</p>
        <h2>Browser extension</h2>
        <p>The TypeWhisper browser extension for Chrome and Firefox can start and stop dictation and tell website profiles which
        site is open, also where TypeWhisper cannot read the address bar. In its settings, set the port to {{PORT}} (it defaults to
        8978) and paste the token. Requests from browser extensions are allowed and still need the token; requests from web pages
        stay blocked.</p>
        <p>PUT /v1/browser/context takes JSON <code>client_id</code> (1 to 128 characters), <code>focused</code> (boolean) and
        optional <code>url</code> and <code>title</code>; other or repeated fields return 400. A focused report belongs to the window
        in front when it arrives, and website profiles then use its URL instead of reading the address bar. Reports expire after
        three minutes, so repeat them every minute. <code>focused: false</code> clears only that client's report. Only http, https
        and file URLs count; new tabs and browser pages mean no website. The response has <code>status</code> active, ignored
        (TypeWhisper or no identifiable window in front) or cleared, with <code>process_name</code> and <code>url</code>.
        GET /v1/status reports <code>supports_browser_context</code>.</p>
        <h2>Transcription options</h2>
        <p>Upload audio as multipart field <code>file</code>, send raw audio, or POST JSON with a <code>path</code> to /v1/transcribe/local-file.
        Multipart uses the option names below; raw audio uses corresponding x- headers with hyphens (for example x-response-format).
        Local-file JSON uses snake_case keys.</p>
        <table><thead><tr><th>Option</th><th>Meaning</th></tr></thead><tbody>
        <tr><td>language</td><td>Explicit language. Multipart and raw audio reject it together with language hints (400);
        local-file JSON accepts both and treats the hints as advisory alongside the explicit language.</td></tr>
        <tr><td>language_hint(s)</td><td>Repeat language_hint in multipart; use comma-separated x-language-hints for raw audio or a language_hints JSON array.</td></tr>
        <tr><td>task</td><td>transcribe (default) or translate.</td></tr>
        <tr><td>target_language</td><td>Translate the resulting text and, when requested, segments to this language.
        If the spoken language is unknown, this returns 422 (<code>source_language_unknown</code>): send <code>language</code>, or use a speech model
        that reports the language. A hint, or several languages in the settings, does not name the language.</td></tr>
        <tr><td>response_format</td><td>json (default), verbose_json, text, srt, or vtt.</td></tr>
        <tr><td>prompt</td><td>Optional context for the transcription engine.</td></tr>
        <tr><td>engine</td><td>Request-scoped engine override.</td></tr>
        <tr><td>model</td><td>Request-scoped model override; use engine to disambiguate bare model IDs.</td></tr>
        <tr><td>await_download</td><td>Query option for uploads/raw audio, JSON boolean for local files; default false.</td></tr>
        <tr><td>apply_corrections</td><td>Apply dictionary corrections (default true). Multipart field, x-apply-corrections raw header, or query option; JSON boolean for local files.</td></tr>
        </tbody></table>
        <p>Boolean strings accept true/false, 1/0, yes/no, or on/off, ignoring case and surrounding whitespace.
        JSON requires real booleans. Conflicting apply_corrections values from the query and body/header return 400.</p>
        <h2>Response formats</h2>
        <p>json returns text, language, duration, no_speech_probability, engine, and model.
        verbose_json adds segments with text, start, end, and no_speech_probability.</p>
        <p>text returns the final transcript as text/plain. srt returns application/x-subrip; vtt returns text/vtt beginning with WEBVTT.
        All text responses use UTF-8. Subtitles require at least one provider segment with finite timestamps, nonnegative starts,
        an end after its start when rounded to milliseconds, and non-decreasing starts; otherwise the API returns 422.
        Segment translation preserves provider timing.</p>
        <h2>Discovery</h2>
        <p>ApiDiscoveryFile publishes <code>$XDG_CONFIG_HOME/typewhisper/api-discovery.json</code>, defaulting to
        <code>~/.config/typewhisper/api-discovery.json</code>. It contains version, port, socket_path, and token;
        it is restricted to the current user and removed when the API stops.</p>
        <h2>Status codes</h2>
        <table><thead><tr><th>Code</th><th>Meaning</th></tr></thead><tbody>
        <tr><td>400</td><td>Invalid request, options or JSON, undecodable uploaded audio, or a model that cannot translate (<code>translation_unsupported</code>).</td></tr>
        <tr><td>401</td><td>Missing or invalid bearer token.</td></tr>
        <tr><td>403</td><td>Forbidden origin or host. Web page origins are blocked; browser extension origins are allowed.
        Requests other pages trigger (a Sec-Fetch-Site other than none or same-origin) are blocked too.</td></tr>
        <tr><td>404</td><td>Unknown route or requested resource.</td></tr>
        <tr><td>405</td><td>Unsupported method for a known path; see Allow.</td></tr>
        <tr><td>409</td><td>Conflicting profile shortcut, dictation or recorder state. Model conflicts include loading a model
        without downloading it first, unloading an inactive model and deleting a loaded model.</td></tr>
        <tr><td>413</td><td>Request body exceeds the upload or JSON limit.</td></tr>
        <tr><td>422</td><td>Subtitle output requires valid segment timestamps, or the local-file path is missing, not a regular file,
        unreadable, or not decodable (one answer for all, after the model and option checks). With <code>target_language</code>: the spoken language
        is unknown (<code>source_language_unknown</code>), or the local model gave no usable translation (<code>translation_failed</code>).</td></tr>
        <tr><td>429</td><td>Too many requests are running; nothing is queued, so retry after the Retry-After seconds.
        Uploads, transcription, model and text work, requests with a JSON body, and unknown routes share {{MAX_WORK}} places.
        Three other groups have {{MAX_SHORT}} places each: stopping dictation or the recorder; /docs and requests without a valid token; everything else.</td></tr>
        <tr><td>500</td><td>Unexpected server error.</td></tr>
        <tr><td>501</td><td>Requested target language cannot be reached from the spoken language, or is Japanese without an AI provider
        (<code>translation_unsupported_language</code>).</td></tr>
        <tr><td>502</td><td>Translation did not preserve the segments (<code>translation_mismatch</code>), or the speech or AI provider rejected the
        credentials (<code>provider_authentication_failed</code>) or the request (<code>provider_rejected_request</code>), or gave no usable answer (<code>provider_failed</code>).</td></tr>
        <tr><td>503</td><td>Service, model, download (<code>model_download_failed</code>), audio conversion, or the speech or AI provider is unavailable
        (<code>provider_unavailable</code>, <code>provider_rate_limited</code>, <code>provider_not_configured</code>). Has a Retry-After header in seconds if the provider sent one.</td></tr>
        </tbody></table>
        </body></html>
        """;
}
