namespace TypeWhisper.Linux.Services;

internal static class HttpApiRoutes
{
    internal static IReadOnlyList<(string Method, string Path, HttpApiRequestGroup Group, string Description)> Descriptions { get; } =
        Array.AsReadOnly<(string, string, HttpApiRequestGroup, string)>([
            ("GET", "/docs", HttpApiRequestGroup.Public, "Read the HTTP API documentation (no token required)."),
            ("GET", "/docs/", HttpApiRequestGroup.Public, "Read the HTTP API documentation (no token required)."),
            ("GET", "/v1/status", HttpApiRequestGroup.Short, "Read service readiness and active model information."),
            ("GET", "/v1/capabilities", HttpApiRequestGroup.Short, "Discover routes, response formats, and upload limits."),
            ("GET", "/v1/models", HttpApiRequestGroup.Short, "List available transcription models."),
            ("POST", "/v1/models/load", HttpApiRequestGroup.Work, "Load an engine model, optionally waiting for its download."),
            ("POST", "/v1/models/unload", HttpApiRequestGroup.Work, "Unload the active engine model."),
            ("DELETE", "/v1/models", HttpApiRequestGroup.Work, "Delete downloaded files for an unselected, unloaded model."),
            ("POST", "/v1/transcribe", HttpApiRequestGroup.Work, "Transcribe a multipart upload or raw audio body."),
            ("POST", "/v1/transcribe/local-file", HttpApiRequestGroup.Work, "Transcribe a local file specified by a JSON path."),
            ("GET", "/v1/history", HttpApiRequestGroup.Short, "Search transcription history with q, limit, and offset."),
            ("DELETE", "/v1/history", HttpApiRequestGroup.Short, "Delete a history record by id."),
            ("GET", "/v1/profiles", HttpApiRequestGroup.Short, "List profiles under both rules and profiles."),
            ("PUT", "/v1/profiles/toggle", HttpApiRequestGroup.Short, "Toggle a profile by id."),
            ("GET", "/v1/rules", HttpApiRequestGroup.Short, "Alias for the profiles list."),
            ("PUT", "/v1/rules/toggle", HttpApiRequestGroup.Short, "Alias for toggling a profile by id."),
            ("POST", "/v1/dictation/start", HttpApiRequestGroup.Short, "Start a dictation session."),
            ("POST", "/v1/dictation/stop", HttpApiRequestGroup.Stop, "Stop the active dictation session."),
            ("GET", "/v1/dictation/status", HttpApiRequestGroup.Short, "Read dictation state."),
            ("GET", "/v1/dictation/transcription", HttpApiRequestGroup.Short, "Read a dictation session result."),
            ("PUT", "/v1/browser/context", HttpApiRequestGroup.Work, "Report the active tab from the TypeWhisper browser extension for website profiles."),
            ("POST", "/v1/recorder/start", HttpApiRequestGroup.Short, "Start a microphone recorder session (no automatic transcription)."),
            ("POST", "/v1/recorder/stop", HttpApiRequestGroup.Stop, "Stop the recorder session and save the WAV file."),
            ("GET", "/v1/recorder/status", HttpApiRequestGroup.Short, "Read recorder state."),
            ("GET", "/v1/recorder/session", HttpApiRequestGroup.Short, "Read a recorder session by id."),
            ("GET", "/v1/dictionary/terms", HttpApiRequestGroup.Short, "List dictionary terms."),
            ("PUT", "/v1/dictionary/terms", HttpApiRequestGroup.Work, "Add dictionary terms."),
            ("DELETE", "/v1/dictionary/terms", HttpApiRequestGroup.Work, "Delete a dictionary term."),
            ("GET", "/v1/dictionary/corrections", HttpApiRequestGroup.Short, "List dictionary corrections."),
            ("PUT", "/v1/dictionary/corrections", HttpApiRequestGroup.Work, "Add or update a dictionary correction."),
            ("DELETE", "/v1/dictionary/corrections", HttpApiRequestGroup.Work, "Delete a dictionary correction."),
            ("POST", "/v1/text/process", HttpApiRequestGroup.Work, "Run raw transcript text through the final dictation pipeline without inserting it."),
        ]);

    public static IReadOnlyList<(string Method, string Path)> All { get; } =
        Array.AsReadOnly(Descriptions.Select(route => (route.Method, route.Path)).ToArray());

    /// <summary>Anything outside the catalog gets the strictest limit.</summary>
    public static HttpApiRequestGroup GroupOf(string method, string path) =>
        Descriptions.FirstOrDefault(route => route.Method == method && route.Path == path).Group;

    public static bool Contains(string method, string path) => All.Contains((method, path));
}
