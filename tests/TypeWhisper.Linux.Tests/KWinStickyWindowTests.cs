using TypeWhisper.Linux.Services;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class KWinStickyWindowTests
{
    [Fact]
    public void BuildScript_MatchesOnlyTheGivenWindowOfThisProcess()
    {
        Assert.Equal(
            "for (const w of workspace.windowList()) if (w.pid === 42"
            + " && w.captionNormal === \"TypeWhisper Overlay\") w.onAllDesktops = true;",
            KWinStickyWindow.BuildScript(42, "TypeWhisper Overlay")
        );
    }

    [Fact]
    public void BuildScript_EscapesTheTitle()
    {
        var script = KWinStickyWindow.BuildScript(42, "a\"; evil(); \"\u2028Оверлей");

        Assert.DoesNotContain("\"; evil()", script);
        Assert.All(script, static c => Assert.InRange(c, ' ', '~'));
    }
}
