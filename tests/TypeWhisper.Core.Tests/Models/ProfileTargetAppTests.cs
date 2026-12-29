using System.Text.Json;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Tests.Models;

public sealed class ProfileTargetAppTests
{
    private static Profile Create(string? targetApp = null) => new() { Id = "test", Name = "Test", TargetAppProcessName = targetApp };

    [Theory]
    [InlineData("discord", true)]
    [InlineData(" Signal ", true)]
    [InlineData("telegram-desktop", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("/usr/bin/discord", false)]
    [InlineData("discord,slack", false)]
    [InlineData("dis\ncord", false)]
    [InlineData("a`;b", false)]
    public void IsValid_AcceptsProcessNamesWithoutAPath(string value, bool expected) =>
        Assert.Equal(expected, ProfileTargetApp.IsValid(value));

    [Fact]
    public void IsValid_RejectsNamesLongerThanTheLimit() =>
        Assert.False(ProfileTargetApp.IsValid(new string('a', ProfileTargetApp.MaxLength + 1)));

    [Fact]
    public void Of_TrimsTheName() => Assert.Equal("discord", ProfileTargetApp.Of(Create(" discord ")));

    [Fact]
    public void Of_IgnoresAnInvalidHandEditedName() => Assert.Null(ProfileTargetApp.Of(Create("/usr/bin/discord")));

    [Fact]
    public void Of_IsNullWithoutAProfileOrTarget()
    {
        Assert.Null(ProfileTargetApp.Of(null));
        Assert.Null(ProfileTargetApp.Of(Create()));
    }

    [Fact]
    public void Json_LeavesTheFieldsOutWhenUnset()
    {
        var json = JsonSerializer.Serialize(Create());

        Assert.DoesNotContain(nameof(Profile.TargetAppProcessName), json, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(Profile.TargetAppSubmitWithoutFieldCheck), json, StringComparison.Ordinal);
    }

    [Fact]
    public void Json_RoundTripsTheTarget()
    {
        var json = JsonSerializer.Serialize(Create("discord") with { TargetAppSubmitWithoutFieldCheck = true });
        var read = JsonSerializer.Deserialize<Profile>(json)!;

        Assert.Equal("discord", read.TargetAppProcessName);
        Assert.True(read.TargetAppSubmitWithoutFieldCheck);
    }
}
