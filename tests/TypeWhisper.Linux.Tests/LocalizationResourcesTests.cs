using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>
///     Guards the interface-language JSON catalogs. English is the canonical
///     key set; every other language must cover it with the same placeholders
///     (a missing key would silently fall back to English via <c>Loc</c>) and
///     must never contain orphan keys — those are typos or stale keys.
///     This replaces the compile-time safety a resx designer would have given.
/// </summary>
public sealed partial class LocalizationResourcesTests
{
    private const string CanonicalLanguage = "en";

    private static readonly JsonSerializerOptions s_jsonOptions =
        new() { PropertyNameCaseInsensitive = true };

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ru")]
    [InlineData("ja")]
    [InlineData("zh")]
    public void RecoveryKeys_AreTranslatedWithMatchingPlaceholders(string language)
    {
        string[] keys = ["History.Retry", "History.Retrying", "History.RetryCopied",
            "History.RetryFailed", "History.RetryAudioMissing", "History.StatusTranscriptionFailed",
            "History.StatusProcessingFailed", "Dictation.RecoveryRetention", "Dictation.RecoveryRetentionHint",
            "History.RetryBusy", "History.RetryEmpty", "History.RetryClipboardFailed", "History.RetryRecordMissing"];
        var catalog = Load(language);
        foreach (var key in keys)
        {
            Assert.False(string.IsNullOrWhiteSpace(catalog[key]));
            if (language != "en")
                Assert.NotEqual(Load("en")[key], catalog[key]);
        }
        Assert.Contains("{0}", catalog["History.RetryFailed"]);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ru")]
    [InlineData("ja")]
    [InlineData("zh")]
    public void AppImportKeys_AreTranslatedWithMatchingPlaceholders(string language)
    {
        var english = Load("en");
        var catalog = Load(language);
        var keys = english.Keys
            .Where(key => key.StartsWith("AppImport.", StringComparison.Ordinal)
                || key.StartsWith("HandyImport.", StringComparison.Ordinal)
                || key.StartsWith("WisprImport.", StringComparison.Ordinal)
                || key.StartsWith("Dictionary.ImportFrom", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(34, keys.Count);
        foreach (var key in keys)
        {
            Assert.False(string.IsNullOrWhiteSpace(catalog[key]), key);
            for (var i = 0; i < 4; i++)
            {
                Assert.Equal(english[key].Contains($"{{{i}}}"), catalog[key].Contains($"{{{i}}}"));
            }

            // "{0} → {1}" has no words to translate.
            if (language != "en" && key != "AppImport.CorrectionEntry")
            {
                Assert.NotEqual(english[key], catalog[key]);
            }
        }

        foreach (var outcome in Enum.GetNames<TypeWhisper.Core.Services.AppImport.DictionaryImportOutcome>())
        {
            Assert.True(catalog.ContainsKey($"AppImport.Outcome{outcome}"), outcome);
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ru")]
    [InlineData("ja")]
    [InlineData("zh")]
    public void DictionaryCsvReportsHaveTranslatedReasonsAndCounts(string language)
    {
        var english = Load("en");
        var catalog = Load(language);
        foreach (var reason in Enum.GetNames<TypeWhisper.Core.Models.DictionaryCsvSkip>())
            Assert.Contains("{0}", catalog[$"Dictionary.CsvSkip{reason}"]);
        foreach (var error in Enum.GetNames<TypeWhisper.Core.Models.DictionaryCsvError>())
            Assert.False(string.IsNullOrWhiteSpace(catalog[$"Dictionary.Csv{error}"]));
        Assert.Contains("{0}", catalog["Dictionary.CsvInvalidHeader"]);
        Assert.Contains("{1}", catalog["Dictionary.CsvInvalidHeader"]);
        Assert.Contains("{0}", catalog["Dictionary.CsvSummary"]);
        Assert.Contains("{1}", catalog["Dictionary.CsvSummary"]);
        Assert.Contains("UTF-8", catalog["Dictionary.CsvEncoding"]);
        Assert.Contains("UTF-16", catalog["Dictionary.CsvEncoding"]);
        if (language == "en")
            return;

        foreach (var key in english.Keys.Where(key => key.StartsWith("Dictionary.Csv", StringComparison.Ordinal)))
            Assert.NotEqual(english[key], catalog[key]);
    }

    [Theory]
    [InlineData(CanonicalLanguage)]
    [MemberData(nameof(NonCanonicalLanguages))]
    public void AccelerationReady_NamesTheBackendWithoutPredictingCpuUse(string language)
    {
        var catalog = Load(language);
        var cuda = catalog["Dictation.AccelCudaReady"];
        var vulkan = catalog["Dictation.AccelVulkanReady"];
        Assert.Contains("CUDA", cuda, StringComparison.Ordinal);
        Assert.Contains("Vulkan", vulkan, StringComparison.Ordinal);
        foreach (var text in new[] { cuda, vulkan })
        {
            Assert.DoesNotContain("CPU", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ЦП", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void GermanDashboardAndProfiles_UseUmlautsAndThePluginDisplayName()
    {
        var german = Load("de");
        Assert.Contains("Schreibaktivität", german["Dashboard.StatisticsHint"]);
        Assert.Contains("zurück", german["Dashboard.Subtitle"]);
        Assert.Contains("für", german["Profiles.ProcessNamesHint"]);
        Assert.Contains("Wähle", german["ProfilesContext.SelectProfileFirst"]);
        Assert.Contains("übernehmen", german["ProfilesContext.UseCurrentApp"]);
        Assert.Contains("übernehmen", german["ProfilesContext.UseCurrentDomain"]);
        Assert.Contains("Parakeet-CTC-Wortschatz", german["Dictionary.AcousticBoostingHint"]);
        Assert.Contains("Parakeet-CTC-Wortschatz", german["Dictionary.AcousticBoostingStatusNoPlugin"]);
    }

    [Fact]
    public void GermanProfilePrompts_UseInformalAddress()
    {
        foreach (var (key, text) in Load("de"))
        {
            if (key.StartsWith("Profiles.Browser", StringComparison.Ordinal)
                || key is "Profiles.CleanupOverrideHint" or "Profiles.HotkeyMalformed" or "Profiles.HotkeyPromptActionRequired")
                Assert.DoesNotMatch(@"\b(Sie|Ihnen|Ihr(?:e|en|em|er|es)?)\b", text);
        }
    }

    [Fact]
    public void CanonicalCatalogLoadsAndIsNonEmpty()
    {
        var en = Load(CanonicalLanguage);
        Assert.NotEmpty(en);
        Assert.DoesNotContain(en, kv => string.IsNullOrWhiteSpace(kv.Value));
    }

    [Fact]
    public void CanonicalCatalog_HasAutostartPreservationMessageWithPathPlaceholder()
    {
        var en = Load(CanonicalLanguage);

        Assert.True(
            en.TryGetValue("General.AutostartEntryPreserved", out var value),
            "Missing canonical key: General.AutostartEntryPreserved"
        );
        Assert.False(string.IsNullOrWhiteSpace(value));
        Assert.Contains("{0}", value, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ru")]
    [InlineData("ja")]
    [InlineData("zh")]
    public void Catalogs_HaveLanguageSelectionAndRecorderOutcomeStringsWithPlaceholders(
        string language
    )
    {
        var catalog = Load(language);
        var keys = new[]
        {
            "Dictation.LanguageSelectionRequired",
            "Dictation.LanguageSelectionRequiredAuto",
            "LanguageSelection.LanguageNotSupported",
            "Plugins.RevealSecretMultiline",
            "Recorder.StatusSavedNoTranscript",
            "Recorder.StatusSavedTranscriptionFailed",
        };

        foreach (var key in keys)
        {
            Assert.True(
                catalog.TryGetValue(key, out var value),
                $"Missing {language} key: {key}"
            );
            Assert.False(string.IsNullOrWhiteSpace(value), $"{language} key is empty: {key}");
        }

        var languageNotSupported = catalog["LanguageSelection.LanguageNotSupported"];
        Assert.Contains("{0}", languageNotSupported, StringComparison.Ordinal);
        Assert.Contains("{1}", languageNotSupported, StringComparison.Ordinal);
        Assert.Contains("{2}", languageNotSupported, StringComparison.Ordinal);
        Assert.Contains(
            "{0}",
            catalog["Recorder.StatusSavedTranscriptionFailed"],
            StringComparison.Ordinal
        );

        if (language == CanonicalLanguage)
        {
            return;
        }

        var en = Load(CanonicalLanguage);
        foreach (var key in keys)
        {
            Assert.NotEqual(en[key], catalog[key]);
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ru")]
    [InlineData("ja")]
    [InlineData("zh")]
    public void Catalogs_HaveUiOperationFailureStringsWithRequiredPlaceholders(
        string language
    )
    {
        var catalog = Load(language);

        Assert.True(
            catalog.TryGetValue("Common.OperationFailed", out var pattern),
            $"Missing {language} key: Common.OperationFailed"
        );
        Assert.Contains("{0}", pattern, StringComparison.Ordinal);
        Assert.Contains("{1}", pattern, StringComparison.Ordinal);
        Assert.True(
            catalog.TryGetValue("Common.OperationFailedTitle", out var title),
            $"Missing {language} key: Common.OperationFailedTitle"
        );
        Assert.False(string.IsNullOrWhiteSpace(title));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ru")]
    [InlineData("ja")]
    [InlineData("zh")]
    public void Catalogs_HaveSecretProtectionWarningsWithRequiredPlaceholder(
        string language
    )
    {
        var catalog = Load(language);
        var keys = new[]
        {
            "Security.BackupBlockedByUnresolvedSecrets",
            "Security.SecretMigrationWarning",
            "Security.SecretMigrationWarningTitle",
            "Security.SecretProtectionUnavailable",
        };

        foreach (var key in keys)
        {
            Assert.True(
                catalog.TryGetValue(key, out var value),
                $"Missing {language} key: {key}"
            );
            Assert.False(
                string.IsNullOrWhiteSpace(value),
                $"{language} key is empty: {key}"
            );
        }

        Assert.Contains(
            "{0}",
            catalog["Security.BackupBlockedByUnresolvedSecrets"],
            StringComparison.Ordinal
        );
        Assert.Contains(
            "{0}",
            catalog["Security.SecretMigrationWarning"],
            StringComparison.Ordinal
        );

        if (language == CanonicalLanguage)
        {
            return;
        }

        var en = Load(CanonicalLanguage);
        foreach (var key in keys)
        {
            Assert.NotEqual(en[key], catalog[key]);
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ru")]
    [InlineData("ja")]
    [InlineData("zh")]
    public void Catalogs_HaveSelectedProviderFailureStringsWithRequiredPlaceholder(string language)
    {
        var catalog = Load(language);
        Assert.Contains(catalog["Nav.Plugins"], catalog["Prompts.NoProviderConfigure"]);
        Assert.Contains(catalog["Nav.Plugins"], catalog["Prompts.ProviderWarning"]);
        Assert.Contains(catalog["Nav.Plugins"], catalog["Prompts.SelectedProviderDisabled"]);
        Assert.Contains(catalog["Nav.Plugins"], catalog["Prompts.SelectedProviderUnavailable"]);
        Assert.Contains(catalog["Nav.Plugins"], catalog["Prompts.SelectedModelMissing"]);
        var keys = new[]
        {
            "Prompts.ProviderUnavailableFormat",
            "Prompts.ProviderDisabledFormat",
            "Prompts.SelectedProviderDisabled",
            "Prompts.SelectedProviderMissing",
            "Prompts.SelectedModelMissing",
            "Prompts.SelectedProviderUnavailable",
        };

        foreach (var key in keys)
        {
            Assert.True(catalog.TryGetValue(key, out var value), $"Missing {language} key: {key}");
            Assert.False(string.IsNullOrWhiteSpace(value), $"{language} key is empty: {key}");
            Assert.Contains("{0}", value, StringComparison.Ordinal);
        }

        Assert.Contains("{1}", catalog["Prompts.SelectedModelMissing"], StringComparison.Ordinal);

        if (language == CanonicalLanguage)
        {
            return;
        }

        var en = Load(CanonicalLanguage);
        foreach (var key in keys)
        {
            Assert.NotEqual(en[key], catalog[key]);
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ru")]
    [InlineData("ja")]
    [InlineData("zh")]
    public void Catalogs_HaveTerminalClipboardFallback(string language)
    {
        var catalog = Load(language);

        Assert.True(
            catalog.TryGetValue("TextInsertion.TerminalClipboardFallback", out var value),
            $"Missing {language} key: TextInsertion.TerminalClipboardFallback"
        );
        Assert.False(
            string.IsNullOrWhiteSpace(value),
            $"{language} key is empty: TextInsertion.TerminalClipboardFallback"
        );
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ru")]
    [InlineData("ja")]
    [InlineData("zh")]
    public void Catalogs_HaveRecentTranscriptionFeedbackStringsWithRequiredPlaceholders(
        string language
    )
    {
        var catalog = Load(language);
        var keysWithoutPlaceholders = new[]
        {
            "RecentTranscriptions.CopiedToClipboard",
            "RecentTranscriptions.InsertionFailed",
            "RecentTranscriptions.Pasted",
            "RecentTranscriptions.PasteToolInstallHintWayland",
            "RecentTranscriptions.PasteToolInstallHintWaylandYdotool",
            "RecentTranscriptions.PasteToolInstallHintX11",
            "RecentTranscriptions.Typed",
        };

        foreach (var key in keysWithoutPlaceholders)
        {
            Assert.True(
                catalog.TryGetValue(key, out var value),
                $"Missing {language} key: {key}"
            );
            Assert.False(
                string.IsNullOrWhiteSpace(value),
                $"{language} key is empty: {key}"
            );
        }

        Assert.True(
            catalog.TryGetValue("TextInsertion.ClipboardInstallHint", out var clipboardHint),
            $"Missing {language} key: TextInsertion.ClipboardInstallHint"
        );
        Assert.Contains("{0}", clipboardHint, StringComparison.Ordinal);
    }

    [Fact]
    public void CanonicalCatalog_HasNativeDictationDisclosuresWithoutObsoleteEvdevClaims()
    {
        var en = Load(CanonicalLanguage);
        var disclosureKeys = new[]
        {
            "Shortcuts.NativeDictationOwnershipActive",
            "Shortcuts.NativeDictationInstallDeferred",
            "Shortcuts.NativeDictationRemovalActive",
            "Shortcuts.NativeDictationRemovalDeferred",
        };

        foreach (var key in disclosureKeys)
        {
            Assert.True(en.TryGetValue(key, out var value), $"Missing canonical key: {key}");
            Assert.False(string.IsNullOrWhiteSpace(value), $"Canonical key is empty: {key}");
        }

        Assert.DoesNotContain("Shortcuts.EvdevDisabledForIntegration", en.Keys);
        Assert.DoesNotContain("Shortcuts.EvdevStillOffAfterRemoval", en.Keys);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ru")]
    [InlineData("ja")]
    [InlineData("zh")]
    public void Catalogs_HaveNativeDictationHeuristicDisclosures(string language)
    {
        var catalog = Load(language);
        var disclosureKeys = new[]
        {
            "Shortcuts.NativeDictationInstallDeferred",
            "Shortcuts.NativeDictationRemovalDeferred",
            "Shortcuts.DesktopIntegrationStaleHint",
            "Shortcuts.DesktopIntegrationStaleUnsupported",
        };

        foreach (var key in disclosureKeys)
        {
            Assert.True(catalog.TryGetValue(key, out var value), $"Missing {language} key: {key}");
            Assert.False(string.IsNullOrWhiteSpace(value), $"{language} key is empty: {key}");
        }

        var unsupported = catalog["Shortcuts.DesktopIntegrationStaleUnsupported"];
        Assert.Contains("{0}", unsupported, StringComparison.Ordinal);
        Assert.Contains("{1}", unsupported, StringComparison.Ordinal);

        if (language != CanonicalLanguage)
        {
            return;
        }

        foreach (
            var key in new[]
            {
                "Shortcuts.NativeDictationInstallDeferred",
                "Shortcuts.NativeDictationRemovalDeferred",
            }
        )
        {
            Assert.Contains("reload or re-login", catalog[key], StringComparison.Ordinal);
            Assert.DoesNotContain("startup", catalog[key], StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ru")]
    [InlineData("ja")]
    [InlineData("zh")]
    public void Catalogs_HaveDynamicHotkeyRejectionStrings(string language)
    {
        var catalog = Load(language);
        // Loc.GetString swallows FormatException, so a dropped placeholder degrades
        // silently at runtime — assert the format args survive translation.
        var blankIdKeys = new[]
        {
            "Shortcuts.ProfileHotkeyInactiveBlankId",
            "Shortcuts.PromptActionHotkeyInactiveBlankId",
        };
        var conflictKeys = new[]
        {
            "Shortcuts.ProfileHotkeyInactiveConflict",
            "Shortcuts.PromptActionHotkeyInactiveConflict",
        };

        foreach (var key in blankIdKeys.Concat(conflictKeys))
        {
            Assert.True(
                catalog.TryGetValue(key, out var value),
                $"Missing {language} key: {key}"
            );
            Assert.False(string.IsNullOrWhiteSpace(value), $"{language} key is empty: {key}");
            Assert.Contains("{0}", value, StringComparison.Ordinal);
        }

        foreach (var key in conflictKeys)
        {
            Assert.Contains("{1}", catalog[key], StringComparison.Ordinal);
        }
    }

    [Fact]
    public void CanonicalCatalog_HasGlobalHotkeyOptOutMessages()
    {
        // GlobalHotkeySetupTaskTests assert through Loc.Instance, which returns the key itself
        // when it is missing — so the catalog needs its own explicit coverage.
        var en = Load(CanonicalLanguage);
        var keys = new[]
        {
            "Setup.GlobalHotkeyOptedOut",
            "Setup.GlobalHotkeyOptedOutRuleInstalled",
            "Setup.GlobalHotkeyOptedOutRuleInstalledDetail",
            "Setup.GlobalHotkeyRevokeButton",
        };

        foreach (var key in keys)
        {
            Assert.True(en.TryGetValue(key, out var value), $"Missing canonical key: {key}");
            Assert.False(string.IsNullOrWhiteSpace(value), $"Canonical key is empty: {key}");
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ru")]
    [InlineData("ja")]
    [InlineData("zh")]
    public void Catalogs_HaveGlobalHotkeyRevocationMessages(string language)
    {
        var catalog = Load(language);
        var keys = new[]
        {
            "Setup.GlobalHotkeyAccessRevoked",
            "Setup.GlobalHotkeyAddedRelogin",
            "Setup.GlobalHotkeyGroupRevokeFailedDetail",
            "Setup.GlobalHotkeyGroupRevokedDetail",
            "Setup.GlobalHotkeyOptedOutRuleInstalled",
            "Setup.GlobalHotkeyOptedOutRuleInstalledDetail",
            "Setup.GlobalHotkeyReloginToRevoke",
            "Setup.GlobalHotkeyRevokeFailed",
        };

        foreach (var key in keys)
        {
            Assert.True(
                catalog.TryGetValue(key, out var value),
                $"Missing {language} key: {key}"
            );
            Assert.False(string.IsNullOrWhiteSpace(value), $"{language} key is empty: {key}");
        }
    }

    [Fact]
    public void CanonicalCatalog_HasDesktopIntegrationStaleAndRefreshMessages()
    {
        var en = Load(CanonicalLanguage);
        var keys = new[]
        {
            "Shortcuts.DesktopIntegrationStale",
            "Shortcuts.DesktopIntegrationStaleHint",
            "Shortcuts.DesktopIntegrationStaleUnsupported",
            "Shortcuts.RefreshDesktopIntegrationOn",
        };

        foreach (var key in keys)
        {
            Assert.True(en.TryGetValue(key, out var value), $"Missing canonical key: {key}");
            Assert.False(string.IsNullOrWhiteSpace(value), $"Canonical key is empty: {key}");
        }

        Assert.Contains("older hotkey or activation mode", en["Shortcuts.DesktopIntegrationStaleHint"]);
        Assert.Contains("old desktop shortcut may stay authoritative", en["Shortcuts.DesktopIntegrationStaleHint"]);
        Assert.Contains("Refresh desktop integration", en["Shortcuts.RefreshDesktopIntegrationOn"]);
    }

    [Theory]
    [InlineData(
        "en",
        "Local",
        "Cloud",
        "Mixed",
        "User controlled",
        "Text-to-Speech",
        "Integrations",
        "Unknown"
    )]
    [InlineData(
        "de",
        "Lokal",
        "Cloud",
        "Gemischt",
        "Benutzergesteuert",
        "Sprachausgabe",
        "Integrationen",
        "Unbekannt"
    )]
    [InlineData(
        "es",
        "Local",
        "Nube",
        "Mixto",
        "Controlado por el usuario",
        "Texto a voz",
        "Integraciones",
        "Desconocido"
    )]
    [InlineData(
        "ru",
        "Локально",
        "Облако",
        "Смешанный",
        "Управляется пользователем",
        "Синтез речи",
        "Интеграции",
        "Неизвестно"
    )]
    public void Catalogs_HaveNetworkAccessAndNewCategoryLabels(
        string language,
        string local,
        string network,
        string mixed,
        string userControlled,
        string tts,
        string integration,
        string unknown
    )
    {
        var catalog = Load(language);

        AssertCatalogValue(catalog, language, "Plugins.BadgeLocal", local);
        AssertCatalogValue(catalog, language, "Plugins.BadgeCloud", network);
        AssertCatalogValue(catalog, language, "Plugins.BadgeMixed", mixed);
        AssertCatalogValue(catalog, language, "Plugins.BadgeUserControlled", userControlled);
        AssertCatalogValue(catalog, language, "Plugins.CategoryTts", tts);
        AssertCatalogValue(catalog, language, "Plugins.CategoryIntegration", integration);
        AssertCatalogValue(catalog, language, "Plugins.CategoryUnknown", unknown);
    }

    private static void AssertCatalogValue(
        Dictionary<string, string> catalog,
        string language,
        string key,
        string expected
    )
    {
        Assert.True(catalog.TryGetValue(key, out var actual), $"Missing {language} key: {key}");
        Assert.Equal(expected, actual);
    }

    [Theory]
    [MemberData(nameof(NonCanonicalLanguages))]
    public void TranslationKeysAreSubsetOfEnglish(string lang)
    {
        var en = Load(CanonicalLanguage);
        var translation = Load(lang);

        var orphans = translation.Keys.Where(k => !en.ContainsKey(k)).ToList();

        Assert.True(
            orphans.Count == 0,
            $"{lang}.json has keys not present in {CanonicalLanguage}.json: {string.Join(", ", orphans)}"
        );
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ru")]
    [InlineData("ja")]
    [InlineData("zh")]
    public void Catalogs_HaveProfileCardRuleStringsWithPlaceholders(string language)
    {
        var catalog = Load(language);
        Assert.True(
            catalog.TryGetValue("Profiles.AppRulesCount", out var appRules),
            $"Missing {language} key: Profiles.AppRulesCount"
        );
        Assert.Contains("{0}", appRules, StringComparison.Ordinal);

        Assert.True(
            catalog.TryGetValue("Profiles.UrlRulesCount", out var urlRules),
            $"Missing {language} key: Profiles.UrlRulesCount"
        );
        Assert.Contains("{0}", urlRules, StringComparison.Ordinal);

        Assert.True(
            catalog.TryGetValue("Profiles.RulesSummary", out var rulesSummary),
            $"Missing {language} key: Profiles.RulesSummary"
        );
        Assert.Contains("{0}", rulesSummary, StringComparison.Ordinal);
        Assert.Contains("{1}", rulesSummary, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(NonCanonicalLanguages))]
    public void TranslationsCoverEveryKeyWithTheSamePlaceholders(string lang)
    {
        var en = Load(CanonicalLanguage);
        var translation = Load(lang);

        var missing = en.Keys.Where(key => !translation.ContainsKey(key)).ToList();
        Assert.True(missing.Count == 0, $"{lang}.json is missing: {string.Join(", ", missing)}");
        var mismatched = en.Where(pair => !Placeholders(pair.Value).SequenceEqual(Placeholders(translation[pair.Key])))
            .Select(pair => pair.Key)
            .ToList();
        Assert.True(mismatched.Count == 0, $"{lang}.json placeholders differ from English: {string.Join(", ", mismatched)}");
    }

    private static IEnumerable<string> Placeholders(string text) =>
        PlaceholderPattern().Matches(text).Select(match => match.Value).Order(StringComparer.Ordinal);

    [GeneratedRegex(@"\{\d+(?:[:,][^}]*)?\}")]
    private static partial Regex PlaceholderPattern();

    [Theory]
    [MemberData(nameof(NonCanonicalLanguages))]
    public void TranslationValuesAreNonEmpty(string lang)
    {
        var translation = Load(lang);
        Assert.DoesNotContain(translation, kv => string.IsNullOrWhiteSpace(kv.Value));
    }

    public static TheoryData<string> NonCanonicalLanguages()
    {
        var data = new TheoryData<string>();
        var languages = Directory
            .EnumerateFiles(LocalizationDir(), "*.json")
            .Select(file => Path.GetFileNameWithoutExtension(file))
            .Where(lang => !string.Equals(lang, CanonicalLanguage, StringComparison.Ordinal));
        foreach (var lang in languages)
        {
            data.Add(lang);
        }

        return data;
    }

    private static Dictionary<string, string> Load(string lang)
    {
        var path = Path.Join(LocalizationDir(), $"{lang}.json");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path), s_jsonOptions)!;
    }

    // Resolve the source-tree localization folder relative to THIS test file,
    // so the test doesn't depend on Content files being copied to test output.
    private static string LocalizationDir([CallerFilePath] string thisFile = "")
    {
        var testDir = Path.GetDirectoryName(thisFile)!;
        return Path.GetFullPath(
            Path.Join(testDir, "..", "..", "src", "TypeWhisper.Linux", "Resources", "Localization")
        );
    }
}
