using System.Text.Json;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services.Hotkey.DeSetup;

namespace TypeWhisper.Linux.Services.ActiveWindow;

/// <summary>
///     Hyprland active-window provider. Gated on the
///     <c>HYPRLAND_INSTANCE_SIGNATURE</c> environment variable, which Hyprland
///     only sets inside a live session. Queries <c>hyprctl activewindow -j</c>
///     and parses the JSON payload — <c>class</c> maps to ProcessName / AppId,
///     <c>title</c> to Title, and <c>address</c> to WindowId.
/// </summary>
public sealed class HyprlandActiveWindowProvider : IActiveWindowProvider, IAppWindowLocator
{
    private readonly ProviderProcessRunner _processRunner;

    public HyprlandActiveWindowProvider()
        : this(new ProcessRunner()) { }

    public HyprlandActiveWindowProvider(IProcessRunner processRunner)
    {
        _processRunner = new ProviderProcessRunner(processRunner);
    }

    public string Name => "hyprland";

    public bool IsApplicable()
    {
        return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE"))
            && DesktopDetector.BinaryExists("hyprctl");
    }

    public async Task<ActiveWindowSnapshot?> TryGetActiveWindowAsync(CancellationToken ct)
    {
        try
        {
            var (exit, output) = await _processRunner
                .RunAsync("hyprctl", ["activewindow", "-j"], ct)
                .ConfigureAwait(false);
            if (exit != 0 || string.IsNullOrWhiteSpace(output))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(output);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var klass = TryGetString(root, "class");
            var title = TryGetString(root, "title");
            var address = TryGetString(root, "address");
            var pidValue =
                root.TryGetProperty("pid", out var pidProp)
                && pidProp.ValueKind == JsonValueKind.Number
                    ? pidProp.GetInt32()
                    : 0;

            // Skip our own windows (overlay can momentarily hold focus) so the
            // transcript is aimed at the user's target app, not TypeWhisper itself.
            if (pidValue > 0 && pidValue == Environment.ProcessId)
            {
                return null;
            }

            // /proc/PID/comm gives the binary identity that user profiles match against
            // (consistent with the X11/xdotool path); see GnomeWindowCallsProvider for rationale.
            var rawIdentity = pidValue > 0 ? TryReadProcComm(pidValue) : null;
            if (string.IsNullOrWhiteSpace(rawIdentity))
            {
                rawIdentity = klass;
            }

            var processName = !string.IsNullOrWhiteSpace(rawIdentity)
                ? ProcessNameNormalizer.Normalize(rawIdentity).ToLowerInvariant()
                : null;

            return new ActiveWindowSnapshot(
                string.IsNullOrWhiteSpace(processName) ? null : processName,
                string.IsNullOrWhiteSpace(title) ? null : title,
                string.IsNullOrWhiteSpace(address) ? null : address,
                string.IsNullOrWhiteSpace(klass) ? null : klass,
                Name,
                pidValue > 0 ? pidValue : null
            );
        }
        catch
        {
            return null;
        }
    }

    async Task<string?> IAppWindowLocator.TryFindAppWindowAsync(TargetAppMatcher app, CancellationToken ct)
    {
        var (exit, output) = await _processRunner
            .RunAsync("hyprctl", ["clients", "-j"], ct)
            .ConfigureAwait(false);
        if (exit != 0 || string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(output);
            return FindAppWindow(doc.RootElement, app);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    async Task<bool> IAppWindowLocator.TryActivateAppWindowAsync(string windowId, CancellationToken ct)
    {
        var (exit, output) = await _processRunner
            .RunAsync("hyprctl", ["dispatch", "focuswindow", $"address:{windowId}"], ct)
            .ConfigureAwait(false);
        // hyprctl exits 0 and prints the error when a dispatch fails.
        return exit == 0 && string.Equals(output?.Trim(), "ok", StringComparison.OrdinalIgnoreCase);
    }

    // The most recently focused mapped window; Hyprland counts focusHistoryID up from 0 for the current one.
    internal static string? FindAppWindow(JsonElement clients, TargetAppMatcher app)
    {
        if (clients.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? best = null;
        var bestHistory = int.MaxValue;
        foreach (var client in clients.EnumerateArray())
        {
            if (client.ValueKind != JsonValueKind.Object
                || client.TryGetProperty("mapped", out var mapped) && mapped.ValueKind == JsonValueKind.False
                || TryGetString(client, "address") is not { Length: > 0 } address)
            {
                continue;
            }

            int? pid = client.TryGetProperty("pid", out var pidProp)
                       && pidProp.ValueKind == JsonValueKind.Number
                       && pidProp.TryGetInt32(out var pidValue)
                ? pidValue
                : null;
            if (!app.Matches(pid, TryGetString(client, "class"), TryGetString(client, "initialClass")))
            {
                continue;
            }

            var history = client.TryGetProperty("focusHistoryID", out var historyProp)
                          && historyProp.ValueKind == JsonValueKind.Number
                          && historyProp.TryGetInt32(out var historyValue)
                          && historyValue >= 0
                ? historyValue
                : int.MaxValue - 1;
            if (history >= bestHistory)
            {
                continue;
            }

            best = address;
            bestHistory = history;
        }

        return best;
    }

    private static string? TryGetString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var prop))
        {
            return null;
        }

        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    }

    private static string? TryReadProcComm(int pid)
    {
        try
        {
            var path = $"/proc/{pid}/comm";
            return !File.Exists(path) ? null : File.ReadAllText(path).Trim();
        }
        catch
        {
            return null;
        }
    }
}
