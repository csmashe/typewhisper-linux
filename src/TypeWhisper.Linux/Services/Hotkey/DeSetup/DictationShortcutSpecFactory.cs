using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Linux.Services.Hotkey.DeSetup;

/// <summary>
///     Builds the <see cref="DeShortcutSpec" /> for TypeWhisper's selected recording mode. Shared by the
///     Shortcuts panel and onboarding checklist so both register the same id/trigger/command —
///     a divergence would let one surface install a shortcut the other can't detect.
/// </summary>
public static class DictationShortcutSpecFactory
{
    public const string DictationShortcutId = "typewhisper.dictation.toggle";
    private const string DictationDisplayName = "TypeWhisper: Toggle Dictation";
    private const string DefaultTrigger = "Ctrl+Shift+Space";

    /// <summary>
    ///     Builds the spec for the selected recording mode and <paramref name="writer" />. Toggle uses
    ///     a press-only command on every desktop, PushToTalk requires press/release support, and Hybrid
    ///     is unsupported because native desktop bindings cannot reproduce its tap/hold threshold.
    /// </summary>
    public static DeShortcutSpec? Build(ISettingsService settings, IDeShortcutWriter writer)
    {
        var trigger = string.IsNullOrWhiteSpace(settings.Current.ToggleHotkey)
            ? DefaultTrigger
            : settings.Current.ToggleHotkey;
        // GNOME rejects modifier-only accelerators, Qt cannot preserve their left/right side, and
        // Hyprland release binds need the modifier in the mask. Keep these in the app backend.
        if (DesktopShortcutKey.IsSideSpecificModifier(trigger) && !NativeSupportsModifierOnly(writer))
            return null;
        if (HotkeyService.IsReservedSystemHotkey(trigger))
            return null;
        var gui = ResolveGuiCommand();
        var cancelTrigger = SwapKeyForCancel(trigger);

        return settings.Current.Mode switch
        {
            RecordingMode.Toggle => new DeShortcutSpec(
                DictationShortcutId,
                DictationDisplayName,
                trigger,
                gui,
                null,
                null,
                null
            ),
            RecordingMode.PushToTalk when writer.SupportsPushToTalk => new DeShortcutSpec(
                DictationShortcutId,
                DictationDisplayName,
                trigger,
                $"{gui} record start",
                $"{gui} record stop",
                cancelTrigger,
                cancelTrigger is null ? null : $"{gui} record cancel"
            ),
            _ => null,
        };
    }

    /// <summary>
    ///     Returns the persistent AppImage, the full apphost path when running as
    ///     the installed binary, otherwise the bare <c>typewhisper</c> name. ProcessPath is not
    ///     trusted when it points at the dotnet host (source/IDE runs).
    /// </summary>
    internal static string ResolveGuiCommand(bool manual = false)
    {
        if (InstallLocationResolver.AppImagePath is { } appImage)
            return InstallLocationResolver.QuoteExecutable(appImage);

        // Installed packages put typewhisper on PATH, keeping the copyable examples short.
        if (manual)
            return "typewhisper";

        var path = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(path)
            && string.Equals(Path.GetFileName(path), "typewhisper", StringComparison.Ordinal))
        {
            return path.Contains(' ', StringComparison.Ordinal) ? $"\"{path}\"" : path;
        }

        return "typewhisper";
    }

    public static bool NativeSupportsModifierOnly(IDeShortcutWriter writer) =>
        writer.DesktopId is not ("gnome" or "kde" or "hyprland");

    /// <summary>
    ///     Derives the cancel accelerator by swapping the trigger's final key for Escape, or returns
    ///     null when that yields the recording trigger itself (a trigger already ending in Escape,
    ///     e.g. Ctrl+Shift+Escape) or a bare Escape (a trigger without modifiers, e.g. F9 or
    ///     Right Ctrl), which would take Escape away from every application. Writers skip the
    ///     cancel bind for a null trigger.
    /// </summary>
    private static string? SwapKeyForCancel(string trigger)
    {
        var parts = trigger.Split(
            '+',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
        );
        switch (parts.Length)
        {
            case 0:
                return "Ctrl+Shift+Escape";
            case 1:
                return null;
        }

        // Compare against the trigger rebuilt from the same parts so spacing, casing, and the
        // "Esc" alias ("ctrl + shift + esc") can't hide a collision.
        if (string.Equals(parts[^1], "Esc", StringComparison.OrdinalIgnoreCase))
        {
            parts[^1] = "Escape";
        }

        var normalizedTrigger = string.Join('+', parts);
        parts[^1] = "Escape";
        var cancel = string.Join('+', parts);
        return string.Equals(cancel, normalizedTrigger, StringComparison.OrdinalIgnoreCase)
            ? null
            : cancel;
    }
}
