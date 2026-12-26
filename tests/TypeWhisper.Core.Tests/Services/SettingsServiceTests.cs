using System.Text.Json;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.SpokenFormatting;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>Covers <see cref="SettingsService" />: save/load round-trips, atomic-write/backup recovery, and legacy-field migrations.</summary>
public sealed class SettingsServiceTests : IDisposable
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string _filePath;
    private readonly string _tempDir;

    /// <summary>
    ///     Runs <paramref name="body" /> on <paramref name="participantCount" /> dedicated threads that
    ///     all start together. Dedicated rather than pooled: a <see cref="Barrier" /> needs every
    ///     participant running at once, and the thread pool grows past <c>ProcessorCount</c> only slowly.
    /// </summary>
    private static void RunConcurrently(int participantCount, Action<int> body)
    {
        using var barrier = new Barrier(participantCount);
        var failures = new List<Exception>();
        var threads = new Thread[participantCount];
        for (var i = 0; i < participantCount; i++)
        {
            var idx = i;
            threads[i] = new Thread(() =>
            {
                try
                {
                    // ReSharper disable once AccessToDisposedClosure -- disposed only after every thread is joined below.
                    barrier.SignalAndWait();
                    body(idx);
                }
                catch (Exception ex)
                {
                    lock (failures)
                    {
                        failures.Add(ex);
                    }
                }
            }) { IsBackground = true };
            threads[i].Start();
        }

        foreach (var thread in threads)
        {
            thread.Join();
        }

        if (failures.Count > 0)
        {
            throw new AggregateException(failures);
        }
    }

    public SettingsServiceTests()
    {
        _tempDir = Path.Join(Path.GetTempPath(), $"tw_settings_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _filePath = Path.Join(_tempDir, "settings.json");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, true);
        }
        catch
        {
            // best effort
        }
    }

    [Theory]
    [InlineData("{\"autoPaste\":true,\"autoPaste\":true}")]
    [InlineData("{\"unknownKey\":1,\"unknownKey\":1}")]
    [InlineData("{\"autoPaste\":")]
    public void DamagedFile_KeepsACopyAndUsesTheBackup(string damaged)
    {
        File.WriteAllText(_filePath, damaged);
        File.WriteAllText(_filePath + ".bak", "{\"uiLanguage\":\"de\"}");

        Assert.Equal("de", new SettingsService(_filePath).Current.UiLanguage);
        Assert.Equal("{\"uiLanguage\":\"de\"}", File.ReadAllText(_filePath));
        var copy = Assert.Single(Directory.GetFiles(_tempDir, "settings.json.broken-*"));
        Assert.Equal(damaged, File.ReadAllText(copy));
    }

    [Theory]
    [InlineData("settings.json", null)]
    [InlineData("settings.json.bak", null)]
    [InlineData("settings.json.bak", "{\"uiLanguage\":")]
    public void RepeatedKey_WithoutAUsableOtherFile_KeepsACopyAndUsesDefaults(string damagedFile, string? otherSettings)
    {
        const string damaged = "{\"uiLanguage\":\"de\",\"uiLanguage\":\"de\"}";
        if (otherSettings is not null)
        {
            File.WriteAllText(_filePath, otherSettings);
        }

        File.WriteAllText(Path.Join(_tempDir, damagedFile), damaged);

        Assert.Null(new SettingsService(_filePath).Current.UiLanguage);
        var copy = Assert.Single(Directory.GetFiles(_tempDir, damagedFile + ".broken-*"));
        Assert.Equal(damaged, File.ReadAllText(copy));
    }

    [Fact]
    public void CrashReporting_DefaultsOff_AndRoundTripsOptIn()
    {
        var settings = new SettingsService(_filePath);
        Assert.False(AppSettings.Default.CrashReportingEnabled);
        Assert.False(settings.Current.CrashReportingEnabled);
        settings.Save(AppSettings.Default with { CrashReportingEnabled = true });
        Assert.True(new SettingsService(_filePath).Current.CrashReportingEnabled);
        Assert.Contains("\"crashReportingEnabled\": true", File.ReadAllText(_filePath));
    }

    [Fact]
    public void InterfaceTheme_DefaultsDarkForExistingFiles_AndRoundTrips()
    {
        Assert.Equal(InterfaceTheme.Dark, new SettingsService(_filePath).Current.InterfaceTheme);
        File.WriteAllText(_filePath, "{\"uiLanguage\":\"de\"}");
        Assert.Equal(InterfaceTheme.Dark, new SettingsService(_filePath).Current.InterfaceTheme);

        new SettingsService(_filePath).Save(AppSettings.Default with { InterfaceTheme = InterfaceTheme.Light });

        Assert.Equal(InterfaceTheme.Light, new SettingsService(_filePath).Current.InterfaceTheme);
    }

    [Fact]
    public void PreserveClipboard_DefaultsOnForExistingFiles_AndRoundTrips()
    {
        File.WriteAllText(_filePath, "{\"uiLanguage\":\"de\"}");
        Assert.True(new SettingsService(_filePath).Current.PreserveClipboard);

        new SettingsService(_filePath).Save(AppSettings.Default with { PreserveClipboard = false });

        Assert.False(new SettingsService(_filePath).Current.PreserveClipboard);
    }

    [Fact]
    public void DiagnosticLog_DefaultsOff_AndUnofferedRetentionFallsBackToSevenDays()
    {
        Assert.False(new SettingsService(_filePath).Current.DiagnosticLogEnabled);
        File.WriteAllText(_filePath, "{\"diagnosticLogEnabled\":true,\"diagnosticLogRetentionDays\":999}");
        var loaded = new SettingsService(_filePath).Current;
        Assert.True(loaded.DiagnosticLogEnabled);
        Assert.Equal(7, loaded.DiagnosticLogRetentionDays);

        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default with { DiagnosticLogRetentionDays = 14 });
        Assert.Equal(14, new SettingsService(_filePath).Current.DiagnosticLogRetentionDays);
    }

    [Fact]
    public void LiveTextWindow_DefaultsAttached_AndLoadClampsSizeAndRoundTripsPosition()
    {
        var defaults = new SettingsService(_filePath).Current;
        Assert.False(defaults.LiveTextFloating);
        Assert.Null(defaults.LiveTextWindowLeft);
        Assert.Equal(AppSettings.DefaultLiveTextWindowWidth, defaults.LiveTextWindowWidth);

        File.WriteAllText(_filePath,
            "{\"liveTextFloating\":true,\"liveTextWindowLeft\":-50.5,\"liveTextWindowTop\":30,"
            + "\"liveTextWindowWidth\":10,\"liveTextWindowHeight\":99999}");
        var loaded = new SettingsService(_filePath).Current;

        Assert.True(loaded.LiveTextFloating);
        Assert.Equal(-50.5, loaded.LiveTextWindowLeft);
        Assert.Equal(30, loaded.LiveTextWindowTop);
        Assert.Equal(AppSettings.MinLiveTextWindowWidth, loaded.LiveTextWindowWidth);
        Assert.Equal(AppSettings.MaxLiveTextWindowHeight, loaded.LiveTextWindowHeight);
    }

    [Fact]
    public void Save_DropsNonFiniteLiveTextWindowPosition()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default with { LiveTextWindowLeft = double.NaN, LiveTextWindowTop = double.PositiveInfinity });

        Assert.Null(sut.Current.LiveTextWindowLeft);
        Assert.Null(sut.Current.LiveTextWindowTop);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    public void Load_NullSpokenFormattingProfiles_IsEmpty(string profiles)
    {
        File.WriteAllText(_filePath, "{\"spokenFormattingProfiles\":" + profiles + "}");
        Assert.Empty(new SettingsService(_filePath).Current.SpokenFormattingProfiles);
    }

    [Fact]
    public void Load_NormalizesSpokenFormattingProfiles()
    {
        File.WriteAllText(_filePath, """
            {"spokenFormattingProfiles":[
                {"engineId":" engine ","modelId":" model ","languageCode":"en-US","strategyOverrideRaw":"AUTOMATIC"},
                {"engineId":"engine","modelId":"model","languageCode":"en","strategyOverrideRaw":"future","verificationStateRaw":"futureState"}
            ]}
            """);
        var profile = Assert.Single(new SettingsService(_filePath).Current.SpokenFormattingProfiles);
        Assert.Equal("en", profile.LanguageCode);
        Assert.Equal("future", profile.StrategyOverrideRaw);
        Assert.Equal("futureState", profile.VerificationStateRaw);
    }

    [Fact]
    public void Save_NormalizesSpokenFormattingProfiles()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default with
        {
            SpokenFormattingProfiles = [new DictationSpokenFormattingProfile
            {
                EngineId = " engine ", ModelId = " model ", LanguageCode = "en-US", StrategyOverrideRaw = "AUTOMATIC",
            }],
        });

        var profile = Assert.Single(sut.Current.SpokenFormattingProfiles);
        Assert.Equal("engine", profile.EngineId);
        Assert.Equal("model", profile.ModelId);
        Assert.Equal("en", profile.LanguageCode);
        Assert.Equal("automatic", profile.StrategyOverrideRaw);
        Assert.Equal(profile, new SpokenFormattingProfileStore(sut).Profile("engine", "model", "en-GB"));
    }

    [Fact]
    public void Update_NormalizesSpokenFormattingProfiles()
    {
        var sut = new SettingsService(_filePath);
        sut.Update(current => current with
        {
            SpokenFormattingProfiles = [new DictationSpokenFormattingProfile
            {
                EngineId = " engine ", ModelId = " model ", LanguageCode = "en-US", StrategyOverrideRaw = "AUTOMATIC",
            }],
        });

        var profile = Assert.Single(sut.Current.SpokenFormattingProfiles);
        Assert.Equal("engine", profile.EngineId);
        Assert.Equal("model", profile.ModelId);
        Assert.Equal("en", profile.LanguageCode);
        Assert.Equal("automatic", profile.StrategyOverrideRaw);
        Assert.Equal(profile, new SpokenFormattingProfileStore(sut).Profile("engine", "model", "en-GB"));
    }

    [Fact]
    public void Load_NullVerificationStateRaw_IsUnknown()
    {
        File.WriteAllText(_filePath, """
            {"spokenFormattingProfiles":[
                {"engineId":"engine","modelId":"model","languageCode":"en","verificationStateRaw":null}
            ]}
            """);

        var profile = Assert.Single(new SettingsService(_filePath).Current.SpokenFormattingProfiles);
        Assert.Equal("unknown", profile.VerificationStateRaw);
    }

    [Fact]
    public void Load_LegacyLanguage_MigratesToSingleHint()
    {
        File.WriteAllText(_filePath, """
        {
          "language": "de"
        }
        """);

        var loaded = new SettingsService(_filePath).Current;

        Assert.Equal(["de"], loaded.LanguageHints);
        Assert.Equal("de", loaded.Language);
    }

    [Fact]
    public void SaveAndLoad_NormalizesOrderedLanguageHints()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default with
        {
            LanguageHints = [" de ", "en", "DE", "", "auto"],
        });

        var loaded = new SettingsService(_filePath).Current;

        Assert.Equal(["de", "en"], loaded.LanguageHints);
        Assert.Equal("de", loaded.Language);
    }

    [Fact]
    public void Load_NullLanguageHints_TreatsThemAsAbsent()
    {
        File.WriteAllText(_filePath, """{"language":"de","languageHints":null}""");
        var loaded = new SettingsService(_filePath).Current;
        Assert.Equal("de", loaded.Language);
        Assert.Equal(["de"], loaded.LanguageHints);
    }

    [Fact]
    public void Load_LegacyAutoLanguage_LeavesHintsEmpty()
    {
        File.WriteAllText(_filePath, """{"language":"auto"}""");
        var loaded = new SettingsService(_filePath).Current;
        Assert.Empty(loaded.LanguageHints);
        Assert.Equal("auto", loaded.Language);
    }

    [Fact]
    public void SaveAndLoad_LanguageWithEmptyHints_SurvivesReload()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default with { Language = "de" });

        var loaded = new SettingsService(_filePath).Current;

        Assert.Equal("de", loaded.Language);
        Assert.Equal(["de"], loaded.LanguageHints);
    }

    [Fact]
    public void Update_LanguageChange_RewritesFirstHintAndKeepsTail()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default.WithLanguageHints(["de", "en"]));

        var updated = sut.Update(current => current with { Language = "fr" });

        Assert.Equal("fr", updated.Language);
        Assert.Equal(["fr", "en"], updated.LanguageHints);
    }

    [Fact]
    public void Update_LanguageChangeToTailEntry_DropsTheDuplicate()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default.WithLanguageHints(["de", "en"]));

        var updated = sut.Update(current => current with { Language = "en" });

        Assert.Equal(["en"], updated.LanguageHints);
    }

    [Fact]
    public void Update_LanguageChangeToAuto_ClearsHints()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default.WithLanguageHints(["de", "en"]));

        var updated = sut.Update(current => current with { Language = "auto" });

        Assert.Equal("auto", updated.Language);
        Assert.Empty(updated.LanguageHints);
        Assert.Empty(new SettingsService(_filePath).Current.LanguageHints);
    }

    [Fact]
    public void Update_WithLanguageHintsEmpty_ResetsToAuto()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default.WithLanguageHints(["de"]));

        var updated = sut.Update(current => current.WithLanguageHints([]));

        Assert.Equal("auto", updated.Language);
        Assert.Empty(updated.LanguageHints);
    }

    [Fact]
    public void Update_HintsEmptiedBesideAnExplicitLanguage_KeepsThatLanguage()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default.WithLanguageHints(["de", "en"]));

        var updated = sut.Update(current => current with { LanguageHints = [] });

        Assert.Equal("de", updated.Language);
        Assert.Equal(["de"], updated.LanguageHints);
    }

    [Fact]
    public void Save_FullObjectWithHints_UsesThoseHintsWhateverCameBefore()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default with { Language = "de" });

        sut.Save(AppSettings.Default with { LanguageHints = ["fr", "en"] });

        Assert.Equal("fr", sut.Current.Language);
        Assert.Equal(["fr", "en"], sut.Current.LanguageHints);
    }

    [Fact]
    public void Save_SameHintsTwice_KeepsThem()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default with { LanguageHints = ["de", "en"] });
        sut.Save(AppSettings.Default with { LanguageHints = ["de", "en"] });

        Assert.Equal("de", sut.Current.Language);
        Assert.Equal(["de", "en"], sut.Current.LanguageHints);
    }

    [Fact]
    public void Save_SameExplicitLanguageTwice_KeepsIt()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default with { Language = "de" });
        sut.Save(AppSettings.Default with { Language = "de" });

        Assert.Equal("de", sut.Current.Language);
        Assert.Equal(["de"], sut.Current.LanguageHints);
    }

    [Fact]
    public void Update_HintsChange_MirrorsLanguage()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default.WithLanguageHints(["de", "en"]));

        var updated = sut.Update(current => current with { LanguageHints = ["fr", "de"] });

        Assert.Equal("fr", updated.Language);
        Assert.Equal(["fr", "de"], updated.LanguageHints);
    }

    [Fact]
    public void Load_NoFile_ReturnsDefaults()
    {
        var sut = new SettingsService(_filePath);

        Assert.Equal(AppSettings.Default.Language, sut.Current.Language);
        Assert.False(sut.Current.HasCompletedOnboarding);
    }

    [Fact]
    public void SaveAndLoad_RoundTrips()
    {
        var sut = new SettingsService(_filePath);
        Assert.True(sut.Current.AcousticVocabularyBoostingEnabled);
        var settings = AppSettings.Default with
        {
            Language = "de",
            LanguageHints = ["de", "en"],
            HasCompletedOnboarding = true,
            VocabularyBoostingEnabled = true,
            AcousticVocabularyBoostingEnabled = false,
            AutoAddDictionaryCorrections = true,
            CleanupLevel = CleanupLevel.Light,
            EnglishOutputVariant = EnglishOutputVariant.UnitedStates,
            GermanOutputVariant = GermanOutputVariant.Switzerland,
            ShortUtterancePunctuationEnabled = false,
            PreviewBubbleAutoHideMilliseconds = 3750,
            OverlayCustomLeft = 123.5,
            OverlayCustomTop = 87.25,
            SelectedIndustryPresetId = "real-estate",
            LocalModelAcceleration = AppSettings.LocalModelAccelerationNvidiaCuda,
            LiveTranscriptionStreamingEnabled = true,
            LockPasteToFocusedField = true,
            AppInsertionStrategies = new Dictionary<string, TextInsertionStrategy>
            {
                ["kitty"] = TextInsertionStrategy.DirectTyping,
                ["firefox"] = TextInsertionStrategy.ClipboardPaste,
            },
        };

        sut.Save(settings);

        var sut2 = new SettingsService(_filePath);
        Assert.Equal("de", sut2.Current.Language);
        Assert.Equal(["de", "en"], sut2.Current.LanguageHints);
        Assert.True(sut2.Current.HasCompletedOnboarding);
        Assert.True(sut2.Current.VocabularyBoostingEnabled);
        Assert.False(sut2.Current.AcousticVocabularyBoostingEnabled);
        Assert.True(sut2.Current.AutoAddDictionaryCorrections);
        Assert.Equal(CleanupLevel.Light, sut2.Current.CleanupLevel);
        Assert.Equal(EnglishOutputVariant.UnitedStates, sut2.Current.EnglishOutputVariant);
        Assert.Equal(GermanOutputVariant.Switzerland, sut2.Current.GermanOutputVariant);
        Assert.False(sut2.Current.ShortUtterancePunctuationEnabled);
        Assert.Equal(3750, sut2.Current.PreviewBubbleAutoHideMilliseconds);
        Assert.Equal(123.5, sut2.Current.OverlayCustomLeft);
        Assert.Equal(87.25, sut2.Current.OverlayCustomTop);
        Assert.Equal("real-estate", sut2.Current.SelectedIndustryPresetId);
        Assert.Equal(
            AppSettings.LocalModelAccelerationNvidiaCuda,
            sut2.Current.LocalModelAcceleration
        );
        Assert.True(sut2.Current.LiveTranscriptionStreamingEnabled);
        Assert.True(sut2.Current.LockPasteToFocusedField);
        Assert.Equal(
            TextInsertionStrategy.DirectTyping,
            sut2.Current.AppInsertionStrategies["kitty"]
        );
        Assert.Equal(
            TextInsertionStrategy.ClipboardPaste,
            sut2.Current.AppInsertionStrategies["firefox"]
        );
    }

    [Fact]
    public void Save_CreatesBackupFile()
    {
        var sut = new SettingsService(_filePath);
        var first = AppSettings.Default with { Language = "en" };
        sut.Save(first);

        var second = AppSettings.Default with { Language = "fr" };
        sut.Save(second);

        var bakPath = _filePath + ".bak";
        Assert.True(File.Exists(bakPath));

        var bakJson = File.ReadAllText(bakPath);
        Assert.Contains("en", bakJson);
    }

    [Fact]
    public void Save_DoesNotLeaveTemp()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default with { Language = "de" });

        Assert.False(File.Exists(_filePath + ".tmp"));
    }

    [Fact]
    public void Load_CorruptPrimary_FallsBackToBackup()
    {
        var backup = AppSettings.Default.WithLanguageHints(["de"]) with { HasCompletedOnboarding = true };
        var json = JsonSerializer.Serialize(backup, s_jsonOptions);
        File.WriteAllText(_filePath + ".bak", json);
        File.WriteAllText(_filePath, "{{not valid json!!");

        var sut = new SettingsService(_filePath);

        Assert.Equal("de", sut.Current.Language);
        Assert.True(sut.Current.HasCompletedOnboarding);
    }

    [Fact]
    public void Load_CorruptPrimaryAndBackup_ReturnsDefaults()
    {
        File.WriteAllText(_filePath, "{{corrupt}}");
        File.WriteAllText(_filePath + ".bak", "{{also corrupt}}");

        var sut = new SettingsService(_filePath);

        Assert.Equal(AppSettings.Default.Language, sut.Current.Language);
    }

    [Fact]
    public void Load_CorruptPrimary_RestoresPrimaryFromBackup()
    {
        var backup = AppSettings.Default with { Language = "de" };
        var json = JsonSerializer.Serialize(backup, s_jsonOptions);
        File.WriteAllText(_filePath + ".bak", json);
        File.WriteAllText(_filePath, "{{corrupt}}");

        _ = new SettingsService(_filePath);

        // Primary should now be restored from backup
        var primaryJson = File.ReadAllText(_filePath);
        Assert.Contains("de", primaryJson);
    }

    [Fact]
    public void Save_FiresSettingsChangedEvent()
    {
        var sut = new SettingsService(_filePath);
        AppSettings? received = null;
        sut.SettingsChanged += s => received = s;

        var settings = AppSettings.Default with { Language = "es" };
        sut.Save(settings);

        Assert.NotNull(received);
        Assert.Equal("es", received.Language);
    }

    [Fact]
    public void Save_WhileASubscriberIsStillDelivering_SerializesPublicationInCommitOrder()
    {
        var sut = new SettingsService(_filePath);
        var firstDelivering = new ManualResetEventSlim();
        var releaseFirst = new ManualResetEventSlim();
        var received = new List<string?>();
        var blockFirstDelivery = true;

        sut.SettingsChanged += s =>
        {
            lock (received)
            {
                received.Add(s.Language);
            }

            if (!blockFirstDelivery)
            {
                return;
            }

            blockFirstDelivery = false;
            firstDelivering.Set();
            releaseFirst.Wait(TimeSpan.FromSeconds(5));
        };

        var writerA = new Thread(() => sut.Save(AppSettings.Default with { Language = "a" }))
        {
            IsBackground = true,
        };
        writerA.Start();
        Assert.True(firstDelivering.Wait(TimeSpan.FromSeconds(5)));

        var writerB = new Thread(() => sut.Save(AppSettings.Default with { Language = "b" }))
        {
            IsBackground = true,
        };
        writerB.Start();

        // B hands its snapshot to the active drainer rather than blocking behind a slow
        // subscriber. What it must NOT do is announce "b" while A is still delivering "a" — a
        // subscriber would see the newer value first. Publishing inline fails right here.
        Assert.True(writerB.Join(TimeSpan.FromSeconds(5)));
        lock (received)
        {
            Assert.Equal(["a"], received);
        }

        releaseFirst.Set();
        Assert.True(writerA.Join(TimeSpan.FromSeconds(5)));

        // A's drainer picks up B's queued snapshot before it returns.
        lock (received)
        {
            Assert.Equal(["a", "b"], received);
        }

        Assert.Equal("b", sut.Current.Language);
    }

    [Fact]
    public void Save_ConcurrentCalls_DeliverEveryCommitExactlyOnce()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default);

        const int writers = 16;
        const int savesPerWriter = 20;
        var received = 0;
        // ReSharper disable once AccessToModifiedClosure -- the handler increments the captured counter from many threads (Interlocked); it is read only after every writer has joined.
        sut.SettingsChanged += _ => Interlocked.Increment(ref received);

        RunConcurrently(
            writers,
            idx =>
            {
                for (var i = 0; i < savesPerWriter; i++)
                {
                    sut.Save(AppSettings.Default with { CommandKeyphrase = $"phrase-{idx}-{i}" });
                }
            }
        );

        // Once every writer has returned no drainer can still be active, so the queue must have
        // been fully delivered. Asserts that invariant rather than reproducing the narrow resign
        // race, which needs an interleaving too tight to force without a production seam.
        Assert.Equal(writers * savesPerWriter, Volatile.Read(ref received));
    }

    [Fact]
    public void Save_FromInsideASubscriber_DeliversNestedCommitAfterTheCurrentOne()
    {
        var sut = new SettingsService(_filePath);
        var received = new List<string?>();
        var reentered = false;

        sut.SettingsChanged += s =>
        {
            lock (received)
            {
                received.Add(s.Language);
            }

            if (reentered || s.Language != "a")
            {
                return;
            }

            // Re-entrant save from inside a handler: it must queue, not recurse and deliver "b"
            // to the remaining subscribers before "a" has finished going out.
            reentered = true;
            sut.Save(AppSettings.Default with { Language = "b" });

            lock (received)
            {
                Assert.Equal(["a"], received);
            }
        };

        sut.Save(AppSettings.Default with { Language = "a" });

        lock (received)
        {
            Assert.Equal(["a", "b"], received);
        }
    }

    [Fact]
    public void Save_ConcurrentCalls_DoNotThrow()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default); // ensure the primary file exists before racing

        var exception = Record.Exception(() =>
            RunConcurrently(
                24,
                idx => sut.Save(AppSettings.Default with { CommandKeyphrase = $"phrase-{idx}" })
            )
        );

        Assert.Null(exception);

        // Reload must see a fully-formed, non-torn snapshot (a corrupted temp/primary file would
        // silently fall back to AppSettings.Default inside SettingsService.Load()).
        var reloaded = new SettingsService(_filePath);
        Assert.StartsWith("phrase-", reloaded.Current.CommandKeyphrase);
    }

    [Fact]
    public void Update_ConcurrentDisjointMutations_AllSurvive()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default);

        const int taskCount = 20;
        RunConcurrently(
            taskCount,
            idx => sut.Update(current => current with
            {
                AppInsertionStrategies = new Dictionary<string, TextInsertionStrategy>(
                    current.AppInsertionStrategies,
                    StringComparer.OrdinalIgnoreCase)
                {
                    [$"app{idx}"] = TextInsertionStrategy.DirectTyping,
                },
            })
        );

        var reloaded = new SettingsService(_filePath);
        for (var i = 0; i < taskCount; i++)
        {
            Assert.True(
                reloaded.Current.AppInsertionStrategies.ContainsKey($"app{i}"),
                $"app{i} was lost — Update did not read the latest Current under the write lock.");
        }
    }

    [Fact]
    public async Task Update_GatedTwoWriters_SerializesDelegatesAndPersistsBothChanges()
    {
        var sut = new SettingsService(_filePath);
        var timeout = TimeSpan.FromSeconds(5);
        var writerAEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseWriterA = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var writerBAttempting = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var writerBEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var writerARuns = 0;
        string? writerBSawLanguage = null;

        var writerA = Task.Run(() =>
            sut.Update(current =>
            {
                // ReSharper disable once AccessToModifiedClosure -- the counter is deliberately shared with the outer scope (Interlocked-written here, Volatile-read after both writers complete).
                Interlocked.Increment(ref writerARuns);
                writerAEntered.TrySetResult(true);
                releaseWriterA.Task.WaitAsync(timeout).GetAwaiter().GetResult();
                return current.WithLanguageHints(["writer-a"]);
            })
        );

        await writerAEntered.Task.WaitAsync(timeout);
        var writerB = Task.Run(() =>
        {
            writerBAttempting.TrySetResult(true);
            return sut.Update(current =>
            {
                writerBEntered.TrySetResult(true);
                writerBSawLanguage = current.Language;
                return current with { HasCompletedOnboarding = true };
            });
        });

        await writerBAttempting.Task.WaitAsync(timeout);
        var writerBInterleaved = writerBEntered.Task.IsCompleted;
        releaseWriterA.TrySetResult(true);
        await Task.WhenAll(writerA, writerB).WaitAsync(timeout);

        Assert.False(writerBInterleaved);
        Assert.Equal(1, Volatile.Read(ref writerARuns));
        Assert.Equal("writer-a", writerBSawLanguage);
        Assert.Equal("writer-a", sut.Current.Language);
        Assert.True(sut.Current.HasCompletedOnboarding);

        var reloaded = new SettingsService(_filePath);
        Assert.Equal("writer-a", reloaded.Current.Language);
        Assert.True(reloaded.Current.HasCompletedOnboarding);
    }

    [Fact]
    public void Update_PreservesKeysThisBuildDoesNotKnow()
    {
        File.WriteAllText(
            _filePath,
            """
            {
              "language": "en",
              "featureFromNewerBuild": { "enabled": true, "items": [1, "two", null] },
              "retiredFlag": false
            }
            """
        );

        var sut = new SettingsService(_filePath);
        sut.Update(s => s with { Language = "de" });

        using (var saved = JsonDocument.Parse(File.ReadAllText(_filePath)))
        {
            var root = saved.RootElement;
            Assert.Equal("de", root.GetProperty("language").GetString());
            Assert.Equal(
                """{"enabled":true,"items":[1,"two",null]}""",
                JsonSerializer.Serialize(root.GetProperty("featureFromNewerBuild")));
            Assert.False(root.GetProperty("retiredFlag").GetBoolean());
        }

        // A second build round-trips the same keys, and a no-op save is still a no-op.
        var reloaded = new SettingsService(_filePath);
        var changes = 0;
        reloaded.SettingsChanged += _ => changes++;
        reloaded.Update(s => s);
        Assert.Equal(0, changes);
        Assert.Contains("\"featureFromNewerBuild\"", File.ReadAllText(_filePath));
    }

    [Fact]
    public void Update_KeptLegacyKeys_DoNotReMigrateOverNewerChoices()
    {
        File.WriteAllText(
            _filePath,
            """
            {
              "computeBackend": "cuda",
              "historyRetentionDays": 7
            }
            """
        );

        new SettingsService(_filePath).Update(s => s with
        {
            LocalModelAcceleration = AppSettings.LocalModelAccelerationCpu,
            HistoryRetentionMode = HistoryRetentionMode.Forever,
        });

        var reloaded = new SettingsService(_filePath).Current;
        Assert.Equal(AppSettings.LocalModelAccelerationCpu, reloaded.LocalModelAcceleration);
        Assert.Equal(HistoryRetentionMode.Forever, reloaded.HistoryRetentionMode);
        Assert.Contains("\"computeBackend\"", File.ReadAllText(_filePath));
    }

    [Fact]
    public void Load_LegacyHistoryRetentionDays_MigratesToMinutes()
    {
        File.WriteAllText(
            _filePath,
            """
            {
              "language": "en",
              "historyRetentionDays": 7
            }
            """
        );

        var sut = new SettingsService(_filePath);

        Assert.Equal(HistoryRetentionMode.Duration, sut.Current.HistoryRetentionMode);
        Assert.Equal(7 * 24 * 60, sut.Current.HistoryRetentionMinutes);
    }

    [Fact]
    public void Load_LegacyForeverRetention_MigratesToExplicitMode()
    {
        File.WriteAllText(
            _filePath,
            """
            {
              "language": "en",
              "historyRetentionDays": 9999
            }
            """
        );

        var sut = new SettingsService(_filePath);

        Assert.Equal(HistoryRetentionMode.Forever, sut.Current.HistoryRetentionMode);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsMinuteBasedRetention()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(
            AppSettings.Default with
            {
                HistoryRetentionMode = HistoryRetentionMode.Duration,
                HistoryRetentionMinutes = 60,
            }
        );

        var loaded = new SettingsService(_filePath);

        Assert.Equal(HistoryRetentionMode.Duration, loaded.Current.HistoryRetentionMode);
        Assert.Equal(60, loaded.Current.HistoryRetentionMinutes);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsUntilAppClosesMode()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(
            AppSettings.Default with
            {
                HistoryRetentionMode = HistoryRetentionMode.UntilAppCloses,
            }
        );

        var loaded = new SettingsService(_filePath);

        Assert.Equal(HistoryRetentionMode.UntilAppCloses, loaded.Current.HistoryRetentionMode);
    }

    [Fact]
    public void Load_LegacyComputeBackendCuda_MigratesToNvidiaCuda()
    {
        File.WriteAllText(
            _filePath,
            """
            {
              "language": "en",
              "computeBackend": "cuda"
            }
            """
        );

        var sut = new SettingsService(_filePath);

        Assert.Equal(
            AppSettings.LocalModelAccelerationNvidiaCuda,
            sut.Current.LocalModelAcceleration);
    }

    [Fact]
    public void Load_LegacyComputeBackendCpu_MigratesToCpu()
    {
        File.WriteAllText(
            _filePath,
            """
            {
              "language": "en",
              "computeBackend": "cpu"
            }
            """
        );

        var sut = new SettingsService(_filePath);

        Assert.Equal(
            AppSettings.LocalModelAccelerationCpu,
            sut.Current.LocalModelAcceleration);
    }

    [Fact]
    public void Load_LegacyComputeBackendUnset_DefaultsToCpu()
    {
        // Older fork builds defaulted ComputeBackend to "cpu". When the legacy
        // field is present but empty/missing-value, preserve that default by
        // mapping to LocalModelAccelerationCpu rather than Auto.
        File.WriteAllText(
            _filePath,
            """
            {
              "language": "en",
              "computeBackend": ""
            }
            """
        );

        var sut = new SettingsService(_filePath);

        Assert.Equal(
            AppSettings.LocalModelAccelerationCpu,
            sut.Current.LocalModelAcceleration);
    }

    [Fact]
    public void Load_UnknownLocalModelAcceleration_FallsBackToAuto()
    {
        File.WriteAllText(
            _filePath,
            """
            {
              "language": "en",
              "localModelAcceleration": "directml"
            }
            """
        );

        var sut = new SettingsService(_filePath);

        Assert.Equal(
            AppSettings.LocalModelAccelerationAuto,
            sut.Current.LocalModelAcceleration);
    }

    [Fact]
    public void Load_BothLegacyAndNewFields_PrefersNewField()
    {
        // Migration only runs when localModelAcceleration is absent. When both
        // exist, the new field wins — guarantees a one-shot migration that
        // doesn't keep overwriting an explicit user choice.
        File.WriteAllText(
            _filePath,
            """
            {
              "language": "en",
              "computeBackend": "cuda",
              "localModelAcceleration": "cpu"
            }
            """
        );

        var sut = new SettingsService(_filePath);

        Assert.Equal(
            AppSettings.LocalModelAccelerationCpu,
            sut.Current.LocalModelAcceleration);
    }
}
