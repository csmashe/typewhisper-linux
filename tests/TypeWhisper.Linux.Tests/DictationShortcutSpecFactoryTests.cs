using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services.Hotkey.DeSetup;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class DictationShortcutSpecFactoryTests : IDisposable
{
    private readonly string _tempDir = TestPaths.CreateTempDirectory(
        "TypeWhisper.Linux.DictationShortcutSpecFactoryTests"
    );

    public void Dispose()
    {
        try
        {
            TestPaths.DeleteDirectory(_tempDir);
        }
        catch
        {
            // Best-effort cleanup for temp test directories.
        }
    }

    [Theory]
    [InlineData("hyprland")]
    [InlineData("sway")]
    [InlineData("gnome")]
    [InlineData("kde")]
    public void Build_Toggle_ReturnsPressOnlySpecForEveryWriter(string writerId)
    {
        var settings = CreateSettings(RecordingMode.Toggle);

        var spec = Assert.IsType<DeShortcutSpec>(
            DictationShortcutSpecFactory.Build(settings, CreateWriter(writerId))
        );

        Assert.Null(spec.OnReleaseCommand);
        Assert.Null(spec.OnCancelTrigger);
        Assert.Null(spec.OnCancelCommand);
        Assert.DoesNotContain("record start", spec.OnPressCommand);
        Assert.DoesNotContain("record stop", spec.OnPressCommand);
    }

    [Theory]
    [InlineData("hyprland")]
    [InlineData("sway")]
    public void Build_PushToTalk_ReturnsPressReleaseCancelSpecForCapableWriter(string writerId)
    {
        var settings = CreateSettings(RecordingMode.PushToTalk);

        var spec = Assert.IsType<DeShortcutSpec>(
            DictationShortcutSpecFactory.Build(settings, CreateWriter(writerId))
        );

        Assert.EndsWith("record start", spec.OnPressCommand);
        Assert.EndsWith("record stop", spec.OnReleaseCommand);
        Assert.EndsWith("record cancel", spec.OnCancelCommand);
        Assert.NotEqual(spec.Trigger, spec.OnCancelTrigger);
    }

    [Theory]
    [InlineData("Ctrl+Shift+Escape")]
    [InlineData("Escape")]
    [InlineData("ctrl + shift + escape")]
    public void Build_PushToTalk_EscapeEndingTrigger_DropsCancelBindInsteadOfDuplicatingTrigger(
        string trigger
    )
    {
        var settings = CreateSettings(RecordingMode.PushToTalk, trigger);

        var spec = Assert.IsType<DeShortcutSpec>(
            DictationShortcutSpecFactory.Build(settings, CreateWriter("hyprland"))
        );

        // Swapping the last key for Escape would reproduce the record trigger, so the cancel
        // bind is dropped rather than firing both commands off one accelerator.
        Assert.Null(spec.OnCancelTrigger);
        Assert.Null(spec.OnCancelCommand);
        Assert.EndsWith("record start", spec.OnPressCommand);
        Assert.EndsWith("record stop", spec.OnReleaseCommand);
    }

    [Theory]
    [InlineData("hyprland", "F9")]
    [InlineData("sway", "F9")]
    [InlineData("sway", "Right Ctrl")]
    public void Build_PushToTalk_ModifierlessTrigger_DropsCancelBindInsteadOfGrabbingEscape(
        string writerId,
        string trigger
    )
    {
        var settings = CreateSettings(RecordingMode.PushToTalk, trigger);

        var spec = Assert.IsType<DeShortcutSpec>(
            DictationShortcutSpecFactory.Build(settings, CreateWriter(writerId))
        );

        Assert.Equal(trigger, spec.Trigger);
        Assert.Null(spec.OnCancelTrigger);
        Assert.Null(spec.OnCancelCommand);
        Assert.EndsWith("record start", spec.OnPressCommand);
        Assert.EndsWith("record stop", spec.OnReleaseCommand);
    }

    [Theory]
    [InlineData("gnome", RecordingMode.Toggle)]
    [InlineData("kde", RecordingMode.Toggle)]
    [InlineData("hyprland", RecordingMode.Toggle)]
    [InlineData("hyprland", RecordingMode.PushToTalk)]
    public void Build_SideSpecificModifierTrigger_StaysInAppBackend(string writerId, RecordingMode mode)
    {
        var settings = CreateSettings(mode, "Right Ctrl");

        Assert.Null(DictationShortcutSpecFactory.Build(settings, CreateWriter(writerId)));
    }

    [Theory]
    [InlineData("gnome")]
    [InlineData("kde")]
    public void Build_PushToTalk_ReturnsNullForPressOnlyWriter(string writerId)
    {
        var settings = CreateSettings(RecordingMode.PushToTalk);

        var spec = DictationShortcutSpecFactory.Build(settings, CreateWriter(writerId));

        Assert.Null(spec);
    }

    [Theory]
    [InlineData("hyprland")]
    [InlineData("sway")]
    [InlineData("gnome")]
    [InlineData("kde")]
    public void Build_Hybrid_ReturnsNullForEveryWriter(string writerId)
    {
        var settings = CreateSettings(RecordingMode.Hybrid);

        var spec = DictationShortcutSpecFactory.Build(settings, CreateWriter(writerId));

        Assert.Null(spec);
    }

    [Theory]
    [InlineData("sway")]
    [InlineData("hyprland")]
    [InlineData("gnome")]
    [InlineData("kde")]
    public void AppImageCommands_UseTheSameQuotedPathForSetupAndInstructions(string desktop)
    {
        var originalAppImage = Environment.GetEnvironmentVariable("APPIMAGE");
        var originalDesktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP");
        var swaySocket = Environment.GetEnvironmentVariable("SWAYSOCK");
        var hyprland = Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE");
        var path = Path.Join(_tempDir, "TypeWhisper (Build #2).AppImage");
        File.WriteAllText(path, "");
        try
        {
            Environment.SetEnvironmentVariable("SWAYSOCK", null);
            Environment.SetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE", null);
            Environment.SetEnvironmentVariable("APPIMAGE", path);
            Environment.SetEnvironmentVariable("XDG_CURRENT_DESKTOP", desktop);
            var writer = CreateWriter(desktop);
            var settings = CreateSettings(RecordingMode.Toggle);
            var command = $"\"{path}\"";
            var toggle = Assert.IsType<DeShortcutSpec>(DictationShortcutSpecFactory.Build(settings, writer));
            Assert.Equal(command, toggle.OnPressCommand);
            var configured = desktop == "hyprland" ? command.Replace("#", "##") : command;
            Assert.Contains(configured, writer.PreviewLines(toggle));

            using var hotkey = TestShortcutBackend.CreateHotkeyService();
            using var panel = new ShortcutsSectionViewModel(hotkey, settings, [], action => action());
            Assert.Equal(desktop == "sway" ? $"exec {command}" : configured, panel.CustomShortcutCommand);
            if (!writer.SupportsPushToTalk)
                return;

            settings.Update(current => current with { Mode = RecordingMode.PushToTalk });
            var push = Assert.IsType<DeShortcutSpec>(DictationShortcutSpecFactory.Build(settings, writer));
            Assert.Equal($"{command} record start", push.OnPressCommand);
            Assert.Equal($"{command} record stop", push.OnReleaseCommand);
            Assert.Equal($"{command} record cancel", push.OnCancelCommand);
            Assert.EndsWith($"{configured} record start", panel.PushToTalkPressSnippet);
            Assert.EndsWith($"{configured} record stop", panel.PushToTalkReleaseSnippet);
            Assert.Contains($"{configured} record cancel", writer.PreviewLines(push));
            Assert.Contains(configured, panel.DesktopInstructions);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SWAYSOCK", swaySocket);
            Environment.SetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE", hyprland);
            Environment.SetEnvironmentVariable("APPIMAGE", originalAppImage);
            Environment.SetEnvironmentVariable("XDG_CURRENT_DESKTOP", originalDesktop);
        }
    }

    [Fact]
    public void AppImageCommands_EscapeShellExpansionAndDesktopFieldCodes()
    {
        var original = Environment.GetEnvironmentVariable("APPIMAGE");
        var path = Path.Join(_tempDir, "Type \"QA\" $HOME `test` 100%.AppImage");
        File.WriteAllText(path, "");
        try
        {
            Environment.SetEnvironmentVariable("APPIMAGE", path);
            var settings = CreateSettings(RecordingMode.Toggle);
            var kde = new KdeShortcutWriter();
            var spec = Assert.IsType<DeShortcutSpec>(DictationShortcutSpecFactory.Build(settings, kde));
            Assert.Contains("""Type \"QA\" \$HOME \`test\` 100%.AppImage""", spec.OnPressCommand);
            var exec = kde.PreviewLines(spec).Split('\n').Single(line => line.StartsWith("Exec="));
            Assert.StartsWith("""Exec=/bin/sh -c "exec \\"\\$@\\"" typewhisper "/""", exec);
            Assert.EndsWith("100%%.AppImage\"", exec);

            File.Delete(path);
            Assert.Equal("typewhisper", DictationShortcutSpecFactory.ResolveGuiCommand(manual: true));
        }
        finally
        {
            Environment.SetEnvironmentVariable("APPIMAGE", original);
        }
    }

    [Fact]
    public void SwayCommands_KeepTheirShellQuoting()
    {
        var original = Environment.GetEnvironmentVariable("APPIMAGE");
        var originalDesktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP");
        var hyprland = Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE");
        var path = Path.Join(_tempDir, """Type "QA" \ $HOME.AppImage""");
        File.WriteAllText(path, "");
        try
        {
            Environment.SetEnvironmentVariable("APPIMAGE", path);
            Environment.SetEnvironmentVariable("XDG_CURRENT_DESKTOP", "sway");
            Environment.SetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE", null);
            // What Sway unescapes to the shell command "…/Type \"QA\" \\ \$HOME.AppImage".
            var configured = $"\"{_tempDir}" + """/Type \\\"QA\\\" \\\\ \$HOME.AppImage""" + '"';
            var writer = CreateWriter("sway");
            var settings = CreateSettings(RecordingMode.Toggle);
            var toggle = Assert.IsType<DeShortcutSpec>(DictationShortcutSpecFactory.Build(settings, writer));
            Assert.Contains($"space exec exec {configured}\n", writer.PreviewLines(toggle));

            using var hotkey = TestShortcutBackend.CreateHotkeyService();
            using var panel = new ShortcutsSectionViewModel(hotkey, settings, [], action => action());
            string? copied = null;
            panel.CopyCustomShortcutRequested += (_, text) => copied = text;
            panel.CopyCustomShortcutCommand.Execute(null);
            Assert.Equal($"exec {configured}", copied);
            Assert.Contains($"bindsym $mod+space exec exec {configured}\n", panel.DesktopInstructions);
            Assert.EndsWith($"space exec {configured} record start", panel.PushToTalkPressSnippet);
            Assert.EndsWith($"space exec {configured} record stop", panel.PushToTalkReleaseSnippet);

            settings.Update(current => current with { Mode = RecordingMode.PushToTalk });
            var push = Assert.IsType<DeShortcutSpec>(DictationShortcutSpecFactory.Build(settings, writer));
            var lines = writer.PreviewLines(push);
            Assert.Contains($"space exec {configured} record start\n", lines);
            Assert.Contains($"space exec {configured} record stop\n", lines);
            Assert.Contains($"Escape exec {configured} record cancel\n", lines);
        }
        finally
        {
            Environment.SetEnvironmentVariable("APPIMAGE", original);
            Environment.SetEnvironmentVariable("XDG_CURRENT_DESKTOP", originalDesktop);
            Environment.SetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE", hyprland);
        }
    }

    private SettingsService CreateSettings(RecordingMode mode, string trigger = "Ctrl+Shift+Space")
    {
        var settings = new SettingsService(Path.Join(_tempDir, "settings.json"));
        settings.Load();
        settings.Save(
            settings.Current with
            {
                Mode = mode,
                ToggleHotkey = trigger,
            }
        );
        return settings;
    }

    private static IDeShortcutWriter CreateWriter(string writerId)
    {
        return writerId switch
        {
            "hyprland" => new HyprlandShortcutWriter(),
            "sway" => new SwayShortcutWriter(),
            "gnome" => new GnomeShortcutWriter(),
            "kde" => new KdeShortcutWriter(),
            _ => throw new ArgumentOutOfRangeException(nameof(writerId), writerId, null),
        };
    }
}
