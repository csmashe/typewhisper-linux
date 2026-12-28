using System.Text.Json;
using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>Finding the window of a profile's target app: only the user's own processes, per compositor backend.</summary>
public sealed class TargetAppWindowLocatorTests : IDisposable
{
    private const int OwnPid = 50;
    private const int DiscordPid = 100;
    private const int RootDiscordPid = 200;
    private const int ElectronPid = 300;
    private const int SecondDiscordPid = 101;
    private readonly string _proc = TestPaths.CreateTempDirectory("TypeWhisper.TargetAppWindowLocatorTests");

    public TargetAppWindowLocatorTests()
    {
        AddProcess("self", 1000, "typewhisper");
        AddProcess(OwnPid.ToString(), 1000, "discord");
        AddProcess(DiscordPid.ToString(), 1000, "Discord", "/opt/discord/Discord");
        AddProcess(RootDiscordPid.ToString(), 0, "discord");
        AddProcess(ElectronPid.ToString(), 1000, "electron", cmdline: "/usr/lib/electron/electron\0--app");
    }

    public void Dispose()
    {
        TestPaths.DeleteDirectory(_proc);
    }

    [Fact]
    public void Matcher_FindsOnlyTheUsersOwnProcessesOtherThanTypeWhisper()
    {
        Assert.Equal([DiscordPid], Matcher("discord").FindProcessIds());
    }

    [Fact]
    public void Matcher_MatchesTheProgramWhenTheProcessNameDiffers()
    {
        Assert.True(Matcher("electron").Matches(ElectronPid));
    }

    [Fact]
    public void Matcher_MatchesAWindowClassOfAnOwnProcess()
    {
        var app = Matcher("vesktop");

        Assert.True(app.Matches(ElectronPid, "dev.vencord.Vesktop"));
        Assert.False(app.Matches(ElectronPid, "firefox"));
    }

    [Fact]
    public void Matcher_RejectsAnotherUsersWindowEvenWithTheRightClass()
    {
        Assert.False(Matcher("discord").Matches(RootDiscordPid, "discord"));
        Assert.False(Matcher("discord").Matches(null, "discord"));
    }

    [Fact]
    public void Matcher_ExactNamePattern_IsCaseInsensitiveWithoutFlags()
    {
        Assert.Equal("^[sS][lL][aA][cC][kK]\\.[bB][iI][nN]$", Matcher("Slack.bin").ExactNamePattern());
    }

    [Fact]
    public void Sway_PrefersAVisibleWindowOfTheApp()
    {
        using var tree = JsonDocument.Parse($$"""
            {"id":1,"nodes":[{"id":2,"nodes":[
              {"id":10,"pid":{{RootDiscordPid}},"app_id":"discord","visible":true},
              {"id":11,"pid":{{DiscordPid}},"app_id":"discord","visible":false}],
             "floating_nodes":[{"id":12,"pid":{{DiscordPid}},"app_id":"discord","visible":true}]}]}
            """);

        Assert.Equal("12", SwayActiveWindowProvider.FindAppWindow(tree.RootElement, Matcher("discord")));
    }

    [Theory]
    [InlineData("[20,10,11]", "10")]
    [InlineData("[20,11,10]", "11")]
    [InlineData("[20,12,11,10]", "12")]
    public void Sway_TakesTheAppsWindowUsedLast(string focus, string expected)
    {
        using var tree = JsonDocument.Parse($$"""
            {"id":1,"focus":[2],"nodes":[{"id":2,"focus":{{focus}},"nodes":[
              {"id":10,"pid":{{DiscordPid}},"app_id":"discord","visible":true},
              {"id":11,"pid":{{DiscordPid}},"app_id":"discord","visible":true},
              {"id":20,"pid":{{ElectronPid}},"app_id":"game","visible":true}],
             "floating_nodes":[{"id":12,"pid":{{DiscordPid}},"app_id":"discord","visible":true}]}]}
            """);

        Assert.Equal(expected, SwayActiveWindowProvider.FindAppWindow(tree.RootElement, Matcher("discord")));
    }

    [Fact]
    public void Sway_FallsBackToAHiddenWindow()
    {
        using var tree = JsonDocument.Parse($$"""
            {"id":1,"nodes":[{"id":11,"pid":{{DiscordPid}},"app_id":"discord","visible":false}]}
            """);

        Assert.Equal("11", SwayActiveWindowProvider.FindAppWindow(tree.RootElement, Matcher("discord")));
    }

    [Fact]
    public async Task Sway_ActivatesTheContainerById()
    {
        var runner = new FakeProcessRunner();
        IAppWindowLocator sway = new SwayActiveWindowProvider(runner);

        Assert.True(await sway.TryActivateAppWindowAsync("12", CancellationToken.None));
        Assert.False(await sway.TryActivateAppWindowAsync("12] kill; [con_id=1", CancellationToken.None));
        var invocation = Assert.Single(runner.Invocations);
        Assert.Equal(["[con_id=12]", "focus"], invocation.Args);
    }

    [Fact]
    public void Hyprland_PicksTheMostRecentlyFocusedMappedWindow()
    {
        using var clients = JsonDocument.Parse($$"""
            [{"address":"0xa","pid":{{DiscordPid}},"class":"discord","mapped":true,"focusHistoryID":4},
             {"address":"0xb","pid":{{DiscordPid}},"class":"discord","mapped":false,"focusHistoryID":0},
             {"address":"0xc","pid":{{RootDiscordPid}},"class":"discord","mapped":true,"focusHistoryID":1},
             {"address":"0xd","pid":{{DiscordPid}},"class":"discord","mapped":true,"focusHistoryID":2}]
            """);

        Assert.Equal("0xd", HyprlandActiveWindowProvider.FindAppWindow(clients.RootElement, Matcher("discord")));
    }

    [Fact]
    public async Task Hyprland_ActivationNeedsHyprctlsOk()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith((file, args) => file == "hyprctl" && args[0] == "dispatch", "No such window found");
        IAppWindowLocator hyprland = new HyprlandActiveWindowProvider(runner);

        Assert.False(await hyprland.TryActivateAppWindowAsync("0xd", CancellationToken.None));
        Assert.Equal(["dispatch", "focuswindow", "address:0xd"], Assert.Single(runner.Invocations).Args);
    }

    [Fact]
    public async Task KWin_SearchesTheClassAndSkipsAnotherUsersWindow()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith((_, args) => args[0] == "search" && args[1] == "--class", "{root}\n{mine}\n");
        runner.RespondWith((_, args) => args is ["getwindowpid", "{root}"], RootDiscordPid.ToString());
        runner.RespondWith((_, args) => args is ["getwindowpid", "{mine}"], DiscordPid.ToString());
        IAppWindowLocator kwin = new KWinActiveWindowProvider(runner, NoWindowList);

        Assert.Equal("{mine}", await kwin.TryFindAppWindowAsync(Matcher("discord"), CancellationToken.None));
        Assert.Equal(["search", "--all", "--pid", DiscordPid.ToString(), "--class", ".*"], runner.Invocations.First(call => call.Args[0] == "search").Args);
        Assert.Contains(runner.Invocations, call => call.Args.SequenceEqual(["search", "--class", @"^(.*\..*\.)?[dD][iI][sS][cC][oO][rR][dD]$"]));
    }

    [Fact]
    public async Task KWin_PrefersTheAppsActiveWindowOverAnotherProcesssWindow()
    {
        AddProcess(SecondDiscordPid.ToString(), 1000, "discord");
        var runner = new FakeProcessRunner();
        runner.RespondWith((_, args) => args is ["getactivewindow"], "{front}");
        runner.RespondWith((_, args) => args is ["getwindowclassname", "{front}"], "discord");
        runner.RespondWith((_, args) => args is ["getwindowpid", "{front}"], SecondDiscordPid.ToString());
        runner.RespondWith((_, args) => args[0] == "search", "{back}");
        runner.RespondWith((_, args) => args is ["getwindowpid", "{back}"], DiscordPid.ToString());
        IAppWindowLocator kwin = new KWinActiveWindowProvider(runner, NoWindowList);

        Assert.Equal("{front}", await kwin.TryFindAppWindowAsync(Matcher("discord"), CancellationToken.None));
        Assert.DoesNotContain(runner.Invocations, call => call.Args[0] == "search");
    }

    [Fact]
    public async Task KWin_SearchesWhenAnotherAppIsActive()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith((_, args) => args is ["getactivewindow"], "{game}");
        runner.RespondWith((_, args) => args is ["getwindowclassname", "{game}"], "game");
        runner.RespondWith((_, args) => args is ["getwindowpid", "{game}"], ElectronPid.ToString());
        runner.RespondWith((_, args) => args[0] == "search" && args[1] == "--all", "{chat}");
        runner.RespondWith((_, args) => args is ["getwindowpid", "{chat}"], DiscordPid.ToString());
        IAppWindowLocator kwin = new KWinActiveWindowProvider(runner, NoWindowList);

        Assert.Equal("{chat}", await kwin.TryFindAppWindowAsync(Matcher("discord"), CancellationToken.None));
    }

    [Theory]
    [InlineData(true, true, "{last}")]
    [InlineData(false, true, "{earlier}")]
    [InlineData(false, false, "{last}")]
    public async Task KWin_TakesTheAppsWindowUsedLastAndPrefersAVisibleOne(bool lastVisible, bool earlierVisible, string expected)
    {
        AddProcess(SecondDiscordPid.ToString(), 1000, "discord");
        var runner = new FakeProcessRunner();
        IReadOnlyList<KWinWindow> windows =
        [
            new("{game}", ElectronPid, "game", "game", true),
            new("{root}", RootDiscordPid, "discord", "discord", true),
            new("{last}", SecondDiscordPid, "discord", "discord", lastVisible),
            new("{earlier}", DiscordPid, "discord", "discord", earlierVisible),
        ];
        IAppWindowLocator kwin = new KWinActiveWindowProvider(runner, _ => Task.FromResult<IReadOnlyList<KWinWindow>?>(windows));

        Assert.Equal(expected, await kwin.TryFindAppWindowAsync(Matcher("discord"), CancellationToken.None));
        Assert.DoesNotContain(runner.Invocations, call => call.Args[0] == "search");
    }

    [Fact]
    public async Task KWin_SearchesWhenTheReportHasNoWindowOfTheApp()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith((_, args) => args[0] == "search", "{chat}");
        runner.RespondWith((_, args) => args is ["getwindowpid", "{chat}"], DiscordPid.ToString());
        IAppWindowLocator kwin = new KWinActiveWindowProvider(runner, _ => Task.FromResult<IReadOnlyList<KWinWindow>?>([]));

        Assert.Equal("{chat}", await kwin.TryFindAppWindowAsync(Matcher("discord"), CancellationToken.None));
    }

    [Fact]
    public void KWin_ReadsTheReportedWindows()
    {
        var window = Assert.Single(KWinWindowList.Parse(
            """[{"Id":"{a}","Pid":100,"WindowClass":"discord","Name":"Discord","Visible":true}]""")!);

        Assert.Equal(new KWinWindow("{a}", 100, "discord", "Discord", true), window);
        Assert.Null(KWinWindowList.Parse("undefined"));
    }

    [Fact]
    public async Task Xdotool_SearchesTheAppsProcessesAndTakesTheFrontMostWindow()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith((_, args) => args is ["search", "--onlyvisible", "--pid", "100"], "41\n42\n");
        runner.RespondWith((_, args) => args[0] == "getwindowpid", DiscordPid.ToString());
        IAppWindowLocator xdotool = new XdotoolActiveWindowProvider(runner);

        Assert.Equal("42", await xdotool.TryFindAppWindowAsync(Matcher("discord"), CancellationToken.None));
    }

    [Fact]
    public async Task Xdotool_FindsAWindowOnAnotherWorkspaceButNoUnmanagedOne()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith((_, args) => args is ["search", "--pid", "100"], "41\n42\n43\n");
        runner.RespondWith((_, args) => args is ["get_desktop_for_window", "42"], "1");
        runner.RespondWith((_, args) => args[0] == "getwindowpid", DiscordPid.ToString());
        IAppWindowLocator xdotool = new XdotoolActiveWindowProvider(runner);

        Assert.Equal("42", await xdotool.TryFindAppWindowAsync(Matcher("discord"), CancellationToken.None));
    }

    [Fact]
    public async Task Xdotool_PrefersAVisibleWindowOverOneOnAnotherWorkspace()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith((_, args) => args is ["search", "--onlyvisible", "--class", _], "41");
        runner.RespondWith((_, args) => args is ["search", "--pid", "100"], "42");
        runner.RespondWith((_, args) => args[0] == "get_desktop_for_window", "1");
        runner.RespondWith((_, args) => args[0] == "getwindowpid", DiscordPid.ToString());
        IAppWindowLocator xdotool = new XdotoolActiveWindowProvider(runner);

        Assert.Equal("41", await xdotool.TryFindAppWindowAsync(Matcher("discord"), CancellationToken.None));
    }

    [Fact]
    public async Task Xdotool_FindsNothingWhenTheAppHasNoWindow()
    {
        var runner = new FakeProcessRunner();
        runner.FailWhen((_, args) => args[0] == "search");
        IAppWindowLocator xdotool = new XdotoolActiveWindowProvider(runner);

        Assert.Null(await xdotool.TryFindAppWindowAsync(Matcher("discord"), CancellationToken.None));
    }

    [Fact]
    public void Backend_GnomeOnWaylandHasNone_BecauseXdotoolOnlySeesXWayland()
    {
        var runner = new FakeProcessRunner();
        var service = new ActiveWindowService([Applicable("gnome-window-calls"), new XdotoolActiveWindowProvider(runner)],
            new AtSpiUrlExtractor(runner), runner, isWaylandSession: () => true);

        Assert.Null(service.GetTargetAppBackend());
    }

    [Fact]
    public void Backend_IsTheFirstApplicableProviderThatFindsWindows()
    {
        var runner = new FakeProcessRunner();
        var compositor = new FakeLocatorProvider();
        var service = new ActiveWindowService([Applicable("gnome-window-calls"), compositor, new XdotoolActiveWindowProvider(runner)],
            new AtSpiUrlExtractor(runner), runner, isWaylandSession: () => true);

        Assert.Same(compositor, service.GetTargetAppBackend()?.Provider);
    }

    private static Task<IReadOnlyList<KWinWindow>?> NoWindowList(CancellationToken ct)
    {
        return Task.FromResult<IReadOnlyList<KWinWindow>?>(null);
    }

    private static IActiveWindowProvider Applicable(string name)
    {
        var provider = new Mock<IActiveWindowProvider>();
        provider.Setup(item => item.IsApplicable()).Returns(true);
        provider.SetupGet(item => item.Name).Returns(name);
        return provider.Object;
    }

    private TargetAppMatcher Matcher(string app)
    {
        return new TargetAppMatcher(app, _proc, OwnPid);
    }

    private void AddProcess(string pid, int uid, string comm, string? exe = null, string? cmdline = null)
    {
        var directory = Directory.CreateDirectory(Path.Join(_proc, pid)).FullName;
        File.WriteAllText(Path.Join(directory, "status"), $"Name:\t{comm}\nUid:\t{uid}\t{uid}\t{uid}\t{uid}\n");
        File.WriteAllText(Path.Join(directory, "comm"), comm + "\n");
        File.WriteAllText(Path.Join(directory, "cmdline"), cmdline ?? comm + "\0");
        if (exe is not null)
        {
            File.CreateSymbolicLink(Path.Join(directory, "exe"), exe);
        }
    }

    private sealed class FakeLocatorProvider : IActiveWindowProvider, IAppWindowLocator
    {
        public string Name => "compositor";
        public bool IsApplicable() => true;
        public Task<ActiveWindowSnapshot?> TryGetActiveWindowAsync(CancellationToken ct) => Task.FromResult<ActiveWindowSnapshot?>(null);
        public Task<string?> TryFindAppWindowAsync(TargetAppMatcher app, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<bool> TryActivateAppWindowAsync(string windowId, CancellationToken ct) => Task.FromResult(false);
    }
}
