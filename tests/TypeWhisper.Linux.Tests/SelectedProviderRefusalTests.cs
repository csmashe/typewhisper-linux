using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>
///     The flows that spend a recording before the LLM runs refuse a selection that cannot serve
///     the request up front, and the streaming path reports a configuration failure instead of
///     retrying it as a batch request.
/// </summary>
public sealed class SelectedProviderRefusalTests : IDisposable
{
    private readonly string _tempDir = TestPaths.CreateTempDirectory(
        "TypeWhisper.SelectedProviderRefusalTests"
    );

    public void Dispose()
    {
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
    public void TransformSelection_NoProvider_UsesLocalizedConfigurationMessage()
    {
        using var pluginManager = CreatePluginManager();
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        var processing = new PromptProcessingService(
            pluginManager, settings.Object, new MemoryService(pluginManager)
        );

        Assert.Equal(
            Loc.Instance["Prompts.NoProviderConfigure"],
            TransformSelectionService.DescribeProviderRefusal(processing)
        );
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("unknown")]
    [InlineData("MODEL-R")]
    public void SelectedModel_RejectsBlankOrUnknownButAllowsKnownAndUnfetchedCatalogs(string modelId)
    {
        var ready = new FakeProvider("com.test.ready", "Ready Provider", "model-r");
        using var pluginManager = CreatePluginManager(ready);
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        var processing = new PromptProcessingService(
            pluginManager, settings.Object, new MemoryService(pluginManager)
        );

        Assert.Null(processing.TryDescribeSelectedProviderProblem("plugin:com.test.ready:model-r"));
        // A model the installed provider no longer offers is named as such, not as a missing provider.
        Assert.Equal(
            string.IsNullOrWhiteSpace(modelId)
                ? Loc.Instance.GetString("Prompts.SelectedProviderMissing", $"com.test.ready · {modelId}")
                : Loc.Instance.GetString("Prompts.SelectedModelMissing", modelId, "Ready Provider"),
            processing.TryDescribeSelectedProviderProblem($"plugin:com.test.ready:{modelId}")
        );

        ready.SupportedModels = [];
        Assert.Null(processing.TryDescribeSelectedProviderProblem("plugin:com.test.ready:unfetched"));
    }

    [Theory]
    [InlineData("alias", "alias")]
    [InlineData("retired", "model-r")]
    public async Task SelectedModel_MissingFromTheList_SendsTheModelTheProviderNames(string saved, string sent)
    {
        var ready = new FakeProvider("com.test.ready", "Ready Provider", "model-r")
        {
            Substitute = model => model == "retired" ? "model-r" : model,
        };
        using var pluginManager = CreatePluginManager(ready);
        var selection = $"plugin:com.test.ready:{saved}";
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings { DefaultLlmProvider = selection });
        var processing = new PromptProcessingService(
            pluginManager, settings.Object, new MemoryService(pluginManager)
        );
        var action = new PromptAction { Id = "rewrite", Name = "Rewrite", SystemPrompt = "Rewrite this" };

        Assert.Null(processing.TryDescribeSelectedProviderProblem(selection));
        Assert.Equal(
            $"processed:Ready Provider:{sent}:hello",
            await processing.ProcessAsync(action, "hello", ct: CancellationToken.None, wrapInput: false)
        );
        LlmSelectionMigration.Apply(pluginManager.LlmProviders, settings.Object);
        Assert.Equal(selection, settings.Object.Current.DefaultLlmProvider);
    }

    [Fact]
    public async Task SelectedModel_ThatTheProviderResolvesToAListedModelServesTheRequest()
    {
        var ready = new FakeProvider("com.test.ready", "Ready Provider", "model-r")
        {
            Resolver = model => model switch
            {
                "model-r-latest" => "model-r",
                "retired" => "not-listed",
                _ => null,
            },
        };
        using var pluginManager = CreatePluginManager(ready);
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        var processing = new PromptProcessingService(
            pluginManager, settings.Object, new MemoryService(pluginManager)
        );
        var action = new PromptAction
        {
            Id = "rewrite",
            Name = "Rewrite",
            SystemPrompt = "Rewrite this",
            ProviderOverride = "plugin:com.test.ready:model-r-latest",
        };

        Assert.Null(processing.TryDescribeSelectedProviderProblem("plugin:com.test.ready:model-r-latest"));
        Assert.Equal(
            "processed:Ready Provider:model-r:hello",
            await processing.ProcessAsync(action, "hello", ct: CancellationToken.None, wrapInput: false)
        );
        // A resolution outside the listed models is still a missing model.
        Assert.Equal(
            Loc.Instance.GetString("Prompts.SelectedModelMissing", "retired", "Ready Provider"),
            processing.TryDescribeSelectedProviderProblem("plugin:com.test.ready:retired")
        );
    }

    [Fact]
    public void SelectedModel_OnUnavailableProvider_ReportsUnavailabilityFirst()
    {
        var signedOut = new FakeProvider("com.test.cli", "CLI Provider", "model-c") { IsAvailable = false };
        using var pluginManager = CreatePluginManager(signedOut);
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        var processing = new PromptProcessingService(
            pluginManager, settings.Object, new MemoryService(pluginManager)
        );

        Assert.Equal(
            Loc.Instance.GetString("Prompts.SelectedProviderUnavailable", "CLI Provider"),
            processing.TryDescribeSelectedProviderProblem("plugin:com.test.cli:retired-model")
        );
    }

    [Fact]
    public void TransformSelection_RefusesUnavailableDefaultProvider_BeforeRecording()
    {
        var signedOut = new FakeProvider("com.test.cli", "CLI Provider", "default")
        {
            IsAvailable = false,
        };
        var ready = new FakeProvider("com.test.ready", "Ready Provider", "model-r");
        using var pluginManager = CreatePluginManager(signedOut, ready);
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { DefaultLlmProvider = "plugin:com.test.cli:default" }
        );
        var processing = new PromptProcessingService(
            pluginManager,
            settings.Object,
            new MemoryService(pluginManager)
        );

        var refusal = TransformSelectionService.DescribeProviderRefusal(processing);

        Assert.Equal(
            Loc.Instance.GetString("Prompts.SelectedProviderUnavailable", "CLI Provider"),
            refusal
        );
    }

    [Fact]
    public void TransformSelection_ProceedsWhenTheSelectedProviderCanServe()
    {
        var ready = new FakeProvider("com.test.ready", "Ready Provider", "model-r");
        using var pluginManager = CreatePluginManager(ready);
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { DefaultLlmProvider = "plugin:com.test.ready:model-r" }
        );
        var processing = new PromptProcessingService(
            pluginManager,
            settings.Object,
            new MemoryService(pluginManager)
        );

        Assert.Null(TransformSelectionService.DescribeProviderRefusal(processing));
    }

    // Only a forced-profile (profile hotkey) start knows its profile before the microphone opens;
    // an ordinary start matches after, and reports the same problem through the failure path.
    [Fact]
    public void ProfilePromptAction_ForcedProfileStart_RefusesBeforeTheMicrophoneOpens()
    {
        var ready = new FakeProvider("com.test.ready", "Ready Provider", "model-r");
        using var pluginManager = CreatePluginManager(ready);
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        var processing = new PromptProcessingService(
            pluginManager,
            settings.Object,
            new MemoryService(pluginManager)
        );
        var profile = new Profile { Id = "p1", Name = "Work", PromptActionId = "rewrite" };
        var actions = new[]
        {
            new PromptAction
            {
                Id = "rewrite",
                Name = "Rewrite",
                SystemPrompt = "Rewrite this",
                ProviderOverride = "plugin:com.test.uninstalled:model-u",
            },
        };

        var problem = DictationOrchestrator.DescribeProfilePromptActionProviderProblem(
            profile,
            actions,
            processing
        );

        Assert.Equal(
            Loc.Instance.GetString(
                "Prompts.SelectedProviderMissing",
                "com.test.uninstalled · model-u"
            ),
            problem
        );
    }

    [Fact]
    public void ProfilePromptAction_WithNoBoundAction_DoesNotRefuse()
    {
        using var pluginManager = CreatePluginManager();
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        var processing = new PromptProcessingService(
            pluginManager,
            settings.Object,
            new MemoryService(pluginManager)
        );

        Assert.Null(
            DictationOrchestrator.DescribeProfilePromptActionProviderProblem(
                new Profile { Id = "p1", Name = "Work" },
                [],
                processing
            )
        );
    }

    [Fact]
    public async Task StreamingConfigurationFailure_SurfacesInsteadOfRetryingAsBatch()
    {
        var signedOut = new FakeProvider("com.test.cli", "CLI Provider", "default")
        {
            IsAvailable = false,
        };
        using var pluginManager = CreatePluginManager(signedOut);
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        var processing = new PromptProcessingService(
            pluginManager,
            settings.Object,
            new MemoryService(pluginManager)
        );
        var action = new PromptAction
        {
            Id = "rewrite",
            Name = "Rewrite",
            SystemPrompt = "Rewrite this",
            ProviderOverride = "plugin:com.test.cli:default",
        };
        var batchRuns = 0;

        var error = await Assert.ThrowsAsync<PluginRequestException>(() =>
            DictationOrchestrator.RunPromptActionStreamWithFallbackAsync(
                processing.ProcessStreamingAsync(action, "hello", ct: CancellationToken.None),
                () =>
                {
                    batchRuns++;
                    return Task.FromResult("batch");
                },
                _ => { },
                CancellationToken.None
            )
        );

        Assert.Equal(PluginRequestFailureKind.Configuration, error.FailureKind);
        Assert.False(error.IsTransient);
        Assert.Equal(
            Loc.Instance.GetString("Prompts.SelectedProviderUnavailable", "CLI Provider"),
            error.Message
        );
        Assert.Equal(0, batchRuns);
        // The dictation failure handler shows an InvalidOperationException's own message, so a
        // provider problem found after a context match still names the provider in the overlay.
        Assert.IsType<InvalidOperationException>(error, exactMatch: false);
    }

    [Theory]
    [InlineData(PluginRequestFailureKind.InvalidRequest)]
    [InlineData(PluginRequestFailureKind.Unknown)]
    public async Task StreamingCompatibilityFailure_StillFallsBackToBatch(PluginRequestFailureKind kind)
    {
        var batchRuns = 0;

        var outcome = await DictationOrchestrator.RunPromptActionStreamWithFallbackAsync(
            FaultingStream(
                new PluginRequestException(
                    "streaming is not supported here",
                    kind,
                    isTransient: false
                )
            ),
            () =>
            {
                batchRuns++;
                return Task.FromResult("batch");
            },
            _ => { },
            CancellationToken.None
        );

        // A gateway can reject stream=true or fail to parse its stream response while
        // still supporting a batch request, provided no output has started.
        Assert.Equal("batch", outcome.Text);
        Assert.True(outcome.StreamFaulted);
        Assert.Equal(1, batchRuns);
    }

    [Fact]
    public async Task StreamingCreditDenial_SurfacesInsteadOfRetryingAsBatch()
    {
        var batchRuns = 0;

        // OpenAiApiHelper classifies an unlisted 4xx such as 402 as InvalidRequest.
        var error = await Assert.ThrowsAsync<PluginRequestException>(() =>
            DictationOrchestrator.RunPromptActionStreamWithFallbackAsync(
                FaultingStream(
                    new PluginRequestException(
                        "API error 402: credits depleted",
                        PluginRequestFailureKind.InvalidRequest,
                        402
                    )
                ),
                () =>
                {
                    batchRuns++;
                    return Task.FromResult("batch");
                },
                _ => { },
                CancellationToken.None
            )
        );

        Assert.Equal(402, error.HttpStatusCode);
        Assert.Equal(0, batchRuns);
    }

    [Fact]
    public void TwoBrokenSelections_LogOneEntryEach_WhenTheyAlternate()
    {
        var signedOut = new FakeProvider("com.test.cli", "CLI Provider", "default")
        {
            IsAvailable = false,
        };
        using var pluginManager = CreatePluginManager(signedOut);
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { DefaultLlmProvider = "plugin:com.test.cli:default" }
        );
        var errorLog = new RecordingErrorLogService();
        var processing = new PromptProcessingService(
            pluginManager,
            settings.Object,
            new MemoryService(pluginManager),
            errorLog
        );

        // An unavailable default and a prompt override on an uninstalled provider, hit alternately.
        for (var round = 0; round < 2; round++)
        {
            processing.TryDescribeSelectedProviderProblem();
            processing.TryDescribeSelectedProviderProblem("plugin:com.test.uninstalled:model-u");
        }

        Assert.Equal(
            new[]
            {
                Loc.Instance.GetString("Prompts.SelectedProviderUnavailable", "CLI Provider"),
                Loc.Instance.GetString(
                    "Prompts.SelectedProviderMissing",
                    "com.test.uninstalled · model-u"
                ),
            },
            errorLog.AddedEntries.Select(entry => entry.Message).ToArray()
        );
    }

    private static async IAsyncEnumerable<string> FaultingStream(Exception failure)
    {
        await Task.Yield();
        // A server rejecting streaming has not produced a token. Once output has
        // started, recovery intentionally refuses to restart the request as batch.
        if (failure is not null)
            throw failure;
        yield break;
    }

    [Fact]
    public async Task ConfigurationFailure_LogsOnePromptEntryPerDistinctMessage()
    {
        var signedOut = new FakeProvider("com.test.cli", "CLI Provider", "default")
        {
            IsAvailable = false,
        };
        using var pluginManager = CreatePluginManager(signedOut);
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { DefaultLlmProvider = "plugin:com.test.cli:default" }
        );
        var errorLog = new RecordingErrorLogService();
        var processing = new PromptProcessingService(
            pluginManager,
            settings.Object,
            new MemoryService(pluginManager),
            errorLog
        );
        var action = new PromptAction
        {
            Id = "rewrite",
            Name = "Rewrite",
            SystemPrompt = "Rewrite this",
        };

        // Three dictations against the same broken configuration.
        processing.TryDescribeSelectedProviderProblem();
        await Assert.ThrowsAsync<PluginRequestException>(() =>
            processing.ProcessAsync(action, "hello", ct: CancellationToken.None)
        );
        processing.TryDescribeSelectedProviderProblem();

        var entry = Assert.Single(errorLog.AddedEntries);
        Assert.Equal(ErrorCategory.Prompt, entry.Category);
        Assert.Equal(
            Loc.Instance.GetString("Prompts.SelectedProviderUnavailable", "CLI Provider"),
            entry.Message
        );
    }

    private PluginManager CreatePluginManager(params FakeProvider[] providers)
    {
        return TestPluginManagerFactory.Create(
            providers,
            loadedPlugins: providers
                .Select(provider =>
                    TestPluginManagerFactory.CreateLoadedPlugin(
                        _tempDir,
                        provider.PluginId,
                        provider
                    )
                )
                .ToList()
        );
    }

    private sealed class RecordingErrorLogService : IErrorLogService
    {
        public List<(string Message, string Category)> AddedEntries { get; } = [];

        public IReadOnlyList<ErrorLogEntry> Entries => [];

        public event Action? EntriesChanged;

        public void AddEntry(string message, string category = ErrorCategory.General)
        {
            AddedEntries.Add((message, category));
            EntriesChanged?.Invoke();
        }

        public void ClearAll()
        {
            AddedEntries.Clear();
            EntriesChanged?.Invoke();
        }

        public string ExportDiagnostics()
        {
            return string.Empty;
        }
    }

    private sealed class FakeProvider : ILlmProviderPlugin
    {
        public FakeProvider(string pluginId, string providerName, string modelId)
        {
            PluginId = pluginId;
            ProviderName = providerName;
            SupportedModels = [new PluginModelInfo(modelId, modelId.ToUpperInvariant())];
        }

        public string PluginId { get; }
        public string PluginName => ProviderName;
        public string PluginVersion => "1.0.0";
        public string ProviderName { get; }
        public bool IsAvailable { get; init; } = true;
        public IReadOnlyList<PluginModelInfo> SupportedModels { get; set; }
        public Func<string, string?>? Resolver { get; init; }

        public string? ResolveSavedModelId(string modelId) => Resolver?.Invoke(modelId);
        public Func<string, string?>? Substitute { get; init; }
        public string? ModelForUnlistedSelection(string modelId) => Substitute?.Invoke(modelId);

        public Task ActivateAsync(IPluginHostServices host)
        {
            return Task.CompletedTask;
        }

        public Task DeactivateAsync()
        {
            return Task.CompletedTask;
        }

        public Task<string> ProcessAsync(
            string systemPrompt,
            string userText,
            string model,
            CancellationToken ct
        )
        {
            return Task.FromResult($"processed:{ProviderName}:{model}:{userText}");
        }

        public void Dispose() { }
    }
}
