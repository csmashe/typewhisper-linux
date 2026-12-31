using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.SpokenFormatting;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>Covers <see cref="PostProcessingPipeline" />: step ordering, spoken normalization, translation gating, cancellation, and error resilience.</summary>
public class PostProcessingPipelineTests
{
    private readonly PostProcessingPipeline _sut = new();

    [Fact]
    public async Task AutomaticFormatting_KeepsBothStagesAndTheirPriorities()
    {
        var formatter = new SpokenFormattingService(new SpokenFormattingRulesLoader());
        string? afterBreaks = null;
        const string input = "A neue Zeile B Fragezeichen. C newline D exclamation point!";
        var result = await _sut.ProcessAsync(input, new PipelineOptions
        {
            NormalizeSpokenLineBreaks = true,
            NormalizeSpokenPunctuation = true,
            AutomaticSpokenFormatter = (text, category) => formatter.NormalizeAutomatic(text, "de", category),
            PluginPostProcessors = [new PluginPostProcessor(55, (text, _) =>
            {
                afterBreaks = text;
                return Task.FromResult(text);
            })],
        });

        Assert.Equal("A\nB Fragezeichen. C\nD exclamation point!", afterBreaks);
        Assert.Equal("A\nB? C\nD!", result.Text);
        Assert.Equal(["SpokenCommands", "Plugin(55)", "SpokenPunctuation"], result.Steps.Take(3).Select(step => step.Name));
    }

    [Theory]
    [InlineData("de", "Der Punkt ist klar Komma Doppelpunkt Tabulator Ausrufezeichenwort")]
    [InlineData("es", "punto coma tabulador abrir comillas")]
    [InlineData("ru", "точка запятая табуляция открыть скобку")]
    public async Task AutomaticFormatting_LeavesOtherRuleCategoriesAlone(string language, string input)
    {
        var formatter = new SpokenFormattingService(new SpokenFormattingRulesLoader());
        var result = await _sut.ProcessAsync(input, new PipelineOptions
        {
            NormalizeSpokenLineBreaks = true,
            NormalizeSpokenPunctuation = true,
            AutomaticSpokenFormatter = (text, category) => formatter.NormalizeAutomatic(text, language, category),
        });

        Assert.Equal(input, result.Text);
    }

    [Fact]
    public async Task SpokenFormatter_ReplacesLegacyPassesAtPriority50()
    {
        var pipeline = new PostProcessingPipeline();
        var result = await pipeline.ProcessAsync("hello comma world", new PipelineOptions
        {
            NormalizeSpokenLineBreaks = true,
            NormalizeSpokenPunctuation = true,
            SpokenFormatter = text => text.Replace(" comma", ","),
            PluginPostProcessors = [
                new PluginPostProcessor(49, (text, _) => Task.FromResult(text)),
                new PluginPostProcessor(51, (text, _) => Task.FromResult(text))],
        });
        Assert.Equal("hello, world", result.Text);
        Assert.Equal(["Plugin(49)", "SpokenFormatting", "Plugin(51)"], result.Steps.Take(3).Select(step => step.Name));
        Assert.DoesNotContain(result.Steps, step => step.Name is "SpokenCommands" or "SpokenPunctuation");
    }

    [Fact]
    public async Task ProcessAsync_SwissGermanOutput_RunsBeforeDictionaryCorrections()
    {
        var result = await _sut.ProcessAsync("Eine große Straße", new PipelineOptions
        {
            GermanOutputVariant = GermanOutputVariant.Switzerland,
            DetectedLanguage = "de",
            DictionaryCorrector = text => text.Replace("grosse", "GROSSE"),
        });

        Assert.Equal("Eine GROSSE Strasse", result.Text);
        Assert.Contains(result.Steps, step => step is { Name: PostProcessingStepNames.OutputVariant, Changed: true });
    }

    [Fact]
    public async Task ProcessAsync_SwissGermanOutput_RunsAfterGermanTranslation()
    {
        var options = new PipelineOptions
        {
            GermanOutputVariant = GermanOutputVariant.Switzerland,
            DetectedLanguage = "en",
            TranslationHandler = (_, _, _, _) => Task.FromResult("Die Straße ist groß."),
            TranslationTarget = "de",
        };

        var result = await _sut.ProcessAsync("The road is big.", options);

        Assert.Equal("Die Strasse ist gross.", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_EnglishAndGermanVariants_ShareOneStep()
    {
        var result = await _sut.ProcessAsync("Große colour", new PipelineOptions
        {
            EnglishOutputVariant = EnglishOutputVariant.UnitedStates,
            GermanOutputVariant = GermanOutputVariant.Switzerland,
            DetectedLanguage = "de",
        });

        Assert.Equal("Grosse colour", result.Text);
        Assert.Single(result.Steps, step => step.Name == PostProcessingStepNames.OutputVariant);
    }

    [Fact]
    public async Task ProcessAsync_EnglishOutputVariant_RunsBeforeDictionaryCorrections()
    {
        var result = await _sut.ProcessAsync("the colour labs", new PipelineOptions
        {
            EnglishOutputVariant = EnglishOutputVariant.UnitedStates,
            DetectedLanguage = "en",
            DictionaryCorrector = text => text.Replace("color labs", "Colour Labs"),
        });

        Assert.Equal("the Colour Labs", result.Text);
        Assert.Contains(result.Steps, step => step is { Name: PostProcessingStepNames.OutputVariant, Changed: true });
        Assert.DoesNotContain(result.Steps, step => step.Name == PostProcessingStepNames.TranslatedOutputVariant);
    }

    [Fact]
    public async Task ProcessAsync_EnglishOutputVariant_RunsAfterEnglishTranslation()
    {
        var options = new PipelineOptions
        {
            EnglishOutputVariant = EnglishOutputVariant.UnitedStates,
            DetectedLanguage = "de",
            TranslationHandler = (_, _, _, _) => Task.FromResult("The colour was analysed."),
            TranslationTarget = "en",
        };

        var result = await _sut.ProcessAsync("Die Farbe wurde analysiert.", options);

        Assert.Equal("The color was analyzed.", result.Text);
        Assert.Contains(result.Steps, step => step is { Name: PostProcessingStepNames.TranslatedOutputVariant, Changed: true });
    }

    [Fact]
    public async Task ProcessAsync_EnglishOutputVariant_SameLanguageTranslationKeepsDictionaryOverride()
    {
        var options = new PipelineOptions
        {
            EnglishOutputVariant = EnglishOutputVariant.UnitedStates,
            DetectedLanguage = "en",
            DictionaryCorrector = text => text.Replace("color labs", "Colour Labs"),
            TranslationHandler = (_, _, _, _) => Task.FromResult("TRANSLATED"),
            TranslationTarget = "en",
        };

        var result = await _sut.ProcessAsync("the colour labs", options);

        Assert.Equal("the Colour Labs", result.Text);
        Assert.Contains(result.Steps, step => step is { Name: PostProcessingStepNames.TranslatedOutputVariant, Changed: false });
    }

    [Fact]
    public async Task ProcessAsync_EnglishOutputVariant_SkipsTranslatedNonEnglish()
    {
        var result = await _sut.ProcessAsync("The colour.", new PipelineOptions
        {
            EnglishOutputVariant = EnglishOutputVariant.UnitedStates,
            DetectedLanguage = "en",
            TranslationTarget = "de",
            TranslationHandler = (_, _, _, _) => Task.FromResult("Die Farbe heißt Colour."),
        });

        Assert.Equal("Die Farbe heißt Colour.", result.Text);
        Assert.Contains(result.Steps, step => step is { Name: PostProcessingStepNames.TranslatedOutputVariant, Changed: false });
    }

    [Fact]
    public async Task ProcessAsync_AsTranscribed_AddsNoOutputVariantStep()
    {
        var result = await _sut.ProcessAsync("The colour.", new PipelineOptions
        {
            EnglishOutputVariant = EnglishOutputVariant.AsTranscribed,
            DetectedLanguage = "de",
            TranslationTarget = "en",
            TranslationHandler = (_, _, _, _) => Task.FromResult("The colour."),
        });

        Assert.Equal("The colour.", result.Text);
        Assert.DoesNotContain(result.Steps, step =>
            step.Name is PostProcessingStepNames.OutputVariant or PostProcessingStepNames.TranslatedOutputVariant);
    }

    [Fact]
    public async Task ProcessAsync_ShortUtterancePunctuationDisabled_RemovesModelPunctuation()
    {
        var result = await _sut.ProcessAsync("Hallo, Marco.", new PipelineOptions
        {
            ShortUtterancePunctuationEnabled = false,
        });

        Assert.Equal("Hallo Marco", result.Text);
        Assert.Contains(result.Steps, step =>
            step is { Name: PostProcessingStepNames.ShortUtterancePunctuation, Changed: true });
    }

    [Fact]
    public async Task ProcessAsync_ShortUtterancePunctuationEnabled_AddsNoStep()
    {
        var result = await _sut.ProcessAsync("Hallo, Marco.", new PipelineOptions());

        Assert.Equal("Hallo, Marco.", result.Text);
        Assert.DoesNotContain(result.Steps, step =>
            step.Name == PostProcessingStepNames.ShortUtterancePunctuation);
    }

    [Fact]
    public async Task ProcessAsync_ShortUtterancePunctuation_RunsBeforeSpokenCommands()
    {
        var result = await _sut.ProcessAsync("Thanks.", new PipelineOptions
        {
            ShortUtterancePunctuationEnabled = false,
            NormalizeSpokenLineBreaks = true,
        });

        Assert.Equal(PostProcessingStepNames.ShortUtterancePunctuation, result.Steps[0].Name);
        Assert.Equal(PostProcessingStepNames.SpokenCommands, result.Steps[1].Name);
    }

    [Fact]
    public async Task ProcessAsync_NoOptions_ReturnsRawText()
    {
        var result = await _sut.ProcessAsync("hello world", new PipelineOptions());
        Assert.Equal("hello world", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_SpokenLineBreaks_Disabled_LeavesCommandWords()
    {
        var result = await _sut.ProcessAsync(
            "When is reading club new line should be tomorrow.",
            new PipelineOptions { NormalizeSpokenLineBreaks = false }
        );
        Assert.Equal("When is reading club new line should be tomorrow.", result.Text);
    }

    [Theory]
    // "new line" becomes a single break; the trailing period/space is absorbed.
    [InlineData("When is reading club new line should be tomorrow.",
        "When is reading club\nshould be tomorrow.")]
    // A preceding ? is preserved.
    [InlineData("When is Reading Club? New Line. Should be tomorrow.",
        "When is Reading Club?\nShould be tomorrow.")]
    // "new paragraph" -> blank line; the preceding sentence period stays.
    [InlineData("First point. New paragraph. Second point.",
        "First point.\n\nSecond point.")]
    // single-token "newline" spelling works too.
    [InlineData("line one newline line two", "line one\nline two")]
    public async Task ProcessAsync_SpokenLineBreaks_Enabled_Converts(string input, string expected)
    {
        var result = await _sut.ProcessAsync(
            input,
            new PipelineOptions
            {
                TranscriptionNumberNormalizationEnabled = false,
                NormalizeSpokenLineBreaks = true,
            }
        );
        Assert.Equal(expected, result.Text);
    }

    [Fact]
    public async Task ProcessAsync_SpokenLineBreaks_NewParagraphTakesPrecedenceOverNewLine()
    {
        // The longer phrase must win so "new paragraph" isn't half-eaten by the
        // "new line" pattern.
        var result = await _sut.ProcessAsync(
            "a new paragraph b",
            new PipelineOptions { NormalizeSpokenLineBreaks = true }
        );
        Assert.Equal("a\n\nb", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_SpokenPunctuation_Disabled_LeavesPhrase()
    {
        var result = await _sut.ProcessAsync(
            "can you review this question mark",
            new PipelineOptions { NormalizeSpokenPunctuation = false }
        );
        Assert.Equal("can you review this question mark", result.Text);
    }

    [Theory]
    // End-of-utterance "question mark" -> "?", trailing space trimmed.
    [InlineData("can you review this question mark", "can you review this?")]
    // STT often pads the phrase with its own period; it's absorbed.
    [InlineData("can you review this question mark.", "can you review this?")]
    // Sentence-internal: a single following space is preserved.
    [InlineData("is this right question mark and then we ship",
        "is this right? and then we ship")]
    // "exclamation point" and "exclamation mark" both -> "!".
    [InlineData("we won the deal exclamation point", "we won the deal!")]
    [InlineData("we won the deal exclamation mark", "we won the deal!")]
    // STT already emitted the symbol AND left the words: dedupe to one symbol.
    [InlineData("can you review this question mark?", "can you review this?")]
    public async Task ProcessAsync_SpokenPunctuation_Enabled_Converts(string input, string expected)
    {
        var result = await _sut.ProcessAsync(
            input,
            new PipelineOptions { NormalizeSpokenPunctuation = true }
        );
        Assert.Equal(expected, result.Text);
    }

    [Theory]
    // Common content words are deliberately NOT converted (collision risk);
    // the model handles these.
    [InlineData("the price went up during that period")]
    [InlineData("we forgot the oxford comma again")]
    public async Task ProcessAsync_SpokenPunctuation_LeavesContentWords(string input)
    {
        var result = await _sut.ProcessAsync(
            input,
            new PipelineOptions { NormalizeSpokenPunctuation = true }
        );
        Assert.Equal(input, result.Text);
    }

    [Fact]
    public async Task ProcessAsync_SpokenPunctuation_DoesNotEatTrailingSentence()
    {
        // The capital is left for the LLM; this pass only fixes the symbol and
        // spacing, it does not collapse the following sentence into the prior.
        var result = await _sut.ProcessAsync(
            "are we done question mark. Let me know",
            new PipelineOptions { NormalizeSpokenPunctuation = true }
        );
        Assert.Equal("are we done? Let me know", result.Text);
    }

    [Theory]
    // Whitespace cleanup must be LOCAL to the converted phrase — indentation,
    // tabs, and aligned columns elsewhere in the transcript must survive even
    // when a spoken-punctuation phrase is present.
    [InlineData("we won the deal exclamation point\n\tstill   aligned",
        "we won the deal!\n\tstill   aligned")]
    [InlineData("is it ready question mark\ncol1   col2\tcol3",
        "is it ready?\ncol1   col2\tcol3")]
    // Multiple spaces with no spoken-punctuation phrase are left untouched.
    [InlineData("plain   text\twith\tgaps", "plain   text\twith\tgaps")]
    public async Task ProcessAsync_SpokenPunctuation_PreservesUnrelatedWhitespace(
        string input,
        string expected
    )
    {
        var result = await _sut.ProcessAsync(
            input,
            new PipelineOptions { NormalizeSpokenPunctuation = true }
        );
        Assert.Equal(expected, result.Text);
    }

    [Fact]
    public async Task ProcessAsync_DictionaryCorrections_Applied()
    {
        var options = new PipelineOptions
        {
            DictionaryCorrector = text => text.Replace("teh", "the"),
        };

        var result = await _sut.ProcessAsync("teh quick fox", options);
        Assert.Equal("the quick fox", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_SnippetExpansion_Applied()
    {
        var options = new PipelineOptions
        {
            SnippetExpander = text => text.Replace("brb", "be right back"),
        };

        var result = await _sut.ProcessAsync("brb", options);
        Assert.Equal("be right back", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_ReturnsStepChangeMetadata()
    {
        var options = new PipelineOptions
        {
            CleanupHandler = (text, _) => Task.FromResult(text.Trim()),
            SnippetExpander = text => text.Replace("brb", "be right back"),
            DictionaryCorrector = text => text,
        };

        var result = await _sut.ProcessAsync(" brb ", options);

        Assert.Equal("be right back", result.Text);
        Assert.Contains(result.Steps, step => step is { Name: "Cleanup", Changed: true });
        Assert.Contains(result.Steps, step => step is { Name: "Snippets", Changed: true });
        Assert.Contains(result.Steps, step => step is { Name: "Dictionary", Changed: false });
    }

    [Fact]
    public async Task ProcessAsync_LlmHandler_Applied()
    {
        var options = new PipelineOptions
        {
            LlmHandler = (text, _) => Task.FromResult(text.ToUpperInvariant()),
        };

        var result = await _sut.ProcessAsync("hello", options);
        Assert.Equal("HELLO", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_RequiredLlmHandlerFailure_Throws()
    {
        var options = new PipelineOptions
        {
            LlmHandler = (_, _) => throw new InvalidOperationException("LLM failed"),
            RequireLlmSuccess = true,
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _sut.ProcessAsync("raw transcript", options)
        );
        Assert.Equal("LLM failed", ex.Message);
    }

    [Fact]
    public async Task ProcessAsync_RequiredLlmWithoutHandler_Throws()
    {
        var options = new PipelineOptions { RequireLlmSuccess = true };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _sut.ProcessAsync("raw transcript", options)
        );
    }

    [Fact]
    public async Task ProcessAsync_Translation_Applied()
    {
        var options = new PipelineOptions
        {
            TranslationHandler = (text, _, tgt, _) => Task.FromResult($"[{tgt}] {text}"),
            TranslationTarget = "fr",
            DetectedLanguage = "en",
        };

        var result = await _sut.ProcessAsync("hello", options);
        Assert.Equal("[fr] hello", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_RequiredTranslationFailure_RethrowsOriginalException()
    {
        var expected = new IOException("translation unavailable");
        var options = new PipelineOptions
        {
            TranslationHandler = (_, _, _, _) => throw expected,
            TranslationTarget = "fr",
            DetectedLanguage = "en",
            RequireTranslationSuccess = true,
        };

        var ex = await Assert.ThrowsAsync<IOException>(() => _sut.ProcessAsync("hello", options));

        // Bare `throw;` must preserve the original exception instance, not wrap or re-create it.
        Assert.Same(expected, ex);
    }

    [Fact]
    public async Task ProcessAsync_RequireTranslationSuccessWithoutHandler_Throws()
    {
        var options = new PipelineOptions { RequireTranslationSuccess = true, TranslationTarget = "fr" };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _sut.ProcessAsync("hello", options)
        );
        Assert.Equal("Required translation is not configured.", ex.Message);
    }

    [Fact]
    public async Task ProcessAsync_TranslationFailureNotRequired_KeepsCurrentText()
    {
        var translationAttempted = false;
        var options = new PipelineOptions
        {
            TranslationHandler = (_, _, _, _) =>
            {
                translationAttempted = true;
                throw new IOException("translation unavailable");
            },
            TranslationTarget = "fr",
            DetectedLanguage = "en",
        };

        var result = await _sut.ProcessAsync("hello", options);

        // Prove the step actually ran and failed, then the failure was swallowed.
        Assert.True(translationAttempted);
        Assert.Equal("hello", result.Text);
        var translationStep = Assert.Single(result.Steps, s => s.Name == PostProcessingStepNames.Translation);
        Assert.False(translationStep.Succeeded);
    }

    [Fact]
    public async Task ProcessAsync_RequireTranslationSuccess_DoesNotRethrowNonTranslationFailure()
    {
        var translated = false;
        var options = new PipelineOptions
        {
            // A non-Translation step fails; RequireTranslationSuccess must not turn this into a rethrow.
            CleanupHandler = (_, _) => throw new IOException("cleanup unavailable"),
            TranslationHandler = (text, _, _, _) =>
            {
                translated = true;
                return Task.FromResult($"[fr] {text}");
            },
            TranslationTarget = "fr",
            DetectedLanguage = "en",
            RequireTranslationSuccess = true,
        };

        var result = await _sut.ProcessAsync("hello", options);

        // Cleanup failure was swallowed; Translation still ran and succeeded on the current text.
        Assert.True(translated);
        Assert.Equal("[fr] hello", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_Translation_UsesDetectedLanguageWhenEffectiveLanguageMatchesTarget()
    {
        string? sourceLanguage = null;
        var options = new PipelineOptions
        {
            TranslationHandler = (text, src, tgt, _) =>
            {
                sourceLanguage = src;
                return Task.FromResult($"[{tgt}] {text}");
            },
            TranslationTarget = "it",
            EffectiveSourceLanguage = "it",
            DetectedLanguage = "en",
        };

        var result = await _sut.ProcessAsync("ciao mondo", options);

        Assert.Equal("[it] ciao mondo", result.Text);
        Assert.Equal("en", sourceLanguage);
    }

    [Fact]
    public async Task ProcessAsync_Translation_SkippedWhenSameLanguage()
    {
        var options = new PipelineOptions
        {
            TranslationHandler = (text, _, tgt, _) => Task.FromResult($"[{tgt}] {text}"),
            TranslationTarget = "en",
            DetectedLanguage = "en",
        };

        var result = await _sut.ProcessAsync("hello", options);
        Assert.Equal("hello", result.Text);
    }

    [Theory]
    [InlineData("en_us", null, "en")]
    [InlineData("en-US", null, "en")]
    [InlineData("en", null, "en-US")]
    [InlineData("en", null, "EN")]
    [InlineData(null, "en-US", "en")]
    [InlineData("zh-TW", null, "zh")]
    [InlineData("cmn-Hans-CN", null, "zh")]
    public async Task ProcessAsync_Translation_SkippedWhenOnlyTheRegionDiffers(
        string? detected, string? effective, string target)
    {
        var options = new PipelineOptions
        {
            EnglishOutputVariant = EnglishOutputVariant.UnitedStates,
            DictionaryCorrector = text => text.Replace("color labs", "Colour Labs"),
            TranslationHandler = (_, _, _, _) => throw new NotSupportedException("must not translate"),
            TranslationTarget = target,
            RequireTranslationSuccess = true,
            DetectedLanguage = detected,
            EffectiveSourceLanguage = effective,
        };

        var result = await _sut.ProcessAsync("the color labs", options);

        // A second respelling would undo the dictionary's correction.
        Assert.Equal("the Colour Labs", result.Text);
    }

    [Theory]
    [InlineData("de_DE", "en-US")]
    [InlineData("yue-Hant-HK", "zh")]
    public async Task ProcessAsync_Translation_PassesOriginalTagsWhenLanguagesDiffer(string source, string target)
    {
        (string Source, string Target)? received = null;
        var options = new PipelineOptions
        {
            TranslationHandler = (_, src, tgt, _) =>
            {
                received = (src, tgt);
                return Task.FromResult("translated");
            },
            TranslationTarget = target,
            DetectedLanguage = source,
        };

        var result = await _sut.ProcessAsync("original", options);

        Assert.Equal("translated", result.Text);
        Assert.Equal((source, target), received);
    }

    [Fact]
    public async Task ProcessAsync_PriorityOrdering_PluginsBeforeLlm()
    {
        var executionOrder = new List<string>();

        var options = new PipelineOptions
        {
            PluginPostProcessors =
            [
                new PluginPostProcessor(
                    100,
                    (text, _) =>
                    {
                        executionOrder.Add("Plugin100");
                        return Task.FromResult(text + "+P100");
                    }
                ),
            ],
            LlmHandler = (text, _) =>
            {
                executionOrder.Add("LLM");
                return Task.FromResult(text + "+LLM");
            },
            SnippetExpander = text =>
            {
                executionOrder.Add("Snippets");
                return text + "+SNP";
            },
            VocabularyBooster = text =>
            {
                executionOrder.Add("Boosting");
                return text + "+BOOST";
            },
            DictionaryCorrector = text =>
            {
                executionOrder.Add("Dictionary");
                return text + "+DICT";
            },
        };

        var result = await _sut.ProcessAsync("start", options);

        // Priority order: Plugin(100) → LLM(300) → Snippets(500) → Boosting(550) → Dictionary(600)
        Assert.Equal(["Plugin100", "LLM", "Snippets", "Boosting", "Dictionary"], executionOrder);
        Assert.Equal("start+P100+LLM+SNP+BOOST+DICT", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_NumberNormalization_RunsBeforeLaterPostProcessing()
    {
        var executionOrder = new List<string>();

        var options = new PipelineOptions
        {
            TranscriptionNumberNormalizationEnabled = true,
            TranscriptionTask = TranscriptionTask.Transcribe,
            DetectedLanguage = "en",
            ConfiguredLanguage = "en",
            AppFormatter = (text, _) =>
            {
                executionOrder.Add($"Formatting:{text}");
                return text + "+FMT";
            },
            LlmHandler = (text, _) =>
            {
                executionOrder.Add($"LLM:{text}");
                return Task.FromResult(text + "+LLM");
            },
            SnippetExpander = text =>
            {
                executionOrder.Add($"Snippets:{text}");
                return text + "+SNP";
            },
            VocabularyBooster = text =>
            {
                executionOrder.Add($"Boosting:{text}");
                return text + "+BOOST";
            },
            DictionaryCorrector = text =>
            {
                executionOrder.Add($"Dictionary:{text}");
                return text + "+DICT";
            },
            TranslationHandler = (text, _, _, _) =>
            {
                executionOrder.Add($"Translation:{text}");
                return Task.FromResult(text + "+TR");
            },
            TranslationTarget = "fr",
        };

        var result = await _sut.ProcessAsync("twenty three", options);

        Assert.Equal("23+FMT+LLM+SNP+BOOST+DICT+TR", result.Text);
        Assert.Equal(
            [
                "Formatting:23",
                "LLM:23+FMT",
                "Snippets:23+FMT+LLM",
                "Boosting:23+FMT+LLM+SNP",
                "Dictionary:23+FMT+LLM+SNP+BOOST",
                "Translation:23+FMT+LLM+SNP+BOOST+DICT",
            ],
            executionOrder);
    }

    [Fact]
    public async Task ProcessAsync_NumberNormalizationGloballyDisabled_PreservesWords()
    {
        var options = new PipelineOptions
        {
            TranscriptionNumberNormalizationEnabled = false,
            DetectedLanguage = "en",
        };

        var result = await _sut.ProcessAsync("twenty three", options);

        Assert.Equal("twenty three", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_NumberNormalizationGloballyEnabled_NormalizesWords()
    {
        var options = new PipelineOptions
        {
            TranscriptionNumberNormalizationEnabled = true,
            DetectedLanguage = "en",
        };

        var result = await _sut.ProcessAsync("twenty three", options);

        Assert.Equal("23", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_NumberNormalization_UsesLaterConfiguredLanguageCandidate()
    {
        var options = new PipelineOptions
        {
            TranscriptionNumberNormalizationEnabled = true,
            DetectedLanguage = "de",
            ConfiguredLanguage = "de",
            ConfiguredLanguageCandidates = ["de", "en"],
        };

        var result = await _sut.ProcessAsync("Set the value to twenty three", options);

        Assert.Equal("Set the value to 23", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_NumberNormalization_NoLanguageInformation_FallsBackToEnglish()
    {
        var options = new PipelineOptions
        {
            TranscriptionNumberNormalizationEnabled = true,
        };

        var result = await _sut.ProcessAsync("Set the value to twenty three", options);

        Assert.Equal("Set the value to 23", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_NumberNormalization_NoLanguageInformation_PreservesEnglishWordsThatAreForeignNumbers()
    {
        var options = new PipelineOptions
        {
            TranscriptionNumberNormalizationEnabled = true,
        };

        var result = await _sut.ProcessAsync("the value is null", options);

        Assert.Equal("the value is null", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_NumberNormalization_UsesEnglishForTranslateTask()
    {
        var options = new PipelineOptions
        {
            TranscriptionNumberNormalizationEnabled = true,
            TranscriptionTask = TranscriptionTask.Translate,
            DetectedLanguage = "de",
            ConfiguredLanguage = "de",
        };

        var result = await _sut.ProcessAsync("twenty three", options);

        Assert.Equal("23", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_Cleanup_RunsBeforeLlmAndSnippets()
    {
        var executionOrder = new List<string>();

        var options = new PipelineOptions
        {
            PluginPostProcessors =
            [
                new PluginPostProcessor(
                    100,
                    (text, _) =>
                    {
                        executionOrder.Add("Plugin100");
                        return Task.FromResult(text + "+P100");
                    }
                ),
            ],
            CleanupHandler = (text, _) =>
            {
                executionOrder.Add("Cleanup");
                return Task.FromResult(text + "+CLEAN");
            },
            LlmHandler = (text, _) =>
            {
                executionOrder.Add("LLM");
                return Task.FromResult(text + "+LLM");
            },
            SnippetExpander = text =>
            {
                executionOrder.Add("Snippets");
                return text + "+SNP";
            },
        };

        var result = await _sut.ProcessAsync("start", options);

        Assert.Equal(["Plugin100", "Cleanup", "LLM", "Snippets"], executionOrder);
        Assert.Equal("start+P100+CLEAN+LLM+SNP", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_MultiplePlugins_SortedByPriority()
    {
        var executionOrder = new List<string>();

        var options = new PipelineOptions
        {
            PluginPostProcessors =
            [
                new PluginPostProcessor(
                    700,
                    (text, _) =>
                    {
                        executionOrder.Add("Plugin700");
                        return Task.FromResult(text + "+P700");
                    }
                ),
                new PluginPostProcessor(
                    50,
                    (text, _) =>
                    {
                        executionOrder.Add("Plugin50");
                        return Task.FromResult(text + "+P50");
                    }
                ),
                new PluginPostProcessor(
                    400,
                    (text, _) =>
                    {
                        executionOrder.Add("Plugin400");
                        return Task.FromResult(text + "+P400");
                    }
                ),
            ],
        };

        var result = await _sut.ProcessAsync("start", options);

        // Plugin50(50) → Plugin400(400) → Plugin700(700)
        Assert.Equal(["Plugin50", "Plugin400", "Plugin700"], executionOrder);
        Assert.Equal("start+P50+P400+P700", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_PluginBetweenLlmAndSnippets()
    {
        var executionOrder = new List<string>();

        var options = new PipelineOptions
        {
            PluginPostProcessors =
            [
                new PluginPostProcessor(
                    400,
                    (text, _) =>
                    {
                        executionOrder.Add("Plugin400");
                        return Task.FromResult(text);
                    }
                ),
            ],
            LlmHandler = (text, _) =>
            {
                executionOrder.Add("LLM");
                return Task.FromResult(text);
            },
            SnippetExpander = text =>
            {
                executionOrder.Add("Snippets");
                return text;
            },
        };

        await _sut.ProcessAsync("test", options);

        // LLM(300) → Plugin(400) → Snippets(500)
        Assert.Equal(["LLM", "Plugin400", "Snippets"], executionOrder);
    }

    [Fact]
    public async Task ProcessAsync_ErrorResilience_ContinuesAfterFailure()
    {
        var options = new PipelineOptions
        {
            PluginPostProcessors =
            [
                new PluginPostProcessor(
                    100,
                    (_, _) => throw new InvalidOperationException("Plugin failed")
                ),
            ],
            DictionaryCorrector = text => text + "+DICT",
        };

        var result = await _sut.ProcessAsync("hello", options);

        // Plugin failed but dictionary still applied
        Assert.Equal("hello+DICT", result.Text);
        Assert.Contains(
            result.Steps,
            step => step is { Succeeded: false, ErrorMessage: "Plugin failed" }
        );
    }

    [Fact]
    public async Task ProcessAsync_InternalCleanupCancellation_ContinuesAfterFailure()
    {
        using var privateCts = new CancellationTokenSource();
        await privateCts.CancelAsync();

        var options = new PipelineOptions
        {
            CleanupHandler = async (text, _) =>
            {
                // ReSharper disable once AccessToDisposedClosure -- runs synchronously while ProcessAsync is awaited, before the using disposes privateCts.
                await Task.Delay(Timeout.Infinite, privateCts.Token);
                return text;
            },
            SnippetExpander = text => text + "+SNIPPET",
        };

        var result = await _sut.ProcessAsync("hello", options, CancellationToken.None);

        Assert.Equal("hello+SNIPPET", result.Text);
        Assert.Contains(
            result.Steps,
            step => step is { Name: "Cleanup", Succeeded: false }
        );
    }

    [Fact]
    public async Task ProcessAsync_InternalPluginTaskCancellation_ContinuesAfterFailure()
    {
        using var unrelatedCts = new CancellationTokenSource();
        await unrelatedCts.CancelAsync();

        var options = new PipelineOptions
        {
            PluginPostProcessors =
            [
                new PluginPostProcessor(
                    100,
                    // ReSharper disable once AccessToDisposedClosure -- thrown synchronously while ProcessAsync is awaited, before the using disposes unrelatedCts.
                    (_, _) => throw new TaskCanceledException(
                        "Simulated internal HTTP timeout",
                        null,
                        unrelatedCts.Token
                    )
                ),
            ],
            DictionaryCorrector = text => text + "+DICT",
        };

        var result = await _sut.ProcessAsync("hello", options, CancellationToken.None);

        Assert.Equal("hello+DICT", result.Text);
        Assert.Contains(
            result.Steps,
            step => step is
            {
                Name: "Plugin(100)",
                Succeeded: false,
                ErrorMessage: "Simulated internal HTTP timeout",
            }
        );
    }

    [Fact]
    public async Task ProcessAsync_Translation_UsesAutoWhenSourceUnknown()
    {
        string? sourceLanguage = null;
        var options = new PipelineOptions
        {
            TranslationHandler = (text, src, _, _) =>
            {
                sourceLanguage = src;
                return Task.FromResult(text);
            },
            TranslationTarget = "fr",
        };

        await _sut.ProcessAsync("bonjour", options);

        Assert.Equal("auto", sourceLanguage);
    }

    [Fact]
    public async Task ProcessAsync_Cancellation_Throws()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var options = new PipelineOptions { DictionaryCorrector = text => text };

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            _sut.ProcessAsync("test", options, cts.Token)
        );
    }

    [Fact]
    public async Task ProcessAsync_StepCancelsCallerTokenThenThrows_Propagates()
    {
        using var cts = new CancellationTokenSource();

        var options = new PipelineOptions
        {
            PluginPostProcessors =
            [
                new PluginPostProcessor(
                    100,
                    (_, _) =>
                    {
                        // ReSharper disable AccessToDisposedClosure -- runs synchronously while ProcessAsync is awaited, before the using disposes cts.
                        cts.Cancel();
                        throw new OperationCanceledException(cts.Token);
                        // ReSharper restore AccessToDisposedClosure
                    }
                ),
            ],
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            _sut.ProcessAsync("test", options, cts.Token)
        );
    }

    [Fact]
    public async Task ProcessAsync_StatusCallback_CalledForLlmAndTranslation()
    {
        var statusCalls = new List<string>();

        var options = new PipelineOptions
        {
            LlmHandler = (text, _) => Task.FromResult(text),
            TranslationHandler = (text, _, _, _) => Task.FromResult(text),
            TranslationTarget = "fr",
            DetectedLanguage = "en",
            StatusCallback = status =>
            {
                statusCalls.Add(status);
                return Task.CompletedTask;
            },
        };

        await _sut.ProcessAsync("test", options);

        Assert.Contains("AI", statusCalls);
        Assert.Contains("Translation", statusCalls);
    }

    [Fact]
    public async Task ProcessAsync_TranslationAlwaysLast()
    {
        var executionOrder = new List<string>();

        var options = new PipelineOptions
        {
            DictionaryCorrector = text =>
            {
                executionOrder.Add("Dictionary");
                return text;
            },
            TranslationHandler = (text, _, _, _) =>
            {
                executionOrder.Add("Translation");
                return Task.FromResult(text);
            },
            TranslationTarget = "fr",
            DetectedLanguage = "en",
        };

        await _sut.ProcessAsync("test", options);

        Assert.Equal("Dictionary", executionOrder[0]);
        Assert.Equal("Translation", executionOrder[1]);
    }

    [Fact]
    public async Task ProcessAsync_VocabularyBoosting_RunsBeforeDictionary()
    {
        var executionOrder = new List<string>();

        var options = new PipelineOptions
        {
            VocabularyBooster = text =>
            {
                executionOrder.Add("Boosting");
                return text.Replace("type whisper", "TypeWhisper");
            },
            DictionaryCorrector = text =>
            {
                executionOrder.Add("Dictionary");
                return text.Replace("TypeWhisper", "TYPEWHISPER");
            },
        };

        var result = await _sut.ProcessAsync("type whisper", options);

        Assert.Equal(["Boosting", "Dictionary"], executionOrder);
        Assert.Equal("TYPEWHISPER", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_VocabularyBoostingDisabled_LeavesTextUnchanged()
    {
        var options = new PipelineOptions { DictionaryCorrector = text => text };

        var result = await _sut.ProcessAsync("type whisper", options);

        Assert.Equal("type whisper", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_OutlookFormatting_DoesNotEmitHtmlTags()
    {
        var options = new PipelineOptions
        {
            TranscriptionNumberNormalizationEnabled = false,
            AppFormatter = AppFormatterService.Format,
            TargetProcessName = "OUTLOOK",
        };

        var result = await _sut.ProcessAsync("- one\n- two", options);

        Assert.Equal("- one\n- two", result.Text);
        Assert.DoesNotContain("<", result.Text);
        Assert.DoesNotContain(">", result.Text);
    }

    [Fact]
    public async Task ProcessAsync_ReportsStepCompletedForEveryStepWithOutcome()
    {
        var completed = new List<(string Name, TimeSpan Elapsed, bool Succeeded)>();
        var result = await _sut.ProcessAsync("hello", new PipelineOptions
        {
            PluginPostProcessors = [
                new PluginPostProcessor(10, (text, _) => Task.FromResult(text + "!")),
                new PluginPostProcessor(20, (_, _) => throw new InvalidOperationException("boom"))],
            StepCompleted = (name, elapsed, succeeded) => completed.Add((name, elapsed, succeeded)),
        });

        Assert.Equal(result.Steps.Select(step => step.Name), completed.Select(step => step.Name));
        Assert.Equal(result.Steps.Select(step => step.Succeeded), completed.Select(step => step.Succeeded));
        Assert.Contains(completed, step => step is { Name: "Plugin(20)", Succeeded: false });
        Assert.All(completed, step => Assert.True(step.Elapsed >= TimeSpan.Zero));
    }

    [Fact]
    public async Task ProcessAsync_ReportedFailureKeepsTheTextAndFailsOnlyThatStep()
    {
        string? reported = null;
        var completed = new List<(string Name, bool Succeeded)>();

        var result = await _sut.ProcessAsync("hello", new PipelineOptions
        {
            PluginPostProcessors =
            [
                new PluginPostProcessor(10, (text, _) =>
                {
                    reported = "script failed";
                    return Task.FromResult(text + "!");
                }),
                new PluginPostProcessor(20, (_, _) =>
                {
                    reported = "script failed";
                    throw new InvalidOperationException("boom");
                }),
                new PluginPostProcessor(30, (text, _) => Task.FromResult(text + "?")),
            ],
            TakeReportedFailure = () =>
            {
                var failure = reported;
                reported = null;
                return failure;
            },
            StepCompleted = (name, _, succeeded) => completed.Add((name, succeeded)),
        });

        Assert.Equal("hello!?", result.Text);
        Assert.Equal(
            [
                new PostProcessingStepResult("Plugin(10)", true, false, "script failed"),
                new PostProcessingStepResult("Plugin(20)", false, false, "boom"),
                new PostProcessingStepResult("Plugin(30)", true),
            ],
            result.Steps.Where(step => step.Name.StartsWith(PostProcessingStepNames.PluginPrefix, StringComparison.Ordinal)));
        Assert.Contains(("Plugin(10)", false), completed);
        Assert.Contains(("Plugin(30)", true), completed);
    }

    [Fact]
    public async Task ProcessAsync_ThrowingStepCompletedObserverDoesNotDuplicateOrFailSteps()
    {
        var result = await _sut.ProcessAsync("hello", new PipelineOptions
        {
            PluginPostProcessors = [new PluginPostProcessor(10, (text, _) => Task.FromResult(text + "!"))],
            StepCompleted = (_, _, _) => throw new InvalidOperationException("observer"),
        });

        Assert.Equal("hello!", result.Text);
        var step = Assert.Single(result.Steps, s => s.Name == "Plugin(10)");
        Assert.True(step.Succeeded);
    }

    [Theory]
    [InlineData("hello", "\nHELLO\n", "HELLO")]
    [InlineData("hello", "HELLO\r\n", "HELLO")]
    [InlineData("hello\n", "HELLO\n", "HELLO\n")]
    [InlineData("hello\n", "HELLO\n\n", "HELLO\n")]
    [InlineData("hello\n", "HELLO", "HELLO")]
    [InlineData("hello", "  HELLO ", "  HELLO ")]
    [InlineData("hello", "one\ntwo", "one\ntwo")]
    [InlineData("hello", "\n", "")]
    [InlineData("umm\n", "\n", "\n")]
    [InlineData("hello\r\n", "HELLO\n\n", "HELLO\r\n")]
    [InlineData("\r\nhello", "\n\nHELLO", "\r\nHELLO")]
    [InlineData("umm\r\n", "\n\n", "\r\n")]
    [InlineData("hello\n", "HELLO\r\n", "HELLO\r\n")]
    public async Task ProcessAsync_ExternalStep_CannotAddLineBreaksAtTheEdges(string input, string output, string expected)
    {
        PipelineOptions[] steps =
        [
            new() { LlmHandler = (_, _) => Task.FromResult(output) },
            new() { TranslationHandler = (_, _, _, _) => Task.FromResult(output), TranslationTarget = "de" },
            new() { PluginPostProcessors = [new PluginPostProcessor(400, (_, _) => Task.FromResult(output))] },
        ];

        foreach (var options in steps)
        {
            Assert.Equal(expected, (await new PostProcessingPipeline().ProcessAsync(input, options)).Text);
        }
    }
}
