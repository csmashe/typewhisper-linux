using System.Text.Json;
using System.Text.Json.Serialization;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.Linux.Services.Plugins;

// Display metadata only. An inactive role must never enter the request routing table.
internal sealed record InactiveLlmProvider(string Name, string ExtensionName, bool Disabled)
{
    private const string Compatible = "com.typewhisper.openai-compatible";
    private const string Cli = "com.typewhisper.authenticated-cli";
    private const string Copilot = "com.typewhisper.github-copilot";
    private const string CliProfile = "authenticated-cli-profile-";
    private const string CopilotProfile = "github-copilot-profile-";

    internal static InactiveLlmProvider? Find(
        PluginManager manager, string selectionId, string dataRoot)
    {
        // Additional roles use their own selection ids. Check the owning manifest
        // and exact stored profile id instead of guessing from a prefix alone.
        if (!PluginSelectionExtensions.IsValidSelectionId(selectionId))
            return null;

        var direct = manager.GetPlugin(selectionId);
        var owner = direct?.Manifest.Id ?? selectionId switch
        {
            "authenticated-cli-codex" or "authenticated-cli-claude" or "authenticated-cli-opencode" => Cli,
            "github-copilot" => Copilot,
            _ when selectionId.StartsWith("openai-compatible-", StringComparison.Ordinal) => Compatible,
            _ when selectionId.StartsWith(CliProfile, StringComparison.Ordinal) => Cli,
            _ when selectionId.StartsWith(CopilotProfile, StringComparison.Ordinal) => Copilot,
            _ => selectionId,
        };
        var plugin = direct ?? manager.GetPlugin(owner);
        // An additional-only plugin has no role selectable by its manifest id.
        if (plugin is null || (direct is not null
                ? plugin.Instance is not ILlmProviderPlugin
                : plugin.Instance is not IAdditionalLlmProvidersProvider))
        {
            return null;
        }

        PluginLocalization? localization = null;
        try
        {
            localization = new PluginLocalization(plugin.PluginDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A missing or unreadable translation directory leaves the manifest name.
        }

        var extension = Localized("Manifest.Name", plugin.Manifest.Name);
        var name = selectionId switch
        {
            _ when direct is not null => extension,
            "authenticated-cli-codex" => Localized("Provider.Codex", "Codex CLI"),
            "authenticated-cli-claude" => Localized("Provider.Claude", "Claude Code CLI"),
            "authenticated-cli-opencode" => Localized("Provider.OpenCode", "OpenCode Zen"),
            "github-copilot" => extension,
            _ => ReadProfileName(dataRoot, owner, selectionId, extension),
        };

        return name is null ? null : new InactiveLlmProvider(name, extension, manager.IsSwitchedOff(plugin));

        string Localized(string key, string fallback)
        {
            var text = localization?.GetString(key);
            return string.IsNullOrWhiteSpace(text) || text == key ? fallback : text;
        }
    }

    // Only project display and identity fields. Opening a normal settings store
    // can repair corrupt files. Ignore secrets, environment values and endpoints.
    // ReSharper disable ClassNeverInstantiated.Local -- nested JSON records are constructed by System.Text.Json.
    private sealed record Account(string? Host, string? Login);
    private sealed record Profile(string? Id, string? Name, string? Provider, Account? Account);
    private sealed record Configuration(Profile?[]? Profiles);
    private sealed record ProfileNames(
        Profile?[]? AdditionalProfiles,
        [property: JsonPropertyName("cliProfiles.v1")] Profile?[]? CliProfiles,
        [property: JsonPropertyName("configuration.v1")] Configuration? CopilotConfiguration);
    // ReSharper restore ClassNeverInstantiated.Local
    private static readonly JsonSerializerOptions s_options = new() { PropertyNameCaseInsensitive = true };

    private static string? ReadProfileName(string dataRoot, string owner, string selectionId, string extension)
    {
        try
        {
            using var stream = File.OpenRead(Path.Join(dataRoot, owner, "settings.json"));
            var saved = JsonSerializer.Deserialize<ProfileNames>(stream, s_options);
            if (owner == Compatible)
            {
                var server = saved?.AdditionalProfiles?.FirstOrDefault(p => p?.Id == selectionId);
                if (server is null)
                    return null;

                return string.IsNullOrWhiteSpace(server.Name) ? extension : server.Name.Trim();
            }

            // Only ids that can survive the bundled plugins' profile restore.
            var id = selectionId[(owner == Cli ? CliProfile.Length : CopilotProfile.Length)..];
            if (id.Length is 0 or > 64 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
                return null;

            if (owner == Cli)
            {
                var session = saved?.CliProfiles?.FirstOrDefault(p => p?.Id == id);
                return session is { Provider: "codex" or "claude" or "opencode", Name.Length: <= 100 }
                    && !string.IsNullOrWhiteSpace(session.Name) ? session.Name : null;
            }

            var profile = saved?.CopilotConfiguration?.Profiles?.FirstOrDefault(p => p?.Id == id);
            return profile?.Account is { Host: { } host, Login.Length: > 0 and <= 100 }
                && Uri.TryCreate(host, UriKind.Absolute, out var uri)
                && uri is { Scheme: "https", UserInfo.Length: 0, AbsolutePath: "/" }
                && !string.IsNullOrWhiteSpace(profile.Name)
                    ? $"{extension} · {profile.Name}"
                    : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Neither malformed settings nor exception details belong in a provider label.
            return null;
        }
    }
}
