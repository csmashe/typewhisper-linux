using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>
///     A browser extension's report picks the website profile at dictation start, also in a browser
///     whose address bar TypeWhisper can't read.
/// </summary>
public sealed class DictationBrowserExtensionContextTests
{
    private const string BrowserProcess = "unlisted-browser";
    private const string BrowserTitle = "Docs — Unlisted Browser";
    private const string PrivateUrl = "https://docs.example.com/private";
    private const string PublicUrl = "https://public.example.org/";

    // The extension named the tab recording started in, so its address holds while a timer changes the title.
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(PrivateUrl, PrivateUrl, "42", PrivateUrl, false)]
    [InlineData(PublicUrl, PublicUrl, "42", PublicUrl, true)]
    [InlineData(PublicUrl, PrivateUrl, "42", null, false)]
    [InlineData(PublicUrl, null, "42", null, false)]
    [InlineData(PublicUrl, PublicUrl, "43", null, false)]
    public Task ChangingTitleOfAReportedTabRequiresASecondAddressReadInTheSameWindow(
        string reported, string? read, string windowId, string? expectedUrl, bool clipboardAllowed) =>
        BoundedTest.RunAsync(async () =>
        {
            var reads = 0;
            await using var fixture = new OrchestratorCompositionFixture(
                focusedApp: ("firefox", "Timer 1 — Mozilla Firefox"), focusedWindowId: "42",
                readAddressBar: _ =>
                {
                    reads++;
                    return read;
                });
            await ConfigureContextAsync(fixture);
            ReportTab(fixture, reported, "Timer 1");
            ChangeTitleAfterRecordingStarts(fixture, "Timer 2 — Mozilla Firefox", windowId);

            await DictateAsync(fixture, "Draft this message.");

            var record = Assert.Single(fixture.History.Records);
            Assert.Equal(expectedUrl, record.AppUrl);
            Assert.Equal(expectedUrl == PrivateUrl ? "Private" : "General", record.ProfileName);
            Assert.Equal(windowId == "42" ? 1 : 0, reads);
            Assert.Equal(clipboardAllowed ? 1 : 0, fixture.InsertionPlatform.ClipboardContextReads);
            Assert.Equal(clipboardAllowed, record.ClipboardContextApplied);
        });

    // A tab switch looks the same as a timer here, so neither site's profile may decide.
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(PrivateUrl)]
    [InlineData(PublicUrl)]
    public Task ChangingTitleWithoutAReportNeverUsesTheAddress(string url) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture(
                focusedApp: ("firefox", "Timer 1 — Mozilla Firefox"), focusedWindowId: "42",
                readAddressBar: window =>
                {
                    window.Focus("firefox", "Other — Mozilla Firefox", "42");
                    return url;
                });
            await ConfigureContextAsync(fixture);

            await DictateAsync(fixture, "Draft this message.");

            var record = Assert.Single(fixture.History.Records);
            Assert.Null(record.AppUrl);
            Assert.Equal("General", record.ProfileName);
            Assert.Equal(0, fixture.InsertionPlatform.ClipboardContextReads);
        });

    // The report belongs to the tab switched to, not the one recording started in.
    [Fact]
    [Trait("Category", "Integration")]
    public Task ChangingTitleWithAnotherTabsReportNeverUsesTheAddress() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture(
                focusedApp: ("firefox", "Private — Mozilla Firefox"), focusedWindowId: "42", readAddressBar: _ => PublicUrl);
            await ConfigureContextAsync(fixture);
            ReportTab(fixture, PublicUrl, "Public");
            ChangeTitleAfterRecordingStarts(fixture, "Public — Mozilla Firefox", "42");

            await DictateAsync(fixture, "Draft this message.");

            Assert.Null(Assert.Single(fixture.History.Records).AppUrl);
            Assert.Equal(0, fixture.InsertionPlatform.ClipboardContextReads);
        });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("firefox", false, true, false)]
    [InlineData(BrowserProcess, true, true, false)]
    [InlineData("firefox", false, false, true)]
    [InlineData("gedit", false, true, true)]
    [InlineData("", false, true, false)]
    public Task UnknownWebsiteRespectsOptOutBeforeReadingClipboard(
        string process, bool reportWithoutAddress, bool enabled, bool clipboardAllowed) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture(focusedApp: (process, "Draft"));
            await ConfigureContextAsync(fixture, enabled);
            if (reportWithoutAddress)
                Assert.NotNull(fixture.Provider.GetRequiredService<BrowserExtensionContextStore>()
                    .Report("extension", true, null, null, new ActiveWindowSnapshot(process, "Draft", null, null, "integration-scripted")));

            await DictateAsync(fixture, "Draft this message.");

            Assert.Equal(clipboardAllowed ? 1 : 0, fixture.InsertionPlatform.ClipboardContextReads);
            Assert.Equal(clipboardAllowed, Assert.Single(fixture.History.Records).ClipboardContextApplied);
        });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("Public", "Private — Firefox", false)]
    [InlineData("Public", "Public - Private — Firefox", false)]
    [InlineData("Public", "Public — Firefox", true)]
    [InlineData("Public", "Public - Google Chrome", true)]
    [InlineData("Public", null, false)]
    [InlineData(null, "Private — Firefox", false)]
    public Task ExtensionReportMustIdentifyTheCurrentTabBeforeAllowingClipboard(
        string? tabTitle, string? focusedTitle, bool allowed) =>
        BoundedTest.RunAsync(async () =>
        {
            var chrome = focusedTitle == "Public - Google Chrome";
            var process = chrome ? "chrome" : "firefox";
            await using var fixture = new OrchestratorCompositionFixture(
                focusedApp: (process, focusedTitle), focusedWindowId: "42");
            await ConfigureContextAsync(fixture);
            var store = fixture.Provider.GetRequiredService<BrowserExtensionContextStore>();
            Assert.NotNull(store.Report("extension", true, PublicUrl, tabTitle,
                new ActiveWindowSnapshot(process, chrome ? focusedTitle : "Public — Firefox", "42", null, "integration-scripted")));

            await DictateAsync(fixture, "Draft this message.");

            Assert.Equal(allowed ? 1 : 0, fixture.InsertionPlatform.ClipboardContextReads);
            if (!allowed && tabTitle is not null && focusedTitle is not null)
                Assert.Null(Assert.Single(fixture.History.Records).AppUrl);
        });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(null, null)]
    [InlineData("42", 123)]
    public Task PartialExtensionWindowIdentityCannotGrantClipboardAccess(string? reportWindow, int? reportPid) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture(
                focusedApp: ("firefox", "Docs"), focusedWindowId: "42");
            await ConfigureContextAsync(fixture);
            var store = fixture.Provider.GetRequiredService<BrowserExtensionContextStore>();
            Assert.NotNull(store.Report("extension", true, PublicUrl, "Docs",
                new ActiveWindowSnapshot("firefox", "Docs", reportWindow, null, "integration-scripted", reportPid)));

            await DictateAsync(fixture, "Draft this message.");

            Assert.Equal(0, fixture.InsertionPlatform.ClipboardContextReads);
        });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("Other tab", "42")]
    [InlineData("Timer 2", "43")]
    public Task SwitchingDuringSecondReadRejectsTheAddressAndItsCache(string finalTitle, string finalId) =>
        BoundedTest.RunAsync(async () =>
        {
            var reads = 0;
            await using var fixture = new OrchestratorCompositionFixture(
                focusedApp: ("firefox", "Timer 1"), focusedWindowId: "42", readAddressBar: window =>
                {
                    window.Focus("firefox", finalTitle, finalId);
                    return ++reads == 1 ? PublicUrl : null;
                });
            await ConfigureContextAsync(fixture);
            ReportTab(fixture, PublicUrl, "Timer 1");
            ChangeTitleAfterRecordingStarts(fixture, "Timer 2", "42");

            await DictateAsync(fixture, "Draft this message.");

            Assert.Equal(1, reads);
            Assert.Null(Assert.Single(fixture.History.Records).AppUrl);
            Assert.Equal(0, fixture.InsertionPlatform.ClipboardContextReads);
            var service = fixture.Provider.GetRequiredService<ActiveWindowService>();
            var snapshot = new ActiveWindowSnapshot("firefox", "Timer 2", "42", null, "integration-scripted");
            Assert.Null(service.ReadAddressBarUrl(snapshot, isPolling: true).Url);
            Assert.Equal(2, reads);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task ATitleGuessCannotConfirmAChangingWebsite() =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture(
                focusedApp: ("zen", "Inbox Mail — Zen Browser"), focusedWindowId: "42", readAddressBar: window =>
                {
                    window.Focus("zen", "New Mail — Zen Browser", "42");
                    return null;
                });
            await ConfigureContextAsync(fixture);

            await DictateAsync(fixture, "Draft this message.");

            Assert.Null(Assert.Single(fixture.History.Records).AppUrl);
            Assert.Equal(0, fixture.InsertionPlatform.ClipboardContextReads);
        });

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("missing", "Private", 0)]
    [InlineData("disabled", "Private", 0)]
    [InlineData("general", "General", 1)]
    public Task OnlyAnActiveForcedProfileBypassesWebsiteMatching(string forcedId, string expected, int reads) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture(
                focusedApp: ("firefox", "Docs"), focusedWindowId: "42", readAddressBar: _ => PrivateUrl);
            await ConfigureContextAsync(fixture);
            fixture.Provider.GetRequiredService<IProfileService>().AddProfile(
                new Profile { Id = "disabled", Name = "Disabled", IsEnabled = false });

            await DictateAsync(fixture, "Draft this message.", forcedId);

            Assert.Equal(expected, Assert.Single(fixture.History.Records).ProfileName);
            Assert.Equal(reads, fixture.InsertionPlatform.ClipboardContextReads);
        });

    [Fact]
    [Trait("Category", "Integration")]
    public Task MissingWebsiteCannotReuseAnEarlierDictationsClipboardOrOverrideInheritedPrivacy() =>
        BoundedTest.RunAsync(async () =>
        {
            var reads = 0;
            await using var fixture = new OrchestratorCompositionFixture(
                focusedApp: ("firefox", "Docs"), focusedWindowId: "42", readAddressBar: _ => ++reads == 1 ? PublicUrl : null);
            await ConfigureContextAsync(fixture, clipboardOverride: null);
            await DictateAsync(fixture, "First message.");
            Assert.True(Assert.Single(fixture.History.Records).ClipboardContextApplied);
            fixture.Llm.EnqueueStream("Second message.");

            await DictateAsync(fixture, "Second message.");

            Assert.Equal(1, fixture.InsertionPlatform.ClipboardContextReads);
            var second = Assert.Single(fixture.History.Records, record => record.RawText == "Second message.");
            Assert.Null(second.AppUrl);
            Assert.False(second.ClipboardContextApplied);
        });

    private static void ReportTab(OrchestratorCompositionFixture fixture, string url, string title) =>
        Assert.NotNull(fixture.Provider.GetRequiredService<BrowserExtensionContextStore>().Report("extension", true, url, title,
            new ActiveWindowSnapshot("firefox", title, "42", null, "integration-scripted")));

    private static void ChangeTitleAfterRecordingStarts(OrchestratorCompositionFixture fixture, string title, string windowId)
    {
        var queries = 0;
        fixture.ActiveWindow!.OnQuery = () =>
        {
            if (++queries == 2)
                fixture.ActiveWindow.Focus("firefox", title, windowId);
        };
    }

    private static async Task ConfigureContextAsync(
        OrchestratorCompositionFixture fixture, bool enabled = true, bool? clipboardOverride = false)
    {
        var profiles = fixture.Provider.GetRequiredService<IProfileService>();
        profiles.AddProfile(new Profile { Id = "general", Name = "General", CleanupLevelOverride = CleanupLevel.Medium,
            ClipboardContextOverride = true });
        profiles.AddProfile(new Profile { Id = "private", Name = "Private", CleanupLevelOverride = CleanupLevel.Medium,
            UrlPatterns = ["docs.example.com"], ClipboardContextOverride = clipboardOverride, IsEnabled = enabled });
        await fixture.InsertionPlatform.SetClipboardTextAsync("synthetic clipboard");
        fixture.Llm.EnqueueStream("Draft this message.");
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("https://docs.example.com/page", "Best regards")]
    [InlineData("https://other.example.com/", "Sig.")]
    [InlineData(null, "Sig.")]
    public Task ReportedTabSelectsTheWebsiteProfile(string? reportedUrl, string expected)
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture(focusedApp: (BrowserProcess, BrowserTitle));
            SeedWebsiteProfile(fixture);
            var store = fixture.Provider.GetRequiredService<BrowserExtensionContextStore>();
            Assert.NotNull(store.Report(
                "extension-1",
                true,
                reportedUrl,
                "Docs",
                new ActiveWindowSnapshot(BrowserProcess, BrowserTitle, null, null, "integration-scripted")
            ));

            var result = await DictateAsync(fixture, "Sig.");

            Assert.Equal(expected, result.Text);
        });
    }

    [Fact]
    [Trait("Category", "Integration")]
    public Task ReportedTabSelectsTheWebsiteProfileWhenTheWindowHasNoTitle()
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture(focusedApp: (BrowserProcess, null));
            SeedWebsiteProfile(fixture);
            var store = fixture.Provider.GetRequiredService<BrowserExtensionContextStore>();
            Assert.NotNull(store.Report(
                "extension-1",
                true,
                "https://docs.example.com/page",
                "Docs",
                new ActiveWindowSnapshot(BrowserProcess, null, null, null, "integration-scripted")
            ));

            var result = await DictateAsync(fixture, "Sig.");

            Assert.Equal("Best regards", result.Text);
        });
    }

    [Fact]
    [Trait("Category", "Integration")]
    public Task WithoutAReportTheWebsiteProfileIsNotSelected()
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture(focusedApp: (BrowserProcess, BrowserTitle));
            SeedWebsiteProfile(fixture);

            var result = await DictateAsync(fixture, "Sig.");

            Assert.Equal("Sig.", result.Text);
        });
    }

    private static void SeedWebsiteProfile(OrchestratorCompositionFixture fixture)
    {
        fixture.Settings.Update(current => current.WithLanguageHints(["en"]));
        fixture.Provider.GetRequiredService<IProfileService>().AddProfile(
            new Profile { Id = "docs", Name = "Docs", UrlPatterns = ["docs.example.com"] });
        fixture.Provider.GetRequiredService<ISnippetService>().AddSnippet(new Snippet
        {
            Id = "docs-sig", Trigger = "sig", Replacement = "Best regards",
            TriggerMode = SnippetTriggerMode.ExactPhrase, ProfileIds = ["docs"],
        });
    }

    private static async Task<DictationSessionResult> DictateAsync(
        OrchestratorCompositionFixture fixture, string transcript, string? forcedId = null)
    {
        fixture.Plugin.EnqueueText(transcript);
        var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync(forcedId));
        Assert.True(sessionId > 0);
        fixture.FeedNonSilentAudio();
        var resultTask = fixture.WaitForResultAsync(sessionId);
        await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
        return await BoundedTest.WaitAsync(resultTask);
    }
}
