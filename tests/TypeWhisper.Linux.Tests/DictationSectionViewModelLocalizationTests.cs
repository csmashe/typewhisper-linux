using Moq;
using System.Runtime.CompilerServices;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class DictationSectionViewModelLocalizationTests
{
    private static readonly string[] s_languages = ["de", "es", "ja", "ru", "zh", "en"];

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ja")]
    [InlineData("ru")]
    [InlineData("zh")]
    public void LoadedCpuStatus_TranslatesStandardLabelAndPreservesCustomProviderText(string language)
    {
        var previous = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = language;
            var status = new TranscriptionAccelerationStatus(
                TranscriptionAccelerationBackend.Cpu, "Using CPU", "detail", RequiresRestart: true);
            Assert.Equal(Loc.Instance["Dictation.AccelCpuActive"] + " — detail "
                + Loc.Instance["Dictation.RestartToApply"], DictationSectionViewModel.FormatAccelerationStatus(status));
            Assert.Equal("Using CPU", status.DisplayText);
            var custom = new TranscriptionAccelerationStatus(TranscriptionAccelerationBackend.Cpu, "Provider label");
            Assert.Equal("Provider label", DictationSectionViewModel.FormatAccelerationStatus(custom));
        }
        finally
        {
            Loc.Instance.CurrentLanguage = previous;
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ja")]
    [InlineData("ru")]
    [InlineData("zh")]
    public void BundledAcceleration_GpuLabelsPreserveDeviceNames(string language)
    {
        var previous = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = language;
            var cuda = new TranscriptionAccelerationStatus(TranscriptionAccelerationBackend.NvidiaCuda, "Using NVIDIA CUDA");
            var vulkan = new TranscriptionAccelerationStatus(TranscriptionAccelerationBackend.Vulkan, "Using Vulkan", "Device 42");
            Assert.Equal(Loc.Instance["Dictation.AccelCudaActive"], DictationSectionViewModel.FormatAccelerationStatus(cuda));
            Assert.Equal(Loc.Instance["Dictation.AccelVulkanActive"] + " — Device 42",
                DictationSectionViewModel.FormatAccelerationStatus(vulkan));
            Assert.Equal("Using Vulkan", vulkan.DisplayText);
            Assert.Equal("Custom Vulkan — Device 42", DictationSectionViewModel.FormatAccelerationStatus(
                vulkan with { DisplayText = "Custom Vulkan" }));
        }
        finally
        {
            Loc.Instance.CurrentLanguage = previous;
        }
    }

    [Theory]
    [InlineData("Dictation.AccelGpuFallback",
        "The engine stopped unexpectedly on the graphics card, so TypeWhisper switched it to the CPU. "
        + "Change the acceleration setting to try the graphics card again.")]
    [InlineData("Dictation.AccelQwenCpuOnly", "Qwen3-ASR always runs on the CPU; a graphics card does not make it faster.")]
    public void BundledAcceleration_OnlyTranslatesExactCpuDetails(string key, string detail)
    {
        var previous = Loc.Instance.CurrentLanguage;
        try
        {
            var status = new TranscriptionAccelerationStatus(TranscriptionAccelerationBackend.Cpu, "Using CPU", detail);
            foreach (var language in s_languages)
            {
                Loc.Instance.CurrentLanguage = language;
                Assert.Equal(Loc.Instance["Dictation.AccelCpuActive"] + " — " + Loc.Instance[key],
                    DictationSectionViewModel.FormatAccelerationStatus(status));
                Assert.Equal(detail, status.Detail);
                var custom = status with { Detail = detail + " (provider note)" };
                Assert.EndsWith(custom.Detail, DictationSectionViewModel.FormatAccelerationStatus(custom));
            }
        }
        finally
        {
            Loc.Instance.CurrentLanguage = previous;
        }
    }

    [Fact]
    public void LanguageChange_RefreshesEngineAndModelStatusLabels()
    {
        var originalLanguage = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
            using var pluginManager = TestPluginManagerFactory.Create();
            var commands = new SystemCommandAvailabilityService();
            using var models = new ModelManagerService(pluginManager, settings.Object, commands);
            using var audio = new AudioRecordingService(_ => { }, () => 0, () => { });
            var accessibilityBus = new Mock<IAccessibilityBusActivation>();
            accessibilityBus.Setup(bus => bus.IsActivatedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
            var dictation = (DictationOrchestrator)RuntimeHelpers.GetUninitializedObject(typeof(DictationOrchestrator));
            var sut = new DictationSectionViewModel(dictation, models, audio, settings.Object, pluginManager, commands,
                new CudaLibraryPathSetupService(), accessibilityBus.Object, () => []);
            Assert.Null(sut.SelectedModel);
            Assert.Equal("No engine selected", sut.EngineName);

            Loc.Instance.CurrentLanguage = "de";

            Assert.Equal(Loc.Instance["Dictation.MicTestIdle"], sut.MicrophoneTestStatus);
            sut.MicrophoneTestStatus = "microphone error";
            Loc.Instance.CurrentLanguage = "es";
            Assert.Equal("microphone error", sut.MicrophoneTestStatus);
            Assert.Equal(Loc.Instance["Dictation.NoEngineSelected"], sut.EngineName);
            Assert.Equal(Loc.Instance["Dictation.StatusNotSelected"], sut.ModelStatusText);
            Assert.NotEqual("No engine selected", sut.EngineName);
        }
        finally
        {
            Loc.Instance.CurrentLanguage = originalLanguage;
        }
    }

    [Fact]
    public void LanguageChange_RebuildsLocalizedOptions_PreservesSelectionsWithoutSaving()
    {
        var originalLanguage = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            var settings = TestPluginManagerFactory.CreateSettings(
                new AppSettings
                {
                    Language = "fr",
                    CleanupLevel = CleanupLevel.High,
                    EnglishOutputVariant = EnglishOutputVariant.UnitedKingdom,
                    GermanOutputVariant = GermanOutputVariant.Switzerland,
                    SpokenFormattingStrategy = SpokenFormattingStrategy.FallbackOnly,
                    LocalModelAcceleration = AppSettings.LocalModelAccelerationCpu,
                    AppInsertionStrategies = new Dictionary<string, TextInsertionStrategy>
                    {
                        ["firefox"] = TextInsertionStrategy.DirectTyping,
                    },
                }.WithLanguageHints(["fr", "de"])
            );
            using var pluginManager = TestPluginManagerFactory.Create();
            var commands = new SystemCommandAvailabilityService();
            using var models = new ModelManagerService(
                pluginManager,
                settings.Object,
                commands
            );
            using var audio = new AudioRecordingService(
                _ => { },
                () => 0,
                () => { }
            );
            // ReSharper disable once InconsistentNaming -- "a11y" is the standard numeronym for accessibility.
            var accessibilityBus = new Mock<IAccessibilityBusActivation>();
            accessibilityBus
                .Setup(bus => bus.IsActivatedAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);
            var dictation = (DictationOrchestrator)RuntimeHelpers.GetUninitializedObject(
                typeof(DictationOrchestrator)
            );
            var sut = new DictationSectionViewModel(
                dictation,
                models,
                audio,
                settings.Object,
                pluginManager,
                commands,
                new CudaLibraryPathSetupService(),
                accessibilityBus.Object,
                () => []
            )
            {
                NewInsertionStrategy = TextInsertionStrategy.CopyOnly,
            };
            settings.Invocations.Clear();

            var accelerationBefore = sut.SelectedAccelerationOption!;
            var languageBefore = Assert.Single(
                sut.LanguageChoices,
                option => option.Code == "auto"
            );
            var chipBefore = Assert.Single(sut.AdditionalLanguages);
            var cleanupBefore = sut.SelectedCleanupLevelOption!;
            var englishBefore = sut.SelectedEnglishOutputVariantOption!;
            var germanBefore = sut.SelectedGermanOutputVariantOption!;
            var spokenBefore = sut.SelectedSpokenFormattingStrategyOption!;
            var insertionBefore = sut.SelectedNewInsertionStrategyOption!;
            var appStrategyRow = Assert.Single(sut.AppInsertionStrategies);
            var appInsertionBefore = appStrategyRow.SelectedStrategyOption!;
            HashSet<string?> expectedPropertyChanges =
            [
                nameof(DictationSectionViewModel.SelectedSpokenFormattingStrategyOption),
                nameof(DictationSectionViewModel.IsSpokenFormattingVerificationVisible),
                nameof(DictationSectionViewModel.HasSpokenFormattingOverride),
                nameof(DictationSectionViewModel.SpokenFormattingProfileStatus),
                nameof(DictationSectionViewModel.SpokenFormattingProfileContext),
                nameof(DictationSectionViewModel.SpokenFormattingScenarios),
                nameof(DictationSectionViewModel.IsAdditionalLanguagesVisible),
                nameof(DictationSectionViewModel.HasAdditionalLanguages),
                nameof(DictationSectionViewModel.SelectedAdditionalLanguage),
                nameof(DictationSectionViewModel.IsEnglishOutputVariantVisible),
                nameof(DictationSectionViewModel.IsGermanOutputVariantVisible),
                nameof(DictationSectionViewModel.AudioDuckingUnavailableReason),
                nameof(DictationSectionViewModel.MediaPauseUnavailableReason),
                nameof(DictationSectionViewModel.SoundFeedbackUnavailableReason),
                nameof(DictationSectionViewModel.CudaLibraryPathActionText),
                nameof(DictationSectionViewModel.DownloadCudaRuntimeText),
                nameof(DictationSectionViewModel.ClearGpuRuntimeText),
                nameof(DictationSectionViewModel.AccelerationStatusText),
            ];
            HashSet<string?> propertyChanges = [];

            sut.AccelerationOptions.CollectionChanged += (_, _) =>
                sut.SelectedAccelerationOption = null;
            sut.LanguageChoices.CollectionChanged += (_, _) =>
                sut.SelectedLanguageOption = null;
            sut.CleanupLevelOptions.CollectionChanged += (_, _) =>
                sut.SelectedCleanupLevelOption = null;
            sut.EnglishOutputVariantOptions.CollectionChanged += (_, _) =>
                sut.SelectedEnglishOutputVariantOption = null;
            sut.GermanOutputVariantOptions.CollectionChanged += (_, _) =>
                sut.SelectedGermanOutputVariantOption = null;
            sut.InsertionStrategyOptions.CollectionChanged += (_, _) =>
            {
                sut.SelectedNewInsertionStrategyOption = null;
                appStrategyRow.SelectedStrategyOption = null;
            };
            sut.PropertyChanged += (_, args) => propertyChanges.Add(args.PropertyName);

            sut.SelectedAdditionalLanguage = Assert.Single(
                sut.AvailableAdditionalLanguages,
                option => option.Code == "en"
            );

            Loc.Instance.CurrentLanguage = "de";

            Assert.Superset(expectedPropertyChanges, propertyChanges);
            Assert.NotSame(accelerationBefore, sut.SelectedAccelerationOption);
            Assert.Equal(
                AppSettings.LocalModelAccelerationCpu,
                sut.SelectedAccelerationOption?.Value
            );
            var autoLanguageAfter = Assert.Single(
                sut.LanguageChoices,
                option => option.Code == "auto"
            );
            Assert.NotEqual(languageBefore.DisplayName, autoLanguageAfter.DisplayName);
            Assert.Equal("fr", sut.SelectedLanguageOption?.Code);
            Assert.Equal("en", sut.SelectedAdditionalLanguage?.Code);
            var chipAfter = Assert.Single(sut.AdditionalLanguages);
            Assert.Equal("de", chipAfter.Code);
            Assert.NotSame(chipBefore, chipAfter);
            Assert.Equal(sut.LanguageChoices.Single(option => option.Code == "de").DisplayName, chipAfter.DisplayName);
            Assert.True(sut.IsAdditionalLanguagesVisible);
            Assert.NotEqual(cleanupBefore.DisplayName, sut.SelectedCleanupLevelOption?.DisplayName);
            Assert.NotSame(cleanupBefore, sut.SelectedCleanupLevelOption);
            Assert.Equal(CleanupLevel.High, sut.SelectedCleanupLevelOption?.Value);
            Assert.NotSame(englishBefore, sut.SelectedEnglishOutputVariantOption);
            Assert.NotSame(germanBefore, sut.SelectedGermanOutputVariantOption);
            Assert.NotSame(spokenBefore, sut.SelectedSpokenFormattingStrategyOption);
            Assert.NotEqual(spokenBefore.DisplayName, sut.SelectedSpokenFormattingStrategyOption?.DisplayName);
            Assert.Equal(SpokenFormattingStrategy.FallbackOnly, sut.SelectedSpokenFormattingStrategyOption?.Value);
            Assert.NotEqual(englishBefore.DisplayName, sut.SelectedEnglishOutputVariantOption?.DisplayName);
            Assert.NotEqual(germanBefore.DisplayName, sut.SelectedGermanOutputVariantOption?.DisplayName);
            Assert.Equal(EnglishOutputVariant.UnitedKingdom, sut.SelectedEnglishOutputVariantOption?.Value);
            Assert.Equal(GermanOutputVariant.Switzerland, sut.SelectedGermanOutputVariantOption?.Value);
            Assert.NotEqual(
                insertionBefore.DisplayName,
                sut.SelectedNewInsertionStrategyOption?.DisplayName
            );
            Assert.NotSame(insertionBefore, sut.SelectedNewInsertionStrategyOption);
            Assert.Equal(
                TextInsertionStrategy.CopyOnly,
                sut.SelectedNewInsertionStrategyOption?.Value
            );
            Assert.NotEqual(
                appInsertionBefore.DisplayName,
                appStrategyRow.SelectedStrategyOption?.DisplayName
            );
            Assert.Equal(TextInsertionStrategy.DirectTyping, appStrategyRow.Strategy);
            settings.Verify(
                service => service.Update(It.IsAny<Func<AppSettings, AppSettings>>()),
                Times.Never
            );
        }
        finally
        {
            Loc.Instance.CurrentLanguage = originalLanguage;
        }
    }

    [Fact]
    public void PreviewLevel_DirectDeliveryRequiresAttachedNonRecordingPreview()
    {
        var settings = TestPluginManagerFactory.CreateSettings(AppSettings.Default);
        using var pluginManager = TestPluginManagerFactory.Create();
        var commands = new SystemCommandAvailabilityService();
        using var models = new ModelManagerService(
            pluginManager,
            settings.Object,
            commands
        );
        var serviceJobs = new List<Action>();
        using var audio = new AudioRecordingService(
            _ => { },
            () => 0,
            () => { },
            postToUiThread: serviceJobs.Add
        );
        // ReSharper disable once InconsistentNaming -- "a11y" is the standard numeronym for accessibility.
        var accessibilityBus = new Mock<IAccessibilityBusActivation>();
        accessibilityBus
            .Setup(bus => bus.IsActivatedAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var dictation = (DictationOrchestrator)RuntimeHelpers.GetUninitializedObject(
            typeof(DictationOrchestrator)
        );
        var sut = new DictationSectionViewModel(
            dictation,
            models,
            audio,
            settings.Object,
            pluginManager,
            commands,
            new CudaLibraryPathSetupService(),
            accessibilityBus.Object,
            () => []
        );

        sut.ActivatePreview();
        audio.ProcessAudioBufferForTest([0.1f]);
        serviceJobs[0]();
        Assert.Equal(0.8, sut.PreviewLevel, precision: 5);

        sut.DeactivatePreview();
        serviceJobs[1]();
        Assert.Equal(0, sut.PreviewLevel);

        Assert.True(audio.StartPreview());
        audio.ProcessAudioBufferForTest([0.2f]);
        serviceJobs[2]();
        Assert.Equal(0, sut.PreviewLevel);

        sut.ActivatePreview();
        var session = Assert.IsType<AudioRecordingService.AudioCaptureSession>(
            audio.TryStartRecording(whisperModeEnabled: false)
        );
        sut.IsRecording = true;
        audio.ProcessAudioBufferForTest([0.3f]);
        serviceJobs[3]();
        Assert.Equal(0, sut.PreviewLevel);

        // ReSharper disable once MethodHasAsyncOverload -- synchronous teardown keeps this focused on delivery guards.
        audio.StopRecording(session);
        sut.DeactivatePreview();
    }
}
