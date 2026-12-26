using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class X11NoInputFocusTests
{
    /// <summary>
    ///     A window that opens without the focus must also refuse it later, while it is invisible.
    ///     Checks only that each one is shown through the helper; the hint itself needs an X server.
    /// </summary>
    [Fact]
    public void EveryWindowShownWithoutActivation_RefusesTheKeyboardFocus()
    {
        var root = Path.Join(FindRepositoryRoot(), "src", "TypeWhisper.Linux", "Views");
        var windows = Directory
            .EnumerateFiles(root, "*.axaml", SearchOption.AllDirectories)
            .Where(path => File.ReadAllText(path).Contains("ShowActivated=\"False\"", StringComparison.Ordinal))
            .ToList();

        Assert.Superset(
            new HashSet<string?> { "DictationOverlayWindow.axaml", "LearnedCorrectionToastWindow.axaml", "LiveTextWindow.axaml" },
            windows.Select(Path.GetFileName).ToHashSet());
        Assert.Empty(windows
            .Where(path => !File.ReadAllText($"{path}.cs").Contains("X11NoInputFocus.Show(this);", StringComparison.Ordinal))
            .Select(Path.GetFileName));
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Join(directory.FullName, "TypeWhisper.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
