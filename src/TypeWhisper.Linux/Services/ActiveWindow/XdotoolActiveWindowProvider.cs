using System.Diagnostics;
using System.Globalization;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services.Hotkey.DeSetup;

namespace TypeWhisper.Linux.Services.ActiveWindow;

/// <summary>
///     X11 / XWayland active-window provider backed by <c>xdotool</c>. Gated on
///     the presence of the <c>xdotool</c> binary on PATH so it stays out of the
///     way on pure-Wayland sessions where xdotool returns errors or stale data.
///     This is the last entry in the orchestrator chain — compositor-native
///     providers win first under Wayland, xdotool covers everything else.
/// </summary>
public sealed class XdotoolActiveWindowProvider : IActiveWindowProvider, IAppWindowLocator
{
    private readonly ProviderProcessRunner _processRunner;

    public XdotoolActiveWindowProvider()
        : this(new ProcessRunner()) { }

    public XdotoolActiveWindowProvider(IProcessRunner processRunner)
    {
        _processRunner = new ProviderProcessRunner(processRunner);
    }

    public string Name => "xdotool";

    public bool IsApplicable()
    {
        return DesktopDetector.BinaryExists("xdotool");
    }

    public async Task<ActiveWindowSnapshot?> TryGetActiveWindowAsync(CancellationToken ct)
    {
        try
        {
            var windowId = await RunXdotoolAsync(["getactivewindow"], ct)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(windowId))
            {
                return null;
            }

            // Query the captured window, not the active one again: focus can move between calls.
            var title = await RunXdotoolAsync(["getwindowname", windowId], ct)
                .ConfigureAwait(false);
            var pidText = await RunXdotoolAsync(["getwindowpid", windowId], ct)
                .ConfigureAwait(false);

            string? processName = null;
            int? processId = null;
            // ReSharper disable once InvertIf — no early-exit tail; the block conditionally
            // resolves processName and uses the `out var pid` binding, so a guard wouldn't simplify.
            if (!string.IsNullOrWhiteSpace(pidText) && int.TryParse(pidText, out var pid))
            {
                processId = pid;
                try
                {
                    using var proc = Process.GetProcessById(pid);
                    processName = proc.ProcessName;
                }
                catch
                {
                    processName = null;
                }
            }

            return new ActiveWindowSnapshot(
                processName,
                string.IsNullOrWhiteSpace(title) ? null : title,
                windowId,
                null,
                Name,
                processId
            );
        }
        catch
        {
            return null;
        }
    }

    async Task<bool> IAppWindowLocator.TryActivateAppWindowAsync(string windowId, CancellationToken ct)
    {
        var (exitCode, _) = await _processRunner
            .RunAsync("xdotool", ["windowactivate", "--sync", windowId], ct)
            .ConfigureAwait(false);
        return exitCode == 0;
    }

    // Searches the app's processes first, then its window class for apps whose process carries another name.
    async Task<string?> IAppWindowLocator.TryFindAppWindowAsync(TargetAppMatcher app, CancellationToken ct)
    {
        var searches = app.FindProcessIds()
            .Select(pid => (string[])["search", "--onlyvisible", "--pid", pid.ToString(CultureInfo.InvariantCulture)])
            .Append(["search", "--onlyvisible", "--classname", app.ExactNamePattern()])
            .Append(["search", "--onlyvisible", "--class", app.ExactNamePattern()]);
        foreach (var search in searches)
        {
            var output = await RunXdotoolAsync(search, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(output))
            {
                continue;
            }

            // xdotool lists windows bottom to top, so the last one is the front-most.
            foreach (var windowId in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Reverse())
            {
                var pidText = await RunXdotoolAsync(["getwindowpid", windowId], ct).ConfigureAwait(false);
                if (int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && app.IsOwned(pid))
                {
                    return windowId;
                }
            }
        }

        return null;
    }

    private async Task<string?> RunXdotoolAsync(
        IReadOnlyList<string> args,
        CancellationToken ct
    )
    {
        var (exitCode, output) = await _processRunner
            .RunAsync("xdotool", args, ct)
            .ConfigureAwait(false);
        return exitCode == 0 ? output?.Trim() : null;
    }
}
