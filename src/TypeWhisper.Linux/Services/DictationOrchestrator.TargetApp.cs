using TypeWhisper.Core.Models;

namespace TypeWhisper.Linux.Services;

// A profile can send its dictation to another app than the one it started in, such as a chat app next to a game.
public sealed partial class DictationOrchestrator
{
    /// <summary>
    ///     Brings the profile's target app forward, inserts there and returns to the window the dictation started in.
    ///     Where that can't happen, nothing is inserted anywhere: the text goes to the clipboard and the notice says why.
    /// </summary>
    private async Task<(InsertionResult Insertion, string? Notice, bool EnterSuppressed)> DeliverToTargetAppAsync(
        RecordingContext context,
        string app,
        string text,
        bool pressEnter,
        CancellationToken cancelToken
    )
    {
        var strategy = ResolveInsertionStrategy(app);
        if (!_settings.Current.AutoPaste || strategy is TextInsertionStrategy.CopyOnly || (text.Length == 0 && !pressEnter))
        {
            return (await _textInsertion.InsertTextAsync(new TextInsertionRequest(text, AutoPaste: false)).ConfigureAwait(false),
                null, false);
        }

        var activation = await _targetApps.ActivateAsync(app, cancelToken).ConfigureAwait(false);
        if (!activation.CanInsert)
        {
            var copied = await _textInsertion
                .InsertTextAsync(new TextInsertionRequest(text, AutoPaste: false))
                .ConfigureAwait(false);
            return (copied, TargetAppNotice(activation), false);
        }

        // Without a confirmed text field Enter could land anywhere in the app, so it needs the profile's consent.
        var autoEnter = pressEnter && (activation.FieldConfirmed || context.Profile?.TargetAppSubmitWithoutFieldCheck == true);
        try
        {
            if (!await _targetApps.IsStillInFrontAsync(activation, cancelToken).ConfigureAwait(false))
            {
                var copied = await _textInsertion
                    .InsertTextAsync(new TextInsertionRequest(text, AutoPaste: false))
                    .ConfigureAwait(false);
                return (copied, TargetAppNotice(activation with { Outcome = TargetAppOutcome.ActivationFailed }), false);
            }

            // No window ID: re-activating the target would pull it back after the user switched away.
            var insertion = await _textInsertion.InsertTextAsync(
                new TextInsertionRequest(
                    text,
                    AutoPaste: true,
                    TargetWindowId: null,
                    app,
                    TargetWindowTitle: null,
                    autoEnter,
                    strategy,
                    TargetStillFocused: () => _targetApps.IsStillInFrontAsync(activation, CancellationToken.None)
                )
            ).ConfigureAwait(false);
            return (insertion, null, pressEnter && !autoEnter);
        }
        finally
        {
            await _targetApps.ReturnAsync(activation).ConfigureAwait(false);
        }
    }

    internal static string? TargetAppNotice(TargetAppActivation activation)
    {
        var key = activation.Outcome switch
        {
            TargetAppOutcome.NotOpen => "Overlay.TargetAppNotOpen",
            TargetAppOutcome.Unsupported => "Overlay.TargetAppUnsupported",
            TargetAppOutcome.ActivationFailed => "Overlay.TargetAppActivationFailed",
            TargetAppOutcome.PasswordField => "Overlay.TargetAppPasswordField",
            TargetAppOutcome.FieldUnchecked => "Overlay.TargetAppFieldUnchecked",
            _ => null,
        };
        return key is null ? null : Localization.Loc.Instance.GetString(key, activation.App);
    }
}
