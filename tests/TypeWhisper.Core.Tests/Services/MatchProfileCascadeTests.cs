using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>Guards <see cref="ProfileService" />'s profile-match cascade: app/website/global tiers, priority ties, and manual override.</summary>
public sealed class MatchProfileCascadeTests : IDisposable
{
    private readonly string _filePath;
    private readonly ProfileService _sut;

    public MatchProfileCascadeTests()
    {
        _filePath = Path.GetTempFileName();
        _sut = new ProfileService(_filePath);
    }

    public void Dispose()
    {
        if (File.Exists(_filePath))
        {
            File.Delete(_filePath);
        }
    }

    [Fact]
    public void AppAndWebsiteBeatsWebsiteOnlyAndAppOnly()
    {
        _sut.AddProfile(
            NewProfile(
                "appAndSite",
                ["chrome"],
                ["docs.google.com"],
                1
            )
        );
        _sut.AddProfile(
            NewProfile(
                "siteOnly",
                [],
                ["docs.google.com"],
                100
            )
        );
        _sut.AddProfile(
            NewProfile("appOnly", ["chrome"], [], 100)
        );

        var result = _sut.MatchProfile("chrome", "https://docs.google.com/document/d/abc");

        Assert.Equal(MatchKind.AppAndWebsite, result.Kind);
        Assert.Equal("appAndSite", result.Profile?.Name);
        Assert.Equal("docs.google.com", result.MatchedDomain);
    }

    [Fact]
    public void WebsiteBeatsAppWhenAppAndWebsiteAbsent()
    {
        _sut.AddProfile(
            NewProfile("siteOnly", [], ["docs.google.com"], 1)
        );
        _sut.AddProfile(
            NewProfile("appOnly", ["chrome"], [], 100)
        );

        var result = _sut.MatchProfile("chrome", "https://docs.google.com/document/d/abc");

        Assert.Equal(MatchKind.Website, result.Kind);
        Assert.Equal("siteOnly", result.Profile?.Name);
    }

    [Fact]
    public void AppBeatsGlobalWhenWebsiteTiersEmpty()
    {
        _sut.AddProfile(NewProfile("global", [], [], 100));
        _sut.AddProfile(
            NewProfile("appOnly", ["chrome"], [], 1)
        );

        var result = _sut.MatchProfile("chrome", null);

        Assert.Equal(MatchKind.App, result.Kind);
        Assert.Equal("appOnly", result.Profile?.Name);
    }

    [Fact]
    public void GlobalUsedWhenNothingElseMatches()
    {
        _sut.AddProfile(NewProfile("global", [], [], 0));

        var result = _sut.MatchProfile("notepad", null);

        Assert.Equal(MatchKind.Global, result.Kind);
        Assert.Equal("global", result.Profile?.Name);
    }

    [Fact]
    public void WonByPriorityFlagsUniqueWinnerOverLowerPriorityPeer()
    {
        _sut.AddProfile(NewProfile("low", ["chrome"], [], 1));
        _sut.AddProfile(
            NewProfile("high", ["chrome"], [], 50)
        );

        var result = _sut.MatchProfile("chrome", null);

        Assert.Equal("high", result.Profile?.Name);
        Assert.Equal(1, result.CompetingProfileCount);
        Assert.True(result.WonByPriority);
    }

    [Fact]
    public void CompetingProfileCountReflectsPriorityTie()
    {
        _sut.AddProfile(NewProfile("a", ["chrome"], [], 50));
        _sut.AddProfile(NewProfile("b", ["chrome"], [], 50));

        var result = _sut.MatchProfile("chrome", null);

        Assert.Equal(MatchKind.App, result.Kind);
        Assert.Equal(2, result.CompetingProfileCount);
        Assert.False(result.WonByPriority);
    }

    [Fact]
    public void NoMatchReturnedWhenNothingApplies()
    {
        _sut.AddProfile(
            NewProfile("appOnly", ["chrome"], [], 0)
        );

        var result = _sut.MatchProfile("notepad", null);

        Assert.Equal(MatchKind.NoMatch, result.Kind);
        Assert.Null(result.Profile);
    }

    [Fact]
    public void ForcedProfileIdReturnsManualOverride()
    {
        var forced = NewProfile("forced", [], [], 0);
        _sut.AddProfile(forced);

        var result = _sut.MatchProfile("chrome", null, forced.Id);

        Assert.Equal(MatchKind.ManualOverride, result.Kind);
        Assert.Equal(forced.Id, result.Profile?.Id);
    }

    [Fact]
    public void AnyModeProfileMatchesWebsiteOnlyContext()
    {
        var anyProfile = NewProfile("any", ["chrome"], ["github.com"], 0, ProfileContextMatchMode.Any);
        _sut.AddProfile(anyProfile);

        var result = _sut.MatchProfile("firefox", "https://github.com/typewhisper");

        Assert.Equal(MatchKind.Website, result.Kind);
        Assert.Equal(anyProfile.Id, result.Profile?.Id);
        Assert.Equal("github.com", result.MatchedDomain);
    }

    [Fact]
    public void AnyModeProfileMatchesAppOnlyContext()
    {
        var anyProfile = NewProfile("any", ["antigravity"], ["perplexity.ai"], 0, ProfileContextMatchMode.Any);
        _sut.AddProfile(anyProfile);

        var result = _sut.MatchProfile("antigravity", null);

        Assert.Equal(MatchKind.App, result.Kind);
        Assert.Equal(anyProfile.Id, result.Profile?.Id);
        Assert.Null(result.MatchedDomain);
    }

    [Fact]
    public void AnyModeProfileWithBothHitsIsAppAndWebsite()
    {
        var anyProfile = NewProfile("any", ["chrome"], ["github.com"], 0, ProfileContextMatchMode.Any);
        _sut.AddProfile(anyProfile);

        var result = _sut.MatchProfile("chrome", "https://github.com/x");

        Assert.Equal(MatchKind.AppAndWebsite, result.Kind);
        Assert.Equal(anyProfile.Id, result.Profile?.Id);
        Assert.Equal("github.com", result.MatchedDomain);
    }

    [Fact]
    public void AnyModePartialHitRanksBelowFullHit()
    {
        var anyProfile = NewProfile("any", ["firefox"], ["github.com"], 100, ProfileContextMatchMode.Any);
        _sut.AddProfile(anyProfile);
        var allProfile = NewProfile("all", ["chrome"], ["github.com"], 1);
        _sut.AddProfile(allProfile);

        var result = _sut.MatchProfile("chrome", "https://github.com/x");

        Assert.Equal(MatchKind.AppAndWebsite, result.Kind);
        Assert.Equal(allProfile.Id, result.Profile?.Id);
        Assert.Equal("github.com", result.MatchedDomain);
    }

    [Fact]
    public void AnyModeWebsiteHitBeatsAppOnlyProfile()
    {
        var anyProfile = NewProfile("any", ["chrome"], ["github.com"], 1, ProfileContextMatchMode.Any);
        _sut.AddProfile(anyProfile);
        var appProfile = NewProfile("app", ["firefox"], [], 100);
        _sut.AddProfile(appProfile);

        var result = _sut.MatchProfile("firefox", "https://github.com/x");

        Assert.Equal(MatchKind.Website, result.Kind);
        Assert.Equal(anyProfile.Id, result.Profile?.Id);
        Assert.Equal("github.com", result.MatchedDomain);
    }

    [Fact]
    public void AnyModeAppHitCompetesOnPriorityInAppTier()
    {
        var anyProfile = NewProfile("any", ["firefox"], ["github.com"], 1, ProfileContextMatchMode.Any);
        _sut.AddProfile(anyProfile);
        var appProfile = NewProfile("app", ["firefox"], [], 5);
        _sut.AddProfile(appProfile);

        var result = _sut.MatchProfile("firefox", null);

        Assert.Equal(MatchKind.App, result.Kind);
        Assert.Equal(appProfile.Id, result.Profile?.Id);
        Assert.Null(result.MatchedDomain);
        Assert.True(result.WonByPriority);
    }

    [Fact]
    public void AllModeProfileStillRequiresBothContexts()
    {
        _sut.AddProfile(NewProfile("website", ["chrome"], ["github.com"], 0));
        _sut.AddProfile(NewProfile("app", ["antigravity"], ["perplexity.ai"], 0));

        Assert.Equal(MatchKind.NoMatch, _sut.MatchProfile("firefox", "https://github.com/typewhisper").Kind);
        Assert.Equal(MatchKind.NoMatch, _sut.MatchProfile("antigravity", null).Kind);
    }

    [Theory]
    [InlineData("www.p3.test", "https://p3.test/")]
    [InlineData("www.github.io", "https://github.io/")]
    [InlineData("*.www.example.test", "https://docs.www.example.test/")]
    [InlineData("https://p4.test", "https://www.p4.test/")]
    [InlineData("https://p5.test/", "http://sub.p5.test/")]
    [InlineData("p6.test/", "https://p6.test/other")]
    [InlineData("p7.test/page", "https://p7.test/")]
    [InlineData("p8.test:19954", "http://p8.test:8080/")]
    [InlineData("*.p12.test/*", "https://p12.test/")]
    [InlineData("*.p12.test/*", "https://sub.p12.test/")]
    [InlineData("https://www.p13.test/page", "https://p13.test/another")]
    [InlineData("https://www.bücher.test/path", "https://xn--bcher-kva.test/")]
    [InlineData("localhost:8080", "http://localhost/")]
    [InlineData("intranet", "http://intranet/")]
    [InlineData("https://intranet:8090/page", "http://intranet/")]
    [InlineData("[::1]:8080", "http://[::1]/")]
    [InlineData("my_host.test", "https://my_host.test/page")]
    [InlineData("https://my_host.test:8080/page", "https://sub.my_host.test/")]
    [InlineData("*.my_host.test", "https://sub.my_host.test/")]
    [InlineData("_internal.example.test", "https://_internal.example.test/")]
    [InlineData("_internal.example.test", "https://sub._internal.example.test/")]
    [InlineData("example.test", "https://_internal.example.test/")]
    [InlineData("dev_box", "http://dev_box:3000/")]
    public void SavedAddressesMatchByDomain(string pattern, string url)
    {
        _sut.AddProfile(NewProfile("site", [], [pattern], 0));

        var reloaded = new ProfileService(_filePath);
        Assert.Equal(MatchKind.Website, reloaded.MatchProfile("firefox", url).Kind);
    }

    [Theory]
    [InlineData("www.example.test", "https://notexample.test/")]
    [InlineData("www.github.io", "https://other.github.io/")]
    [InlineData("https://www.co.uk/", "https://other.co.uk/")]
    [InlineData("*.example.test/path", "https://example.test.evil/")]
    [InlineData("https://docs.example.test/path", "https://example.test/")]
    [InlineData("https://www.example.test/?redirect=other.test", "https://other.test/")]
    [InlineData("*.test", "https://other.test/")]
    [InlineData("www.com", "https://other.com/")]
    [InlineData("com", "https://other.com/")]
    [InlineData("intranet", "https://other.intranet/")]
    [InlineData("www.www.example.test", "https://example.test/")]
    [InlineData("www.127.0.0.1", "https://127.0.0.1/")]
    [InlineData("127.0.0.1", "https://other.127.0.0.1/")]
    [InlineData("https://example.test@evil.test", "https://evil.test/")]
    [InlineData("*example.test", "https://example.test/")]
    [InlineData(".example.test", "https://example.test/")]
    [InlineData("https://", "https://other.test/")]
    [InlineData("a＜b.test", "https://a＜b.test/")]
    [InlineData("a℀b.test", "https://a℀b.test/")]
    [InlineData("a¨b.test", "https://a¨b.test/")]
    [InlineData("-my_host.test", "https://-my_host.test/")]
    [InlineData("my_host-.test", "https://my_host-.test/")]
    public void InvalidOrUnrelatedWebsiteRulesNeverTurnIntoGlobalMatches(string pattern, string url)
    {
        _sut.AddProfile(NewProfile("site", [], [pattern], 0));
        Assert.Equal(MatchKind.NoMatch, _sut.MatchProfile("firefox", url).Kind);
        Assert.Equal(MatchKind.NoMatch, _sut.MatchProfile("editor", null).Kind);
    }

    [Fact]
    public void MatchedDomainDoesNotEchoPrivatePartsOfAnOldAddress()
    {
        _sut.AddProfile(NewProfile("site", [], ["https://example.test:445/private?token=secret"], 0));
        Assert.Equal("example.test", _sut.MatchProfile(null, "https://example.test/").MatchedDomain);
    }

    [Theory]
    [InlineData("xn--bcher-kva.test", "https://bücher.test/a")]
    [InlineData("bücher.test", "https://xn--bcher-kva.test/a")]
    [InlineData("BÜCHER.test", "https://xn--bcher-kva.test/a")]
    [InlineData("xn--bcher-kva.test", "https://shop.bücher.test/")]
    [InlineData("bücher.test", "https://shop.xn--bcher-kva.test/")]
    [InlineData("*.xn--bcher-kva.test", "https://bücher.test/")]
    [InlineData("*.bücher.test", "https://shop.xn--bcher-kva.test/")]
    [InlineData("[::1]", "https://[::1]:8080/")]
    public void UrlPatternMatchesEquivalentIdnHostForms(string pattern, string url)
    {
        var profile = NewProfile("idn", [], [pattern], 0);
        _sut.AddProfile(profile);

        var result = _sut.MatchProfile(null, url);

        Assert.Equal(MatchKind.Website, result.Kind);
        Assert.Equal(profile.Id, result.Profile?.Id);
        Assert.Equal(pattern, result.MatchedDomain);
    }

    [Theory]
    [InlineData("bücher.test", "https://xbücher.test/")]
    [InlineData("bücher.test", "https://bücher.test.evil/")]
    [InlineData("bücher.test", "https://evil.test/?u=bücher.test")]
    [InlineData("bücher.test", "https://bucher.test/")]
    [InlineData("xn--bcher-kva.test", "https://bϋcher.test/")]
    [InlineData("bücher.test", "not a url")]
    public void UrlPatternRejectsDifferentIdnHosts(string pattern, string url)
    {
        _sut.AddProfile(NewProfile("idn", [], [pattern], 0));

        Assert.Equal(MatchKind.NoMatch, _sut.MatchProfile(null, url).Kind);
    }

    private static Profile NewProfile(
        string name,
        IReadOnlyList<string> processNames,
        IReadOnlyList<string> urlPatterns,
        int priority,
        ProfileContextMatchMode contextMatchMode = ProfileContextMatchMode.All
    )
    {
        return new Profile
        {
            Id = Guid.NewGuid().ToString(),
            Name = name,
            IsEnabled = true,
            Priority = priority,
            ProcessNames = processNames,
            UrlPatterns = urlPatterns,
            ContextMatchMode = contextMatchMode,
        };
    }
}
