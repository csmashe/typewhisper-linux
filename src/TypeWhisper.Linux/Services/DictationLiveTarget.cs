using TypeWhisper.Core.Models;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     The model that will transcribe a dictation, as far as it is known while the dictation is still
///     being recorded. Live audio may only go to that model, so it stays unknown while a profile that
///     would pick another one can still match.
/// </summary>
internal sealed class DictationLiveTarget
{
    private readonly TaskCompletionSource<string?> _decided =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationToken _canceled;
    private readonly Func<IEnumerable<Profile>> _profiles;
    private readonly Func<AppSettings> _settings;
    private volatile bool _revoked;
    private volatile State _state;

    private DictationLiveTarget(
        Func<IEnumerable<Profile>> profiles, Func<AppSettings> settings, State state, CancellationToken canceled)
    {
        _canceled = canceled;
        _profiles = profiles;
        _settings = settings;
        _state = state;
        DecideIfKnown();
    }

    public static DictationLiveTarget ForProfile(
        Profile? profile, Func<AppSettings> settings, CancellationToken canceled) =>
        new(static () => [], settings, new State(profile, null), canceled);

    /// <summary>A dictation whose profile depends on the active window, which is still being read.</summary>
    public static DictationLiveTarget ForActiveWindow(
        Func<IEnumerable<Profile>> profiles, Func<AppSettings> settings, CancellationToken canceled) =>
        new(profiles, settings, new State(null, MayMatchWindow), canceled);

    /// <summary>The model a dictation with <paramref name="profile" /> is transcribed with.</summary>
    public static string? ResolveModelId(Profile? profile, AppSettings settings) =>
        profile?.TranscriptionModelOverride ?? settings.SelectedModelId;

    /// <summary>Streaming doesn't support translation, so a translated dictation gets no live stream.</summary>
    public static bool Translates(Profile? profile, AppSettings settings) =>
        string.Equals(
            profile?.SelectedTask ?? settings.TranscriptionTask, "translate", StringComparison.OrdinalIgnoreCase);

    /// <summary>The profile that applies unless a contender still matches.</summary>
    public Profile? Profile => _state.Profile;

    /// <summary>
    ///     The model, or null while the model or the task is unknown. Read against the current settings
    ///     and profiles, because both can still change it.
    /// </summary>
    public string? ModelId
    {
        get
        {
            // A cancel only queues the callback that revokes, so that can come late.
            if (_revoked || _canceled.IsCancellationRequested)
            {
                return null;
            }

            var state = _state;
            var settings = _settings();
            var modelId = ResolveModelId(state.Profile, settings);
            return string.IsNullOrWhiteSpace(modelId)
                || (state.MayStillMatch is { } mayStillMatch
                    && _profiles().Any(profile =>
                        mayStillMatch(profile)
                        && (ResolveModelId(profile, settings) != modelId
                            || Translates(profile, settings) != Translates(state.Profile, settings))))
                    ? null
                    : modelId;
        }
    }

    /// <summary>Completes with the model once it is known, or with null when matching ends without it.</summary>
    public Task<string?> Decided => _decided.Task;

    /// <summary>The dictation was canceled, so no model gets its audio.</summary>
    public void Revoke()
    {
        _revoked = true;
        _decided.TrySetResult(null);
    }

    /// <summary>The active window was read; <paramref name="app" /> is empty when it could not be.</summary>
    public void WindowMatched(Profile? profile, string? app, bool websiteMayFollow)
    {
        var appKnown = !string.IsNullOrWhiteSpace(app);
        Func<Profile, bool>? mayStillMatch = (appKnown, websiteMayFollow) switch
        {
            _ when _state.MayStillMatch is null => null,
            (true, false) => null,
            (true, true) => contender => MayReplace(contender, profile, app!),
            _ => static contender =>
                contender.IsEnabled && (contender.UrlPatterns.Count > 0 || contender.ProcessNames.Count > 0),
        };
        _state = new State(profile, mayStillMatch);
        DecideIfKnown();
    }

    /// <summary>The website was read too, so <paramref name="profile" /> is final.</summary>
    public void WebsiteMatched(Profile? profile)
    {
        _state = new State(profile, null);
        DecideIfKnown();
    }

    public void MatchingEnded() => _decided.TrySetResult(ModelId);

    private void DecideIfKnown()
    {
        if (ModelId is { } modelId)
        {
            _decided.TrySetResult(modelId);
        }
    }

    // Without an app or website a profile applies to every window, unless its own hotkey starts it.
    private static bool MayMatchWindow(Profile profile) =>
        profile.IsEnabled
        && (profile.ProcessNames.Count > 0
            || profile.UrlPatterns.Count > 0
            || string.IsNullOrWhiteSpace(profile.HotkeyData));

    // With the website, the match runs again and takes any better kind. For an app or global profile
    // that means it was added or enabled since the window was read, or it would have matched already.
    private static bool MayReplace(Profile contender, Profile? matched, string app) =>
        contender.UrlPatterns.Count > 0
            ? contender.IsEnabled
            : MayMatchWindow(contender)
              && (contender.ProcessNames.Count > 0
                  ? matched is not { ProcessNames.Count: > 0 }
                    && contender.ProcessNames.Contains(app, StringComparer.OrdinalIgnoreCase)
                  : matched is null);

    // MayStillMatch tells the profiles that can still replace Profile, or is null when it is final.
    private sealed record State(Profile? Profile, Func<Profile, bool>? MayStillMatch);
}
