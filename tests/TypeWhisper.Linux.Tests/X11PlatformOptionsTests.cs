using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class X11PlatformOptionsTests
{
    [Fact]
    public void SessionManagement_IsDisabled_SoLogoutIsNeverCancelled()
    {
        Assert.False(Program.CreateX11PlatformOptions().EnableSessionManagement);
    }
}
