using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class DictationOrchestratorDeferredUrlTests
{
    private static readonly ActiveWindowSnapshot s_tabA =
        new("firefox", "Alpha — Mozilla Firefox", "42", "firefox", "gnome-shell");

    [Fact]
    public void Same_window_and_title_keeps_the_deferred_url()
    {
        Assert.True(DictationOrchestrator.IsSameWindowAndTab(s_tabA, s_tabA with { }));
    }

    [Fact]
    public void Tab_switch_in_the_same_window_discards_the_deferred_url()
    {
        var tabB = s_tabA with { Title = "Beta — Mozilla Firefox" };

        Assert.False(DictationOrchestrator.IsSameWindowAndTab(s_tabA, tabB));
    }

    [Fact]
    public void Different_owner_pid_discards_the_deferred_url()
    {
        var owned = s_tabA with { ProcessId = 100 };

        Assert.False(DictationOrchestrator.IsSameWindowAndTab(owned, owned with { ProcessId = 200 }));
        Assert.True(DictationOrchestrator.IsSameWindowAndTab(owned, owned with { }));
        Assert.False(DictationOrchestrator.IsSameWindowAndTab(owned, s_tabA));
    }

    [Fact]
    public void Same_title_cannot_override_changed_or_missing_identity()
    {
        Assert.False(DictationOrchestrator.IsSameWindowAndTab(s_tabA, s_tabA with { Source = "xdotool" }));
        Assert.False(DictationOrchestrator.IsSameWindowAndTab(s_tabA, s_tabA with { WindowId = null }));
        Assert.False(DictationOrchestrator.IsSameWindowAndTab(s_tabA, s_tabA with { ProcessName = "chrome" }));
        Assert.False(DictationOrchestrator.IsSameWindowAndTab(s_tabA, s_tabA with { AppId = "chrome" }));
        Assert.False(DictationOrchestrator.IsSameWindowAndTab(s_tabA, s_tabA with { ProcessIdUnresolved = true }));
    }

    [Fact]
    public void Missing_owner_is_not_a_known_desktop_target()
    {
        Assert.True(DictationOrchestrator.IsUnidentifiedWindow(null));
        Assert.True(DictationOrchestrator.IsUnidentifiedWindow(s_tabA with { ProcessIdUnresolved = true }));
        Assert.True(DictationOrchestrator.IsUnidentifiedWindow(s_tabA with { ProcessName = null, AppId = null }));
        Assert.False(DictationOrchestrator.IsUnidentifiedWindow(s_tabA with { ProcessName = "gedit", AppId = null }));
    }

    [Theory]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, true, false)]
    [InlineData(null, null, false, true)]
    public void Unknown_site_only_disables_the_sources_the_rule_forbids(
        bool? screen, bool? clipboard, bool expectedScreen, bool expectedClipboard)
    {
        var settings = AppSettings.Default with { ScreenContextEnabled = false, ClipboardContextEnabled = true };
        var rule = new Profile { Id = "private", Name = "Private", UrlPatterns = ["private.example"],
            ScreenContextOverride = screen, ClipboardContextOverride = clipboard };
        var unrelated = rule with { UrlPatterns = [], ScreenContextOverride = false, ClipboardContextOverride = false };

        Assert.Equal((expectedScreen, expectedClipboard), DictationOrchestrator.RespectWebsiteOptOuts(
            [rule, unrelated, unrelated with { UrlPatterns = ["other.example"], IsEnabled = false }], settings, true, true));
        Assert.Equal((false, false), DictationOrchestrator.RespectWebsiteOptOuts([rule], settings, false, false));
    }

    [Fact]
    public void Different_window_discards_the_deferred_url()
    {
        Assert.False(DictationOrchestrator.IsSameWindowAndTab(s_tabA, s_tabA with { WindowId = "43" }));
    }

    [Fact]
    public void Missing_snapshot_discards_the_deferred_url()
    {
        Assert.False(DictationOrchestrator.IsSameWindowAndTab(null, s_tabA));
        Assert.False(DictationOrchestrator.IsSameWindowAndTab(s_tabA, null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_title_discards_the_deferred_url(string? title)
    {
        var untitled = s_tabA with { Title = title };

        Assert.False(DictationOrchestrator.IsSameWindowAndTab(untitled, untitled with { }));
        Assert.False(DictationOrchestrator.IsSameWindowAndTab(s_tabA, untitled));
        Assert.False(DictationOrchestrator.IsSameWindowAndTab(untitled, s_tabA));
    }

    [Fact]
    public void Reported_url_accepts_an_untitled_window_but_not_a_tab_switch()
    {
        var untitled = s_tabA with { Title = null };
        var tabB = s_tabA with { Title = "Beta — Mozilla Firefox" };

        Assert.True(DictationOrchestrator.IsSameWindowAndTab(untitled, untitled with { }, allowUntitled: true));
        Assert.False(DictationOrchestrator.IsSameWindowAndTab(untitled, untitled with { WindowId = "43" }, allowUntitled: true));
        Assert.False(DictationOrchestrator.IsSameWindowAndTab(s_tabA, tabB, allowUntitled: true));
        Assert.False(DictationOrchestrator.IsSameWindowAndTab(s_tabA, untitled, allowUntitled: true));
    }
}
