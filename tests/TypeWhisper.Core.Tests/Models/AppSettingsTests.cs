using System.Text.Json;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Tests.Models;

/// <summary>Covers <see cref="AppSettings" /> defaults and its normalize/clamp helpers (auto-hide, acceleration, overlay position).</summary>
public class AppSettingsTests
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    [Fact]
    public void DefaultLockPasteToFocusedField_IsFalse() =>
        Assert.False(AppSettings.Default.LockPasteToFocusedField);

    [Fact]
    public void DefaultPreserveClipboard_IsTrue() => Assert.True(AppSettings.Default.PreserveClipboard);

    [Fact]
    public void CursorContextFormatting_DefaultsOn_IncludingForSettingsSavedBeforeIt()
    {
        var legacy = JsonSerializer.Deserialize<AppSettings>("{}", s_jsonOptions)!;
        foreach (var settings in new[] { AppSettings.Default, legacy })
        {
            Assert.True(settings.FitDictationToCursorContext);
            Assert.True(settings.StripFinalPeriodFromStandaloneValues);
        }
    }

    [Fact]
    public void GetLanguageHints_AutoLanguage_IsEmpty() => Assert.Empty(AppSettings.Default.GetLanguageHints());

    [Fact]
    public void GetLanguageHints_SingleLanguage_WrapsLegacyLanguage() =>
        Assert.Equal(["de"], (AppSettings.Default with { Language = "de" }).GetLanguageHints());

    [Fact]
    public void GetLanguageHints_ExplicitHints_WinOverLanguage() =>
        Assert.Equal(["fr", "en"], (AppSettings.Default with { Language = "de", LanguageHints = ["fr", "en"] }).GetLanguageHints());

    [Fact]
    public void LanguageHints_NullJsonValue_DeserializesAsEmpty()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("""{ "language": "de", "languageHints": null }""", s_jsonOptions);

        Assert.NotNull(settings);
        Assert.Empty(settings.LanguageHints);
        Assert.Equal(["de"], settings.GetLanguageHints());
    }

    [Fact]
    public void NormalizeLanguageHints_TrimsDedupesAndDropsAuto() =>
        Assert.Equal(["de", "en"], AppSettings.NormalizeLanguageHints([" de ", "en", "DE", "", "auto", null]));

    [Fact]
    public void WithLanguageHints_MirrorsFirstHintIntoLanguage()
    {
        var settings = AppSettings.Default.WithLanguageHints([" de ", "en"]);
        Assert.Equal("de", settings.Language);
        Assert.Equal(["de", "en"], settings.LanguageHints);
        Assert.Equal("auto", settings.WithLanguageHints([]).Language);
        Assert.Empty(settings.WithLanguageHints([]).LanguageHints);
    }

    [Fact]
    public void DefaultEnglishOutputVariant_PreservesTranscribedSpelling()
    {
        Assert.Equal(EnglishOutputVariant.AsTranscribed, AppSettings.Default.EnglishOutputVariant);
    }

    [Fact]
    public void DefaultGermanOutputVariant_PreservesTranscribedSpelling()
    {
        Assert.Equal(GermanOutputVariant.AsTranscribed, AppSettings.Default.GermanOutputVariant);
    }

    [Fact]
    public void MissingToggleHotkey_LoadsTheLinuxDefault()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("{}", s_jsonOptions);

        Assert.NotNull(settings);
        Assert.Equal("Ctrl+Shift+Space", settings.ToggleHotkey);
    }

    [Fact]
    public void LegacyHotkeyProperties_AreUnmappedOnLoadAndKeptOnSave()
    {
        const string legacyJson =
            """
            {
              "pushToTalkHotkey": "Ctrl+Shift+F8",
              "toggleOnlyHotkey": "Ctrl+Shift+F9",
              "holdOnlyHotkey": "Ctrl+Shift+F10",
              "language": "de",
              "autoPaste": false
            }
            """;

        var settings = JsonSerializer.Deserialize<AppSettings>(legacyJson, s_jsonOptions);

        Assert.NotNull(settings);
        Assert.Equal("de", settings.Language);
        Assert.False(settings.AutoPaste);
        Assert.NotNull(settings.UnmappedSettings);
        Assert.Equal(
            ["pushToTalkHotkey", "toggleOnlyHotkey", "holdOnlyHotkey"],
            settings.UnmappedSettings.Keys.ToArray());

        var reserializedJson = JsonSerializer.Serialize(settings, s_jsonOptions);
        using var reserialized = JsonDocument.Parse(reserializedJson);
        var root = reserialized.RootElement;

        // Retired keys stay on disk untouched, so a build that still reads them keeps its value.
        Assert.Equal("Ctrl+Shift+F8", root.GetProperty("pushToTalkHotkey").GetString());
        Assert.Equal("Ctrl+Shift+F9", root.GetProperty("toggleOnlyHotkey").GetString());
        Assert.Equal("Ctrl+Shift+F10", root.GetProperty("holdOnlyHotkey").GetString());
    }

    [Fact]
    public void DefaultPreviewBubbleAutoHideMilliseconds_IsFifteenHundred()
    {
        Assert.Equal(1500, AppSettings.DefaultPreviewBubbleAutoHideMilliseconds);
        Assert.Equal(1500, AppSettings.Default.PreviewBubbleAutoHideMilliseconds);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(1500, 1500)]
    [InlineData(5000, 5000)]
    [InlineData(5001, 5000)]
    public void NormalizePreviewBubbleAutoHideMilliseconds_ClampsToSupportedRange(
        int input,
        int expected)
    {
        Assert.Equal(expected, AppSettings.NormalizePreviewBubbleAutoHideMilliseconds(input));
    }

    [Fact]
    public void DefaultSelectedIndustryPresetId_IsGeneral()
    {
        Assert.Equal("general", AppSettings.Default.SelectedIndustryPresetId);
    }

    [Fact]
    public void DefaultShortUtterancePunctuationEnabled_IsTrue()
    {
        Assert.True(AppSettings.Default.ShortUtterancePunctuationEnabled);
    }

    [Fact]
    public void DefaultTranscriptionNumberNormalizationEnabled_IsTrue()
    {
        Assert.True(AppSettings.Default.TranscriptionNumberNormalizationEnabled);
    }

    [Fact]
    public void DefaultLocalModelAcceleration_IsAuto()
    {
        Assert.Equal(
            AppSettings.LocalModelAccelerationAuto,
            AppSettings.Default.LocalModelAcceleration);
    }

    [Theory]
    [InlineData(null, "auto")]
    [InlineData("", "auto")]
    [InlineData("   ", "auto")]
    [InlineData("AUTO", "auto")]
    [InlineData("auto", "auto")]
    [InlineData("cpu", "cpu")]
    [InlineData("CPU", "cpu")]
    [InlineData("nvidia-cuda", "nvidia-cuda")]
    [InlineData("NVIDIA-CUDA", "nvidia-cuda")]
    [InlineData("NVIDIA CUDA", "nvidia-cuda")]
    [InlineData("cuda", "nvidia-cuda")]
    [InlineData("vulkan", "vulkan")]
    [InlineData("Vulkan", "vulkan")]
    [InlineData("directml", "auto")]
    [InlineData("anything-else", "auto")]
    public void NormalizeLocalModelAcceleration_NormalizesKnownValuesAndFallsBackToAuto(
        string? input,
        string expected)
    {
        Assert.Equal(expected, AppSettings.NormalizeLocalModelAcceleration(input));
    }

    [Fact]
    public void DefaultOverlayCustomPosition_IsNull()
    {
        Assert.Null(AppSettings.Default.OverlayCustomLeft);
        Assert.Null(AppSettings.Default.OverlayCustomTop);
    }

    [Theory]
    // Inside work area → passthrough.
    [InlineData(100, 50, 0, 0, 1920, 1080, 320, 80, 100, 50)]
    // Past the right/bottom edge → clamped to right/bottom minus size.
    [InlineData(2000, 1200, 0, 0, 1920, 1080, 320, 80, 1600, 1000)]
    // Past the left/top edge → clamped to the work area origin.
    [InlineData(-50, -25, 0, 0, 1920, 1080, 320, 80, 0, 0)]
    // Multi-monitor: non-zero work-area origin.
    [InlineData(50, 30, 1920, 0, 3840, 1080, 320, 80, 1920, 30)]
    // Degenerate: window larger than the work area → clamps to the min, not negative.
    [InlineData(500, 500, 0, 0, 200, 100, 400, 200, 0, 0)]
    public void ClampOverlayPositionToWorkArea_ClampsToBounds(
        double left,
        double top,
        double workAreaLeft,
        double workAreaTop,
        double workAreaRight,
        double workAreaBottom,
        double windowWidth,
        double windowHeight,
        double expectedLeft,
        double expectedTop)
    {
        var (clampedLeft, clampedTop) = AppSettings.ClampOverlayPositionToWorkArea(
            left,
            top,
            workAreaLeft,
            workAreaTop,
            workAreaRight,
            workAreaBottom,
            windowWidth,
            windowHeight);

        Assert.Equal(expectedLeft, clampedLeft);
        Assert.Equal(expectedTop, clampedTop);
    }
}
