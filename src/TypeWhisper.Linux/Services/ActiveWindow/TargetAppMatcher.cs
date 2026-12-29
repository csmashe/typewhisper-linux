using System.Globalization;
using System.Text;

namespace TypeWhisper.Linux.Services.ActiveWindow;

/// <summary>
///     Decides which windows belong to the app a profile sends its dictation to. A window counts only when its
///     process runs as the current user and is not TypeWhisper, and when that process's name, program or the
///     window's class or app ID is the app's name.
/// </summary>
internal sealed class TargetAppMatcher
{
    private readonly Dictionary<int, bool> _owned = [];
    private readonly int _ownPid;
    private readonly string? _ownUid;
    private readonly string _procRoot;

    public TargetAppMatcher(string appName, string procRoot = "/proc", int? ownPid = null)
    {
        AppName = Normalize(appName);
        _procRoot = procRoot;
        _ownPid = ownPid ?? Environment.ProcessId;
        _ownUid = ReadUid("self");
    }

    private string AppName { get; }

    /// <summary>
    ///     The user's own processes named like the app, so backends that search windows by process can ask for
    ///     them. Bounded, since only a handful ever carry one name.
    /// </summary>
    public IReadOnlyList<int> FindProcessIds(int limit = 16)
    {
        var found = new List<int>();
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(_procRoot))
            {
                if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                    || !IsOwnedProcess(pid)
                    || !ProcessNames(pid).Contains(AppName))
                {
                    continue;
                }

                found.Add(pid);
                if (found.Count >= limit)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A process list that can't be read finds nothing; the class search can still match.
        }

        return found;
    }

    /// <summary>Whether <paramref name="pid" /> is another process of the current user, for a window a search already matched by name.</summary>
    public bool IsOwned(int? pid)
    {
        return pid is > 0 && IsOwnedProcess(pid.Value);
    }

    /// <summary>Whether a window of process <paramref name="pid" /> with these classes or app IDs is the app's.</summary>
    public bool Matches(int? pid, params string?[] windowIdentities)
    {
        if (!IsOwned(pid))
        {
            return false;
        }

        return windowIdentities.Any(identity => !string.IsNullOrWhiteSpace(identity) && Normalize(identity) == AppName)
               || ProcessNames(pid!.Value).Contains(AppName);
    }

    /// <summary>
    ///     A regular expression that matches the app's name exactly, case-insensitively, without flags, so it works
    ///     in xdotool's POSIX and kdotool's JavaScript search patterns alike. A reverse-DNS class such as
    ///     org.telegram.desktop also matches a dotless name for its last part, as <see cref="Normalize" /> shortens it.
    /// </summary>
    public string ExactNamePattern()
    {
        var pattern = new StringBuilder(AppName.Contains('.') ? "^" : @"^(.*\..*\.)?");
        foreach (var c in AppName)
        {
            if (char.IsLetter(c) && char.ToUpperInvariant(c) != c)
            {
                pattern.Append('[').Append(c).Append(char.ToUpperInvariant(c)).Append(']');
            }
            else if (".[]{}()\\*+?^$|".Contains(c))
            {
                pattern.Append('\\').Append(c);
            }
            else
            {
                pattern.Append(c);
            }
        }

        return pattern.Append('$').ToString();
    }

    private static string Normalize(string? name)
    {
        return ProcessNameNormalizer.Normalize(name).ToLowerInvariant();
    }

    private bool IsOwnedProcess(int pid)
    {
        if (pid == _ownPid || _ownUid is null)
        {
            return false;
        }

        if (_owned.TryGetValue(pid, out var owned))
        {
            return owned;
        }

        owned = ReadUid(pid.ToString(CultureInfo.InvariantCulture)) == _ownUid;
        _owned[pid] = owned;
        return owned;
    }

    private HashSet<string> ProcessNames(int pid)
    {
        var directory = Path.Join(_procRoot, pid.ToString(CultureInfo.InvariantCulture));
        var names = new HashSet<string>(StringComparer.Ordinal);
        Add(TryRead(() => File.ReadAllText(Path.Join(directory, "comm"))));
        Add(TryRead(() => new FileInfo(Path.Join(directory, "exe")).LinkTarget));
        Add(TryRead(() => File.ReadAllText(Path.Join(directory, "cmdline")).Split('\0')[0]));
        return names;

        void Add(string? value)
        {
            var name = Normalize(value);
            if (name.Length > 0)
            {
                names.Add(name);
            }
        }
    }

    // The real user ID, the first number on the Uid line of /proc/<pid>/status.
    private string? ReadUid(string process)
    {
        var status = TryRead(() => File.ReadAllLines(Path.Join(_procRoot, process, "status")));
        var line = status?.FirstOrDefault(item => item.StartsWith("Uid:", StringComparison.Ordinal));
        return line?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1);
    }

    private static T? TryRead<T>(Func<T?> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The process ended or hides this file.
            return default;
        }
    }
}
