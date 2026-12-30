namespace TypeWhisper.Linux.Services;

/// <summary>
///     Resolution of the XDG base directories the app writes user data into.
/// </summary>
internal static class XdgPaths
{
    /// <summary>
    ///     <c>$XDG_DATA_HOME</c>, falling back to <c>~/.local/share</c> when it is unset
    ///     or relative. The spec treats a relative value as invalid, and honouring one
    ///     would resolve writes against the CWD, where the session never looks. The same
    ///     call <see cref="TypeWhisper.Core.TypeWhisperEnvironment.BasePath" /> makes.
    /// </summary>
    internal static string ResolveDataHome()
    {
        // DoNotVerify: the default option returns an empty string for a missing folder.
        return Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify
        );
    }
}
