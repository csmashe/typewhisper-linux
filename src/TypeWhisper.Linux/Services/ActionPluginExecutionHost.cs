using System.Diagnostics;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Shared action-plugin execution, result normalization, and completion-event path.
/// </summary>
public sealed class ActionPluginExecutionHost(
    PluginEventBus eventBus,
    ISettingsService settings,
    IErrorLogService errorLog
)
{
    /// <summary>How long a dictation or a prompt action waits for its action plugin.</summary>
    internal TimeSpan Limit { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>
    ///     Runs the plugin once and stops waiting at the limit or on a cancel, even when the plugin
    ///     ignores its token. It may have done its work by then, so the result says so.
    /// </summary>
    internal async Task<ActionPluginExecutionResult> ExecuteAsync(
        IActionPlugin plugin,
        string input,
        ActionContext context,
        string? appName,
        CancellableAction? action
    )
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(action?.Token ?? CancellationToken.None);
        stop.CancelAfter(Limit);
        // The plugin's own source, cancelled after the wait has ended: a callback that blocks in the
        // plugin would otherwise hold up the wait. Never disposed, an abandoned plugin can still hold it.
        var pluginSource = new CancellationTokenSource();
        // Off this thread, because a plugin can also block before its first await.
        var work = Task.Run(
            async () => Normalize(await plugin.ExecuteAsync(input, context, pluginSource.Token)),
            CancellationToken.None);

        await Task.WhenAny(work, Task.Delay(Timeout.Infinite, stop.Token)).ConfigureAwait(false);
        var answered = work.IsCompleted;
        var canceled = action?.End() == true;

        if (!answered)
        {
            _ = DictationOrchestrator.CancelProviderAsync(pluginSource);
            _ = LogLateResultAsync(work, plugin.PluginName, input, context.OriginalText);
        }
        else if (work.IsCompletedSuccessfully)
        {
            var completed = await work.ConfigureAwait(false);
            // Not for a late result, which nobody is waiting for any more.
            PublishCompleted(plugin, completed, appName);
            return completed;
        }
        else if (!canceled && work.Exception?.InnerException is { } failure and not OperationCanceledException)
        {
            // A timeout the plugin explains itself says more than ours.
            return failure is TimeoutException
                ? Normalize(new ActionResult(
                    false, DictationOrchestrator.SanitizeForDisplay(failure.Message, input, context.OriginalText)))
                : await work.ConfigureAwait(false);
        }

        // Also for a plugin that let its own request run out, which says only "A task was canceled".
        var message = Loc.Instance.GetString(
            canceled ? "ActionResult.Canceled" : "ActionResult.DidNotFinish", plugin.PluginName);
        // The overlay can belong to a newer dictation, so the message would otherwise go unseen.
        errorLog.AddEntry(message, ErrorCategory.Plugin);

        return Normalize(new ActionResult(false, message, DisplayDuration: 5)) with
        {
            IsCanceled = canceled,
            AbandonReason = canceled ? "Action plugin canceled." : "Action plugin did not finish in time.",
        };
    }

    private async Task LogLateResultAsync(
        Task<ActionPluginExecutionResult> work, string pluginName, string input, string? originalText)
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

        outcome = DictationOrchestrator.SanitizeForDisplay(outcome, input, originalText);
        Trace.WriteLine($"[ActionPluginExecutionHost] Abandoned action plugin '{pluginName}' {outcome}");
        errorLog.AddEntry(
            $"The action of '{pluginName}' ended after TypeWhisper had stopped waiting for it. It {outcome}",
            ErrorCategory.Plugin
        );
    }

    private void PublishCompleted(IActionPlugin plugin, ActionPluginExecutionResult normalized, string? appName)
    {
        eventBus.Publish(
            new ActionCompletedEvent
            {
                ActionId = plugin.ActionId,
                Success = normalized.Success,
                Message = normalized.Message,
                Url = normalized.Url,
                Icon = normalized.Icon,
                DisplayDurationMilliseconds = normalized.DisplayDurationMilliseconds,
                AppName = appName,
            }
        );
    }

    internal ActionPluginExecutionResult Normalize(ActionResult result)
    {
        var message = string.IsNullOrWhiteSpace(result.Message)
            ? Loc.Instance[result.Success ? "ActionResult.Completed" : "ActionResult.Failed"]
            : result.Message;
        var url = UrlLauncher.NormalizeHttpUrl(result.Url);
        if (!string.IsNullOrWhiteSpace(result.Url) && url is null)
        {
            var logMessage = $"Action result URL was rejected because it is not absolute HTTP(S): {result.Url}";
            Trace.WriteLine($"[ActionPluginExecutionHost] {logMessage}");
            try
            {
                errorLog.AddEntry(logMessage, ErrorCategory.Plugin);
            }
            catch (Exception ex)
            {
                // Diagnostics must not turn a completed external action into a host failure.
                Trace.WriteLine(
                    $"[ActionPluginExecutionHost] Failed to record rejected URL: {ex.Message}"
                );
            }
        }

        var icon = string.IsNullOrWhiteSpace(result.Icon) ? null : result.Icon.Trim();
        var duration = EffectiveDisplayDurationMilliseconds(result.DisplayDuration);
        return new ActionPluginExecutionResult(result.Success, message, url, icon, duration);
    }

    private int EffectiveDisplayDurationMilliseconds(double requestedSeconds)
    {
        var globalDuration = AppSettings.NormalizePreviewBubbleAutoHideMilliseconds(
            settings.Current.PreviewBubbleAutoHideMilliseconds
        );
        if (globalDuration == 0)
        {
            return 0;
        }

        if (!double.IsFinite(requestedSeconds))
        {
            return globalDuration;
        }

        var clampedSeconds = Math.Clamp(
            requestedSeconds,
            AppSettings.MinPreviewBubbleAutoHideMilliseconds / 1000d,
            AppSettings.MaxPreviewBubbleAutoHideMilliseconds / 1000d
        );
        return (int)Math.Round(clampedSeconds * 1000d, MidpointRounding.AwayFromZero);
    }
}

public sealed record ActionPluginExecutionResult(
    bool Success,
    string Message,
    string? Url,
    string? Icon,
    int DisplayDurationMilliseconds
)
{
    /// <summary>Why the host stopped waiting for the plugin, for the History entry. Null when the plugin answered.</summary>
    internal string? AbandonReason { get; init; }

    internal bool IsCanceled { get; init; }
}
