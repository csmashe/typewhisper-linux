using System.Diagnostics;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Linux.Services;

public sealed partial class DictationOrchestrator
{
    /// <summary>How long a dictation waits for its action plugin. Later dictations wait with it.</summary>
    internal TimeSpan ActionPluginLimit { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>
    ///     Runs the plugin once and stops waiting at the limit or on a cancel, even when the plugin
    ///     ignores its token. It may have done its work by then, so the result says so.
    /// </summary>
    private async Task<ActionPluginExecutionResult> ExecuteActionPluginAsync(
        IActionPlugin actionPlugin,
        RecordingContext context,
        string inputText,
        string rawText,
        string? detectedLanguage
    )
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(
            context.Dictation is { } running ? _cancellation.BeginAction(running) : CancellationToken.None);
        stop.CancelAfter(ActionPluginLimit);
        // The plugin's own source, cancelled after the wait has ended: a callback that blocks in the
        // plugin would otherwise hold up the wait. Never disposed, an abandoned plugin can still hold it.
        var plugin = new CancellationTokenSource();
        // Off this thread, because a plugin can also block before its first await.
        var work = Task.Run(async () => _actionPluginExecutionHost.Normalize(await actionPlugin.ExecuteAsync(
            inputText,
            new ActionContext(
                context.AppTitle,
                context.AppProcess,
                context.AppUrl,
                detectedLanguage,
                rawText
            ),
            plugin.Token
        )), CancellationToken.None);

        await Task.WhenAny(work, Task.Delay(Timeout.Infinite, stop.Token)).ConfigureAwait(false);
        var answered = work.IsCompleted;
        var canceled = context.Dictation is { } ended && _cancellation.EndAction(ended);

        if (!answered)
        {
            _ = CancelProviderAsync(plugin);
            _ = LogLateActionAsync(work, actionPlugin.PluginName, inputText, rawText);
        }
        else if (work.IsCompletedSuccessfully)
        {
            var completed = await work.ConfigureAwait(false);
            // Not for a late result, which nobody is waiting for any more.
            _actionPluginExecutionHost.PublishCompleted(actionPlugin, completed, context.AppTitle);
            return completed;
        }
        else if (!canceled && work.Exception?.InnerException is { } failure and not OperationCanceledException)
        {
            // A timeout the plugin explains itself says more than ours.
            return failure is TimeoutException
                ? _actionPluginExecutionHost.Normalize(
                    new ActionResult(false, SanitizeForDisplay(failure.Message, inputText, rawText)))
                : await work.ConfigureAwait(false);
        }

        // Also for a plugin that let its own request run out, which says only "A task was canceled".
        var message = Loc.Instance.GetString(
            canceled ? "ActionResult.Canceled" : "ActionResult.DidNotFinish", actionPlugin.PluginName);
        if (!canceled || !IsContextStillOwningOverlay(context))
        {
            // The overlay can belong to a newer dictation, so the message would otherwise go unseen.
            _errorLog.AddEntry(message, ErrorCategory.Plugin);
        }

        return _actionPluginExecutionHost.Normalize(new ActionResult(false, message, DisplayDuration: 5)) with
        {
            IsCanceled = canceled,
            AbandonReason = canceled ? "Action plugin canceled." : "Action plugin did not finish in time.",
        };
    }

    private async Task LogLateActionAsync(
        Task<ActionPluginExecutionResult> work, string pluginName, string inputText, string rawText)
    {
        string outcome;
        try
        {
            var late = await work.ConfigureAwait(false);
            outcome = $"{(late.Success ? "succeeded" : "failed")}: {late.Message}";
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            outcome = $"failed: {ex.Message}";
        }

        outcome = SanitizeForDisplay(outcome, inputText, rawText);
        Trace.WriteLine($"[Dictation] Abandoned action plugin '{pluginName}' {outcome}");
        _errorLog.AddEntry(
            $"The action of '{pluginName}' ended after TypeWhisper had stopped waiting for it. It {outcome}",
            ErrorCategory.Plugin
        );
    }
}
