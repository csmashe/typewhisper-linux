using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Linux.Services;

public sealed partial class DictationOrchestrator
{
    /// <summary>Later dictations wait with a dictation whose action plugin runs.</summary>
    internal TimeSpan ActionPluginLimit
    {
        get => _actionPluginExecutionHost.Limit;
        set => _actionPluginExecutionHost.Limit = value;
    }

    private Task<ActionPluginExecutionResult> ExecuteActionPluginAsync(
        IActionPlugin actionPlugin,
        RecordingContext context,
        string inputText,
        string rawText,
        string? detectedLanguage
    ) => _actionPluginExecutionHost.ExecuteAsync(
        actionPlugin,
        inputText,
        new ActionContext(
            context.AppTitle,
            context.AppProcess,
            context.AppUrl,
            detectedLanguage,
            rawText
        ),
        context.AppTitle,
        context.Dictation is { } running ? new CancellableAction(_cancellation, running) : null
    );
}
