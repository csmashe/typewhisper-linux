using System.Diagnostics;
using System.Text.RegularExpressions;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Extracts lasting personal facts from dictated speech via an LLM and
///     stores them in the configured memory plugin. Facts are queried at
///     prompt-processing time to inject relevant context into LLM requests.
/// </summary>
public sealed partial class MemoryService
{
    private const int MinTextLength = 30;
    internal const int MaxRecalledFacts = 5;
    internal const int MaxFactLength = 1600;


    private const string ExtractionPrompt = """
                                            Extract any lasting personal facts from the following transcribed speech.
                                            Facts include: names, job titles, preferences, locations, relationships,
                                            projects, tools used, responsibilities, or recurring topics.

                                            Return ONLY the facts as a bullet list (one per line, starting with "- ").
                                            If there are no lasting facts, return exactly "NONE".
                                            Do not include temporary information like meeting times or deadlines.
                                            """;

    // Per-session rate-limit: extraction is an LLM call and should not fire
    // on every short dictation. 30 s is long enough to batch conversational
    // speech but short enough that a single long session still gets facts
    // extracted in a timely manner.
    private static readonly TimeSpan s_cooldown = TimeSpan.FromSeconds(30);

    private readonly PluginManager _pluginManager;
    private DateTime _lastExtraction = DateTime.MinValue;

    public MemoryService(PluginManager pluginManager)
    {
        _pluginManager = pluginManager;
    }

    /// <summary>
    ///     Checks whether <paramref name="text" /> is to be extracted and starts the pause before the next
    ///     extraction. Calls no plugin, so a dictation can claim it in its turn and the earlier text wins.
    /// </summary>
    public bool TryClaimExtraction(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length < MinTextLength
            || DateTime.UtcNow - _lastExtraction < s_cooldown
            || _pluginManager.GetPlugins<IMemoryStoragePlugin>().Count == 0)
        {
            return false;
        }

        _lastExtraction = DateTime.UtcNow;
        return true;
    }

    /// <summary>
    ///     Extracts from a text that <see cref="TryClaimExtraction" /> accepted. Off the caller's thread,
    ///     because a plugin that blocks must not hold up the dictation.
    /// </summary>
    public Task ExtractAndStoreAsync(
        string text,
        ILlmProviderRole llm,
        string model,
        LlmCallCapture? capture = null,
        CancellationToken ct = default
    ) => Task.Run(() => ExtractCoreAsync(text, llm, model, capture, ct), CancellationToken.None);

    private async Task ExtractCoreAsync(
        string text,
        ILlmProviderRole llm,
        string model,
        LlmCallCapture? capture,
        CancellationToken ct
    )
    {
        var plugins = _pluginManager.GetPlugins<IMemoryStoragePlugin>();
        if (plugins.Count == 0)
        {
            return;
        }

        var memoryPlugin = plugins[0];
        try
        {
            // Record before the call so a mid-request fault is still captured.
            var provenance = RecordProvenance(capture, llm, model, text);

            var result = await llm.ProcessAsync(ExtractionPrompt, text, model, ct);
            provenance?.ResponseReceived = result;

            if (
                string.IsNullOrWhiteSpace(result)
                || result.Trim().Equals("NONE", StringComparison.OrdinalIgnoreCase)
            )
            {
                return;
            }

            var facts = result
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => line.StartsWith("- ", StringComparison.Ordinal))
                .Select(line => line[2..].Trim())
                .Where(fact => fact.Length > 5);

            foreach (var fact in facts)
            {
                try
                {
                    await memoryPlugin.StoreAsync(fact, ct);
                }
                catch (ArgumentException ex)
                {
                    // One fact the plugin rejects (e.g. too long) must not drop the rest.
                    Debug.WriteLine($"[MemoryService] skipped invalid fact: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[MemoryService] extraction failed: {ex.Message}");
        }
    }

    // Mirrors PromptProcessingService.RecordProvenance for the extraction call:
    // records that memory extraction also sent the dictation text to an LLM and
    // returns the entry so the caller can attach the response (null when capture
    // is disabled).
    private LlmCallProvenance? RecordProvenance(
        LlmCallCapture? capture,
        ILlmProviderRole provider,
        string modelId,
        string userPrompt
    )
    {
        if (capture is null)
        {
            return null;
        }

        var providerId = provider.GetLlmSelectionId();
        // Look the plugin up by its owning plugin ID: a profile-backed role's
        // selection ID is the profile's, which matches no manifest ID.
        var plugin = _pluginManager.GetPlugin(provider.PluginId);
        var ranLocally = plugin?.Metadata.RanLocally ?? false;

        var provenance = new LlmCallProvenance
        {
            Stage = "Memory",
            SystemPromptSent = ExtractionPrompt,
            UserPromptSent = userPrompt,
            ProviderName = provider.ProviderName,
            ProviderId = providerId,
            ModelId = modelId,
            RanLocally = ranLocally,
            InjectedMemoryContext = null,
        };
        capture.Add(provenance);
        return provenance;
    }

    /// <summary>
    ///     Global recall from the first memory plugin; a failing plugin counts as no context.
    /// </summary>
    public async Task<string?> GetContextAsync(string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var plugins = _pluginManager.GetPlugins<IMemoryStoragePlugin>();
        var memoryPlugin = plugins.Count > 0 ? plugins[0] : null;
        if (memoryPlugin is null)
        {
            return null;
        }

        try
        {
            return FormatContext(await memoryPlugin.SearchAsync(query, MaxRecalledFacts, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Debug.WriteLine($"[MemoryService] context lookup failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    ///     Recall from the profile's chosen source only. When it is unavailable or fails, the
    ///     prompt action fails (the dictation stays in History) instead of running without it.
    /// </summary>
    public async Task<string?> GetContextFromSourceAsync(
        string query,
        string sourceId,
        CancellationToken ct = default
    )
    {
        var source = _pluginManager
            .GetPlugins<IMemoryStoragePlugin>()
            .FirstOrDefault(plugin => plugin.PluginId == sourceId);
        if (source is null)
        {
            throw SourceProblem("Memory.SourceUnavailable");
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        IReadOnlyList<string> matches;
        try
        {
            matches = await source.SearchAsync(query, MaxRecalledFacts, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Debug.WriteLine($"[MemoryService] context lookup failed: {ex.Message}");
            throw SourceProblem("Memory.SourceFailed", ex);
        }

        // A source disabled or replaced while it searched must not supply the result.
        if (
            !_pluginManager.IsEnabled(sourceId)
            || !ReferenceEquals(_pluginManager.GetPlugin(sourceId)?.Instance, source)
        )
        {
            throw SourceProblem("Memory.SourceUnavailable");
        }

        return FormatContext(matches);
    }

    // A configuration failure, so streaming does not retry it as batch and search the source again.
    private static PluginRequestException SourceProblem(string key, Exception? inner = null) =>
        new(
            Localization.Loc.Instance[key],
            PluginRequestFailureKind.Configuration,
            isTransient: false,
            innerException: inner
        );

    // At most five facts of at most 1,600 characters, one per line, so a long or multiline
    // entry cannot crowd out the prompt or pose as a separate fact.
    internal static string? FormatContext(IReadOnlyList<string> memories)
    {
        var lines = memories
            .Select(memory => Whitespace().Replace(memory, " ").Trim())
            .Where(memory => memory.Length > 0)
            .Take(MaxRecalledFacts)
            .Select(memory => memory.Length > MaxFactLength ? memory[..MaxFactLength] : memory)
            .Select(memory => $"- {memory}")
            .ToList();
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
