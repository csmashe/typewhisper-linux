using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class DictationLiveTargetTests
{
    private const string Default = "plugin:cloud:one";

    private static readonly Profile s_local = new() { Id = "local", Name = "Local", TranscriptionModelOverride = "plugin:local:two" };
    private static readonly Profile s_global = new() { Id = "global", Name = "Global" };
    private static readonly Profile s_browser = new() { Id = "browser", Name = "Browser", ProcessNames = ["firefox"] };

    // The website is read after the window, and the match that follows takes any better profile.
    [Fact]
    public void WhileTheWebsiteIsRead_OnlyAProfileThatCanStillWinWithholdsTheModel()
    {
        Assert.Null(ModelWith(null, s_local));
        Assert.Null(ModelWith(null, s_local with { ProcessNames = ["Firefox"] }));
        Assert.Null(ModelWith(s_global, s_local with { ProcessNames = ["firefox"] }));
        Assert.Null(ModelWith(s_browser, s_local with { UrlPatterns = ["bank.example"] }));

        Assert.Equal(Default, ModelWith(null, s_local with { ProcessNames = ["editor"] }));
        Assert.Equal(Default, ModelWith(null, s_local with { HotkeyData = "Ctrl+Alt+K" }));
        Assert.Equal(Default, ModelWith(null, s_local with { ProcessNames = ["firefox"], IsEnabled = false }));
        Assert.Equal(Default, ModelWith(s_global, s_local));
        Assert.Equal(Default, ModelWith(s_browser, s_local));
        Assert.Equal(Default, ModelWith(s_browser, s_local with { ProcessNames = ["firefox"] }));
    }

    private static string? ModelWith(Profile? matched, Profile added)
    {
        var profiles = new List<Profile>();
        var target = DictationLiveTarget.ForActiveWindow(
            () => profiles, () => AppSettings.Default with { SelectedModelId = Default }, CancellationToken.None);
        target.WindowMatched(matched, "firefox", websiteMayFollow: true);
        profiles.Add(added);
        return target.ModelId;
    }
}
