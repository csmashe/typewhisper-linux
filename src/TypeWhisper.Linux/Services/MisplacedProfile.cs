using System.Text.Json;
using TypeWhisper.Linux.Services.Ipc;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     The profile in <c>~/TypeWhisper</c>. Up to 0.20.0, TypeWhisper kept its data there when it was
///     started from the home folder while <c>~/.local/share</c> did not exist.
/// </summary>
/// <param name="Folder">Where the profile is.</param>
/// <param name="DataFolder">Where it belongs.</param>
/// <param name="Obstacle">Why it must stay where it is, or <c>null</c> when it can be moved.</param>
internal sealed record MisplacedProfile(string Folder, string DataFolder, string? Obstacle)
{
    /// <summary>
    ///     Finds the profile, or <c>null</c> when there is none, the folder belongs to something else, or
    ///     it is the <paramref name="dataFolder" /> itself. Changes nothing.
    /// </summary>
    internal static MisplacedProfile? Find(string dataFolder)
    {
        var home = Environment.GetFolderPath(
            Environment.SpecialFolder.UserProfile,
            Environment.SpecialFolderOption.DoNotVerify
        );
        if (!Path.IsPathRooted(home))
        {
            return null;
        }

        var folder = new DirectoryInfo(Path.Join(home, "TypeWhisper"));
        var hasKey = File.Exists(Path.Join(folder.FullName, "secret-protection.key"));
        var settings = new FileInfo(Path.Join(folder.FullName, "settings.json"));
        if (!hasKey && !(settings.Exists && Directory.Exists(Path.Join(folder.FullName, "Data"))))
        {
            return null;
        }

        string? obstacle;
        try
        {
            var linked = folder.LinkTarget is not null;
            var owned = SocketPathResolver.IsOwnedByCurrentUser(folder.FullName);
            // Never open settings through an unsafe folder or a symlink just to identify it.
            var identified = !linked && owned && settings.LinkTarget is null
                             && SocketPathResolver.IsOwnedByCurrentUser(settings.FullName)
                             && HasTypeWhisperSettings(settings);
            if (!identified && !hasKey)
            {
                return null;
            }

            if (Path.Exists(dataFolder))
            {
                return ResolveLink(folder.FullName) == ResolveLink(dataFolder)
                    ? null
                    : new MisplacedProfile(folder.FullName, dataFolder, "that folder already exists");
            }

            obstacle =
                linked ? "it is a link"
                : !owned ? "it belongs to another user"
                : ContainsLink(folder) ? "it contains a link"
                : !identified ? "its settings.json could not be read"
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!hasKey)
            {
                return null;
            }

            obstacle = ex.Message;
        }

        // Gone by now when another start moved it during these checks.
        return Directory.Exists(folder.FullName)
            ? new MisplacedProfile(folder.FullName, dataFolder, obstacle)
            : null;
    }

    /// <summary>
    ///     Renames the profile to the data folder, unless there is an obstacle, and returns a warning when
    ///     it stays where it is. A rename is all or nothing and never replaces a folder with content.
    /// </summary>
    internal string? Move()
    {
        var reason = Obstacle;
        if (reason is null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(DataFolder)!);
                Directory.Move(Folder, DataFolder);
                return null;
            }
            catch (DirectoryNotFoundException) when (!Directory.Exists(Folder))
            {
                // Another start moved it first.
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                reason = ex.Message;
            }
        }

        return $"The older TypeWhisper data in '{Folder}' is not used and was not moved to '{DataFolder}': {reason}";
    }

    // Nested links count too: a relative one can point elsewhere after the move.
    private static bool ContainsLink(DirectoryInfo folder)
    {
        var everything = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.None };
        return folder.EnumerateFileSystemInfos("*", everything).Any(entry => entry.LinkTarget is not null);
    }

    // Both keys have been in every version's settings.
    private static bool HasTypeWhisperSettings(FileInfo file)
    {
        try
        {
            // A pipe or device, which could block the read, has no length.
            if (file is not { Exists: true, Length: > 0 })
            {
                return false;
            }

            using var settings = JsonDocument.Parse(File.ReadAllText(file.FullName));
            return settings.RootElement.ValueKind == JsonValueKind.Object
                   && settings.RootElement.TryGetProperty("toggleHotkey", out _)
                   && settings.RootElement.TryGetProperty("autoPaste", out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static string ResolveLink(string path)
    {
        var folder = new DirectoryInfo(path);
        return (folder.ResolveLinkTarget(returnFinalTarget: true) ?? folder).FullName;
    }
}
