using System.Globalization;

namespace TypeWhisper.Plugin.CohereTranscribe;

/// <summary>
///     Finds which process listens on a loopback TCP port, from <c>/proc</c>, so audio only goes to the CrispASR server
///     the plugin started, never to another program that took the port first.
/// </summary>
internal static class LoopbackListenerOwner
{
    private const string ListenState = "0A";
    private const string Loopback = "0100007F";

    /// <summary>The socket inode listening on 127.0.0.1:<paramref name="port" />, or null when nothing listens.</summary>
    internal static long? FindListenerInode(int port, string? tcpTable = null)
    {
        tcpTable ??= ReadOrEmpty("/proc/net/tcp");
        var address = $"{Loopback}:{port.ToString("X4", CultureInfo.InvariantCulture)}";
        foreach (var line in tcpTable.Split('\n').Skip(1))
        {
            // sl local_address rem_address st tx_queue:rx_queue tr:tm->when retrnsmt uid timeout inode
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length > 9
                && fields[1].Equals(address, StringComparison.OrdinalIgnoreCase)
                && fields[3] == ListenState
                && long.TryParse(fields[9], NumberStyles.None, CultureInfo.InvariantCulture, out var inode)
                && inode > 0)
                return inode;
        }

        return null;
    }

    /// <summary>The process in the tree under <paramref name="rootPid" /> that holds the socket, or null.</summary>
    internal static int? FindOwnerInTree(int rootPid, long inode, string procRoot = "/proc")
    {
        var children = new Dictionary<int, List<int>>();
        foreach (var directory in SafeEnumerateDirectories(procRoot))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                || ReadParent(Path.Join(directory, "stat")) is not { } parent)
                continue;
            if (!children.TryGetValue(parent, out var list))
                children[parent] = list = [];
            list.Add(pid);
        }

        var pending = new Queue<int>([rootPid]);
        var seen = new HashSet<int>();
        while (pending.TryDequeue(out var pid))
        {
            if (!seen.Add(pid))
                continue;
            if (HoldsSocket(pid, inode, procRoot))
                return pid;
            foreach (var child in children.GetValueOrDefault(pid) ?? [])
                pending.Enqueue(child);
        }

        return null;
    }

    internal static bool HoldsSocket(int pid, long inode, string procRoot = "/proc")
    {
        var target = $"socket:[{inode.ToString(CultureInfo.InvariantCulture)}]";
        foreach (var descriptor in SafeEnumerateFiles(Path.Join(procRoot, pid.ToString(CultureInfo.InvariantCulture), "fd")))
        {
            try
            {
                if (new FileInfo(descriptor).LinkTarget == target)
                    return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The descriptor closed while we looked.
            }
        }

        return false;
    }

    /// <summary>The parent pid from a <c>/proc/[pid]/stat</c> line; the command name may contain spaces and ')'.</summary>
    internal static int? ReadParent(string statPath)
    {
        var stat = ReadOrEmpty(statPath);
        var end = stat.LastIndexOf(')');
        if (end < 0)
            return null;
        var fields = stat[(end + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 1
               && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parent)
            ? parent
            : null;
    }

    private static string ReadOrEmpty(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static string[] SafeEnumerateDirectories(string path)
    {
        try
        {
            return Directory.GetDirectories(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string[] SafeEnumerateFiles(string path)
    {
        try
        {
            return Directory.GetFiles(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
