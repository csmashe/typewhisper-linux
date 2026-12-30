using System.Text;
using System.Text.RegularExpressions;
using TypeWhisper.Linux.Services.Localization;

namespace TypeWhisper.Linux.Services.Hotkey.DeSetup;

/// <summary>
///     Sway shortcut writer. Config syntax differs from Hyprland and live-apply
///     uses <c>swaymsg reload</c> (Sway lacks per-bind IPC, so a full reload is
///     the only reliable path).
/// </summary>
public sealed partial class SwayShortcutWriter : IDeShortcutWriter
{
    private const int MaxWriteAttempts = 3;

    private const string RemovalRequiresReloadWarning =
        "Sway may still have the live binding. Run `swaymsg reload` (or restart Sway) to remove it.";

    private static readonly TimeSpan s_reloadTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<
        AtomicFileSnapshot,
        string,
        CancellationToken,
        Task<bool>
    > _conditionalWriteAsync;

    private readonly IProcessRunner _processRunner;

    public SwayShortcutWriter()
        : this(new ProcessRunner()) { }

    // ReSharper disable once MemberCanBePrivate.Global -- public DI seam: callers inject an IProcessRunner; the parameterless overload chains here with a real ProcessRunner.
    public SwayShortcutWriter(IProcessRunner processRunner)
        : this(processRunner, AtomicFileWriter.WriteIfUnchangedAsync) { }

    internal SwayShortcutWriter(
        Func<AtomicFileSnapshot, string, CancellationToken, Task<bool>> conditionalWriteAsync
    )
        : this(new ProcessRunner(), conditionalWriteAsync) { }

    internal SwayShortcutWriter(
        IProcessRunner processRunner,
        Func<AtomicFileSnapshot, string, CancellationToken, Task<bool>> conditionalWriteAsync
    )
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _conditionalWriteAsync = conditionalWriteAsync
                                 ?? throw new ArgumentNullException(nameof(conditionalWriteAsync));
    }

    public string DesktopId => "sway";
    public string DisplayName => "Sway";
    public bool SupportsPushToTalk => true;

    // swaymsg reload applies the bind live (a warning is surfaced if it couldn't).
    public bool RequiresSessionRestartToApply => false;

    public bool IsCurrentDesktop()
    {
        return DesktopDetector.DetectId() == "sway" && DesktopDetector.BinaryExists("swaymsg");
    }

    public string PreviewLines(DeShortcutSpec spec)
    {
        var sb = new StringBuilder();
        sb.Append(Loc.Instance.GetString("Shortcuts.PreviewManagedBlock", "~/.config/sway/config"))
            .Append('\n');
        foreach (var line in BuildManagedLines(spec))
        {
            sb.Append("  ").Append(line).Append('\n');
        }

        return sb.ToString();
    }

    public async Task<bool> IsInstalledAsync(DeShortcutSpec spec, CancellationToken ct)
    {
        var inner = await ReadManagedBlockLinesAsync(ct).ConfigureAwait(false);
        // A stale trigger or manual edit reads as not-installed.
        var expected = BuildManagedLines(spec).Select(l => l.TrimEnd()).ToList();
        return inner is not null
               && inner.Count == expected.Count
               && inner.Zip(expected).All(p => ManagedLineMatches(p.First, p.Second));
    }

    // Sway resolves bindsym names case-insensitively, and blocks written before the keysym
    // mapping kept single letters upper-case ("Ctrl+K"); only the exec command must match verbatim.
    private static bool ManagedLineMatches(string actual, string expected)
    {
        const string marker = " exec ";
        var a = actual.IndexOf(marker, StringComparison.Ordinal);
        var e = expected.IndexOf(marker, StringComparison.Ordinal);
        if (a < 0 || e < 0)
        {
            return string.Equals(actual, expected, StringComparison.Ordinal);
        }

        return string.Equals(actual[..a], expected[..e], StringComparison.OrdinalIgnoreCase)
               && string.Equals(actual[a..], expected[e..], StringComparison.Ordinal);
    }

    // The sway config holds one managed sentinel block carrying no shortcut id, so this answers
    // for the only shortcut this writer installs.
    public async Task<bool> IsManagedShortcutPresentAsync(
        string shortcutId,
        CancellationToken ct
    )
    {
        return await ReadManagedBlockLinesAsync(ct).ConfigureAwait(false) is not null;
    }

    public async Task<DeShortcutWriteResult> WriteAsync(DeShortcutSpec spec, CancellationToken ct)
    {
        var path = ResolveConfigPath();
        var dir = Path.GetDirectoryName(path)!;
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            return new DeShortcutWriteResult(
                false,
                $"Could not create {dir}: {ex.Message}",
                []
            );
        }

        var managed = BuildManagedLines(spec).ToList();
        var committed = false;
        for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
        {
            try
            {
                var snapshot = await AtomicFileWriter.CaptureAsync(path, ct)
                    .ConfigureAwait(false);
                var scan = SentinelBlock.Scan(snapshot.Contents);
                if (scan.Mismatched)
                {
                    return new DeShortcutWriteResult(
                        false,
                        $"Your sway config has an unbalanced TypeWhisper managed block. {scan.Reason} Fix it manually and try again.",
                        []
                    );
                }

                var updated = SentinelBlock.ReplaceOrAppend(snapshot.Contents, managed);
                // ReSharper disable once InvertIf -- the conditional-write commit/break is the deliberate success path of the capture-and-retry loop; leave it as-is rather than inverting into a continue.
                if (
                    await _conditionalWriteAsync(snapshot, updated, ct).ConfigureAwait(false)
                )
                {
                    committed = true;
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new DeShortcutWriteResult(
                    false,
                    $"Could not write {path}: {ex.Message}",
                    []
                );
            }
        }

        if (!committed)
        {
            return new DeShortcutWriteResult(
                false,
                "Sway config kept changing while TypeWhisper was updating it. Please retry.",
                []
            );
        }

        var reloaded = await ReloadAsync(ct).ConfigureAwait(false);
        const string message = "Sway shortcut installed in ~/.config/sway/config";
        var warning = reloaded
            ? null
            : "Config written, but `swaymsg reload` failed. Reload Sway manually to pick up the binding.";
        return new DeShortcutWriteResult(true, message, [path], warning);
    }

    public async Task<DeShortcutWriteResult> RemoveAsync(string shortcutId, CancellationToken ct)
    {
        var path = ResolveConfigPath();
        for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
        {
            try
            {
                var snapshot = await AtomicFileWriter.CaptureAsync(path, ct)
                    .ConfigureAwait(false);
                if (!snapshot.Existed)
                {
                    return new DeShortcutWriteResult(
                        true,
                        "No sway config to update.",
                        [],
                        RemovalRequiresReloadWarning
                    );
                }

                var scan = SentinelBlock.Scan(snapshot.Contents);
                if (scan.Mismatched)
                {
                    return new DeShortcutWriteResult(
                        false,
                        $"Your sway config has an unbalanced TypeWhisper managed block. {scan.Reason} Fix it manually and try again.",
                        []
                    );
                }

                if (scan.OpenLine is null)
                {
                    return new DeShortcutWriteResult(
                        true,
                        "No Sway integration to remove.",
                        [],
                        RemovalRequiresReloadWarning
                    );
                }

                var updated = SentinelBlock.Remove(snapshot.Contents);
                if (
                    !await _conditionalWriteAsync(snapshot, updated, ct).ConfigureAwait(false)
                )
                {
                    continue;
                }

                var reloaded = await ReloadAsync(ct).ConfigureAwait(false);
                var warning = reloaded
                    ? null
                    : RemovalRequiresReloadWarning;
                return new DeShortcutWriteResult(
                    true,
                    "Sway managed block removed.",
                    [path],
                    warning
                );
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new DeShortcutWriteResult(
                    false,
                    $"Could not write {path}: {ex.Message}",
                    []
                );
            }
        }

        return new DeShortcutWriteResult(
            false,
            "Sway config kept changing while TypeWhisper was removing its managed block. Please retry.",
            []
        );
    }

    /// <summary>
    ///     Converts "Ctrl+Shift+Space" to Sway's "Ctrl+Shift+space" form.
    ///     Sway key names are lower-case (xkbcommon convention); "+" separates tokens.
    /// </summary>
    public static string ToSwayBind(string trigger)
    {
        if (string.IsNullOrWhiteSpace(trigger))
        {
            return string.Empty;
        }

        var parts = trigger.Split(
            '+',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
        );
        if (parts.Length == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var p = parts[i].ToLowerInvariant();
            var mapped = p switch
            {
                "ctrl" or "control" => "Ctrl",
                "shift" => "Shift",
                "alt" => "Alt",
                "super" or "win" or "windows" or "cmd" or "meta" => "Mod4",
                _ => parts[i],
            };
            if (sb.Length > 0)
            {
                sb.Append('+');
            }

            sb.Append(mapped);
        }

        var tail = parts[^1];
        if (sb.Length > 0)
        {
            sb.Append('+');
        }

        sb.Append(DesktopShortcutKey.ToKeysym(tail));
        return sb.ToString();
    }

    // Sway unescapes \\ and \" when it loads the config. It also strips the quotes of an exec whose
    // only argument is quoted, so the shell's own exec goes in front of a bare quoted path.
    internal static string EscapeCommand(string command)
    {
        var escaped = UnescapedBySway().Replace(command, @"\\$0");
        return command.StartsWith('"') && command.EndsWith('"') ? $"exec {escaped}" : escaped;
    }

    [GeneratedRegex(@"\\[\\""]")]
    private static partial Regex UnescapedBySway();

    private static IEnumerable<string> BuildManagedLines(DeShortcutSpec spec)
    {
        var trigger = ToSwayBind(spec.Trigger);
        // --no-repeat suppresses key-repeat spam during PTT; Sway still delivers press + release.
        yield return $"bindsym --no-repeat {trigger} exec {EscapeCommand(spec.OnPressCommand)}";
        if (!string.IsNullOrWhiteSpace(spec.OnReleaseCommand))
        {
            yield return $"bindsym --release {trigger} exec {EscapeCommand(spec.OnReleaseCommand)}";
        }

        if (
            !string.IsNullOrWhiteSpace(spec.OnCancelTrigger)
            && !string.IsNullOrWhiteSpace(spec.OnCancelCommand)
        )
        {
            yield return $"bindsym {ToSwayBind(spec.OnCancelTrigger!)} exec {EscapeCommand(spec.OnCancelCommand)}";
        }
    }

    private static async Task<IReadOnlyList<string>?> ReadManagedBlockLinesAsync(
        CancellationToken ct
    )
    {
        var path = ResolveConfigPath();
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var existing = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            var scan = SentinelBlock.Scan(existing);
            if (scan.Mismatched || scan.OpenLine is null)
            {
                return null;
            }

            return SentinelBlock.ExtractBlockLines(existing);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Raced with a delete between the Exists probe and the read — not installed.
            return null;
        }
        // Permission and transient I/O failures propagate: callers treat an
        // indeterminate probe as "unknown" rather than erasing a known state.
    }

    private static string ResolveConfigPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var configHome = string.IsNullOrEmpty(xdg) ? Path.Join(home, ".config") : xdg;
        return Path.Join(configHome, "sway", "config");
    }

    private async Task<bool> ReloadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!DesktopDetector.BinaryExists("swaymsg"))
        {
            return false;
        }

        var result = await _processRunner.RunAsync(
                "swaymsg",
                ["reload"],
                timeout: s_reloadTimeout,
                ct: ct
            )
            .ConfigureAwait(false);
        // Some runners report cancellation as a result rather than throwing; enforce it either way.
        ct.ThrowIfCancellationRequested();
        return result.Succeeded;
    }
}
