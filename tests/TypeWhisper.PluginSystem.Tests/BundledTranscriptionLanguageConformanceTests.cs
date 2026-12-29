extern alias CohereTranscribe;
extern alias GigaAm;
extern alias SherpaOnnx;

using System.Text.Json;
using TypeWhisper.Linux.Services;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Plugin.AssemblyAi;
using TypeWhisper.Plugin.CloudflareAsr;
using TypeWhisper.Plugin.Cohere;
using TypeWhisper.Plugin.Deepgram;
using TypeWhisper.Plugin.ElevenLabs;
using TypeWhisper.Plugin.FishAudio;
using TypeWhisper.Plugin.Gemini;
using TypeWhisper.Plugin.Gladia;
using TypeWhisper.Plugin.GoogleCloudStt;
using TypeWhisper.Plugin.Groq;
using TypeWhisper.Plugin.Meta;
using TypeWhisper.Plugin.MicrosoftAi;
using TypeWhisper.Plugin.OpenAi;
using TypeWhisper.Plugin.OpenAiCompatible;
using TypeWhisper.Plugin.OpenRouter;
using TypeWhisper.Plugin.Qwen3Stt;
using TypeWhisper.Plugin.Reson8;
using TypeWhisper.Plugin.SmallestAi;
using TypeWhisper.Plugin.Soniox;
using TypeWhisper.Plugin.Speechmatics;
using TypeWhisper.Plugin.Voxtral;
using TypeWhisper.Plugin.WhisperCpp;
using TypeWhisper.Plugin.Xai;
using TypeWhisper.Plugin.Zoom;
using CohereTranscribePlugin = CohereTranscribe::TypeWhisper.Plugin.CohereTranscribe.CohereTranscribePlugin;
using GigaAmPlugin = GigaAm::TypeWhisper.Plugin.GigaAm.GigaAmPlugin;
using SherpaOnnxPlugin = SherpaOnnx::TypeWhisper.Plugin.SherpaOnnx.SherpaOnnxPlugin;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class BundledTranscriptionLanguageConformanceTests
{
    private static readonly JsonSerializerOptions s_jsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly string[] s_automaticInputs = [" auto ", "AUTO", "auto"];
    private static readonly string[] s_invalidInputs = ["zz-QQ-!!", "notalang"];
    private static readonly (string Raw, string Canonical)[] s_explicitInputs =
    [
        ("en", "en"),
        ("de-DE", "de-DE"),
        ("zh-Hans-CN", "zh-Hans-CN"),
    ];

    [Fact]
    public void EveryBundledRole_ConformsToLanguageSelectionMatrix()
    {
        var roles = CreateBundledRoles();
        try
        {
            // A new transcription plugin must also be added to CreateBundledRoles.
            Assert.Equal(
                TranscriptionPluginClasses(),
                roles.Select(role => role.GetType().FullName!).Order(StringComparer.Ordinal)
            );
            Assert.Distinct(roles.Select(role => role.ProviderId));

            // Role-independent, so assert once, outside the loop below.
            Assert.False(LanguageSelection.TryParse("", out _));
            Assert.False(LanguageSelection.TryParse("   ", out _));
            foreach (var raw in s_invalidInputs)
            {
                Assert.False(LanguageSelection.TryParse(raw, out _));
            }

            foreach (var role in roles)
            {
                var capabilities = Assert.IsType<ITranscriptionLanguageSelectionCapabilities>(
                    role,
                    exactMatch: false
                );
                Assert.NotEqual(
                    LanguageSelectionSupport.Unknown,
                    capabilities.AutomaticDetectionSupport
                );
                Assert.NotEqual(
                    LanguageSelectionSupport.Unknown,
                    capabilities.ExplicitSelectionSupport
                );

                foreach (var raw in s_automaticInputs)
                {
                    Assert.True(LanguageSelection.TryParse(raw, out var selection));
                    Assert.True(selection.IsAutomatic);
                    AssertConversion(
                        role,
                        selection,
                        capabilities.AutomaticDetectionSupport,
                        null
                    );
                }

                foreach (var (raw, canonical) in s_explicitInputs)
                {
                    Assert.True(LanguageSelection.TryParse(raw, out var selection));
                    AssertConversion(
                        role,
                        selection,
                        capabilities.ExplicitSelectionSupport,
                        canonical
                    );
                }
            }
        }
        finally
        {
            foreach (var disposable in roles.OfType<IDisposable>())
            {
                disposable.Dispose();
            }
        }
    }

    [Fact]
    public void ModelDependentRoles_AdvertiseCurrentModelCapabilities()
    {
        // Deepgram accepts automatic detection on every model, so switching
        // models must not start rejecting it.
        using var deepgram = new DeepgramPlugin();
        foreach (var model in new[] { "nova-3", "nova-2" })
        {
            deepgram.SelectModel(model);
            Assert.Equal(
                LanguageSelectionSupport.Supported,
                deepgram.AutomaticDetectionSupport
            );
            Assert.Null(deepgram.ToLegacyLanguage(LanguageSelection.Automatic));
        }

        // Cloudflare's original Whisper only auto-detects; Turbo also takes an explicit language.
        using var cloudflare = new CloudflareAsrPlugin();
        cloudflare.SelectModel("whisper");
        Assert.True(cloudflare.ResolveEffectiveSelection(LanguageSelection.Explicit("de")).IsAutomatic);
        cloudflare.SelectModel("whisper-large-v3-turbo");
        Assert.Equal(
            "de",
            cloudflare.ToLegacyLanguage(LanguageSelection.Explicit("de-DE"))
        );
        Assert.Throws<TranscriptionLanguageNotSupportedException>(
            () => cloudflare.ToLegacyLanguage(LanguageSelection.Explicit("tlh"))
        );

        using var sherpa = new SherpaOnnxPlugin();
        sherpa.SelectModel("parakeet-tdt-0.6b");
        Assert.Equal(
            LanguageSelectionSupport.Supported,
            sherpa.AutomaticDetectionSupport
        );
        Assert.Equal(
            LanguageSelectionSupport.Unsupported,
            sherpa.ExplicitSelectionSupport
        );
        sherpa.SelectModel("canary-180m-flash");
        AssertNoDetection(sherpa);
        Assert.Equal(
            LanguageSelectionSupport.Supported,
            sherpa.ExplicitSelectionSupport
        );
        Assert.Equal(["en", "de", "fr", "es"], sherpa.SupportedLanguages);
        Assert.Equal(
            "de",
            sherpa.ToLegacyLanguage(LanguageSelection.Explicit("DE"))
        );
        Assert.Throws<TranscriptionLanguageNotSupportedException>(
            () => sherpa.ToLegacyLanguage(LanguageSelection.Explicit("it"))
        );
        // Canary lists base codes only, so a regional tag folds to its base.
        Assert.Equal(
            "en",
            sherpa.ToLegacyLanguage(LanguageSelection.Explicit("en-US"))
        );
    }

    private static void AssertNoDetection(ITranscriptionEngineRole role)
    {
        var capabilities = Assert.IsType<ITranscriptionLanguageSelectionCapabilities>(
            role,
            exactMatch: false
        );
        Assert.Equal(
            LanguageSelectionSupport.Unsupported,
            capabilities.AutomaticDetectionSupport
        );
        Assert.Throws<LanguageSelectionNotSupportedException>(
            () => role.ToLegacyLanguage(LanguageSelection.Automatic)
        );
    }

    private static void AssertConversion(
        ITranscriptionEngineRole role,
        LanguageSelection selection,
        LanguageSelectionSupport support,
        string? expected
    )
    {
        if (support == LanguageSelectionSupport.Unsupported)
        {
            var capabilities = (ITranscriptionLanguageSelectionCapabilities)role;
            if (
                !selection.IsAutomatic
                && capabilities.AutomaticDetectionSupport != LanguageSelectionSupport.Unsupported
            )
            {
                // An auto-only model detects the saved language itself, so the explicit choice degrades to automatic.
                Assert.Null(role.ToLegacyLanguage(selection));
                return;
            }

            Assert.Throws<LanguageSelectionNotSupportedException>(
                () => role.ToLegacyLanguage(selection)
            );
            return;
        }

        if (
            !selection.IsAutomatic
            && role.SupportedLanguages.Count > 0
            && !role.SupportedLanguages.Contains(
                selection.LanguageTag!,
                StringComparer.OrdinalIgnoreCase
            )
        )
        {
            // Base-only lists fold a regional tag to its base; any regional entry keeps the list strict.
            var separator = selection.LanguageTag!.IndexOf('-');
            var baseTag = separator >= 0 ? selection.LanguageTag[..separator] : null;
            if (
                baseTag is not null
                && role.SupportedLanguages.Contains(baseTag, StringComparer.OrdinalIgnoreCase)
                && !role.SupportedLanguages.Any(tag => tag.Contains('-'))
            )
            {
                Assert.Equal(baseTag, role.ToLegacyLanguage(selection));
                return;
            }

            Assert.Throws<TranscriptionLanguageNotSupportedException>(
                () => role.ToLegacyLanguage(selection)
            );
            return;
        }

        Assert.Equal(expected, role.ToLegacyLanguage(selection));
    }

    private static string[] TranscriptionPluginClasses() =>
        PluginCatalogTestData
            .Catalog.Plugins.Select(entry =>
                Path.Join(
                    Path.GetDirectoryName(PluginCatalogTestData.GetFullPath(entry.ProjectPath)),
                    PluginManifest.FileName
                )
            )
            .Select(path =>
                JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(path), s_jsonOptions)!
            )
            .Where(manifest => manifest.Categories!.Contains(PluginCategory.Transcription))
            .Select(manifest => manifest.PluginClass)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static List<ITranscriptionEngineRole> CreateBundledRoles()
    {
        var roles = new List<ITranscriptionEngineRole>
        {
            new AssemblyAiPlugin(),
            new CloudflareAsrPlugin(),
            new CoherePlugin(),
            new CohereTranscribePlugin(),
            new DeepgramPlugin(),
            new ElevenLabsPlugin(),
            new FishAudioPlugin(),
            new GeminiPlugin(),
            new GigaAmPlugin(),
            new GladiaPlugin(),
            new GoogleCloudSttPlugin(),
            new GroqPlugin(),
            new MetaPlugin(),
            new MicrosoftAiPlugin(),
            new OpenAiPlugin(),
            new OpenAiCompatiblePlugin(),
            new OpenRouterPlugin(),
            new Qwen3SttPlugin(),
            new Reson8Plugin(),
            new SherpaOnnxPlugin(),
            new SmallestAiPlugin(),
            new SonioxPlugin(),
            new SpeechmaticsPlugin(),
            new VoxtralPlugin(),
            new WhisperCppPlugin(),
            new XaiPlugin(),
            new ZoomPlugin(),
        };

        foreach (var role in roles.Where(role => role.SelectedModelId is null))
        {
            if (role.TranscriptionModels.Count > 0)
            {
                role.SelectModel(role.TranscriptionModels[0].Id);
            }
        }

        return roles;
    }
}
