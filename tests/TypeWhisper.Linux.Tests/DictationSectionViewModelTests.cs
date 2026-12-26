using Moq;
using System.Reflection;
using System.Runtime.CompilerServices;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class DictationSectionViewModelTests
{
    [Fact]
    public void LiveCleanupAvailability_DefaultFillerProcessorBlocksWithoutChangingPreference()
    {
        var filler = new Mock<IPostProcessorPlugin>();
        filler.SetupGet(plugin => plugin.Priority).Returns(70);
        filler.SetupGet(plugin => plugin.ProcessorName).Returns("Filler Words");
        using var context = new ViewModelTestContext(
            AppSettings.Default with { LiveCleanupEnabled = true },
            new FakeAudioDeviceEnumerator(), processors: [filler.Object]);

        Assert.False(context.Sut.CanUseLiveCleanup);
        Assert.True(context.Sut.ShowLiveCleanupUnavailableReason);
        Assert.Contains("Filler Words", context.Sut.LiveCleanupUnavailableReason);
        Assert.Contains("Plugins", context.Sut.LiveCleanupUnavailableReason);
        Assert.True(context.Sut.LiveCleanupEnabled);
        Assert.True(context.Settings.Object.Current.LiveCleanupEnabled);
    }

    [Fact]
    public void LiveCleanupAvailability_PluginAndProviderUpdatesNotifyWithoutSaving()
    {
        var pending = new Queue<Action>();
        var processor = new Mock<IPostProcessorPlugin>();
        processor.SetupGet(plugin => plugin.Priority).Returns(250);
        processor.SetupGet(plugin => plugin.ProcessorName).Returns("Early processor");
        using var context = new ViewModelTestContext(
            AppSettings.Default with { LiveCleanupEnabled = true },
            new FakeAudioDeviceEnumerator(), dispatchNotification: pending.Enqueue,
            processors: [processor.Object]);
        var notifications = new List<string?>();
        context.Sut.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);

        // A provider-only change must leave the blocking processor and preference intact.
        context.NotifyPluginStateChanged();
        Assert.Empty(notifications);
        while (pending.TryDequeue(out var notify)) notify();
        Assert.Contains(nameof(context.Sut.CanUseLiveCleanup), notifications);
        Assert.Contains(nameof(context.Sut.LiveCleanupUnavailableReason), notifications);
        Assert.False(context.Sut.CanUseLiveCleanup);

        // Disabling the blocker leaves later processors active and restores the control.
        var laterProcessor = new Mock<IPostProcessorPlugin>();
        laterProcessor.SetupGet(plugin => plugin.Priority).Returns(251);
        context.SetPostProcessors([laterProcessor.Object]);
        context.NotifyPluginStateChanged();
        while (pending.TryDequeue(out var notify)) notify();
        Assert.True(context.Sut.CanUseLiveCleanup);
        Assert.False(context.Sut.ShowLiveCleanupUnavailableReason);
        Assert.Empty(context.Sut.LiveCleanupUnavailableReason);
        Assert.True(context.Sut.LiveCleanupEnabled);
        Assert.True(context.Settings.Object.Current.LiveCleanupEnabled);
        context.Settings.Verify(service => service.Update(It.IsAny<Func<AppSettings, AppSettings>>()), Times.Never);

        context.Sut.LiveCleanupEnabled = false;
        Assert.False(context.Settings.Object.Current.LiveCleanupEnabled);
        context.SetPostProcessors([processor.Object]);
        context.NotifyPluginStateChanged();
        while (pending.TryDequeue(out var notify)) notify();
        Assert.False(context.Sut.CanUseLiveCleanup);
        Assert.False(context.Sut.LiveCleanupEnabled);
    }

    [Fact]
    public void VulkanPreference_OnUnsupportedPlugin_RevertsToCpu()
    {
        var plugin = new ModelDependentLanguagePlugin();
        var pending = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        using var context = new ViewModelTestContext(AppSettings.Default,
            new FakeAudioDeviceEnumerator(), [plugin], dispatchNotification: pending.Enqueue);
        context.Sut.SelectedModel = context.Sut.ModelOptions.Single(m => m.ModelId == plugin.FirstFullModelId);
        context.Sut.LocalModelAcceleration = AppSettings.LocalModelAccelerationVulkan;
        // The revert is posted to the UI thread; drain it the way the other view-model tests do.
        while (pending.TryDequeue(out var job))
        {
            job();
        }
        Assert.Equal(AppSettings.LocalModelAccelerationCpu, context.Sut.LocalModelAcceleration);
        Assert.False(context.Sut.CanUseVulkan);
        Assert.Equal(Loc.Instance["Dictation.AccelVulkanNotSupported"], context.Sut.StatusText);
    }

    [Theory]
    [InlineData("-1", -1, "-1")]
    [InlineData("0", 1, "1")]
    [InlineData("900", 365, "365")]
    [InlineData("7", 7, "7")]
    // Unparseable text is left in the box so the user can keep typing.
    [InlineData("invalid", 30, "invalid")]
    public void RecoveryRetention_ParsesAndClamps(string input, int expected, string expectedText)
    {
        using var context = new ViewModelTestContext(AppSettings.Default,
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)));
        Assert.Equal("30", context.Sut.DictationRecoveryRetentionDays);
        context.Sut.DictationRecoveryRetentionDays = input;
        Assert.Equal(expected, context.Settings.Object.Current.DictationRecoveryRetentionDays);
        Assert.Equal(expectedText, context.Sut.DictationRecoveryRetentionDays);
    }

    [Fact]
    public void LockPasteToFocusedField_LoadsFromSettings()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default with { LockPasteToFocusedField = true },
            new FakeAudioDeviceEnumerator()
        );
        Assert.True(context.Sut.LockPasteToFocusedField);
    }

    [Fact]
    public void PreserveClipboard_LoadsFromSettings()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default with { PreserveClipboard = false },
            new FakeAudioDeviceEnumerator()
        );
        Assert.False(context.Sut.PreserveClipboard);
    }

    [Fact]
    public void PreserveClipboard_Change_PersistsToSettings()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default, new FakeAudioDeviceEnumerator()
        );
        context.Sut.PreserveClipboard = false;
        context.Settings.Verify(
            service => service.Update(It.Is<Func<AppSettings, AppSettings>>(
                mutation => !mutation(AppSettings.Default).PreserveClipboard)),
            Times.Once
        );
    }

    [Fact]
    public void PasteSwitches_StaleSettingsReplay_DoesNotOverwriteLatestValues()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default, new FakeAudioDeviceEnumerator()
        );
        context.Sut.PreserveClipboard = false;
        context.Sut.LockPasteToFocusedField = true;
        var staleSnapshot = context.Settings.Object.Current;
        context.Sut.PreserveClipboard = true;
        context.Sut.LockPasteToFocusedField = false;

        typeof(DictationSectionViewModel).GetMethod("RefreshFromSettings", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(context.Sut, [staleSnapshot]);

        Assert.False(context.Sut.PreserveClipboard);
        Assert.True(context.Sut.LockPasteToFocusedField);
        Assert.True(context.Settings.Object.Current.PreserveClipboard);
        Assert.False(context.Settings.Object.Current.LockPasteToFocusedField);
    }

    [Fact]
    public void LockPasteToFocusedField_Change_PersistsToSettings()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default, new FakeAudioDeviceEnumerator()
        );
        context.Sut.LockPasteToFocusedField = true;
        context.Settings.Verify(
            service => service.Update(It.Is<Func<AppSettings, AppSettings>>(
                mutation => mutation(AppSettings.Default).LockPasteToFocusedField)),
            Times.Once
        );
    }

    [Fact]
    public void LockPasteAvailability_FollowsRunningClient()
    {
        var client = new Mock<IAtSpiEventClient>();
        var pendingNotifications = new Queue<Action>();
        using var context = new ViewModelTestContext(
            AppSettings.Default with { TargetAppCorrectionLearningEnabled = true },
            new FakeAudioDeviceEnumerator(), atSpiClient: client.Object,
            dispatchNotification: pendingNotifications.Enqueue
        );
        Assert.False(context.Sut.IsLockPasteToFocusedFieldAvailable);
        var notifications = new List<string?>();
        context.Sut.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);
        foreach (var running in new[] { true, false })
        {
            notifications.Clear();
            client.SetupGet(value => value.IsRunning).Returns(running);
            client.Raise(value => value.RunningChanged += null);
            Assert.Empty(notifications);
            Assert.Single(pendingNotifications);
            pendingNotifications.Dequeue()();
            Assert.Contains(nameof(context.Sut.IsLockPasteToFocusedFieldAvailable), notifications);
            Assert.Equal(running, context.Sut.IsLockPasteToFocusedFieldAvailable);
        }
    }

    [Fact]
    public void CursorContextSettings_LoadAndPersist()
    {
        var disabled = AppSettings.Default with
        {
            FitDictationToCursorContext = false, StripFinalPeriodFromStandaloneValues = false,
        };
        using var context = new ViewModelTestContext(disabled, new FakeAudioDeviceEnumerator());
        Assert.False(context.Sut.FitDictationToCursorContext);
        Assert.False(context.Sut.StripFinalPeriodFromStandaloneValues);

        context.Sut.FitDictationToCursorContext = true;
        context.Sut.StripFinalPeriodFromStandaloneValues = true;
        context.Settings.Verify(
            service => service.Update(It.Is<Func<AppSettings, AppSettings>>(mutation =>
                mutation(disabled).FitDictationToCursorContext)),
            Times.Once
        );
        context.Settings.Verify(
            service => service.Update(It.Is<Func<AppSettings, AppSettings>>(mutation =>
                mutation(disabled).StripFinalPeriodFromStandaloneValues)),
            Times.Once
        );
    }

    [Fact]
    public void CursorContextAvailability_FollowsConsentAndRunningClient()
    {
        var client = new Mock<IAtSpiEventClient>();
        var pendingNotifications = new Queue<Action>();
        using var context = new ViewModelTestContext(
            AppSettings.Default, new FakeAudioDeviceEnumerator(), atSpiClient: client.Object,
            dispatchNotification: pendingNotifications.Enqueue
        );
        var notifications = new List<string?>();
        context.Sut.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);

        client.SetupGet(value => value.IsRunning).Returns(true);
        client.Raise(value => value.RunningChanged += null);
        pendingNotifications.Dequeue()();
        Assert.Contains(nameof(context.Sut.IsCursorContextFormattingAvailable), notifications);
        Assert.False(context.Sut.IsCursorContextFormattingAvailable);

        notifications.Clear();
        context.Sut.TargetAppCorrectionLearningEnabled = true;
        Assert.Contains(nameof(context.Sut.IsCursorContextFormattingAvailable), notifications);
        Assert.True(context.Sut.IsCursorContextFormattingAvailable);
    }

    [Fact]
    public void LockPasteAvailability_RequiresLearningConsent()
    {
        var client = new Mock<IAtSpiEventClient>();
        client.SetupGet(value => value.IsRunning).Returns(true);
        using var context = new ViewModelTestContext(
            AppSettings.Default, new FakeAudioDeviceEnumerator(), atSpiClient: client.Object
        );
        var notifications = new List<string?>();
        context.Sut.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);

        Assert.False(context.Sut.IsLockPasteToFocusedFieldAvailable);
        context.Sut.TargetAppCorrectionLearningEnabled = true;
        Assert.Contains(nameof(context.Sut.IsLockPasteToFocusedFieldAvailable), notifications);
        Assert.True(context.Sut.IsLockPasteToFocusedFieldAvailable);
        context.Sut.TargetAppCorrectionLearningEnabled = false;
        Assert.False(context.Sut.IsLockPasteToFocusedFieldAvailable);
    }

    [Fact]
    public void SpokenFormattingStrategy_HydratesAndPersistsSelection()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default with { SpokenFormattingStrategy = SpokenFormattingStrategy.FallbackOnly },
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)));
        Assert.Equal(SpokenFormattingStrategy.FallbackOnly, context.Sut.SelectedSpokenFormattingStrategyOption?.Value);
        context.Sut.SelectedSpokenFormattingStrategyOption = context.Sut.SpokenFormattingStrategyOptions
            .Single(option => option.Value == SpokenFormattingStrategy.NativeOnly);
        Assert.Equal(SpokenFormattingStrategy.NativeOnly, context.Settings.Object.Current.SpokenFormattingStrategy);
        Assert.False(context.Sut.IsSpokenFormattingVerificationVisible);
    }

    [Fact]
    public void SpokenFormattingVerification_UsesSelectedIdentityAndSavesAndClearsOverrides()
    {
        var plugin = new ModelDependentLanguagePlugin();
        using var context = new ViewModelTestContext(
            AppSettings.Default.WithLanguageHints(["de"]) with { SelectedModelId = plugin.FirstFullModelId },
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)), [plugin]);
        Assert.True(context.Sut.IsSpokenFormattingVerificationVisible);
        Assert.False(context.Sut.HasSpokenFormattingOverride);
        Assert.NotEmpty(context.Sut.SpokenFormattingScenarios);
        Assert.Contains("multilingual", context.Sut.SpokenFormattingProfileContext);
        Assert.Contains("de", context.Sut.SpokenFormattingProfileContext);
        Assert.Contains(context.Sut.SpokenFormattingScenarios, row => row.Expected.Contains('⏎'));
        Assert.Contains(context.Sut.SpokenFormattingScenarios, row => row.Expected.Contains('⇥'));

        context.Sut.SpokenFormattingNativeWorksCommand.Execute(null);
        var profile = Assert.Single(context.Settings.Object.Current.SpokenFormattingProfiles);
        Assert.Equal(plugin.ProviderId, profile.EngineId);
        Assert.Equal("multilingual", profile.ModelId);
        Assert.Equal("de", profile.LanguageCode);
        Assert.Equal(SpokenFormattingStrategy.NativeOnly, profile.StrategyOverride);
        Assert.Equal(SpokenFormattingVerificationState.UserVerifiedGood, profile.VerificationState);
        Assert.True(context.Sut.HasSpokenFormattingOverride);
        Assert.NotNull(profile.LastVerifiedAt);

        context.Sut.SpokenFormattingUseFallbackCommand.Execute(null);
        profile = Assert.Single(context.Settings.Object.Current.SpokenFormattingProfiles);
        Assert.Equal(SpokenFormattingStrategy.FallbackOnly, profile.StrategyOverride);
        Assert.Equal(SpokenFormattingVerificationState.UserVerifiedBad, profile.VerificationState);
        context.Sut.SpokenFormattingResetOverrideCommand.Execute(null);
        Assert.Empty(context.Settings.Object.Current.SpokenFormattingProfiles);
        Assert.False(context.Sut.HasSpokenFormattingOverride);
        Assert.Equal(SpokenFormattingStrategy.Automatic, context.Settings.Object.Current.SpokenFormattingStrategy);

        context.Sut.Language = "fr";
        Assert.False(context.Sut.IsSpokenFormattingVerificationVisible);
        context.Sut.Language = "auto";
        Assert.True(context.Sut.IsSpokenFormattingVerificationVisible);
        Assert.Contains("en", context.Sut.SpokenFormattingProfileContext);
        context.Sut.SelectedModel = null;
        Assert.False(context.Sut.IsSpokenFormattingVerificationVisible);
    }

    [Theory]
    [InlineData(true, "en")]
    [InlineData(false, "de")]
    public void SpokenFormattingVerification_TranslationUsesOutputLanguageAndRefreshes(bool supportsTranslation, string expectedLanguage)
    {
        var plugin = new ModelDependentLanguagePlugin { SupportsTranslation = supportsTranslation };
        using var context = new ViewModelTestContext(
            AppSettings.Default.WithLanguageHints(["de"]) with { SelectedModelId = plugin.FirstFullModelId },
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)), [plugin]);
        Assert.EndsWith(" · de", context.Sut.SpokenFormattingProfileContext);
        var notifications = new List<string?>();
        context.Sut.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);

        var updated = context.Settings.Object.Update(current => current with { TranscriptionTask = "translate" });
        typeof(DictationSectionViewModel).GetMethod("RefreshFromSettings", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(context.Sut, [updated]);

        Assert.Contains(nameof(DictationSectionViewModel.SpokenFormattingProfileContext), notifications);
        Assert.Contains(nameof(DictationSectionViewModel.SpokenFormattingScenarios), notifications);
        Assert.EndsWith($" · {expectedLanguage}", context.Sut.SpokenFormattingProfileContext);
        context.Sut.SpokenFormattingNativeWorksCommand.Execute(null);
        Assert.Equal(expectedLanguage, Assert.Single(context.Settings.Object.Current.SpokenFormattingProfiles).LanguageCode);
    }

    [Fact]
    public void SpokenFormattingVerification_NativeFirstCaptionFollowsEffectiveStrategy()
    {
        var plugin = new ModelDependentLanguagePlugin();
        using var context = new ViewModelTestContext(
            AppSettings.Default.WithLanguageHints(["de"]) with { SelectedModelId = plugin.FirstFullModelId },
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)), [plugin]);
        var notifications = new List<string?>();
        context.Sut.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);
        Assert.True(context.Sut.IsSpokenFormattingVerifyNativeFirstVisible);
        context.Sut.SpokenFormattingStrategy = SpokenFormattingStrategy.NativeOnly;
        Assert.False(context.Sut.IsSpokenFormattingVerifyNativeFirstVisible);
        context.Sut.SpokenFormattingUseFallbackCommand.Execute(null);
        Assert.True(context.Sut.IsSpokenFormattingVerifyNativeFirstVisible);
        context.Sut.SpokenFormattingResetOverrideCommand.Execute(null);
        Assert.False(context.Sut.IsSpokenFormattingVerifyNativeFirstVisible);
        context.Sut.SpokenFormattingStrategy = SpokenFormattingStrategy.FallbackOnly;
        Assert.True(context.Sut.IsSpokenFormattingVerifyNativeFirstVisible);
        context.Sut.SpokenFormattingNativeWorksCommand.Execute(null);
        Assert.False(context.Sut.IsSpokenFormattingVerifyNativeFirstVisible);
        Assert.Contains(nameof(DictationSectionViewModel.IsSpokenFormattingVerifyNativeFirstVisible), notifications);
    }

    [Fact]
    public void AdditionalLanguages_LoadFromSettingsHintsTail()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default.WithLanguageHints(["de", "en", "fr"]),
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)));

        Assert.Equal("de", context.Sut.Language);
        Assert.Equal(["en", "fr"], context.Sut.AdditionalLanguages.Select(option => option.Code));
        Assert.True(context.Sut.IsAdditionalLanguagesVisible);
        Assert.Equal(["de", "en", "fr"], context.Settings.Object.Current.LanguageHints);
    }

    [Fact]
    public void AdditionalLanguages_AddReorderRemove_PersistOrderedHints()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default.WithLanguageHints(["de"]),
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)));

        context.Sut.SelectedAdditionalLanguage = context.Sut.AvailableAdditionalLanguages.Single(option => option.Code == "en");
        context.Sut.AddAdditionalLanguageCommand.Execute(null);
        Assert.Null(context.Sut.SelectedAdditionalLanguage);
        context.Sut.SelectedAdditionalLanguage = context.Sut.AvailableAdditionalLanguages.Single(option => option.Code == "fr");
        context.Sut.AddAdditionalLanguageCommand.Execute(null);
        var french = context.Sut.AdditionalLanguages.Single(option => option.Code == "fr");
        context.Sut.MoveAdditionalLanguageEarlierCommand.Execute(french);
        Assert.Equal(["de", "fr", "en"], context.Settings.Object.Current.LanguageHints);
        Assert.Equal("de", context.Settings.Object.Current.Language);
        context.Sut.MoveAdditionalLanguageEarlierCommand.Execute(french);
        Assert.Equal(["de", "fr", "en"], context.Settings.Object.Current.LanguageHints);
        context.Sut.MoveAdditionalLanguageLaterCommand.Execute(french);
        context.Sut.MoveAdditionalLanguageLaterCommand.Execute(french);
        Assert.Equal(["de", "en", "fr"], context.Settings.Object.Current.LanguageHints);
        context.Sut.RemoveAdditionalLanguageCommand.Execute(french);
        Assert.Equal(["de", "en"], context.Settings.Object.Current.LanguageHints);
    }

    [Fact]
    public void AdditionalLanguages_AddDuplicate_IsIgnored()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default.WithLanguageHints(["de", "en"]),
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)));

        context.Sut.SelectedAdditionalLanguage = new SpokenLanguageOption("EN", "English");
        context.Sut.AddAdditionalLanguageCommand.Execute(null);
        Assert.Equal("en", Assert.Single(context.Sut.AdditionalLanguages).Code);
        Assert.Equal(["de", "en"], context.Settings.Object.Current.LanguageHints);
        Assert.Null(context.Sut.SelectedAdditionalLanguage);
    }

    [Fact]
    public void AvailableAdditionalLanguages_ExcludesAutoPrimaryAndChips()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default.WithLanguageHints(["de", "en"]),
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)));

        Assert.Equal(
            context.Sut.LanguageChoices.Where(option => option.Code is not ("auto" or "de" or "en")),
            context.Sut.AvailableAdditionalLanguages);
        context.Sut.SelectedAdditionalLanguage = context.Sut.AvailableAdditionalLanguages.Single(option => option.Code == "fr");
        context.Sut.AddAdditionalLanguageCommand.Execute(null);
        Assert.DoesNotContain(context.Sut.AvailableAdditionalLanguages, option => option.Code == "fr");
        context.Sut.RemoveAdditionalLanguageCommand.Execute(context.Sut.AdditionalLanguages.Single(option => option.Code == "fr"));
        Assert.Contains(context.Sut.AvailableAdditionalLanguages, option => option.Code == "fr");
    }

    [Fact]
    public void Language_SetToAuto_ClearsAdditionalLanguages()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default.WithLanguageHints(["de", "en"]),
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)));

        context.Sut.Language = "auto";
        Assert.Empty(context.Sut.AdditionalLanguages);
        Assert.Empty(context.Settings.Object.Current.LanguageHints);
        Assert.Equal("auto", context.Settings.Object.Current.Language);
        Assert.False(context.Sut.IsAdditionalLanguagesVisible);
        Assert.False(context.Sut.HasAdditionalLanguages);
    }

    [Fact]
    public void Language_SetToChipCode_DropsThatChip()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default.WithLanguageHints(["de", "en"]),
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)));

        context.Sut.Language = "en";
        Assert.Empty(context.Sut.AdditionalLanguages);
        Assert.Equal(["en"], context.Settings.Object.Current.LanguageHints);
        Assert.Equal("en", context.Settings.Object.Current.Language);
    }

    [Fact]
    public void AdditionalLanguages_UnknownCode_IsKeptWithCodeAsName()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default.WithLanguageHints(["de", "xx"]),
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)));

        var chip = Assert.Single(context.Sut.AdditionalLanguages);
        Assert.Equal("xx", chip.Code);
        Assert.Equal("xx", chip.DisplayName);
    }

    [Fact]
    public void EnglishOutputVariant_LoadsFromSettings()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default with { EnglishOutputVariant = EnglishOutputVariant.UnitedKingdom },
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)));

        Assert.Equal(EnglishOutputVariant.UnitedKingdom, context.Sut.EnglishOutputVariant);
        Assert.Equal(EnglishOutputVariant.UnitedKingdom, context.Sut.SelectedEnglishOutputVariantOption?.Value);
    }

    [Fact]
    public void EnglishOutputVariant_Change_PersistsToSettings()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default,
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)));

        context.Sut.SelectedEnglishOutputVariantOption = context.Sut.EnglishOutputVariantOptions
            .Single(option => option.Value == EnglishOutputVariant.UnitedStates);

        Assert.Equal(EnglishOutputVariant.UnitedStates, context.Settings.Object.Current.EnglishOutputVariant);
        context.Settings.Verify(
            service => service.Update(It.IsAny<Func<AppSettings, AppSettings>>()),
            Times.Once);
    }

    [Theory]
    [InlineData("auto", null, true)]
    [InlineData("en-GB", null, true)]
    [InlineData("de", null, false)]
    [InlineData("de", "en", true)]
    public void IsEnglishOutputVariantVisible_FollowsLanguageAndTarget(string language, string? target, bool expected)
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default,
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)));

        context.Sut.Language = language;
        context.Sut.TranslationTargetLanguage = target;

        Assert.Equal(expected, context.Sut.IsEnglishOutputVariantVisible);
    }

    [Fact]
    public void GermanOutputVariant_LoadsFromSettings()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default with { GermanOutputVariant = GermanOutputVariant.Switzerland },
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)));

        Assert.Equal(GermanOutputVariant.Switzerland, context.Sut.GermanOutputVariant);
        Assert.Equal(GermanOutputVariant.Switzerland, context.Sut.SelectedGermanOutputVariantOption?.Value);
    }

    [Fact]
    public void GermanOutputVariant_Change_PersistsToSettings()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default,
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)));

        context.Sut.SelectedGermanOutputVariantOption = context.Sut.GermanOutputVariantOptions
            .Single(option => option.Value == GermanOutputVariant.Switzerland);

        Assert.Equal(GermanOutputVariant.Switzerland, context.Settings.Object.Current.GermanOutputVariant);
        context.Settings.Verify(
            service => service.Update(It.IsAny<Func<AppSettings, AppSettings>>()),
            Times.Once);
    }

    [Theory]
    [InlineData("de-CH", null, true)]
    [InlineData("auto", null, false)]
    [InlineData("en", "de", true)]
    [InlineData("en", null, false)]
    public void IsGermanOutputVariantVisible_FollowsLanguageAndTarget(string language, string? target, bool expected)
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default,
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)));

        context.Sut.Language = language;
        context.Sut.TranslationTargetLanguage = target;

        Assert.Equal(expected, context.Sut.IsGermanOutputVariantVisible);
    }

    [Fact]
    public void ShortUtterancePunctuationEnabled_LoadsFromSettings()
    {
        var devices = new FakeAudioDeviceEnumerator(
            new FakeDevice(0, "Default Mic", 1, isDefault: true)
        );
        using var context = new ViewModelTestContext(
            AppSettings.Default with { ShortUtterancePunctuationEnabled = false },
            devices
        );

        Assert.False(context.Sut.ShortUtterancePunctuationEnabled);
    }

    [Fact]
    public void ShortUtterancePunctuationEnabled_Change_PersistsToSettings()
    {
        var devices = new FakeAudioDeviceEnumerator(
            new FakeDevice(0, "Default Mic", 1, isDefault: true)
        );
        using var context = new ViewModelTestContext(AppSettings.Default, devices);

        context.Sut.ShortUtterancePunctuationEnabled = false;

        context.Settings.Verify(
            service => service.Update(It.Is<Func<AppSettings, AppSettings>>(
                mutation => !mutation(AppSettings.Default).ShortUtterancePunctuationEnabled)),
            Times.Once
        );
    }

    [Fact]
    public async Task ReadyEngineChange_RebuildsLanguagePickerAndPreservesInvalidSavedChoice()
    {
        var plugin = new ModelDependentLanguagePlugin();
        var devices = new FakeAudioDeviceEnumerator(
            new FakeDevice(0, "Default Mic", 1, isDefault: true)
        );
        using var context = new ViewModelTestContext(
            AppSettings.Default with { Language = "de", SelectedModelId = null },
            devices,
            [plugin]
        );

        Assert.Contains(context.Sut.LanguageChoices, option => option.Code == "it");

        context.Sut.SelectedModel = Assert.Single(
            context.Sut.ModelOptions,
            option => option.ModelId == plugin.FirstFullModelId
        );
        await WaitUntilAsync(() =>
            context.Sut.LanguageChoices.Select(option => option.Code)
                .SequenceEqual(["auto", "de", "fr"])
        );

        Assert.Equal("de", context.Sut.SelectedLanguageOption?.Code);
        Assert.False(context.Sut.LanguageSelectionRequired);
        context.Settings.Invocations.Clear();

        context.Sut.SelectedModel = Assert.Single(
            context.Sut.ModelOptions,
            option => option.ModelId == plugin.SecondFullModelId
        );
        await WaitUntilAsync(() =>
            context.Sut.LanguageChoices.Select(option => option.Code).SequenceEqual(["en"])
        );

        Assert.Equal("de", context.Settings.Object.Current.Language);
        Assert.Equal("de", context.Sut.Language);
        Assert.Null(context.Sut.SelectedLanguageOption);
        Assert.True(context.Sut.LanguageSelectionRequired);
        Assert.False(string.IsNullOrWhiteSpace(context.Sut.LanguageSelectionWarning));
        context.Settings.Verify(
            service => service.Update(It.IsAny<Func<AppSettings, AppSettings>>()),
            Times.Once
        );
    }

    [Fact]
    public async Task ExplicitOnlyEngine_OffersEverySupportedLanguageWithoutAuto()
    {
        var plugin = new ModelDependentLanguagePlugin();
        var devices = new FakeAudioDeviceEnumerator(
            new FakeDevice(0, "Default Mic", 1, isDefault: true)
        );
        using var context = new ViewModelTestContext(
            AppSettings.Default with { Language = "ja", SelectedModelId = null },
            devices,
            [plugin]
        );

        context.Sut.SelectedModel = Assert.Single(
            context.Sut.ModelOptions,
            option => option.ModelId == plugin.FourthFullModelId
        );
        await WaitUntilAsync(() =>
            context.Sut.LanguageChoices.Select(option => option.Code).Order()
                .SequenceEqual(ModelDependentLanguagePlugin.ExplicitOnlyLanguages)
        );

        Assert.Equal("ja", context.Sut.SelectedLanguageOption?.Code);
        Assert.False(context.Sut.LanguageSelectionRequired);
    }

    [Fact]
    public async Task EngineDeclaringLanguagesOutsideDefaults_OffersEachByNativeName()
    {
        var plugin = new ModelDependentLanguagePlugin();
        var devices = new FakeAudioDeviceEnumerator(
            new FakeDevice(0, "Default Mic", 1, isDefault: true)
        );
        using var context = new ViewModelTestContext(
            AppSettings.Default with { Language = "yue", SelectedModelId = null },
            devices,
            [plugin]
        );

        context.Sut.SelectedModel = Assert.Single(
            context.Sut.ModelOptions,
            option => option.ModelId == plugin.FifthFullModelId
        );
        await WaitUntilAsync(() => context.Sut.LanguageChoices.Any(option => option.Code == "haw"));

        Assert.Equal(
            ["auto", "en", "en-US", "haw", "he", "iw", "jw", "uk", "yue"],
            context.Sut.LanguageChoices.Select(option => option.Code).Order(StringComparer.Ordinal)
        );
        Assert.Equal("auto", context.Sut.LanguageChoices[0].Code);
        var names = context.Sut.LanguageChoices.ToDictionary(option => option.Code, option => option.DisplayName);
        Assert.Equal("English (United States)", names["en-US"]);
        Assert.Equal("Українська", names["uk"]);
        Assert.Equal("Basa Jawa", names["jw"]);
        Assert.Equal("עברית (he)", names["he"]);
        Assert.Equal("עברית (iw)", names["iw"]);
        Assert.Equal("yue", context.Sut.SelectedLanguageOption?.Code);
        Assert.False(context.Sut.LanguageSelectionRequired);
    }

    [Fact]
    public async Task SwitchToAnyLanguageEngine_KeepsSavedLanguageOutsideDefaultsSelectable()
    {
        var plugin = new ModelDependentLanguagePlugin();
        var devices = new FakeAudioDeviceEnumerator(
            new FakeDevice(0, "Default Mic", 1, isDefault: true)
        );
        using var context = new ViewModelTestContext(
            AppSettings.Default with { Language = "uk", SelectedModelId = null },
            devices,
            [plugin]
        );

        context.Sut.SelectedModel = Assert.Single(
            context.Sut.ModelOptions,
            option => option.ModelId == plugin.FifthFullModelId
        );
        await WaitUntilAsync(() => context.Sut.LanguageChoices.Any(option => option.Code == "haw"));
        Assert.Equal("uk", context.Sut.SelectedLanguageOption?.Code);

        context.Sut.SelectedModel = Assert.Single(
            context.Sut.ModelOptions,
            option => option.ModelId == plugin.SixthFullModelId
        );
        await WaitUntilAsync(() => context.Sut.LanguageChoices.All(option => option.Code != "haw"));

        Assert.Contains(context.Sut.LanguageChoices, option => option.Code == "de");
        Assert.Equal("uk", context.Sut.SelectedLanguageOption?.Code);
        Assert.False(context.Sut.LanguageSelectionRequired);
    }

    [Fact]
    public void NoActiveEngine_KeepsSavedLanguageOutsideDefaultsSelectable()
    {
        var devices = new FakeAudioDeviceEnumerator(
            new FakeDevice(0, "Default Mic", 1, isDefault: true)
        );
        using var context = new ViewModelTestContext(
            AppSettings.Default with { Language = "uk", SelectedModelId = null },
            devices
        );

        Assert.Equal("uk", context.Sut.SelectedLanguageOption?.Code);
        Assert.Equal("Українська", context.Sut.SelectedLanguageOption?.DisplayName);
    }

    [Theory]
    [InlineData("DE", "de")]
    [InlineData("cmn", "cmn")]
    public void NoActiveEngine_SelectsSavedLanguageRegardlessOfCaseOrName(string saved, string expectedCode)
    {
        var devices = new FakeAudioDeviceEnumerator(
            new FakeDevice(0, "Default Mic", 1, isDefault: true)
        );
        using var context = new ViewModelTestContext(
            AppSettings.Default with { Language = saved, SelectedModelId = null },
            devices
        );

        Assert.Equal(expectedCode, context.Sut.SelectedLanguageOption?.Code);
        Assert.Single(context.Sut.LanguageChoices, option =>
            string.Equals(option.Code, saved, StringComparison.OrdinalIgnoreCase));
        Assert.False(context.Sut.LanguageSelectionRequired);
    }

    [Theory]
    [InlineData("fr", "Français")]
    [InlineData("cs", "Čeština")]
    [InlineData("ht", "Kreyòl ayisyen")]
    [InlineData("multi", null)]
    [InlineData("multi-eu", null)]
    [InlineData("vo", "Volapük")]
    [InlineData("ba", "Башҡорт")]
    [InlineData("oc", "Occitan")]
    [InlineData("und", null)]
    [InlineData("", null)]
    public void GetLanguageDisplayName_UsesCapitalizedNativeNameOrNothing(string code, string? expected)
    {
        Assert.Equal(expected, DictationSectionViewModel.GetLanguageDisplayName(code));
    }

    [Fact]
    public async Task AutoOnlyEngine_InvalidSavedChoice_ShowsSwitchToAutoWarning()
    {
        var plugin = new ModelDependentLanguagePlugin();
        var devices = new FakeAudioDeviceEnumerator(
            new FakeDevice(0, "Default Mic", 1, isDefault: true)
        );
        using var context = new ViewModelTestContext(
            AppSettings.Default with { Language = "de", SelectedModelId = null },
            devices,
            [plugin]
        );

        context.Sut.SelectedModel = Assert.Single(
            context.Sut.ModelOptions,
            option => option.ModelId == plugin.ThirdFullModelId
        );
        await WaitUntilAsync(() =>
            context.Sut.LanguageChoices.Select(option => option.Code).SequenceEqual(["auto"])
        );

        Assert.True(context.Sut.LanguageSelectionRequired);
        Assert.Equal(
            Loc.Instance["Dictation.LanguageSelectionRequiredAuto"],
            context.Sut.LanguageSelectionWarning
        );
        Assert.Equal("de", context.Settings.Object.Current.Language);

        context.Sut.SelectedModel = Assert.Single(
            context.Sut.ModelOptions,
            option => option.ModelId == plugin.SecondFullModelId
        );
        await WaitUntilAsync(() =>
            context.Sut.LanguageChoices.Select(option => option.Code).SequenceEqual(["en"])
        );

        Assert.Equal(
            Loc.Instance["Dictation.LanguageSelectionRequired"],
            context.Sut.LanguageSelectionWarning
        );
    }

    [Fact]
    public async Task EngineDetectingAnyLanguage_OffersEveryLanguageForTextProcessing()
    {
        var plugin = new ModelDependentLanguagePlugin();
        var devices = new FakeAudioDeviceEnumerator(
            new FakeDevice(0, "Default Mic", 1, isDefault: true)
        );
        using var context = new ViewModelTestContext(
            AppSettings.Default with { Language = "de", SelectedModelId = null },
            devices,
            [plugin]
        );

        context.Sut.SelectedModel = Assert.Single(
            context.Sut.ModelOptions,
            option => option.ModelId == plugin.SeventhFullModelId
        );
        await WaitUntilAsync(() => context.Sut.LanguageIsTextOnly);

        Assert.Contains(context.Sut.LanguageChoices, option => option.Code == "auto");
        Assert.Contains(context.Sut.LanguageChoices, option => option.Code == "fr");
        // Outside the default list, yet it has spoken-formatting rules.
        Assert.Contains(context.Sut.LanguageChoices, option => option.Code == "ru");
        Assert.Equal("de", context.Sut.SelectedLanguageOption?.Code);
        Assert.False(context.Sut.LanguageSelectionRequired);
        Assert.Contains(context.Sut.AvailableAdditionalLanguages, option => option.Code == "fr");

        context.Sut.SelectedModel = Assert.Single(
            context.Sut.ModelOptions,
            option => option.ModelId == plugin.ThirdFullModelId
        );
        await WaitUntilAsync(() => !context.Sut.LanguageIsTextOnly);

        Assert.True(context.Sut.LanguageSelectionRequired);
    }

    [Fact]
    public void RefreshDevices_WhenPinnedIdentityDisappears_ClearsRuntimeSelectionAndPreservesPreference()
    {
        const int pinnedIndex = 4;
        const int defaultIndex = 9;
        const string pinnedId = "Wanted Mic|1";
        var devices = new FakeAudioDeviceEnumerator(
            new FakeDevice(pinnedIndex, "Wanted Mic", 1, isDefault: false),
            new FakeDevice(defaultIndex, "Current Default", 1, isDefault: true)
        );
        var originalSettings = AppSettings.Default with
        {
            SelectedMicrophoneDevice = pinnedIndex,
            SelectedMicrophoneDeviceId = pinnedId,
        };
        using var context = new ViewModelTestContext(originalSettings, devices);
        Assert.Equal(pinnedIndex, context.Audio.SelectedDeviceIndex);

        devices.SetDevices(
            new FakeDevice(pinnedIndex, "Replacement Mic", 1, isDefault: false),
            new FakeDevice(defaultIndex, "Current Default", 1, isDefault: true)
        );

        context.Sut.RefreshDevicesCommand.Execute(null);

        Assert.Null(context.Sut.SelectedDevice);
        Assert.Null(context.Audio.SelectedDeviceIndex);
        Assert.False(context.Audio.FollowSystemDefault);
        Assert.Equal(pinnedIndex, context.Settings.Object.Current.SelectedMicrophoneDevice);
        Assert.Equal(pinnedId, context.Settings.Object.Current.SelectedMicrophoneDeviceId);
        context.Settings.Verify(
            service => service.Update(It.IsAny<Func<AppSettings, AppSettings>>()),
            Times.Never
        );

        var session = Assert.IsType<AudioRecordingService.AudioCaptureSession>(
            context.Audio.TryStartRecording(whisperModeEnabled: false)
        );
        Assert.Equal([defaultIndex], context.OpenedDeviceIndices);

        context.Audio.StopRecording(session);
    }

    [Fact]
    public void RefreshDevices_WhenPinnedIdentityMoves_KeepsRuntimeTrackingIt()
    {
        const int originalIndex = 4;
        const int movedIndex = 7;
        const int defaultIndex = 9;
        const string pinnedId = "Wanted Mic|1";
        var devices = new FakeAudioDeviceEnumerator(
            new FakeDevice(originalIndex, "Wanted Mic", 1, isDefault: false),
            new FakeDevice(defaultIndex, "Current Default", 1, isDefault: true)
        );
        using var context = new ViewModelTestContext(
            AppSettings.Default with
            {
                SelectedMicrophoneDevice = originalIndex,
                SelectedMicrophoneDeviceId = pinnedId,
            },
            devices
        );

        devices.SetDevices(
            new FakeDevice(originalIndex, "Replacement Mic", 1, isDefault: false),
            new FakeDevice(movedIndex, "Wanted Mic", 1, isDefault: false),
            new FakeDevice(defaultIndex, "Current Default", 1, isDefault: true)
        );

        context.Sut.RefreshDevicesCommand.Execute(null);

        Assert.Equal(pinnedId, context.Sut.SelectedDevice?.PersistentId);
        Assert.Equal(movedIndex, context.Sut.SelectedDevice?.Index);
        Assert.Equal(movedIndex, context.Audio.SelectedDeviceIndex);
        Assert.False(context.Audio.FollowSystemDefault);

        var session = Assert.IsType<AudioRecordingService.AudioCaptureSession>(
            context.Audio.TryStartRecording(whisperModeEnabled: false)
        );
        Assert.Equal([movedIndex], context.OpenedDeviceIndices);

        context.Audio.StopRecording(session);
    }

    [Fact]
    public void MicrophoneTest_ReportsSignalAndStopsAtTimeLimit()
    {
        var clock = new ManualClock();
        using var context = CreateMicrophoneTestContext(clock);

        context.Sut.ToggleMicrophoneTestCommand.Execute(null);

        Assert.True(context.Sut.IsMicrophoneTestRunning);
        Assert.Equal(Loc.Instance["Dictation.MicTestStop"], context.Sut.MicrophoneTestButtonText);
        Assert.Equal([0], context.OpenedDeviceIndices);
        Assert.Equal(Loc.Instance.GetString("Dictation.MicTestDevice", "Default Mic"), context.Sut.MicrophoneTestDevice);
        Assert.Equal(Loc.Instance["Dictation.MicTestWaiting"], context.Sut.MicrophoneTestStatus);

        context.Audio.ProcessAudioBufferForTest([0.2f, -0.2f]);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(Loc.Instance["Dictation.MicTestSignal"], context.Sut.MicrophoneTestStatus);

        clock.Advance(DictationSectionViewModel.MicrophoneTestDuration);

        Assert.False(context.Sut.IsMicrophoneTestRunning);
        Assert.Equal(Loc.Instance["Dictation.MicTestStart"], context.Sut.MicrophoneTestButtonText);
        // No buffer arrived after the first, so the final result is "no audio".
        Assert.Equal(
            Loc.Instance.GetString("Dictation.MicTestStoppedWithResult", Loc.Instance["Dictation.MicTestNoAudio"]),
            context.Sut.MicrophoneTestStatus
        );
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public void MicrophoneTest_StoppedResultFollowsTheLanguage()
    {
        var original = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            var clock = new ManualClock();
            using var context = CreateMicrophoneTestContext(clock);
            context.Sut.SelectedDevice = context.Sut.Devices.Single(device => device.Index < 0);
            context.Sut.ToggleMicrophoneTestCommand.Execute(null);
            context.Sut.ToggleMicrophoneTestCommand.Execute(null);
            Assert.Equal(Loc.Instance["Dictation.MicTestStopped"], context.Sut.MicrophoneTestStatus);

            Loc.Instance.CurrentLanguage = "ja";

            Assert.Equal(Loc.Instance["Dictation.MicTestStopped"], context.Sut.MicrophoneTestStatus);
            Assert.NotEqual("Test stopped.", context.Sut.MicrophoneTestStatus);
            // The Automatic entry the result names is relabeled too.
            Assert.Equal(
                Loc.Instance.GetString("Dictation.MicTestDevice", Loc.Instance["Dictation.FollowSystemDefaultMic"]),
                context.Sut.MicrophoneTestDevice
            );
        }
        finally
        {
            Loc.Instance.CurrentLanguage = original;
        }
    }

    [Fact]
    public void MicrophoneTest_PageCloseStopsTestAndPreview()
    {
        var clock = new ManualClock();
        using var context = CreateMicrophoneTestContext(clock);
        context.Sut.ActivatePreview();
        context.Sut.ToggleMicrophoneTestCommand.Execute(null);

        context.Sut.DeactivatePreview();

        Assert.False(context.Sut.IsMicrophoneTestRunning);
        Assert.Equal(0, clock.ActiveTimerCount);
        // The preview closed with the page, so a fresh test has to reopen the device.
        context.Sut.ToggleMicrophoneTestCommand.Execute(null);
        Assert.Equal([0, 0, 0], context.OpenedDeviceIndices);
    }

    [Fact]
    public void MicrophoneTest_SelectingAnotherDeviceStopsTestAndReopensPreview()
    {
        var clock = new ManualClock();
        using var context = CreateMicrophoneTestContext(clock);
        context.Sut.ActivatePreview();
        context.Sut.ToggleMicrophoneTestCommand.Execute(null);

        context.Sut.SelectedDevice = context.Sut.Devices.Single(device => device.Name == "USB Mic");

        Assert.False(context.Sut.IsMicrophoneTestRunning);
        Assert.Equal(Loc.Instance["Dictation.MicTestDeviceChanged"], context.Sut.MicrophoneTestStatus);
        Assert.Equal("", context.Sut.MicrophoneTestDevice);
        Assert.Equal([0, 0, 1], context.OpenedDeviceIndices);

        context.Sut.ToggleMicrophoneTestCommand.Execute(null);
        Assert.Equal(Loc.Instance.GetString("Dictation.MicTestDevice", "USB Mic"), context.Sut.MicrophoneTestDevice);
    }

    [Fact]
    public void Selecting_a_device_after_the_table_reordered_uses_its_current_index()
    {
        var devices = new FakeAudioDeviceEnumerator(
            new FakeDevice(0, "Mic B", 1, isDefault: true),
            new FakeDevice(1, "Mic A", 1, isDefault: false)
        );
        using var context = new ViewModelTestContext(AppSettings.Default, devices);
        context.Sut.ActivatePreview();
        var staleMicA = context.Sut.Devices.Single(device => device.Name == "Mic A");

        // A device-table refresh behind the open picker reorders the inputs.
        devices.SetDevices(
            new FakeDevice(0, "Mic A", 1, isDefault: true),
            new FakeDevice(1, "Mic B", 1, isDefault: false)
        );
        context.Sut.SelectedDevice = staleMicA;

        Assert.Equal(0, context.Audio.SelectedDeviceIndex);
        Assert.Equal(0, context.OpenedDeviceIndices[^1]);
        Assert.Equal(0, context.Settings.Object.Current.SelectedMicrophoneDevice);
        Assert.Equal("Mic A|1", context.Settings.Object.Current.SelectedMicrophoneDeviceId);
    }

    [Fact]
    public void MicrophoneTest_ReselectingSameDeviceKeepsTestRunning()
    {
        var clock = new ManualClock();
        using var context = CreateMicrophoneTestContext(clock);
        context.Sut.ActivatePreview();
        context.Sut.ToggleMicrophoneTestCommand.Execute(null);
        var selected = context.Sut.SelectedDevice;

        // Refresh rebuilds the list; the ComboBox clears the selection before it is restored.
        context.Sut.SelectedDevice = null;
        context.Sut.RefreshDevicesCommand.Execute(null);
        context.Sut.SelectedDevice = selected;

        Assert.True(context.Sut.IsMicrophoneTestRunning);
        Assert.Equal([0, 0], context.OpenedDeviceIndices);
    }

    [Fact]
    public void MicrophoneTest_ShowsWhyDictationEndedIt()
    {
        var clock = new ManualClock();
        using var context = CreateMicrophoneTestContext(clock);
        context.Sut.ToggleMicrophoneTestCommand.Execute(null);

        var session = context.Audio.TryStartRecording(false);
        Assert.NotNull(session);
        clock.Advance(TimeSpan.FromMilliseconds(100));

        Assert.False(context.Sut.IsMicrophoneTestRunning);
        Assert.Equal(Loc.Instance["Dictation.MicTestDictationStarted"], context.Sut.MicrophoneTestStatus);

        context.Sut.ToggleMicrophoneTestCommand.Execute(null);
        Assert.False(context.Sut.IsMicrophoneTestRunning);
        Assert.Equal(Loc.Instance["Dictation.MicTestBusy"], context.Sut.MicrophoneTestStatus);
        context.Audio.StopRecording(session);
    }

    [Fact]
    public void MicrophoneTest_NamesAutomaticEntryWhenFollowingDefault()
    {
        using var context = new ViewModelTestContext(
            AppSettings.Default with { SelectedMicrophoneDeviceId = AppSettings.FollowSystemDefaultMicrophoneId },
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "default", 1, isDefault: true)),
            dispatchNotification: static action => action(),
            timeProvider: new ManualClock()
        );

        context.Sut.ToggleMicrophoneTestCommand.Execute(null);

        Assert.Equal(
            Loc.Instance.GetString("Dictation.MicTestDevice", Loc.Instance["Dictation.FollowSystemDefaultMic"]),
            context.Sut.MicrophoneTestDevice
        );
    }

    // Without PipeWire, its client library sometimes never returns from Pa_Initialize. The whole app
    // used to wait for it, because this view model lists the microphones during startup.
    [Fact]
    public async Task StuckAudioStartup_DoesNotBlockConstructionOrUse_AndRecovers()
    {
        using var stuck = new ManualResetEventSlim();
        var portAudio = new PortAudioLifetime(stuck.Wait, static () => { }, TimeSpan.FromMilliseconds(200));
        var recovered = new TaskCompletionSource();
        var unavailable = Loc.Instance[SoundServiceNotRespondingException.MessageKey];
        ViewModelTestContext? context = null;
        try
        {
            context = await WithDeadline(() => new ViewModelTestContext(
                AppSettings.Default,
                new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)),
                dispatchNotification: static action => action(),
                portAudio: portAudio
            ));
            Assert.Equal(unavailable, context.Sut.MicrophoneStatus);
            Assert.True(context.Sut.IsMicrophoneUnavailable);
            Assert.DoesNotContain(context.Sut.Devices, device => device.Index >= 0);

            await WithDeadline(() =>
            {
                context.Sut.ActivatePreview();
                context.Sut.ToggleMicrophoneTestCommand.Execute(null);
                context.Sut.RefreshDevicesCommand.Execute(null);
                Assert.Throws<SoundServiceNotRespondingException>(() => context.Audio.TryStartRecording(false));
                return true;
            });
            Assert.Equal(unavailable, context.Sut.MicrophoneStatus);

            context.Audio.InputDevicesRecovered += recovered.SetResult;
            stuck.Set();
            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(Loc.Instance.GetString("Dictation.InputDevicesAvailable", 1), context.Sut.MicrophoneStatus);
            Assert.Equal("Default Mic", context.Sut.SelectedDevice?.Name);
            Assert.True(context.Audio.IsPreviewing);
            Assert.False(context.Sut.IsMicrophoneUnavailable);
        }
        finally
        {
            stuck.Set();
            context?.Dispose();
        }
    }

    // Following the default refreshes the device table before opening a stream. Doing that on recovery
    // would freeze the window again for every refresh that is slow as well.
    [Fact]
    public async Task SlowAudioStartup_ReopensPreviewWithoutAnotherSlowCall()
    {
        using var stuck = new ManualResetEventSlim();
        var initialized = 0;
        var portAudio = new PortAudioLifetime(
            () =>
            {
                Interlocked.Increment(ref initialized);
                // ReSharper disable once AccessToDisposedClosure -- the test waits for the call to finish.
                stuck.Wait();
            },
            static () => { },
            TimeSpan.FromMilliseconds(200)
        );
        var recovered = new TaskCompletionSource();
        using var context = new ViewModelTestContext(
            AppSettings.Default with { SelectedMicrophoneDeviceId = AppSettings.FollowSystemDefaultMicrophoneId },
            new FakeAudioDeviceEnumerator(new FakeDevice(0, "Default Mic", 1, isDefault: true)),
            dispatchNotification: static action => action(),
            portAudio: portAudio
        );
        context.Sut.ActivatePreview();
        Assert.False(context.Audio.IsPreviewing);

        context.Audio.InputDevicesRecovered += recovered.SetResult;
        stuck.Set();
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(context.Audio.IsPreviewing);
        Assert.Equal(1, initialized);
    }

    [Fact]
    public async Task StuckAudioStartup_DoesNotBlockDisposal()
    {
        using var stuck = new ManualResetEventSlim();
        var portAudio = new PortAudioLifetime(stuck.Wait, static () => { }, TimeSpan.FromMilliseconds(200));
        try
        {
            await WithDeadline(() =>
            {
                new ViewModelTestContext(
                    AppSettings.Default,
                    new FakeAudioDeviceEnumerator(),
                    portAudio: portAudio
                ).Dispose();
                return true;
            });
        }
        finally
        {
            stuck.Set();
        }
    }

    private static Task<T> WithDeadline<T>(Func<T> action) =>
        Task.Run(action).WaitAsync(TimeSpan.FromSeconds(10));

    private static ViewModelTestContext CreateMicrophoneTestContext(ManualClock clock)
    {
        var devices = new FakeAudioDeviceEnumerator(
            new FakeDevice(0, "Default Mic", 1, isDefault: true),
            new FakeDevice(1, "USB Mic", 1, isDefault: false)
        );
        return new ViewModelTestContext(
            AppSettings.Default,
            devices,
            dispatchNotification: static action => action(),
            timeProvider: clock
        );
    }

    private sealed class ViewModelTestContext : IDisposable
    {
        public ViewModelTestContext(
            AppSettings initialSettings,
            FakeAudioDeviceEnumerator devices,
            IReadOnlyList<ITranscriptionEngineRole>? engines = null,
            IAtSpiEventClient? atSpiClient = null,
            Action<Action>? dispatchNotification = null,
            TimeProvider? timeProvider = null,
            IReadOnlyList<IPostProcessorPlugin>? processors = null,
            PortAudioLifetime? portAudio = null
        )
        {
            Func<IReadOnlyList<AudioInputDevice>> listDevices = portAudio is null
                ? devices.GetDevices
                : () => AudioRecordingService.GetInputDevices(portAudio, devices.GetDevices);
            Settings = TestPluginManagerFactory.CreateSettings(initialSettings);
            PluginManager = TestPluginManagerFactory.Create();
            if (processors is not null)
            {
                SetPostProcessors(processors);
            }
            if (engines is not null)
            {
                SetTranscriptionEngines(PluginManager, engines);
            }

            // A fake runner keeps the capability snapshot from probing host commands.
            var commands = new SystemCommandAvailabilityService(new FakeProcessRunner());
            Models = new ModelManagerService(PluginManager, Settings.Object, commands);
            Audio = new AudioRecordingService(
                listDevices,
                OpenedDeviceIndices.Add,
                () => devices.GetDevices().Single(device => device.IsDefault).Index,
                static () => { },
                timeProvider: timeProvider,
                postToUiThread: static _ => { },
                portAudio: portAudio
            );
            // ReSharper disable once InconsistentNaming -- "a11y" is the standard numeronym for accessibility.
            var a11yBus = new Mock<IAccessibilityBusActivation>();
            a11yBus
                .Setup(bus => bus.IsActivatedAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);
            var dictation = (DictationOrchestrator)RuntimeHelpers.GetUninitializedObject(
                typeof(DictationOrchestrator)
            );
            Sut = new DictationSectionViewModel(
                dictation,
                Models,
                Audio,
                Settings.Object,
                PluginManager,
                commands,
                new CudaLibraryPathSetupService(),
                a11yBus.Object,
                listDevices,
                atSpiClient: atSpiClient,
                dispatchNotification: dispatchNotification,
                timeProvider: timeProvider
            );
            Settings.Invocations.Clear();
        }

        public DictationSectionViewModel Sut { get; }
        public Mock<ISettingsService> Settings { get; }
        private PluginManager PluginManager { get; }
        private ModelManagerService Models { get; }
        public AudioRecordingService Audio { get; }
        public List<int> OpenedDeviceIndices { get; } = [];

        public void SetPostProcessors(IReadOnlyList<IPostProcessorPlugin> processors) =>
            typeof(PluginManager).GetField("_postProcessors", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(PluginManager, processors.ToList());

        public void NotifyPluginStateChanged() =>
            ((EventHandler?)typeof(PluginManager).GetField("PluginStateChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(PluginManager))?.Invoke(PluginManager, EventArgs.Empty);

        public void Dispose()
        {
            Audio.Dispose();
            Models.Dispose();
            PluginManager.Dispose();
        }
    }

    private static void SetTranscriptionEngines(
        PluginManager pluginManager,
        IReadOnlyList<ITranscriptionEngineRole> engines
    )
    {
        var field =
            typeof(PluginManager).GetField(
                "_transcriptionEngines",
                BindingFlags.Instance | BindingFlags.NonPublic
            )
            ?? throw new MissingFieldException(
                typeof(PluginManager).FullName,
                "_transcriptionEngines"
            );
        field.SetValue(pluginManager, engines.ToList());
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        // Generous ceiling for loaded CI machines; the loop exits as soon as the
        // condition holds, so the headroom costs nothing on the happy path.
        for (var attempt = 0; attempt < 500; attempt++)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.True(predicate(), "Condition was not reached before the test deadline.");
    }

    private sealed class ModelDependentLanguagePlugin
        : ITranscriptionEnginePlugin,
            ITranscriptionLanguageSelectionCapabilities
    {
        private const string FirstModelId = "multilingual";
        private const string SecondModelId = "english-only";
        private const string ThirdModelId = "auto-only";
        private const string FourthModelId = "explicit-only";
        private const string FifthModelId = "wide";
        private const string SixthModelId = "any-language";
        private const string SeventhModelId = "detects-any-language";

        // Cohere Transcribe's languages.
        internal static string[] ExplicitOnlyLanguages { get; } =
            ["ar", "de", "el", "en", "es", "fr", "it", "ja", "ko", "nl", "pl", "pt", "vi", "zh"];

        // Outside the default list, a regional tag, a duplicate name (he/iw) and a non-language mode.
        private static string[] WideLanguages { get; } =
            ["en", "en-US", "yue", "haw", "he", "iw", "uk", "jw", "multi"];

        public string FirstFullModelId =>
            ModelManagerService.GetPluginModelId(PluginId, FirstModelId);
        public string SecondFullModelId =>
            ModelManagerService.GetPluginModelId(PluginId, SecondModelId);
        public string ThirdFullModelId =>
            ModelManagerService.GetPluginModelId(PluginId, ThirdModelId);
        public string FourthFullModelId =>
            ModelManagerService.GetPluginModelId(PluginId, FourthModelId);
        public string FifthFullModelId =>
            ModelManagerService.GetPluginModelId(PluginId, FifthModelId);
        public string SixthFullModelId =>
            ModelManagerService.GetPluginModelId(PluginId, SixthModelId);
        public string SeventhFullModelId =>
            ModelManagerService.GetPluginModelId(PluginId, SeventhModelId);
        public string PluginId => "com.test.language-picker";
        public string PluginName => "Language picker fake";
        public string PluginVersion => "1.0.0";
        public string ProviderId => "language-picker";
        public string ProviderDisplayName => "Language picker";
        public bool IsConfigured => true;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; } =
        [
            new(FirstModelId, "Multilingual"),
            new(SecondModelId, "English only"),
            new(ThirdModelId, "Auto only"),
            new(FourthModelId, "Explicit only"),
            new(FifthModelId, "Wide"),
            new(SixthModelId, "Any language"),
            new(SeventhModelId, "Detects any language"),
        ];
        public string? SelectedModelId { get; private set; }
        public bool SupportsTranslation { get; init; }
        public LanguageSelectionSupport AutomaticDetectionSupport =>
            SelectedModelId is SecondModelId or FourthModelId
                ? LanguageSelectionSupport.Unsupported
                : LanguageSelectionSupport.Supported;
        public LanguageSelectionSupport ExplicitSelectionSupport =>
            SelectedModelId is ThirdModelId or SeventhModelId
                ? LanguageSelectionSupport.Unsupported
                : LanguageSelectionSupport.Supported;
        public IReadOnlyList<string> SupportedLanguages =>
            SelectedModelId switch
            {
                SecondModelId => ["en"],
                FourthModelId => ExplicitOnlyLanguages,
                FifthModelId => WideLanguages,
                SixthModelId or SeventhModelId => [],
                _ => ["de", "fr"],
            };

        public Task ActivateAsync(IPluginHostServices host) => Task.CompletedTask;
        public Task DeactivateAsync() => Task.CompletedTask;

        public void SelectModel(string modelId)
        {
            SelectedModelId = modelId;
        }

        public Task LoadModelAsync(string modelId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            SelectedModelId = modelId;
            return Task.CompletedTask;
        }

        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio,
            string? language,
            bool translate,
            string? prompt,
            CancellationToken ct
        ) => throw new NotSupportedException();

        public void Dispose() { }
    }
}
