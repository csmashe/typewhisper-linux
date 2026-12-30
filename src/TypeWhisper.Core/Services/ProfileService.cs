using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services;

/// <summary>
///     File-backed <see cref="IProfileService" />: persists dictation profiles as JSON and resolves
///     which profile matches the active window by app name, URL pattern, or global fallback.
/// </summary>
public sealed class ProfileService : IProfileService
{
    private static readonly JsonSerializerOptions s_jsonOptions = new() { WriteIndented = true };
    private static readonly IdnMapping s_idn = new();

    private readonly IErrorLogService? _errorLog;
    private readonly IDefaultNameLocalizer _names;
    private readonly string _filePath;
    private readonly AtomicJsonStore<ImmutableArray<Profile>> _store;

    public ProfileService(
        string filePath,
        IErrorLogService? errorLog = null,
        IDefaultNameLocalizer? names = null
    )
        : this(filePath, AtomicFileWrite.WriteAllText, errorLog, names) { }

    internal ProfileService(
        string filePath,
        Action<string, string>? atomicWrite,
        IErrorLogService? errorLog = null,
        IDefaultNameLocalizer? names = null
    )
    {
        _filePath = Path.GetFullPath(filePath);
        _errorLog = errorLog;
        _names = names ?? DefaultItemNames.English;
        var options = new AtomicJsonStoreOptions<ImmutableArray<Profile>>
        {
            JsonOptions = s_jsonOptions,
            CorruptFilePolicy = AtomicJsonCorruptFilePolicy.PreserveAndReset,
            Deserialize = json =>
            {
                var profiles = JsonSerializer.Deserialize<ImmutableArray<Profile>>(
                    json,
                    s_jsonOptions
                );
                return profiles.IsDefault
                    ? throw new JsonException("Profile JSON deserialized to null.")
                    : Sort(profiles);
            },
        };
        _store = new AtomicJsonStore<ImmutableArray<Profile>>(
            _filePath,
            static () => [],
            options,
            atomicWrite ?? AtomicFileWrite.WriteAllText
        );
    }

    public IReadOnlyList<Profile> Profiles => _store.Current.ToArray();

    public bool TryGetProfiles(out IReadOnlyList<Profile> profiles)
    {
        profiles = _store.GetCurrent(out var reset).ToArray();
        return !reset;
    }

    public event Action? ProfilesChanged;

    public void SeedFirstRunDefaultsIfMissing()
    {
        // Seed only when the file has never been written; if the user later deletes
        // the seeded profile the file still exists, so we never resurrect it.
        if (File.Exists(_filePath))
        {
            return;
        }

        Commit(
            current =>
                current.Any(p => p.Id == FirstRunDefaults.AutoFormatProfileId)
                    ? current
                    : current.Add(FirstRunDefaults.CreateAutoFormatProfile(_names))
        );
    }

    public void LocalizeDefaultNames()
    {
        // A no-op commit would still write a missing or unreadable file, which would stop
        // first-run seeding or overwrite what the user could recover, so commit only a real rename.
        if (!File.Exists(_filePath))
        {
            return;
        }

        var current = _store.GetCurrent(out var reset);
        if (reset || LocalizeDefaultNames(current).Equals(current))
        {
            return;
        }

        Commit(LocalizeDefaultNames);
    }

    private ImmutableArray<Profile> LocalizeDefaultNames(ImmutableArray<Profile> current)
    {
        var idx = FindIndex(current, p => p.Id == FirstRunDefaults.AutoFormatProfileId);
        if (idx < 0 || current[idx].IsNameCustomized
            || !_names.IsShippedName(DefaultItemNames.AutoFormatProfile, current[idx].Name))
        {
            return current;
        }

        var name = _names.GetName(DefaultItemNames.AutoFormatProfile);
        return name == current[idx].Name ? current : current.SetItem(idx, current[idx] with { Name = name });
    }

    public void AddProfile(Profile profile)
    {
        Commit(current => current.Add(profile));
    }

    public void UpdateProfile(Profile profile)
    {
        Commit(
            current =>
            {
                var idx = FindIndex(current, p => p.Id == profile.Id);
                if (idx < 0)
                {
                    return current;
                }

                var existing = current[idx];
                var updated = profile with
                {
                    UpdatedAt = DateTime.UtcNow,
                    IsNameCustomized = existing.IsNameCustomized || profile.IsNameCustomized
                        || !string.Equals(existing.Name, profile.Name, StringComparison.Ordinal),
                };
                return current.SetItem(idx, updated);
            }
        );
    }

    public void DeleteProfile(string id)
    {
        Commit(
            current =>
            {
                var next = current.Where(p => p.Id != id).ToImmutableArray();
                return next.Length == current.Length ? current : next;
            }
        );
    }

    public Profile? ToggleProfileEnabled(string id)
    {
        Profile? updated = null;
        Commit(
            current =>
            {
                var idx = FindIndex(current, profile => profile.Id == id);
                if (idx < 0)
                {
                    return current;
                }

                updated = current[idx] with
                {
                    IsEnabled = !current[idx].IsEnabled,
                UpdatedAt = DateTime.UtcNow,
                };
                return current.SetItem(idx, updated);
            }
        );
        return updated;
    }

    public MatchResult MatchProfile(
        string? processName,
        string? url,
        string? forcedProfileId = null
    )
    {
        return MatchProfile(_store.Current, processName, url, forcedProfileId);
    }

    private static MatchResult MatchProfile(
        ImmutableArray<Profile> profiles,
        string? processName,
        string? url,
        string? forcedProfileId
    )
    {
        if (forcedProfileId is not null)
        {
            // A forced selection pointing at a disabled profile should still fall through —
            // don't activate a profile the user has explicitly turned off.
            var forced = profiles.FirstOrDefault(p => p.Id == forcedProfileId && p.IsEnabled);
            if (forced is not null)
            {
                return new MatchResult(forced, MatchKind.ManualOverride, null, 1, false);
            }
        }

        var enabled = profiles.Where(p => p.IsEnabled).ToList();
        var host = url is not null ? ExtractHost(url) : null;

        var appAndWebsite = new List<(Profile Profile, string? MatchedPattern)>();
        var websiteOnly = new List<(Profile Profile, string? MatchedPattern)>();
        var appOnly = new List<Profile>();
        var global = new List<Profile>();

        foreach (var profile in enabled)
        {
            var processMatches =
                processName is not null
                && profile.ProcessNames.Count > 0
                && profile.ProcessNames.Any(pn =>
                    processName.Equals(pn, StringComparison.OrdinalIgnoreCase)
                );

            string? urlMatchPattern = null;
            if (host is not null && profile.UrlPatterns.Count > 0)
            {
                foreach (var pattern in profile.UrlPatterns)
                {
                    urlMatchPattern = MatchUrlPattern(host, pattern);
                    if (urlMatchPattern is not null)
                        break;
                }
            }

            // Any lets a combined profile compete in the partial tiers once a full hit is ruled out.
            var matchesAny = profile.ContextMatchMode == ProfileContextMatchMode.Any;
            if (processMatches && urlMatchPattern is not null)
            {
                appAndWebsite.Add((profile, urlMatchPattern));
            }
            else if (urlMatchPattern is not null && (profile.ProcessNames.Count == 0 || matchesAny))
            {
                websiteOnly.Add((profile, urlMatchPattern));
            }
            else if (processMatches && (profile.UrlPatterns.Count == 0 || matchesAny))
            {
                appOnly.Add(profile);
            }
            else if (
                profile.ProcessNames.Count == 0
                && profile.UrlPatterns.Count == 0
                && string.IsNullOrWhiteSpace(profile.HotkeyData)
            )
            {
                // No app/URL matchers = global fallback, UNLESS it also has a hotkey,
                // which makes it a hotkey-only profile (explicit trigger, not "match everything").
                // Exclude it here so it never hijacks plain dictation; it's still reachable
                // via forcedProfileId when its chord is pressed.
                global.Add(profile);
            }
        }

        if (appAndWebsite.Count > 0)
        {
            return BuildResult(appAndWebsite, MatchKind.AppAndWebsite, true);
        }

        if (websiteOnly.Count > 0)
        {
            return BuildResult(websiteOnly, MatchKind.Website, true);
        }

        if (appOnly.Count > 0)
        {
            return BuildResult(
                appOnly.Select(p => (p, (string?)null)).ToList(),
                MatchKind.App,
                false
            );
        }

        if (global.Count > 0)
        {
            return BuildResult(
                global.Select(p => (p, (string?)null)).ToList(),
                MatchKind.Global,
                false
            );
        }

        return MatchResult.NoMatch;
    }

    private static MatchResult BuildResult(
        List<(Profile Profile, string? MatchedPattern)> tier,
        MatchKind kind,
        bool includeDomain
    )
    {
        var maxPriority = tier.Max(t => t.Profile.Priority);
        var top = tier.Where(t => t.Profile.Priority == maxPriority).ToList();
        var competing = top.Count;
        var hasLowerPriority = tier.Any(t => t.Profile.Priority < maxPriority);
        var winner = top[0];
        var matchedDomain = includeDomain ? winner.MatchedPattern : null;
        var wonByPriority = competing == 1 && hasLowerPriority;
        return new MatchResult(winner.Profile, kind, matchedDomain, competing, wonByPriority);
    }

    // Accept pasted web addresses as well as host[:port][/path]. Strip only the
    // leading "*." before URI parsing; a wildcard anywhere else in the host is invalid.
    internal static string? NormalizeUrlPattern(string? input)
    {
        var value = input?.Trim();
        if (string.IsNullOrEmpty(value) || value.Any(char.IsControl))
            return null;

        if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            value = value[8..];
        else if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            value = value[7..];

        var end = value.IndexOfAny(['/', '?', '#']);
        var authority = end < 0 ? value : value[..end];
        var wildcard = authority.StartsWith("*.", StringComparison.Ordinal);
        if (wildcard)
            authority = authority[2..];
        if (authority.Length == 0 || authority.EndsWith(':') || authority.Any(char.IsWhiteSpace)
            || authority.IndexOfAny(['*', '@', '\\', '%']) >= 0
            || !Uri.TryCreate("https://" + authority, UriKind.Absolute, out var uri))
            return null;

        // URI parsing also accepts short or numeric IPv4 forms such as "123".
        if (uri.HostNameType == UriHostNameType.IPv4 && authority.Split(':')[0] != uri.Host)
            return null;
        var host = NormalizeHost(uri);
        if (!wildcard)
            return host;
        return host is not null && IsDomainName(host) && host.Contains('.')
            ? "*." + host : null;
    }

    private static string? ExtractHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? NormalizeHost(uri) : null;

    private static string? NormalizeHost(Uri uri)
    {
        // Keep IPv6 brackets; IdnHost drops them.
        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
            return uri.Host;
        // A label that starts with an underscore is Basic, not Dns.
        if (uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.Basic))
            return null;
        try
        {
            var domain = s_idn.GetAscii(uri.Host).TrimEnd('.').ToLowerInvariant();
            // Mapping can produce symbols, such as "<" from a full-width one. UseStd3AsciiRules
            // would reject those too, but also the underscores that intranet hosts use.
            if (!domain.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'))
                return null;
            return domain is "" or "www" ? null : domain;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool IsDomainName(string host) =>
        Uri.CheckHostName(host) is not (UriHostNameType.IPv4 or UriHostNameType.IPv6);

    private static string? MatchUrlPattern(string host, string pattern)
    {
        // Normalize on read too, so previously saved addresses work without rewriting profiles.
        var normalized = NormalizeUrlPattern(pattern);
        if (normalized is null)
            return null;
        var domain = normalized.StartsWith("*.", StringComparison.Ordinal) ? normalized[2..] : normalized;
        // Browsers may hide www. Only the exact bare host is an alias: treating
        // www.github.io as a suffix rule for github.io would include other tenants.
        var hiddenWww = domain.StartsWith("www.", StringComparison.Ordinal) && domain[4..] == host
            && host.Contains('.') && IsDomainName(host);
        var subdomain = domain.Contains('.') && IsDomainName(domain)
            && host.EndsWith("." + domain, StringComparison.Ordinal);
        if (host != domain && !hiddenWww && !subdomain)
            return null;

        // Preserve the spelling of bare IDNs without echoing a pasted URL's private path or query.
        return pattern.IndexOfAny(['/', '?', '#', ':']) >= 0 ? normalized : pattern.Trim();
    }

    private static ImmutableArray<Profile> Sort(ImmutableArray<Profile> profiles)
    {
        for (var index = 1; index < profiles.Length; index++)
        {
            if (profiles[index - 1].Priority < profiles[index].Priority)
            {
                return [.. profiles.OrderByDescending(p => p.Priority)];
            }
        }

        return profiles;
    }

    private void Commit(Func<ImmutableArray<Profile>, ImmutableArray<Profile>> update)
    {
        var changed = false;
        try
        {
            _store.Update(
                current =>
                {
                    var next = Sort(update(current));
                    changed = !next.Equals(current);
                    return next;
                }
            );
        }
        catch (Exception ex)
        {
            // The store refuses to publish over a file it could not load, so surface *why* the
            // user's edit did not stick; callers still see the exception.
            _errorLog?.AddEntry($"Could not save profiles to {_filePath}: {ex.Message}");
            throw;
        }

        if (changed)
        {
            ProfilesChanged?.Invoke();
        }
    }

    private static int FindIndex(
        ImmutableArray<Profile> profiles,
        Func<Profile, bool> predicate
    )
    {
        for (var index = 0; index < profiles.Length; index++)
        {
            if (predicate(profiles[index]))
            {
                return index;
            }
        }
        return -1;
    }
}
