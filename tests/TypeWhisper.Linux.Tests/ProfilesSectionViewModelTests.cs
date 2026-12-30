using System.Reflection;
using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class ProfilesSectionViewModelTests : IDisposable
{
    private readonly HotkeyService _hotkeys = TestShortcutBackend.CreateHotkeyService();
    private readonly string _tempDir = TestPaths.CreateTempDirectory(
        "TypeWhisper.ProfilesSectionViewModelTests"
    );
    private readonly UiOperationGuard _uiOperations = new(
        Mock.Of<IErrorLogService>(),
        _ => Task.CompletedTask,
        (operation, reason) => $"{operation} failed: {reason}"
    );

    public void Dispose()
    {
        _hotkeys.Dispose();
        try
        {
            TestPaths.DeleteDirectory(_tempDir);
        }
        catch
        {
            // Best-effort cleanup for temp test directories.
        }
    }

    [Fact]
    public void WebsiteRules_NormalizeAndDeduplicatePastedAddressesBeforeSaving()
    {
        var service = CreateProfileService();
        using var manager = CreatePluginManager();
        var sut = CreateWebsiteEditor(service, manager);
        sut.AddProfileCommand.Execute(null);
        foreach (var input in new[] { " https://WWW.Example.test:8000/user?q=secret ", "www.example.test/", "*.docs.test/*" })
        {
            sut.UrlPatternInput = input;
            sut.AddUrlPatternChipCommand.Execute(null);
        }

        Assert.Equal(["www.example.test", "*.docs.test"], sut.UrlPatternChips);
        sut.UrlPatternInput = "other.test:8080/page";
        sut.SaveProfileCommand.Execute(null);

        Assert.Equal(["www.example.test", "*.docs.test", "other.test"], Assert.Single(service.Profiles).UrlPatterns);
    }

    [Theory]
    [InlineData(".example.com")]
    [InlineData("*example.com")]
    [InlineData("user@example.com")]
    [InlineData("https://example.com@evil.com/path")]
    [InlineData("ftp://example.com")]
    [InlineData("not a domain")]
    [InlineData("https://")]
    [InlineData("example.com:99999")]
    [InlineData("example.com:")]
    [InlineData("foo..example.com")]
    [InlineData("www.")]
    [InlineData("*.com")]
    [InlineData("a＜b.test")]
    [InlineData("-my_host.test")]
    public void WebsiteRules_InvalidInputStaysEditableAndCannotBeSaved(string pattern)
    {
        var service = CreateProfileService();
        using var manager = CreatePluginManager();
        var sut = CreateWebsiteEditor(service, manager);
        sut.AddProfileCommand.Execute(null);
        var before = Assert.Single(service.Profiles);
        sut.EditName = "Unsaved";
        sut.UrlPatternInput = pattern;

        sut.AddUrlPatternChipCommand.Execute(null);
        sut.SaveProfileCommand.Execute(null);

        Assert.Equal(pattern, sut.UrlPatternInput);
        Assert.Empty(sut.UrlPatternChips);
        Assert.Equal(before, Assert.Single(service.Profiles));
    }

    [Fact]
    public void WebsiteRules_UnderscoreHostsCanBeAddedAndSavedNextToOlderOnes()
    {
        var service = CreateProfileService();
        var original = new Profile { Id = "site", Name = "Site", UrlPatterns = ["my_host.test"] };
        service.AddProfile(original);
        using var manager = CreatePluginManager();
        var sut = CreateWebsiteEditor(service, manager);
        sut.SelectedProfile = original;
        sut.UrlPatternInput = "https://dev_box.test:8080/page";
        sut.AddUrlPatternChipCommand.Execute(null);
        sut.EditName = "Changed";
        sut.SaveProfileCommand.Execute(null);

        Assert.False(sut.HasInvalidUrlPattern);
        var saved = Assert.Single(service.Profiles);
        Assert.Equal("Changed", saved.Name);
        Assert.Equal(["my_host.test", "dev_box.test"], saved.UrlPatterns);
    }

    [Theory]
    [InlineData("-", false, false, null)]
    [InlineData(" ", false, false, null)]
    [InlineData("about:blank", true, false, "about:blank")]
    [InlineData("chrome://newtab", true, false, "newtab")]
    [InlineData("https://user:private-key@example.test/", true, false, "example.test")]
    [InlineData("https://www.example.test:8443/page", true, true, "www.example.test")]
    public void LiveContext_SeparatesADetectedUrlFromOneThatCanBecomeARule(
        string url, bool detected, bool canAdd, string? text)
    {
        using var manager = CreatePluginManager();
        var sut = CreateWebsiteEditor(CreateProfileService(), manager);
        sut.CurrentUrl = "https://before.test/";
        var changed = new List<string?>();
        var commandChanges = 0;
        sut.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        sut.AddCurrentUrlRuleCommand.CanExecuteChanged += (_, _) => commandChanges++;

        sut.CurrentUrl = url;

        Assert.Equal(detected, sut.HasCurrentUrl);
        Assert.Equal(!detected, sut.ShowNoBrowserUrlHint);
        Assert.Equal(canAdd, sut.CanAddCurrentUrlRule);
        Assert.Equal(canAdd, sut.AddCurrentUrlRuleCommand.CanExecute(null));
        if (text is not null)
            Assert.Equal(text, sut.CurrentUrlText);
        Assert.Contains(nameof(sut.HasCurrentUrl), changed);
        Assert.Contains(nameof(sut.CurrentUrlText), changed);
        Assert.Equal(1, commandChanges);
    }

    [Fact]
    public void WebsiteRules_LiveContextAddsOnlyTheDomainAndIgnoresFileUrls()
    {
        var service = CreateProfileService();
        using var manager = CreatePluginManager();
        var sut = CreateWebsiteEditor(service, manager);
        sut.AddProfileCommand.Execute(null);
        sut.CurrentUrl = "https://www.example.test:8443/page";
        Assert.Equal("www.example.test", sut.CurrentUrlPattern);
        sut.AddCurrentUrlRuleCommand.Execute(null);
        sut.AddCurrentUrlRuleCommand.Execute(null);
        Assert.Equal(["www.example.test"], sut.UrlPatternChips);
        sut.CurrentUrl = "file:///home/test/private.txt";
        Assert.Empty(sut.CurrentUrlPattern);
    }

    [Fact]
    public void WebsiteRules_EditingAnOlderProfileKeepsItScopedUntilInvalidEntriesAreRemoved()
    {
        var service = CreateProfileService();
        var original = new Profile { Id = "site", Name = "Site",
            UrlPatterns = ["https://www.example.test/page", "www.example.test", "*bad"] };
        service.AddProfile(original);
        using var manager = CreatePluginManager();
        var sut = CreateWebsiteEditor(service, manager);
        sut.SelectedProfile = original;
        sut.EditName = "Changed";
        sut.SaveProfileCommand.Execute(null);

        Assert.True(sut.HasInvalidUrlPattern);
        Assert.Equal(original, Assert.Single(service.Profiles));
        sut.RemoveUrlPatternChipCommand.Execute("*bad");
        Assert.False(sut.HasInvalidUrlPattern);
        sut.SaveProfileCommand.Execute(null);
        Assert.Equal(["www.example.test"], Assert.Single(service.Profiles).UrlPatterns);
        Assert.Equal(MatchKind.Website, service.MatchProfile("chrome", "https://example.test/").Kind);
    }

    private ProfilesSectionViewModel CreateWebsiteEditor(IProfileService profiles, PluginManager manager) =>
        new(profiles, CreateActiveWindowService().Object, manager,
            new PromptActionService(Path.Join(_tempDir, "prompt-actions.json")), _hotkeys,
            Mock.Of<IDetectionFailureTracker>(), new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(), _uiOperations);

    [Fact]
    public void Constructor_SeedsGlobalDefaultModelOption()
    {
        var service = CreateProfileService();
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));

        var sut = new ProfilesSectionViewModel(
            service,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );

        var option = Assert.Single(sut.ModelOptions);
        Assert.Null(option.Value);
        Assert.Equal("Use global default", option.Label);
    }

    [Fact]
    public void SavingAProfile_KeepsAModelItsEngineNoLongerLists()
    {
        const string retired = "plugin:test-engine:retired";
        var service = CreateProfileService();
        service.AddProfile(new Profile { Id = "docs", Name = "Docs", TranscriptionModelOverride = retired });
        var engine = new Mock<ITranscriptionEngineRole>();
        engine.SetupGet(role => role.PluginId).Returns("test-engine");
        engine.SetupGet(role => role.ProviderDisplayName).Returns("Test engine");
        engine.SetupGet(role => role.TranscriptionModels).Returns([new PluginModelInfo("listed", "Listed")]);
        using var pluginManager = CreatePluginManager();
        PluginManagerTestAccess.SetTranscriptionEngines(pluginManager, [engine.Object]);
        var sut = new ProfilesSectionViewModel(
            service,
            CreateActiveWindowService().Object,
            pluginManager,
            new PromptActionService(Path.Join(_tempDir, "prompt-actions.json")),
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );

        sut.SelectedProfile = sut.Profiles.Single();
        Assert.Equal("Test engine — retired", sut.SelectedModelOption?.Label);
        sut.EditName = "Docs 2";
        sut.SaveProfileCommand.Execute(null);

        var profile = Assert.Single(service.Profiles);
        Assert.Equal("Docs 2", profile.Name);
        Assert.Equal(retired, profile.TranscriptionModelOverride);
    }

    [Fact]
    public void BrowserSetupResult_names_skipped_firefox_profiles()
    {
        var originalLanguage = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            var result = new BrowserAccessibilitySetupHelper.SetupResult(true, "Browser accessibility enabled.")
            {
                SkippedFirefoxProfiles = ["qa.default", "work"],
            };

            var message = ProfilesSectionViewModel.FormatBrowserSetupResult(result);

            Assert.Equal(
                Loc.Instance.GetString("Profiles.BrowserSetupPartialFirefox", "qa.default, work"),
                message
            );
            Assert.Contains("qa.default, work", message, StringComparison.Ordinal);
        }
        finally
        {
            Loc.Instance.CurrentLanguage = originalLanguage;
        }
    }

    [Fact]
    public void Failed_browserSetupResult_with_skipped_profiles_adds_retry_guidance()
    {
        var originalLanguage = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            var result = new BrowserAccessibilitySetupHelper.SetupResult(
                false,
                "Could not enable browser accessibility.",
                "Firefox accessibility: Could not write to: qa.default."
            )
            {
                SkippedFirefoxProfiles = ["qa.default"],
            };

            Assert.Equal(
                "Could not enable browser accessibility. Firefox accessibility: Could not write to: qa.default. "
                + Loc.Instance["Profiles.BrowserSetupFirefoxRetry"],
                ProfilesSectionViewModel.FormatBrowserSetupResult(result)
            );
        }
        finally
        {
            Loc.Instance.CurrentLanguage = originalLanguage;
        }
    }

    [Fact]
    public void BrowserSetupResult_gives_encoding_guidance_for_non_utf8_profiles()
    {
        var originalLanguage = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            var result = new BrowserAccessibilitySetupHelper.SetupResult(true, "Browser accessibility enabled.")
            {
                NonUtf8FirefoxProfiles = ["qa-utf16le.default", "qa-utf16be.default"],
            };

            var message = ProfilesSectionViewModel.FormatBrowserSetupResult(result);

            Assert.Equal(
                Loc.Instance.GetString(
                    "Profiles.BrowserSetupPartialFirefoxEncoding",
                    "qa-utf16le.default, qa-utf16be.default"
                ),
                message
            );
            Assert.Contains("UTF-8", message, StringComparison.Ordinal);
            Assert.DoesNotContain("writable", message, StringComparison.Ordinal);
        }
        finally
        {
            Loc.Instance.CurrentLanguage = originalLanguage;
        }
    }

    [Fact]
    public void BrowserSetupResult_with_both_failures_names_each_remedy()
    {
        var originalLanguage = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            var result = new BrowserAccessibilitySetupHelper.SetupResult(true, "Browser accessibility enabled.")
            {
                SkippedFirefoxProfiles = ["locked.default"],
                NonUtf8FirefoxProfiles = ["utf16.default"],
            };

            Assert.Equal(
                Loc.Instance.GetString("Profiles.BrowserSetupPartialFirefox", "locked.default")
                + " "
                + Loc.Instance.GetString("Profiles.BrowserSetupFirefoxEncodingRetry", "utf16.default"),
                ProfilesSectionViewModel.FormatBrowserSetupResult(result)
            );
        }
        finally
        {
            Loc.Instance.CurrentLanguage = originalLanguage;
        }
    }

    [Fact]
    public void BrowserSetupResult_without_skipped_profiles_keeps_success_wording()
    {
        var originalLanguage = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            var result = new BrowserAccessibilitySetupHelper.SetupResult(true, "Browser accessibility enabled.");

            Assert.Equal(
                Loc.Instance.GetString("Profiles.BrowserSetupSuccess", "Browser accessibility enabled."),
                ProfilesSectionViewModel.FormatBrowserSetupResult(result)
            );
        }
        finally
        {
            Loc.Instance.CurrentLanguage = originalLanguage;
        }
    }

    [Fact]
    public void German_browserSetupResult_has_no_english_summary()
    {
        var originalLanguage = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "de";
            var result = new BrowserAccessibilitySetupHelper.SetupResult(true, "Browser accessibility enabled.");

            var message = ProfilesSectionViewModel.FormatBrowserSetupResult(result);

            Assert.StartsWith("Browser-Barrierefreiheit aktiviert. Starte deine Browser neu", message, StringComparison.Ordinal);
            Assert.DoesNotContain("enabled", message, StringComparison.Ordinal);
        }
        finally
        {
            Loc.Instance.CurrentLanguage = originalLanguage;
        }
    }

    [Fact]
    public void German_browserRevertResult_words_every_part_in_german()
    {
        var originalLanguage = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "de";
            var result = new BrowserAccessibilitySetupHelper.SetupResult(
                true,
                "Browser accessibility integration removed. Removed launchers: firefox.desktop."
            )
            {
                LeftEnvFile = true,
                RemovedLaunchers = ["firefox.desktop", "chromium.desktop"],
                CleanedFirefoxProfiles = ["qa.default"],
                SkippedFirefoxProfiles = ["work"],
            };

            Assert.Equal(
                "Browser-Barrierefreiheitsintegration entfernt. "
                + "Die Umgebungsdatei wurde beibehalten, da sie nicht von TypeWhisper stammt. "
                + "Entfernte Starter: firefox.desktop, chromium.desktop. "
                + "Bereinigte Firefox-Profile: qa.default. "
                + "user.js konnte in diesen Firefox-Profilen nicht aktualisiert werden: work. "
                + "Starte deine Browser neu, damit die Änderung wirksam wird.",
                ProfilesSectionViewModel.FormatBrowserRevertResult(result)
            );
        }
        finally
        {
            Loc.Instance.CurrentLanguage = originalLanguage;
        }
    }

    [Fact]
    public void Browser_result_follows_an_interface_language_switch()
    {
        var originalLanguage = Loc.Instance.CurrentLanguage;
        var service = CreateProfileService();
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            var sut = new ProfilesSectionViewModel(
                service,
                activeWindow.Object,
                pluginManager,
                promptActions,
                _hotkeys,
                Mock.Of<IDetectionFailureTracker>(),
                new GnomeWindowCallsSetupHelper(),
                new BrowserAccessibilitySetupHelper(),
                _uiOperations
            );
            var result = new BrowserAccessibilitySetupHelper.SetupResult(true, "ignored")
            {
                RemovedLaunchers = ["firefox.desktop"],
            };

            sut.ShowBrowserStatusResult(() => ProfilesSectionViewModel.FormatBrowserRevertResult(result));
            Assert.StartsWith("Browser accessibility integration removed.", sut.BrowserAccessibilityStatusMessage, StringComparison.Ordinal);

            Loc.Instance.CurrentLanguage = "de";

            Assert.Equal(
                ProfilesSectionViewModel.FormatBrowserRevertResult(result),
                sut.BrowserAccessibilityStatusMessage
            );
            Assert.StartsWith("Browser-Barrierefreiheitsintegration entfernt.", sut.BrowserAccessibilityStatusMessage, StringComparison.Ordinal);
        }
        finally
        {
            Loc.Instance.CurrentLanguage = originalLanguage;
        }
    }

    [Fact]
    public void Plain_browserRevertResult_names_only_the_removal()
    {
        var originalLanguage = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            var result = new BrowserAccessibilitySetupHelper.SetupResult(true, "ignored");

            Assert.Equal(
                "Browser accessibility integration removed. Restart your browsers for the change to take effect.",
                ProfilesSectionViewModel.FormatBrowserRevertResult(result)
            );
        }
        finally
        {
            Loc.Instance.CurrentLanguage = originalLanguage;
        }
    }

    [Fact]
    public void LanguageChange_RecomputesBrowserStatusState()
    {
        var originalLanguage = Loc.Instance.CurrentLanguage;
        var originalSessionType = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE");
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", "wayland");
            var activeWindow = CreateActiveWindowService();
            using var pluginManager = CreatePluginManager();
            var sut = new ProfilesSectionViewModel(
                CreateProfileService(),
                activeWindow.Object,
                pluginManager,
                new PromptActionService(Path.Join(_tempDir, "browser-status-prompt-actions.json")),
                _hotkeys,
                Mock.Of<IDetectionFailureTracker>(),
                new GnomeWindowCallsSetupHelper(),
                new BrowserAccessibilitySetupHelper(),
                _uiOperations
            );
            // The state depends on this machine's browser setup; any of the three must follow.
            string[] keys = ["Profiles.BrowserStatusConfigured", "Profiles.BrowserStatusPartial", "Profiles.BrowserStatusDisabled"];
            var english = sut.BrowserAccessibilityStatusMessage;
            var key = Assert.Single(keys, k => Loc.Instance[k] == english);

            Loc.Instance.CurrentLanguage = "de";

            Assert.Equal(Loc.Instance[key], sut.BrowserAccessibilityStatusMessage);
            Assert.NotEqual(english, sut.BrowserAccessibilityStatusMessage);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", originalSessionType);
            Loc.Instance.CurrentLanguage = originalLanguage;
        }
    }

    [Fact]
    public void Constructor_DoesNotInspectActiveWindow()
    {
        var service = CreateProfileService();
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));

        _ = new ProfilesSectionViewModel(
            service,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );

        activeWindow.VerifyNoOtherCalls();
    }

    [Fact]
    public void LanguageChange_RebuildsLocalizedOptions_PreservesSelectionsWithoutPersisting()
    {
        var originalLanguage = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            var profiles = new Mock<IProfileService>();
            profiles.SetupGet(service => service.Profiles).Returns([]);
            var activeWindow = CreateActiveWindowService();
            using var pluginManager = CreatePluginManager();
            var promptActions = new PromptActionService(
                Path.Join(_tempDir, "localized-prompt-actions.json")
            );
            var sut = new ProfilesSectionViewModel(
                profiles.Object,
                activeWindow.Object,
                pluginManager,
                promptActions,
                _hotkeys,
                Mock.Of<IDetectionFailureTracker>(),
                new GnomeWindowCallsSetupHelper(),
                new BrowserAccessibilitySetupHelper(),
                _uiOperations
            )
            {
                EditStylePreset = ProfileStylePreset.Developer,
                EditHotkeyBehavior = ProfileHotkeyBehavior.ProcessSelectedText,
                EditContextMatchMode = ProfileContextMatchMode.All,
                EditCleanupLevelOverride = CleanupLevel.High,
                EditWhisperModeOverride = true,
                EditDeveloperFormattingOverride = false,
            };

            var styleBefore = sut.SelectedStylePresetOption!;
            var hotkeyBefore = sut.SelectedHotkeyBehaviorOption!;
            var contextMatchBefore = sut.SelectedContextMatchModeOption!;
            var cleanupBefore = sut.SelectedCleanupOverrideOption!;
            var whisperBefore = sut.SelectedWhisperModeOption!;
            var modelDefaultBefore = sut.ModelOptions[0];
            var promptDefaultBefore = sut.PromptActionOptions[0];
            HashSet<string?> expectedPropertyChanges =
            [
                nameof(ProfilesSectionViewModel.SelectedContextMatchModeOption),
                nameof(ProfilesSectionViewModel.SelectedContextMatchModeHint),
                nameof(ProfilesSectionViewModel.Summary),
                nameof(ProfilesSectionViewModel.SelectedProfileSummary),
                nameof(ProfilesSectionViewModel.SelectedProfileDisplayName),
                nameof(ProfilesSectionViewModel.MatchStatusText),
            ];
            HashSet<string?> propertyChanges = [];

            sut.StylePresetOptions.CollectionChanged += (_, _) =>
                sut.SelectedStylePresetOption = null;
            sut.HotkeyBehaviorOptions.CollectionChanged += (_, _) =>
                sut.SelectedHotkeyBehaviorOption = null;
            sut.ContextMatchModeOptions.CollectionChanged += (_, _) =>
                sut.SelectedContextMatchModeOption = null;
            sut.CleanupOverrideOptions.CollectionChanged += (_, _) =>
                sut.SelectedCleanupOverrideOption = null;
            sut.PropertyChanged += (_, args) =>
            {
                propertyChanges.Add(args.PropertyName);

                // ReSharper disable once InvertIf -- the positive form states the property this handler reacts to.
                if (args.PropertyName == nameof(ProfilesSectionViewModel.WhisperModeOptions))
                {
                    sut.SelectedWhisperModeOption = null;
                    sut.SelectedDeveloperFormattingOverrideOption = null;
                }
            };

            Loc.Instance.CurrentLanguage = "de";

            Assert.Superset(expectedPropertyChanges, propertyChanges);
            Assert.NotEqual(styleBefore.Label, sut.SelectedStylePresetOption?.Label);
            Assert.NotSame(styleBefore, sut.SelectedStylePresetOption);
            Assert.Equal(ProfileStylePreset.Developer, sut.EditStylePreset);
            Assert.NotEqual(hotkeyBefore.Label, sut.SelectedHotkeyBehaviorOption?.Label);
            Assert.NotSame(hotkeyBefore, sut.SelectedHotkeyBehaviorOption);
            Assert.Equal(ProfileHotkeyBehavior.ProcessSelectedText, sut.EditHotkeyBehavior);
            Assert.Equal(ProfileContextMatchMode.All, sut.SelectedContextMatchModeOption!.Value);
            Assert.NotSame(contextMatchBefore, sut.SelectedContextMatchModeOption);
            Assert.Contains(sut.ContextMatchModeOptions, option => ReferenceEquals(option, sut.SelectedContextMatchModeOption));
            Assert.Equal("App und Website", sut.SelectedContextMatchModeOption.Label);
            Assert.NotEqual(cleanupBefore.Label, sut.SelectedCleanupOverrideOption?.Label);
            Assert.NotSame(cleanupBefore, sut.SelectedCleanupOverrideOption);
            Assert.Equal(CleanupLevel.High, sut.EditCleanupLevelOverride);
            Assert.NotEqual(whisperBefore.Label, sut.SelectedWhisperModeOption?.Label);
            Assert.True(sut.EditWhisperModeOverride);
            Assert.False(sut.EditDeveloperFormattingOverride);
            Assert.NotEqual(modelDefaultBefore.Label, sut.ModelOptions[0].Label);
            Assert.NotEqual(promptDefaultBefore.Label, sut.PromptActionOptions[0].Label);
            profiles.Verify(
                service => service.UpdateProfile(It.IsAny<Profile>()),
                Times.Never
            );
        }
        finally
        {
            Loc.Instance.CurrentLanguage = originalLanguage;
        }
    }

    [Fact]
    public void ToggleProfileEnabled_UsesAtomicServiceOperationAndRefreshesProfiles()
    {
        var profile = CreateEditableProfile(hotkeyData: "Alt+F8") with { IsEnabled = false };
        var committed = profile with { IsEnabled = true };
        var profiles = new Mock<IProfileService>();
        profiles
            .SetupSequence(service => service.Profiles)
            .Returns([profile])
            .Returns([profile])
            .Returns([committed]);
        profiles
            .Setup(service => service.ToggleProfileEnabled(profile.Id))
            .Returns(committed);
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        var sut = new ProfilesSectionViewModel(
            profiles.Object,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );

        sut.ToggleProfileEnabledCommand.Execute(profile);

        profiles.Verify(service => service.ToggleProfileEnabled(profile.Id), Times.Once);
        profiles.Verify(service => service.UpdateProfile(It.IsAny<Profile>()), Times.Never);
        Assert.True(Assert.Single(sut.Profiles).IsEnabled);
    }

    [Fact]
    public void ToggleProfileEnabled_CollidingDisabledProfile_DoesNotCallAtomicToggleAndShowsFeedback()
    {
        var profile = CreateEditableProfile(hotkeyData: "Alt+F8") with { IsEnabled = false };
        var profiles = CreateProfileServiceMock(profile);
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        promptActions.AddAction(
            new PromptAction
            {
                Id = "enabled-action",
                Name = "Enabled action",
                SystemPrompt = "x",
                HotkeyKey = "Alt+F8",
            }
        );
        var sut = new ProfilesSectionViewModel(
            profiles.Object,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );

        sut.ToggleProfileEnabledCommand.Execute(profile);

        profiles.Verify(service => service.ToggleProfileEnabled(profile.Id), Times.Never);
        Assert.Equal(profile, sut.SelectedProfile);
        Assert.False(string.IsNullOrWhiteSpace(sut.HotkeyValidationMessage));
        Assert.Equal(sut.HotkeyValidationMessage, sut.SaveValidationMessage);
    }

    [Fact]
    public void ToggleProfileEnabled_ProcessSelectedTextWithoutEnabledAction_DoesNotEnable()
    {
        var profile = CreateEditableProfile(hotkeyData: "Meta+F9") with
        {
            IsEnabled = false,
            HotkeyBehavior = ProfileHotkeyBehavior.ProcessSelectedText,
            PromptActionId = "missing-action",
        };
        var profiles = CreateProfileServiceMock(profile);
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        var sut = new ProfilesSectionViewModel(
            profiles.Object,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );

        sut.ToggleProfileEnabledCommand.Execute(profile);

        profiles.Verify(service => service.ToggleProfileEnabled(profile.Id), Times.Never);
        Assert.Equal(profile, sut.SelectedProfile);
        Assert.Equal(
            Loc.Instance["Profiles.HotkeyPromptActionRequired"],
            sut.HotkeyValidationMessage
        );
    }

    [Fact]
    public void ToggleProfileEnabled_DisablingProfile_NeverRunsActivationGate()
    {
        var profile = CreateEditableProfile(hotkeyData: "Ctrl+NoSuchKey") with
        {
            HotkeyBehavior = ProfileHotkeyBehavior.ProcessSelectedText,
            PromptActionId = "missing-action",
        };
        var committed = profile with { IsEnabled = false };
        var profiles = new Mock<IProfileService>();
        profiles
            .SetupSequence(service => service.Profiles)
            .Returns([profile])
            .Returns([committed]);
        profiles
            .Setup(service => service.ToggleProfileEnabled(profile.Id))
            .Returns(committed);
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        var sut = new ProfilesSectionViewModel(
            profiles.Object,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );

        sut.ToggleProfileEnabledCommand.Execute(profile);

        profiles.Verify(service => service.ToggleProfileEnabled(profile.Id), Times.Once);
        Assert.False(Assert.Single(sut.Profiles).IsEnabled);
        Assert.Null(sut.HotkeyValidationMessage);
    }

    [Fact]
    public void ToggleProfileEnabled_PersistenceFailure_KeepsTheDraft()
    {
        var profile = CreateEditableProfile();
        var profiles = CreateProfileServiceMock(profile);
        profiles
            .Setup(service => service.ToggleProfileEnabled(profile.Id))
            .Throws(new IOException("disk full"));
        using var pluginManager = CreatePluginManager();
        var sut = new ProfilesSectionViewModel(
            profiles.Object,
            CreateActiveWindowService().Object,
            pluginManager,
            new PromptActionService(Path.Join(_tempDir, "prompt-actions.json")),
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        )
        {
            EditName = "Unsaved draft",
        };

        sut.ToggleProfileEnabledCommand.Execute(profile);

        Assert.Equal("Unsaved draft", sut.EditName);
        Assert.True(sut.HasUnsavedEdits);
    }

    [Fact]
    public void AddProfile_PersistenceFailure_DoesNotEscapeAndResyncsAndPresents()
    {
        var committed = CreateEditableProfile();
        var profiles = new Mock<IProfileService>();
        profiles.SetupGet(service => service.Profiles).Returns([committed]);
        profiles
            .Setup(service => service.AddProfile(It.IsAny<Profile>()))
            .Throws(new IOException("disk full"));
        var presented = new List<string>();
        var uiOperations = new UiOperationGuard(
            Mock.Of<IErrorLogService>(),
            message =>
            {
                presented.Add(message);
                return Task.CompletedTask;
            },
            (operation, reason) => $"{operation} failed: {reason}"
        );
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        var sut = new ProfilesSectionViewModel(
            profiles.Object,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            uiOperations
        );

        var exception = Record.Exception(() => sut.AddProfileCommand.Execute(null));

        Assert.Null(exception);
        Assert.Equal(committed, Assert.Single(sut.Profiles));
        Assert.Equal(committed, sut.SelectedProfile);
        Assert.Equal(committed.Name, sut.EditName);
        Assert.Equal(["Add failed: disk full"], presented);
    }

    [Fact]
    public void ContextMatchModeSelector_IsVisibleOnlyWhenBothRuleTypesPresent()
    {
        var service = CreateProfileService();
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));

        var sut = new ProfilesSectionViewModel(
            service,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );
        sut.AddProfileCommand.Execute(null);
        Assert.False(sut.IsContextMatchModeVisible);
        var visibilityChanges = 0;
        sut.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ProfilesSectionViewModel.IsContextMatchModeVisible))
            {
                // ReSharper disable once AccessToModifiedClosure -- the counter is reset between phases on purpose; the handler reads the live value.
                visibilityChanges++;
            }
        };
        sut.ProcessNameInput = "chrome";
        sut.AddProcessNameChipCommand.Execute(null);
        Assert.False(sut.IsContextMatchModeVisible);
        Assert.True(visibilityChanges > 0);
        visibilityChanges = 0;
        sut.UrlPatternInput = "github.com";
        sut.AddUrlPatternChipCommand.Execute(null);
        Assert.True(sut.IsContextMatchModeVisible);
        Assert.True(visibilityChanges > 0);
        sut.RemoveProcessNameChipCommand.Execute("chrome");
        Assert.False(sut.IsContextMatchModeVisible);
    }

    [Fact]
    public void AddProfile_DefaultsContextMatchModeToAny()
    {
        var service = CreateProfileService();
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));

        var sut = new ProfilesSectionViewModel(
            service,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );
        sut.AddProfileCommand.Execute(null);

        Assert.Equal(ProfileContextMatchMode.Any, sut.EditContextMatchMode);
        Assert.Equal(ProfileContextMatchMode.Any, Assert.Single(service.Profiles).ContextMatchMode);
    }

    [Fact]
    public void SelectingLegacyProfile_LoadsAllContextMatchMode()
    {
        var service = CreateProfileService();
        var legacy = new Profile
        {
            Id = "legacy",
            Name = "Legacy",
            ProcessNames = ["chrome"],
            UrlPatterns = ["github.com"],
        };
        service.AddProfile(legacy);
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));

        var sut = new ProfilesSectionViewModel(
            service,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );
        sut.AddProfileCommand.Execute(null);
        sut.SelectedProfile = legacy;

        Assert.Equal(ProfileContextMatchMode.All, sut.EditContextMatchMode);
    }

    [Fact]
    public void SaveProfile_PersistsContextMatchMode()
    {
        var service = CreateProfileService();
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));

        var sut = new ProfilesSectionViewModel(
            service,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );
        sut.AddProfileCommand.Execute(null);
        sut.ProcessNameInput = "chrome";
        sut.AddProcessNameChipCommand.Execute(null);
        sut.UrlPatternInput = "github.com";
        sut.AddUrlPatternChipCommand.Execute(null);
        sut.EditContextMatchMode = ProfileContextMatchMode.All;
        sut.SaveProfileCommand.Execute(null);

        Assert.Equal(ProfileContextMatchMode.All, Assert.Single(service.Profiles).ContextMatchMode);

        var legacy = new Profile
        {
            Id = "legacy",
            Name = "Legacy",
            ProcessNames = ["chrome"],
            UrlPatterns = ["github.com"],
        };
        service.AddProfile(legacy);
        sut.SelectedProfile = legacy;
        sut.EditContextMatchMode = ProfileContextMatchMode.Any;
        sut.SaveProfileCommand.Execute(null);

        Assert.Equal(ProfileContextMatchMode.Any, service.Profiles.Single(profile => profile.Id == legacy.Id).ContextMatchMode);
    }

    [Fact]
    public void SelectingAProfileWithARetiredModelShowsAndSavesTheCurrentModel()
    {
        var service = CreateProfileService();
        using var pluginManager = CreatePluginManager();
        PluginManagerTestAccess.SetTranscriptionEngines(pluginManager, [new RenamedModelEngine()]);
        var sut = new ProfilesSectionViewModel(
            service,
            CreateActiveWindowService().Object,
            pluginManager,
            new PromptActionService(Path.Join(_tempDir, "prompt-actions.json")),
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );
        var profile = new Profile
        {
            Id = "renamed",
            Name = "Renamed",
            ProcessNames = ["firefox"],
            TranscriptionModelOverride = "plugin:test.renamed:model-v1",
        };
        service.AddProfile(profile);

        sut.SelectedProfile = profile;

        Assert.Equal("plugin:test.renamed:model-v2", sut.EditModelId);
        sut.SaveProfileCommand.Execute(null);
        Assert.Equal(
            "plugin:test.renamed:model-v2",
            service.Profiles.Single(saved => saved.Id == "renamed").TranscriptionModelOverride
        );
    }

    [Fact]
    public void ARetiredModelSurvivesTheCatalogArrivingAfterTheProfileWasSelected()
    {
        var service = CreateProfileService();
        using var pluginManager = CreatePluginManager();
        var sut = new ProfilesSectionViewModel(
            service,
            CreateActiveWindowService().Object,
            pluginManager,
            new PromptActionService(Path.Join(_tempDir, "prompt-actions.json")),
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );
        var profile = new Profile
        {
            Id = "renamed",
            Name = "Renamed",
            ProcessNames = ["firefox"],
            TranscriptionModelOverride = "plugin:test.renamed:model-v1",
        };
        service.AddProfile(profile);
        sut.SelectedProfile = profile;

        PluginManagerTestAccess.SetTranscriptionEngines(pluginManager, [new RenamedModelEngine()]);
        typeof(ProfilesSectionViewModel)
            .GetMethod("RefreshModelOptions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(sut, null);

        Assert.Equal("plugin:test.renamed:model-v2", sut.EditModelId);
        Assert.False(sut.HasUnsavedEdits);
        sut.SaveProfileCommand.Execute(null);
        Assert.Equal(
            "plugin:test.renamed:model-v2",
            service.Profiles.Single(saved => saved.Id == "renamed").TranscriptionModelOverride
        );
    }

    private sealed class RenamedModelEngine : ITranscriptionEngineRole
    {
        public string PluginId => "test.renamed";
        public string ProviderId => "renamed";
        public string ProviderDisplayName => "Renamed";
        public bool IsConfigured => true;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels =>
            [new("model-v2", "Model v2") { FormerIds = ["model-v1"] }];
        public string SelectedModelId => "model-v2";
        public bool SupportsTranslation => false;

        public void SelectModel(string modelId) { }

        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct) =>
            Task.FromResult(new PluginTranscriptionResult("", "en", 0));
    }

    [Fact]
    public void SaveProfile_PersistsConfiguredOverrides()
    {
        var service = CreateProfileService();
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));

        var sut = new ProfilesSectionViewModel(
            service,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );
        sut.AddProfileCommand.Execute(null);

        sut.EditName = "Docs";
        sut.ProcessNameInput = "firefox";
        sut.AddProcessNameChipCommand.Execute(null);
        sut.ProcessNameInput = "chrome";
        sut.AddProcessNameChipCommand.Execute(null);
        sut.UrlPatternInput = "docs.google.com";
        sut.AddUrlPatternChipCommand.Execute(null);
        sut.UrlPatternInput = "*.github.com";
        sut.AddUrlPatternChipCommand.Execute(null);
        sut.EditLanguage = "de";
        sut.EditTask = "translate";
        sut.EditTranslationTarget = "en";
        sut.EditWhisperModeOverride = true;
        sut.EditModelId = "plugin:com.typewhisper.sherpa-onnx:parakeet";
        sut.EditStylePreset = ProfileStylePreset.Developer;
        sut.EditCleanupLevelOverride = CleanupLevel.Light;
        sut.EditDeveloperFormattingOverride = false;
        sut.SelectedAutoEnterModeOption =
            sut.AutoEnterModeOptions.Single(option => option.Value == ProfileAutoEnterMode.Always);
        sut.SaveProfileCommand.Execute(null);

        var profile = Assert.Single(service.Profiles);
        Assert.Equal("Docs", profile.Name);
        Assert.Equal(["firefox", "chrome"], profile.ProcessNames);
        Assert.Equal(["docs.google.com", "*.github.com"], profile.UrlPatterns);
        Assert.Equal("de", profile.InputLanguage);
        Assert.Equal("translate", profile.SelectedTask);
        Assert.Equal("en", profile.TranslationTarget);
        Assert.True(profile.WhisperModeOverride);
        Assert.Equal(
            "plugin:com.typewhisper.sherpa-onnx:parakeet",
            profile.TranscriptionModelOverride
        );
        Assert.Equal(ProfileStylePreset.Developer, profile.StylePreset);
        Assert.Equal(CleanupLevel.Light, profile.CleanupLevelOverride);
        Assert.False(profile.DeveloperFormattingOverride);
        Assert.Equal(ProfileAutoEnterMode.Always, profile.AutoEnterMode);
    }

    [Fact]
    public void SaveProfile_PersistsTheTargetApp_AndRefusesAPath()
    {
        var service = CreateProfileService();
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        var sut = new ProfilesSectionViewModel(
            service,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );
        sut.AddProfileCommand.Execute(null);
        Assert.False(sut.HasTargetApp);

        sut.EditTargetApp = "/usr/bin/discord";
        sut.EditTargetAppSubmitWithoutFieldCheck = true;
        Assert.True(sut.IsTargetAppInvalid);
        sut.SaveProfileCommand.Execute(null);
        Assert.Null(Assert.Single(service.Profiles).TargetAppProcessName);

        sut.EditTargetApp = " discord ";
        Assert.False(sut.IsTargetAppInvalid);
        sut.SaveProfileCommand.Execute(null);
        var saved = Assert.Single(service.Profiles);
        Assert.Equal("discord", saved.TargetAppProcessName);
        Assert.True(saved.TargetAppSubmitWithoutFieldCheck);

        // Clearing the app drops its Enter opt-in too, so the profile goes back to inserting where you dictate.
        sut.EditTargetApp = "";
        sut.SaveProfileCommand.Execute(null);
        saved = Assert.Single(service.Profiles);
        Assert.Null(saved.TargetAppProcessName);
        Assert.False(saved.TargetAppSubmitWithoutFieldCheck);

        sut.SelectedProfile = null;
        Assert.Equal("", sut.EditTargetApp);
    }

    [Fact]
    public void SaveProfile_PersistenceFailure_DoesNotEscapeAndResyncsAndPresents()
    {
        var committed = CreateEditableProfile() with { Name = "Committed" };
        var profiles = new Mock<IProfileService>();
        profiles.SetupGet(service => service.Profiles).Returns([committed]);
        profiles
            .Setup(service => service.UpdateProfile(It.IsAny<Profile>()))
            .Throws(new UnauthorizedAccessException("read-only profile store"));
        var presented = new List<string>();
        var uiOperations = new UiOperationGuard(
            Mock.Of<IErrorLogService>(),
            message =>
            {
                presented.Add(message);
                return Task.CompletedTask;
            },
            (operation, reason) => $"{operation} failed: {reason}"
        );
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        var sut = new ProfilesSectionViewModel(
            profiles.Object,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            uiOperations
        )
        {
            EditName = "Unsaved draft",
        };

        var exception = Record.Exception(() => sut.SaveProfileCommand.Execute(null));

        Assert.Null(exception);
        Assert.Equal(committed, Assert.Single(sut.Profiles));
        Assert.Equal(committed, sut.SelectedProfile);
        Assert.Equal("Committed", sut.EditName);
        Assert.Equal(["Save failed: read-only profile store"], presented);
    }

    [Fact]
    public void SaveProfile_KeepsAppAndWebsiteLeftInTheFields()
    {
        var service = CreateProfileService();
        using var pluginManager = CreatePluginManager();
        var sut = CreateViewModel(service, pluginManager);
        sut.AddProfileCommand.Execute(null);
        sut.ProcessNameInput = " firefox ";
        sut.UrlPatternInput = " github.com ";

        sut.SaveProfileCommand.Execute(null);

        var saved = Assert.Single(service.Profiles);
        Assert.Equal(["firefox"], saved.ProcessNames);
        Assert.Equal(["github.com"], saved.UrlPatterns);
        Assert.Equal(["firefox"], sut.ProcessNameChips);
        Assert.Equal(["github.com"], sut.UrlPatternChips);
        Assert.Equal("", sut.ProcessNameInput);
        Assert.Equal("", sut.UrlPatternInput);
        Assert.Null(service.MatchProfile("konsole", null).Profile);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("Firefox")]
    public void SaveProfile_AddsNoRuleForBlankOrRepeatedText(string left)
    {
        var service = CreateProfileService();
        using var pluginManager = CreatePluginManager();
        var sut = CreateViewModel(service, pluginManager);
        sut.AddProfileCommand.Execute(null);
        sut.ProcessNameInput = "firefox";
        sut.AddProcessNameChipCommand.Execute(null);
        sut.ProcessNameInput = left;

        sut.SaveProfileCommand.Execute(null);

        Assert.Equal(["firefox"], Assert.Single(service.Profiles).ProcessNames);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("Profile", "Ctrl+NoSuchKey")]
    public void SaveProfile_RefusedSaveLeavesTypedRulesInTheFields(string name, string? hotkey)
    {
        var service = CreateProfileService();
        using var pluginManager = CreatePluginManager();
        var sut = CreateViewModel(service, pluginManager);
        sut.AddProfileCommand.Execute(null);
        var stored = Assert.Single(service.Profiles);
        sut.ProcessNameInput = "firefox";
        sut.UrlPatternInput = "github.com";
        sut.EditName = name;
        sut.EditHotkeyData = hotkey;

        sut.SaveProfileCommand.Execute(null);

        Assert.Equal("firefox", sut.ProcessNameInput);
        Assert.Equal("github.com", sut.UrlPatternInput);
        Assert.Empty(sut.ProcessNameChips);
        Assert.Empty(sut.UrlPatternChips);
        Assert.Equal(stored, Assert.Single(service.Profiles));
    }

    [Fact]
    public void SaveReasonTracksInvalidDraftLanguageAndSelection()
    {
        var previous = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            var service = CreateProfileService();
            service.AddProfile(CreateEditableProfile());
            service.AddProfile(new Profile { Id = "taken", Name = "Other", HotkeyData = "Alt+F8" });
            using var manager = CreatePluginManager();
            var sut = new ProfilesSectionViewModel(
                service, CreateActiveWindowService().Object, manager,
                new PromptActionService(Path.Join(_tempDir, "prompt-actions.json")), _hotkeys,
                Mock.Of<IDetectionFailureTracker>(), new GnomeWindowCallsSetupHelper(),
                new BrowserAccessibilitySetupHelper(), _uiOperations)
            {
                SelectedProfile = service.Profiles.Single(profile => profile.Id == "profile"),
                EditName = "",
                EditPriority = 8,
            };

            Assert.Null(sut.SaveValidationMessage);
            sut.SaveProfileCommand.Execute(null);
            Assert.Equal(Loc.Instance["Profiles.NameRequired"], sut.SaveValidationMessage);
            Assert.Null(sut.HotkeyValidationMessage);
            sut.EditName = "  ";
            Assert.NotNull(sut.SaveValidationMessage);
            sut.EditName = "Draft";
            Assert.Null(sut.SaveValidationMessage);
            sut.EditHotkeyData = "Alt+F8";
            sut.SaveProfileCommand.Execute(null);
            Assert.Equal(Loc.Instance["Profiles.HotkeyCollision"], sut.SaveValidationMessage);
            Assert.Equal("Draft", sut.EditName);
            Assert.Equal(8, sut.EditPriority);
            Assert.Equal("Profile", service.Profiles.Single(profile => profile.Id == "profile").Name);

            var notified = false;
            sut.PropertyChanged += (_, args) => notified |= args.PropertyName == nameof(sut.SaveValidationMessage);
            Loc.Instance.CurrentLanguage = "de";
            Assert.True(notified);
            Assert.Equal(Loc.Instance["Profiles.HotkeyCollision"], sut.SaveValidationMessage);
            Assert.Equal(sut.HotkeyValidationMessage, sut.SaveValidationMessage);

            sut.EditHotkeyData = "Meta+F9";
            sut.EditHotkeyBehavior = ProfileHotkeyBehavior.ProcessSelectedText;
            sut.EditPromptActionId = null;
            sut.SaveProfileCommand.Execute(null);
            Assert.Equal(Loc.Instance["Profiles.HotkeyPromptActionRequired"], sut.SaveValidationMessage);
            // A bound picker clears its selection while the translated list is rebuilt.
            sut.HotkeyBehaviorOptions.CollectionChanged += (_, _) => sut.SelectedHotkeyBehaviorOption = null;
            Loc.Instance.CurrentLanguage = "en";
            Assert.Equal(Loc.Instance["Profiles.HotkeyPromptActionRequired"], sut.SaveValidationMessage);
            sut.EditIsEnabled = false;
            Assert.Null(sut.SaveValidationMessage);
            sut.EditName = "";
            sut.SaveProfileCommand.Execute(null);
            Assert.Equal(Loc.Instance["Profiles.NameRequired"], sut.SaveValidationMessage);
            sut.SelectedProfile = service.Profiles.Single(profile => profile.Id == "taken");
            Assert.Null(sut.SaveValidationMessage);
        }
        finally
        {
            Loc.Instance.CurrentLanguage = previous;
        }
    }

    [Fact]
    public void SaveProfile_MalformedBindingDoesNotUpdateAndShowsFeedback()
    {
        var existing = CreateEditableProfile(hotkeyData: "Alt+F8");
        var profiles = CreateProfileServiceMock(existing);
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        var sut = new ProfilesSectionViewModel(
            profiles.Object,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        )
        {
            EditHotkeyData = "Ctrl+NoSuchKey",
        };

        sut.SaveProfileCommand.Execute(null);

        profiles.Verify(service => service.UpdateProfile(It.IsAny<Profile>()), Times.Never);
        Assert.Equal("Alt+F8", Assert.Single(profiles.Object.Profiles).HotkeyData);
        Assert.Equal("Ctrl+NoSuchKey", sut.EditHotkeyData);
        Assert.False(string.IsNullOrWhiteSpace(sut.HotkeyValidationMessage));
        Assert.Equal(sut.HotkeyValidationMessage, sut.SaveValidationMessage);
    }

    [Fact]
    public void SaveProfile_DisabledWithCollidingRetainedHotkey_PersistsNonHotkeyEdits()
    {
        var existing = CreateEditableProfile(hotkeyData: "Alt+F8") with { IsEnabled = false };
        var profiles = CreateProfileServiceMock(existing);
        Profile? persisted = null;
        profiles
            .Setup(service => service.UpdateProfile(It.IsAny<Profile>()))
            .Callback<Profile>(profile => persisted = profile);
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        promptActions.AddAction(
            new PromptAction
            {
                Id = "enabled-action",
                Name = "Enabled action",
                SystemPrompt = "x",
                HotkeyKey = "Alt+F8",
            }
        );
        var sut = new ProfilesSectionViewModel(
            profiles.Object,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        )
        {
            EditName = "Updated profile",
        };

        sut.SaveProfileCommand.Execute(null);

        profiles.Verify(service => service.UpdateProfile(It.IsAny<Profile>()), Times.Once);
        Assert.NotNull(persisted);
        Assert.Equal("Updated profile", persisted.Name);
        Assert.Equal("Alt+F8", persisted.HotkeyData);
        Assert.False(persisted.IsEnabled);
        Assert.Null(sut.HotkeyValidationMessage);
    }

    [Fact]
    public void SaveProfile_EnablingDisabledProfileWithCollision_DoesNotUpdate()
    {
        var existing = CreateEditableProfile(hotkeyData: "Alt+F8") with { IsEnabled = false };
        var profiles = CreateProfileServiceMock(existing);
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        promptActions.AddAction(
            new PromptAction
            {
                Id = "enabled-action",
                Name = "Enabled action",
                SystemPrompt = "x",
                HotkeyKey = "Alt+F8",
            }
        );
        var sut = new ProfilesSectionViewModel(
            profiles.Object,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        )
        {
            EditIsEnabled = true,
        };

        sut.SaveProfileCommand.Execute(null);

        profiles.Verify(service => service.UpdateProfile(It.IsAny<Profile>()), Times.Never);
        Assert.False(string.IsNullOrWhiteSpace(sut.HotkeyValidationMessage));
        Assert.Equal(sut.HotkeyValidationMessage, sut.SaveValidationMessage);
    }

    [Fact]
    public void SaveProfile_CrossDynamicPrefixCollisionDoesNotUpdate()
    {
        var existing = CreateEditableProfile();
        var profiles = CreateProfileServiceMock(existing);
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        promptActions.AddAction(
            new PromptAction
            {
                Id = "action",
                Name = "Action",
                SystemPrompt = "x",
                HotkeyKey = "Right Ctrl",
            }
        );
        var sut = new ProfilesSectionViewModel(
            profiles.Object,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        )
        {
            EditHotkeyData = "Ctrl+Alt+E",
        };

        sut.SaveProfileCommand.Execute(null);

        profiles.Verify(service => service.UpdateProfile(It.IsAny<Profile>()), Times.Never);
        Assert.Null(existing.HotkeyData);
        Assert.False(string.IsNullOrWhiteSpace(sut.HotkeyValidationMessage));
        Assert.Equal(sut.HotkeyValidationMessage, sut.SaveValidationMessage);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("missing", false)]
    [InlineData("disabled", true)]
    public void SaveProfile_SelectedTextBindingRequiresEnabledPromptAction(
        string? promptActionId,
        bool addDisabledAction
    )
    {
        var existing = CreateEditableProfile();
        var profiles = CreateProfileServiceMock(existing);
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        if (addDisabledAction)
        {
            promptActions.AddAction(
                new PromptAction
                {
                    Id = "disabled",
                    Name = "Disabled",
                    SystemPrompt = "x",
                    IsEnabled = false,
                }
            );
        }

        var sut = new ProfilesSectionViewModel(
            profiles.Object,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        )
        {
            EditHotkeyBehavior = ProfileHotkeyBehavior.ProcessSelectedText,
            EditPromptActionId = promptActionId,
            EditHotkeyData = "Meta+F9",
        };

        sut.SaveProfileCommand.Execute(null);

        profiles.Verify(service => service.UpdateProfile(It.IsAny<Profile>()), Times.Never);
        Assert.False(string.IsNullOrWhiteSpace(sut.HotkeyValidationMessage));
        Assert.Equal(sut.HotkeyValidationMessage, sut.SaveValidationMessage);
    }

    [Fact]
    public void SaveProfile_SelectedTextBindingWithEnabledActionPersistsCanonicalChord()
    {
        var existing = CreateEditableProfile();
        var profiles = CreateProfileServiceMock(existing);
        Profile? persisted = null;
        profiles
            .Setup(service => service.UpdateProfile(It.IsAny<Profile>()))
            .Callback<Profile>(profile => persisted = profile);
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        promptActions.AddAction(
            new PromptAction
            {
                Id = "enabled",
                Name = "Enabled",
                SystemPrompt = "x",
            }
        );
        var sut = new ProfilesSectionViewModel(
            profiles.Object,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        )
        {
            EditHotkeyBehavior = ProfileHotkeyBehavior.ProcessSelectedText,
            EditPromptActionId = "enabled",
            EditHotkeyData = " super + f9 ",
        };

        sut.SaveProfileCommand.Execute(null);

        profiles.Verify(service => service.UpdateProfile(It.IsAny<Profile>()), Times.Once);
        Assert.NotNull(persisted);
        Assert.Equal("Meta+F9", persisted.HotkeyData);
        Assert.Equal("enabled", persisted.PromptActionId);
        Assert.Null(sut.HotkeyValidationMessage);
    }

    [Theory]
    [InlineData(" alt + f8 ", "Alt+F8")]
    [InlineData("   ", null)]
    public void SaveProfile_StartDictationAcceptsValidOrBlankBinding(
        string draft,
        string? expected
    )
    {
        var existing = CreateEditableProfile(hotkeyData: "Ctrl+Alt+E");
        var profiles = CreateProfileServiceMock(existing);
        Profile? persisted = null;
        profiles
            .Setup(service => service.UpdateProfile(It.IsAny<Profile>()))
            .Callback<Profile>(profile => persisted = profile);
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        var sut = new ProfilesSectionViewModel(
            profiles.Object,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        )
        {
            EditHotkeyBehavior = ProfileHotkeyBehavior.StartDictation,
            EditHotkeyData = draft,
        };

        sut.SaveProfileCommand.Execute(null);

        profiles.Verify(service => service.UpdateProfile(It.IsAny<Profile>()), Times.Once);
        Assert.NotNull(persisted);
        Assert.Equal(expected, persisted.HotkeyData);
        Assert.Null(sut.HotkeyValidationMessage);
    }

    [Fact]
    public async Task ActivateLiveContext_AppliesOneSnapshotAndTracksMatchedProfile()
    {
        var service = CreateProfileService();
        service.AddProfile(
            new Profile
            {
                Id = Guid.NewGuid().ToString(),
                Name = "Firefox",
                IsEnabled = true,
                Priority = 10,
                ProcessNames = ["firefox"],
                UrlPatterns = [],
            }
        );

        var activeWindow = CreateActiveWindowService();
        var snapshot = new ActiveWindowSnapshot("firefox", "Docs", "42", null, "test");
        activeWindow
            .Setup(s => s.GetActiveWindowSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot);
        activeWindow
            .Setup(s => s.GetBrowserUrlForSnapshot(snapshot, true))
            .Returns("https://docs.example.com/page");
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));

        var sut = new ProfilesSectionViewModel(
            service,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );

        try
        {
            sut.ActivateLiveContext();
            await sut.CurrentWindowUpdateTask;

            Assert.Equal("firefox", sut.CurrentProcessName);
            Assert.Equal("Docs", sut.CurrentWindowTitle);
            Assert.Equal("https://docs.example.com/page", sut.CurrentUrl);
            Assert.True(sut.HasMatchedProfile);
            Assert.Equal("Firefox", sut.MatchedProfileName);
            Assert.Equal("Matches Firefox", sut.MatchStatusText);
            activeWindow.Verify(
                s => s.GetActiveWindowSnapshotAsync(It.IsAny<CancellationToken>()),
                Times.Once
            );
            activeWindow.Verify(s => s.GetBrowserUrlForSnapshot(snapshot, true), Times.Once);
        }
        finally
        {
            sut.DeactivateLiveContext();
        }
    }

    [Fact]
    public async Task DeactivateLiveContext_DiscardsCompletingInFlightUpdate()
    {
        var service = CreateProfileService();
        var activeWindow = CreateActiveWindowService();
        var snapshotSource = new TaskCompletionSource<ActiveWindowSnapshot?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var callStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        activeWindow
            .Setup(s => s.GetActiveWindowSnapshotAsync(It.IsAny<CancellationToken>()))
            .Returns(
                (CancellationToken _) =>
                {
                    callStarted.TrySetResult(true);
                    return snapshotSource.Task;
                }
            );
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        var sut = new ProfilesSectionViewModel(
            service,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );

        sut.ActivateLiveContext();
        var update = sut.CurrentWindowUpdateTask;
        await callStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        sut.DeactivateLiveContext();
        snapshotSource.SetResult(
            new ActiveWindowSnapshot("firefox", "Late title", "42", null, "test")
        );
        await update.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("-", sut.CurrentProcessName);
        Assert.Equal("-", sut.CurrentWindowTitle);
        Assert.Equal("-", sut.CurrentUrl);
        activeWindow.Verify(
            s => s.GetBrowserUrlForSnapshot(It.IsAny<ActiveWindowSnapshot?>(), It.IsAny<bool>()),
            Times.Never
        );
    }

    [Fact]
    public async Task UpdateCurrentWindowAsync_IsSingleFlight()
    {
        var service = CreateProfileService();
        var activeWindow = CreateActiveWindowService();
        var snapshotSource = new TaskCompletionSource<ActiveWindowSnapshot?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var callStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        activeWindow
            .Setup(s => s.GetActiveWindowSnapshotAsync(It.IsAny<CancellationToken>()))
            .Returns(
                (CancellationToken _) =>
                {
                    callStarted.TrySetResult(true);
                    return snapshotSource.Task;
                }
            );
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        var sut = new ProfilesSectionViewModel(
            service,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );

        try
        {
            sut.ActivateLiveContext();
            var firstUpdate = sut.CurrentWindowUpdateTask;
            await callStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await sut.UpdateCurrentWindowAsync();

            activeWindow.Verify(
                s => s.GetActiveWindowSnapshotAsync(It.IsAny<CancellationToken>()),
                Times.Once
            );
            snapshotSource.SetResult(null);
            await firstUpdate.WaitAsync(TimeSpan.FromSeconds(5));
            activeWindow.Verify(
                s => s.GetBrowserUrlForSnapshot(It.IsAny<ActiveWindowSnapshot?>(), It.IsAny<bool>()),
                Times.Once
            );
        }
        finally
        {
            sut.DeactivateLiveContext();
        }
    }

    [Fact]
    public async Task LiveContextActivation_IsReferenceCounted()
    {
        var service = CreateProfileService();
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        var sut = new ProfilesSectionViewModel(
            service,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );

        sut.ActivateLiveContext();
        var update = sut.CurrentWindowUpdateTask;
        sut.ActivateLiveContext();
        sut.DeactivateLiveContext();

        Assert.True(sut.IsLiveContextActive);

        sut.DeactivateLiveContext();
        await update.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(sut.IsLiveContextActive);
    }

    [Fact]
    public void RefreshPromptActionOptions_ExcludesManualOnlyActions()
    {
        var service = CreateProfileService();
        var activeWindow = CreateActiveWindowService();
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));
        promptActions.AddAction(
            new PromptAction
            {
                Id = "auto",
                Name = "Auto",
                SystemPrompt = "a",
            }
        );
        promptActions.AddAction(
            new PromptAction
            {
                Id = "manual",
                Name = "Manual",
                SystemPrompt = "m",
                IsManualOnly = true,
            }
        );

        var sut = new ProfilesSectionViewModel(
            service,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );

        // First entry is the "No prompt action" placeholder; the manual-only
        // action must be missing from the rest.
        Assert.DoesNotContain(sut.PromptActionOptions, option => option.Value == "manual");
        Assert.Contains(sut.PromptActionOptions, option => option.Value == "auto");
    }

    [Fact]
    public async Task AddCurrentProcessRule_AddsFocusedProcessToSelectedProfileDraft()
    {
        var service = CreateProfileService();
        var activeWindow = CreateActiveWindowService();
        activeWindow
            .Setup(s => s.GetActiveWindowSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActiveWindowSnapshot("firefox", "Docs", "42", null, "test"));
        using var pluginManager = CreatePluginManager();
        var promptActions = new PromptActionService(Path.Join(_tempDir, "prompt-actions.json"));

        var sut = new ProfilesSectionViewModel(
            service,
            activeWindow.Object,
            pluginManager,
            promptActions,
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );

        try
        {
            sut.ActivateLiveContext();
            await sut.CurrentWindowUpdateTask;
            sut.AddProfileCommand.Execute(null);

            sut.AddCurrentProcessRuleCommand.Execute(null);

            Assert.Equal(["firefox"], sut.ProcessNameChips);
            Assert.Equal("1 app rule(s), 0 URL rule(s)", sut.SelectedProfileSummary);
        }
        finally
        {
            sut.DeactivateLiveContext();
        }
    }

    [Fact]
    public void MemorySource_UnavailableSelectionStaysListedAndSaves()
    {
        var service = CreateProfileService();
        service.AddProfile(
            new Profile { Id = "memory", Name = "Memory", MemorySourceId = "com.test.gone" }
        );
        using var pluginManager = CreatePluginManager();
        var sut = new ProfilesSectionViewModel(
            service,
            CreateActiveWindowService().Object,
            pluginManager,
            new PromptActionService(Path.Join(_tempDir, "prompt-actions.json")),
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );

        sut.SelectedProfile = sut.Profiles.Single();

        Assert.Equal(
            [null, Profile.MemorySourceOff, "com.test.gone"],
            sut.MemorySourceOptions.Select(option => option.Value)
        );
        Assert.Equal(
            Loc.Instance.GetString("Profiles.MemorySourceUnavailable", "com.test.gone"),
            sut.SelectedMemorySourceOption!.Label
        );

        sut.SaveProfileCommand.Execute(null);
        Assert.Equal("com.test.gone", service.Profiles.Single().MemorySourceId);

        sut.SelectedMemorySourceOption = sut.MemorySourceOptions[1];
        sut.SaveProfileCommand.Execute(null);
        Assert.Equal(Profile.MemorySourceOff, service.Profiles.Single().MemorySourceId);

        sut.SelectedMemorySourceOption = sut.MemorySourceOptions[0];
        sut.SaveProfileCommand.Execute(null);
        Assert.Null(service.Profiles.Single().MemorySourceId);
    }

    [Fact]
    public void MemorySource_ClearedComboBoxDoesNotChangeTheSelection()
    {
        var service = CreateProfileService();
        service.AddProfile(
            new Profile { Id = "memory", Name = "Memory", MemorySourceId = Profile.MemorySourceOff }
        );
        using var pluginManager = CreatePluginManager();
        var sut = new ProfilesSectionViewModel(
            service,
            CreateActiveWindowService().Object,
            pluginManager,
            new PromptActionService(Path.Join(_tempDir, "prompt-actions.json")),
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );
        sut.SelectedProfile = sut.Profiles.Single();

        sut.SelectedMemorySourceOption = null;

        Assert.Equal(Profile.MemorySourceOff, sut.EditMemorySourceId);
    }

    [Fact]
    public void LanguageAndTask_ShowLabelsAndSaveTheirValues()
    {
        var originalLanguage = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            var service = CreateProfileService();
            service.AddProfile(new Profile { Id = "plain", Name = "Plain" });
            service.AddProfile(
                new Profile
                {
                    Id = "custom",
                    Name = "Custom",
                    InputLanguage = "de",
                    SelectedTask = "translate",
                }
            );
            using var pluginManager = CreatePluginManager();
            var sut = new ProfilesSectionViewModel(
                service,
                CreateActiveWindowService().Object,
                pluginManager,
                new PromptActionService(Path.Join(_tempDir, "prompt-actions.json")),
                _hotkeys,
                Mock.Of<IDetectionFailureTracker>(),
                new GnomeWindowCallsSetupHelper(),
                new BrowserAccessibilitySetupHelper(),
                _uiOperations
            );

            sut.SelectedProfile = sut.Profiles.Single(profile => profile.Id == "plain");
            Assert.Equal("Use global default", sut.SelectedLanguageOption!.Label);
            Assert.Equal("Use global default", sut.SelectedTaskOption!.Label);
            Assert.Equal(
                ["Use global default", "Transcribe", "Translate to English"],
                sut.TaskOptions.Select(option => option.Label)
            );
            Assert.Equal("Auto detect", sut.LanguageOptions[1].Label);
            Assert.DoesNotContain(sut.LanguageOptions, option => option.Label == option.Code);

            sut.SelectedProfile = sut.Profiles.Single(profile => profile.Id == "custom");
            Assert.Equal("Deutsch", sut.SelectedLanguageOption!.Label);
            Assert.Equal("Translate to English", sut.SelectedTaskOption!.Label);

            sut.SelectedLanguageOption = null;
            sut.SelectedTaskOption = null;
            Assert.Equal("de", sut.EditLanguage);
            Assert.Equal("translate", sut.EditTask);
            var taskOptionNotified = false;
            sut.PropertyChanged += (_, args) =>
                taskOptionNotified |=
                    args.PropertyName == nameof(ProfilesSectionViewModel.SelectedTaskOption);

            Loc.Instance.CurrentLanguage = "de";
            Assert.True(taskOptionNotified);
            Assert.Equal("Ins Englische übersetzen", sut.SelectedTaskOption!.Label);
            Assert.Equal("de", sut.SelectedLanguageOption!.Code);

            sut.SelectedLanguageOption = sut.LanguageOptions[0];
            sut.SelectedTaskOption = sut.TaskOptions[1];
            sut.SaveProfileCommand.Execute(null);
            var saved = service.Profiles.Single(profile => profile.Id == "custom");
            Assert.Null(saved.InputLanguage);
            Assert.Equal("transcribe", saved.SelectedTask);
        }
        finally
        {
            Loc.Instance.CurrentLanguage = originalLanguage;
        }
    }

    [Fact]
    public void Language_UnlistedSavedCodeStaysSelectableForItsProfileOnly()
    {
        var service = CreateProfileService();
        service.AddProfile(new Profile { Id = "named", Name = "Named", InputLanguage = "sv" });
        service.AddProfile(new Profile { Id = "unnamed", Name = "Unnamed", InputLanguage = "zz" });
        service.AddProfile(new Profile { Id = "plain", Name = "Plain" });
        using var pluginManager = CreatePluginManager();
        var sut = new ProfilesSectionViewModel(
            service,
            CreateActiveWindowService().Object,
            pluginManager,
            new PromptActionService(Path.Join(_tempDir, "prompt-actions.json")),
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );

        sut.SelectedProfile = sut.Profiles.Single(profile => profile.Id == "named");
        Assert.Equal("sv", sut.SelectedLanguageOption!.Code);
        Assert.NotEqual("sv", sut.SelectedLanguageOption.Label);

        sut.SelectedProfile = sut.Profiles.Single(profile => profile.Id == "unnamed");
        Assert.Equal("zz", sut.SelectedLanguageOption!.Label);
        Assert.DoesNotContain(sut.LanguageOptions, option => option.Code == "sv");

        sut.SaveProfileCommand.Execute(null);
        Assert.Equal("zz", service.Profiles.Single(profile => profile.Id == "unnamed").InputLanguage);

        sut.SelectedProfile = sut.Profiles.Single(profile => profile.Id == "plain");
        Assert.DoesNotContain(sut.LanguageOptions, option => option.Code == "zz");
    }

    private ProfileService CreateProfileService()
    {
        return new ProfileService(Path.Join(_tempDir, "profiles.json"));
    }

    private ProfilesSectionViewModel CreateViewModel(IProfileService profiles, PluginManager pluginManager)
    {
        return new ProfilesSectionViewModel(
            profiles,
            CreateActiveWindowService().Object,
            pluginManager,
            new PromptActionService(Path.Join(_tempDir, "prompt-actions.json")),
            _hotkeys,
            Mock.Of<IDetectionFailureTracker>(),
            new GnomeWindowCallsSetupHelper(),
            new BrowserAccessibilitySetupHelper(),
            _uiOperations
        );
    }

    private static Profile CreateEditableProfile(string? hotkeyData = null)
    {
        return new Profile
        {
            Id = "profile",
            Name = "Profile",
            HotkeyData = hotkeyData,
        };
    }

    private static Mock<IProfileService> CreateProfileServiceMock(Profile profile)
    {
        var profiles = new Mock<IProfileService>();
        profiles.SetupGet(service => service.Profiles).Returns([profile]);
        return profiles;
    }

    private static Mock<IActiveWindowService> CreateActiveWindowService()
    {
        var activeWindow = new Mock<IActiveWindowService>();
        activeWindow.Setup(service => service.GetActiveWindowProcessName()).Returns((string?)null);
        activeWindow.Setup(service => service.GetActiveWindowTitle()).Returns((string?)null);
        activeWindow.Setup(service => service.GetBrowserUrl()).Returns((string?)null);
        activeWindow
            .Setup(service => service.GetActiveWindowSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((ActiveWindowSnapshot?)null);
        activeWindow
            .Setup(service =>
                service.GetBrowserUrlForSnapshot(It.IsAny<ActiveWindowSnapshot?>(), It.IsAny<bool>())
            )
            .Returns((string?)null);
        activeWindow.Setup(service => service.GetRunningAppProcessNames()).Returns([]);
        return activeWindow;
    }

    private PluginManager CreatePluginManager()
    {
        var activeWindow = new Mock<IActiveWindowService>();
        var profiles = new Mock<IProfileService>();
        var settings = new Mock<ISettingsService>();
        settings.SetupGet(s => s.Current).Returns(new AppSettings());
        profiles.SetupGet(p => p.Profiles).Returns([]);

        return new PluginManager(
            new PluginLoader(Path.Join(_tempDir, "PluginData")),
            new PluginEventBus(),
            activeWindow.Object,
            profiles.Object,
            settings.Object,
            []
        );
    }
}
