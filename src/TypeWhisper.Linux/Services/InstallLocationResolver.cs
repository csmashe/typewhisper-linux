namespace TypeWhisper.Linux.Services;

/// <summary>Reports the AppImage file when launched from one; the executable itself sits in a temporary mount.</summary>
internal static class InstallLocationResolver
{
    // APPIMAGE names the persistent launcher. The running process lives in a temporary mount.
    internal static string? AppImagePath
    {
        get
        {
            var path = Environment.GetEnvironmentVariable("APPIMAGE");
            return path is not null && Path.IsPathFullyQualified(path)
                && !path.AsSpan().ContainsAny('\r', '\n') && File.Exists(path)
                ? path
                : null;
        }
    }

    // Both shell commands and desktop Exec arguments accept these escapes inside double quotes.
    internal static string QuoteExecutable(string path) =>
        "\"" + path.Replace(@"\", @"\\").Replace("\"", "\\\"").Replace("$", "\\$").Replace("`", "\\`") + "\"";

    // Desktops look up the first Exec token before they expand %%. A command with a percent sign
    // becomes an argument, and the shell script that runs it stays static.
    internal static string WrapPercentCommand(string command) =>
        command.Contains('%')
            ? $"/bin/sh -c {QuoteExecutable("exec \"$@\"")} typewhisper {command}"
            : command;

    internal static string Resolve() => Resolve(
        Environment.GetEnvironmentVariable("APPIMAGE"), Environment.ProcessPath, AppContext.BaseDirectory);

    internal static string Resolve(string? appImagePath, string? processPath, string baseDirectory)
    {
        var location = !string.IsNullOrWhiteSpace(appImagePath) && Path.IsPathRooted(appImagePath)
            ? appImagePath
            : Path.GetDirectoryName(processPath);
        if (string.IsNullOrWhiteSpace(location))
        {
            location = baseDirectory;
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
    }
}
