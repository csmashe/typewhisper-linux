using System.Globalization;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services.Hotkey.DeSetup;

namespace TypeWhisper.Linux.Services.ActiveWindow;

/// <summary>
///     KDE Plasma / KWin active-window provider, gated on <c>XDG_CURRENT_DESKTOP</c>
///     containing "KDE" or "Plasma". Uses <c>kdotool</c> (drop-in xdotool clone for
///     KWin); returns null when kdotool is absent. No KWin scripting fallback — it
///     requires a writable scripts directory plus a DBus round-trip per query, making
///     "install kdotool" the better remediation story. Only the target app lookup runs a
///     script, since kdotool can't tell which window was used last.
/// </summary>
public sealed class KWinActiveWindowProvider : IActiveWindowProvider, IActiveWindowActivator, IAppWindowLocator
{
    private readonly ProviderProcessRunner _processRunner;
    private readonly Func<CancellationToken, Task<IReadOnlyList<KWinWindow>?>> _windowsFrontToBack;

    public KWinActiveWindowProvider()
        : this(new ProcessRunner()) { }

    public KWinActiveWindowProvider(IProcessRunner processRunner)
        : this(processRunner, KWinWindowList.TryGetFrontToBackAsync) { }

    internal KWinActiveWindowProvider(
        IProcessRunner processRunner,
        Func<CancellationToken, Task<IReadOnlyList<KWinWindow>?>> windowsFrontToBack
    )
    {
        _processRunner = new ProviderProcessRunner(processRunner);
        _windowsFrontToBack = windowsFrontToBack;
    }

    public string Name => "kwin";

    public bool IsApplicable()
    {
        var raw = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var lower = raw.ToLowerInvariant();
        if (!lower.Contains("kde") && !lower.Contains("plasma"))
        {
            return false;
        }

        return DesktopDetector.BinaryExists("kdotool");
    }

    public async Task<ActiveWindowSnapshot?> TryGetActiveWindowAsync(CancellationToken ct)
    {
        try
        {
            var (idExit, idOutput) = await _processRunner
                .RunAsync("kdotool", ["getactivewindow"], ct)
                .ConfigureAwait(false);
            var windowId = idExit == 0 ? idOutput?.Trim() : null;
            if (string.IsNullOrWhiteSpace(windowId))
            {
                return null;
            }

            var (classExit, classOutput) = await _processRunner
                .RunAsync("kdotool", ["getwindowclassname", windowId], ct)
                .ConfigureAwait(false);
            var klass = classExit == 0 ? classOutput?.Trim() : null;

            var (nameExit, nameOutput) = await _processRunner
                .RunAsync("kdotool", ["getwindowname", windowId], ct)
                .ConfigureAwait(false);
            var title = nameExit == 0 ? nameOutput?.Trim() : null;

            // KWin knows the owning PID of both Wayland-native and XWayland clients, and every
            // kdotool release has getwindowpid. Without it the URL and screen-context readers
            // can't tell two same-title instances apart, so a missed PID (including the caller's
            // budget running out) marks the owner unresolved instead of leaving it to the title.
            var (pidExit, pidOutput) = await _processRunner
                .RunAsync("kdotool", ["getwindowpid", windowId], ct)
                .ConfigureAwait(false);
            var processId = pidExit == 0 ? ParsePid(pidOutput) : null;

            var processName = !string.IsNullOrWhiteSpace(klass)
                ? ProcessNameNormalizer.Normalize(klass).ToLowerInvariant()
                : null;

            return new ActiveWindowSnapshot(
                string.IsNullOrWhiteSpace(processName) ? null : processName,
                string.IsNullOrWhiteSpace(title) ? null : title,
                windowId,
                string.IsNullOrWhiteSpace(klass) ? null : klass,
                Name,
                processId,
                processId is null
            );
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> TryActivateWindowAsync(string windowId, CancellationToken ct)
    {
        var (exitCode, _) = await _processRunner
            .RunAsync("kdotool", ["windowactivate", windowId], ct)
            .ConfigureAwait(false);
        return exitCode == 0;
    }

    Task<bool> IAppWindowLocator.TryActivateAppWindowAsync(string windowId, CancellationToken ct)
    {
        return TryActivateWindowAsync(windowId, ct);
    }

    // The active window when it is the app's, then the app's front-most window, a visible one first. When KWin
    // reports none, kdotool searches the app's processes, then its window class, which is also the process name
    // profiles match on KDE; it can't say which of several windows was used last.
    async Task<string?> IAppWindowLocator.TryFindAppWindowAsync(TargetAppMatcher app, CancellationToken ct)
    {
        if (await TryGetActiveWindowAsync(ct).ConfigureAwait(false) is { WindowId: { } activeId } active
            && app.Matches(active.ProcessId, active.AppId))
        {
            return activeId;
        }

        if (await _windowsFrontToBack(ct).ConfigureAwait(false) is { } windows)
        {
            var own = windows.Where(window => app.Matches(window.Pid, window.WindowClass, window.Name)).ToList();
            if ((own.Find(window => window.Visible) ?? own.FirstOrDefault()) is { } last)
            {
                return last.Id;
            }
        }

        var pattern = app.ExactNamePattern();
        var searches = app.FindProcessIds()
            // --pid alone adds kdotool's default title and class matches as alternatives, so --all requires both.
            .Select(pid => (string[])["search", "--all", "--pid", pid.ToString(CultureInfo.InvariantCulture), "--class", ".*"])
            .Append(["search", "--class", pattern])
            .Append(["search", "--classname", pattern]);
        foreach (var search in searches)
        {
            var (exit, output) = await _processRunner
                .RunAsync("kdotool", search, ct)
                .ConfigureAwait(false);
            if (exit != 0 || string.IsNullOrWhiteSpace(output))
            {
                continue;
            }

            foreach (var windowId in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var (pidExit, pidOutput) = await _processRunner
                    .RunAsync("kdotool", ["getwindowpid", windowId], ct)
                    .ConfigureAwait(false);
                if (pidExit == 0 && app.IsOwned(ParsePid(pidOutput)))
                {
                    return windowId;
                }
            }
        }

        return null;
    }

    private static int? ParsePid(string? output)
    {
        return int.TryParse(
            output?.Trim(),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var pid
        ) && pid > 0
            ? pid
            : null;
    }
}
