using System.Net;
using System.Text;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class UpdateCheckServiceTests : IDisposable
{
    private const string NewVersion = "9999.0.0";

    private readonly string _directory = TestPaths.CreateTempDirectory("update-check");
    private readonly ReleasesHandler _handler = new();
    private readonly LinuxPreferencesService _prefs;
    private readonly List<TimeSpan> _requestTimes = [];
    private readonly List<TimeSpan> _announceTimes = [];
    private readonly List<string> _announced = [];
    private Func<int, bool> _announceWorks = _ => true;
    private DateTime _now = new(2026, 11, 21, 12, 0, 0, DateTimeKind.Utc);

    // Time awake since the loop started, which is what the loop's delays measure. _now also moves while asleep.
    private TimeSpan _awake;
    private TimeSpan _runFor;
    private Action? _afterFirstStep;
    private Action? _afterEveryStep;
    private bool _writeFails;

    public UpdateCheckServiceTests()
    {
        _handler.Requested = () => _requestTimes.Add(_awake);
        _prefs = new LinuxPreferencesService(
            Path.Join(_directory, "linux-preferences.json"),
            (path, contents) =>
            {
                if (_writeFails)
                {
                    throw new IOException("disk full");
                }

                AtomicFileWrite.WriteAllText(path, contents);
            }
        );
    }

    public void Dispose()
    {
        TestPaths.DeleteDirectory(_directory);
    }

    [Fact]
    public async Task Loop_ChecksAtStartupAndAgainADayLaterWhileRunning()
    {
        _runFor = TimeSpan.FromHours(47);
        var sut = CreateService();

        await RunLoopAsync(sut);

        Assert.Equal([TimeSpan.Zero, TimeSpan.FromHours(24)], _requestTimes);
        Assert.True(sut.LastResult.UpdateAvailable);
        Assert.Equal(NewVersion, sut.LastResult.LatestVersion);
    }

    [Fact]
    public async Task Loop_WaitsWhileRecordingAndChecksOnceRecordingEnds()
    {
        var recording = true;
        _afterFirstStep = () => recording = false;
        _runFor = TimeSpan.FromHours(1);
        var sut = CreateService();

        await RunLoopAsync(sut, () => recording);

        Assert.Equal([TimeSpan.FromMinutes(15)], _requestTimes);
    }

    [Fact]
    public async Task Loop_RetriesAFailedCheckAfterAnHour()
    {
        _handler.Fail = true;
        _runFor = TimeSpan.FromHours(2);
        var sut = CreateService();

        await RunLoopAsync(sut);

        Assert.Equal([TimeSpan.Zero, TimeSpan.FromHours(1), TimeSpan.FromHours(2)], _requestTimes);
        Assert.Null(_prefs.Current.LastUpdateCheckUtc);
    }

    [Fact]
    public async Task Loop_ChecksNothingWhileTheSwitchIsOff()
    {
        _prefs.Update(p => p with { CheckForUpdatesOnStartup = false });
        _runFor = TimeSpan.FromHours(48);
        var sut = CreateService();

        await RunLoopAsync(sut);
        Assert.Equal(0, _handler.Requests);

        await sut.CheckAsync();
        Assert.Equal(1, _handler.Requests);
        Assert.True(sut.LastResult.UpdateAvailable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Loop_StopsChecksAndRetriesOnceSwitchedOff(bool checkFails)
    {
        _handler.Fail = checkFails;
        _runFor = TimeSpan.FromHours(48);
        var sut = CreateService();
        _afterFirstStep = () => sut.DailyChecksEnabled = false;

        await RunLoopAsync(sut);

        Assert.Equal([TimeSpan.Zero], _requestTimes);
    }

    [Fact]
    public async Task Loop_SendsNothingWhenSwitchedOffWhileWaitingForAManualCheck()
    {
        var sut = CreateService();
        var manualReply = new TaskCompletionSource();
        _handler.Hold = manualReply.Task;
        var manual = sut.CheckAsync();
        _now += TimeSpan.FromHours(2);
        _runFor = TimeSpan.Zero;
        var loop = RunLoopAsync(sut);

        sut.DailyChecksEnabled = false;
        manualReply.SetResult();
        await manual;
        await loop;

        Assert.Equal(1, _handler.Requests);
    }

    [Theory]
    [InlineData(5, 24)]
    [InlineData(30, 30)]
    public async Task Loop_ChecksWhenDueAfterBeingSwitchedOnAgain(double onAfterHours, double checkedAfterHours)
    {
        _runFor = TimeSpan.FromHours(checkedAfterHours + 1);
        var sut = CreateService();
        _afterFirstStep = () => sut.DailyChecksEnabled = false;
        _afterEveryStep = () =>
        {
            if (_awake >= TimeSpan.FromHours(onAfterHours))
            {
                sut.DailyChecksEnabled = true;
            }
        };

        await RunLoopAsync(sut);

        Assert.Equal([TimeSpan.Zero, TimeSpan.FromHours(checkedAfterHours)], _requestTimes);
    }

    [Fact]
    public async Task Loop_ChecksAtOnceWhenSwitchedOnAndOnlyOnce()
    {
        // Waits that never end by themselves, so only the switch can wake the loop.
        using var waits = new SemaphoreSlim(0);
        using var stop = new CancellationTokenSource();
        var sut = new UpdateCheckService(_prefs, new HttpClient(_handler, disposeHandler: false), () => _now, (_, token) =>
        {
            // ReSharper disable once AccessToDisposedClosure -- the loop has ended before the semaphore is disposed.
            waits.Release();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        }) { DailyChecksEnabled = false };
        var loop = sut.RunBackgroundChecksAsync(() => false, Announce, stop.Token);
        Assert.True(await waits.WaitAsync(TimeSpan.FromSeconds(10), stop.Token));
        Assert.Equal(0, _handler.Requests);

        sut.DailyChecksEnabled = true;
        Assert.True(await waits.WaitAsync(TimeSpan.FromSeconds(10), stop.Token));
        Assert.Equal(1, _handler.Requests);

        sut.DailyChecksEnabled = false;
        sut.DailyChecksEnabled = true;
        Assert.False(await waits.WaitAsync(TimeSpan.FromMilliseconds(100), stop.Token));
        Assert.Equal(1, _handler.Requests);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
    }

    [Fact]
    public async Task Loop_DoesNotAnnounceWhatACheckFindsAfterBeingSwitchedOff()
    {
        var sut = CreateService();
        _handler.Requested = () => sut.DailyChecksEnabled = false;

        await RunLoopAsync(sut);

        Assert.True(sut.LastResult.UpdateAvailable);
        Assert.Empty(_announced);
        Assert.False(_prefs.Current.CheckForUpdatesOnStartup);
    }

    [Fact]
    public async Task Loop_UsesTheCachedResultUntilTheDailyCheckIsDue()
    {
        _prefs.Update(p => p with
        {
            LastUpdateCheckUtc = _now - TimeSpan.FromHours(20),
            LastKnownLatestVersion = NewVersion,
            LastKnownLatestUrl = "https://example.com/cached",
        });
        _runFor = TimeSpan.FromHours(4);
        var sut = CreateService();
        var published = new List<string?>();
        sut.ResultChanged += result => published.Add(result.ReleaseUrl);

        await RunLoopAsync(sut);

        Assert.Equal([TimeSpan.FromHours(4)], _requestTimes);
        Assert.Equal(["https://example.com/cached", "https://example.com/release"], published);
    }

    [Fact]
    public void Later_HidesTheBannerForADayOnly()
    {
        var sut = CreateService();
        var raised = 0;
        sut.ResultChanged += _ => raised++;

        sut.SnoozeUpdate();

        Assert.Equal(1, raised);
        Assert.True(sut.IsSuppressed(NewVersion));
        _now += UpdateCheckService.s_snoozeDuration;
        Assert.False(sut.IsSuppressed(NewVersion));
    }

    [Fact]
    public async Task Loop_ActsOnceWhenLaterEndsAndDoesNothingWhileNothingIsDue()
    {
        var laterEnds = TimeSpan.FromHours(3.1);
        _runFor = TimeSpan.FromHours(23);
        _announceWorks = _ => false;
        var sut = CreateService();
        _prefs.Update(p => p with { UpdateSnoozedUntilUtc = _now + laterEnds });
        var publishTimes = new List<TimeSpan>();
        sut.ResultChanged += _ => publishTimes.Add(_awake);
        LinuxPreferences? afterStartup = null;
        _afterFirstStep = () => afterStartup = _prefs.Current;

        await RunLoopAsync(sut);

        Assert.Equal([TimeSpan.Zero], _requestTimes);
        Assert.Equal([TimeSpan.Zero, laterEnds], publishTimes);
        Assert.Equal([laterEnds], _announceTimes);
        Assert.Same(afterStartup, _prefs.Current);
    }

    [Fact]
    public async Task Loop_ChecksSoonAfterWakingWhenTheLastCheckIsOverADayOld()
    {
        _runFor = TimeSpan.FromHours(1);
        _afterFirstStep = () => _now += TimeSpan.FromHours(24);

        await RunLoopAsync(CreateService());

        Assert.Equal([TimeSpan.Zero, TimeSpan.FromMinutes(15)], _requestTimes);
    }

    [Fact]
    public async Task Loop_RetriesAFailedCheckSoonAfterWakingWhenAnHourHasPassed()
    {
        _handler.Fail = true;
        _runFor = TimeSpan.FromHours(1);
        _afterFirstStep = () => _now += TimeSpan.FromHours(1);

        await RunLoopAsync(CreateService());

        Assert.Equal([TimeSpan.Zero, TimeSpan.FromMinutes(15)], _requestTimes);
    }

    [Fact]
    public async Task Loop_BringsTheBannerBackSoonAfterWakingWhenLaterEndedAsleep()
    {
        _prefs.Update(p => p with
        {
            LastUpdateCheckUtc = _now,
            LastKnownLatestVersion = NewVersion,
            UpdateSnoozedUntilUtc = _now + TimeSpan.FromHours(5),
        });
        _runFor = TimeSpan.FromHours(1);
        _afterFirstStep = () => _now += TimeSpan.FromHours(8);
        var sut = CreateService();
        var bannerTimes = new List<TimeSpan>();
        sut.ResultChanged += result =>
        {
            if (!sut.IsSuppressed(result.LatestVersion))
            {
                bannerTimes.Add(_awake);
            }
        };

        await RunLoopAsync(sut);

        Assert.Equal([TimeSpan.FromMinutes(15)], bannerTimes);
        Assert.Empty(_requestTimes);
    }

    [Fact]
    public async Task Loop_ShowsTheCachedUpdateWhenLaterEndsEvenIfThatRefreshFails()
    {
        _prefs.Update(p => p with
        {
            LastUpdateCheckUtc = _now - TimeSpan.FromHours(23.5),
            LastKnownLatestVersion = NewVersion,
            UpdateSnoozedUntilUtc = _now + TimeSpan.FromMinutes(30),
        });
        _handler.Fail = true;
        _runFor = TimeSpan.FromMinutes(30);
        var sut = CreateService();
        var published = new List<UpdateCheckResult>();
        sut.ResultChanged += published.Add;

        await RunLoopAsync(sut);

        Assert.Equal([TimeSpan.FromMinutes(30)], _requestTimes);
        var last = published[^1];
        Assert.True(last is { Faulted: false, UpdateAvailable: true });
        Assert.False(sut.IsSuppressed(last.LatestVersion));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("9998.0.0")]
    public async Task Loop_KeepsTheNewestReleaseWhenItsWriteFailedAndALaterRefreshFails(string? persisted)
    {
        _prefs.Update(p => p with { LastKnownLatestVersion = persisted });
        _writeFails = true;
        _runFor = TimeSpan.FromHours(1);
        _afterFirstStep = () => _handler.Fail = true;
        var sut = CreateService();

        await RunLoopAsync(sut);

        Assert.Equal(2, _handler.Requests);
        Assert.Equal(persisted, _prefs.Current.LastKnownLatestVersion);
        Assert.True(sut.LastResult is { Faulted: false, UpdateAvailable: true, LatestVersion: NewVersion });
    }

    [Fact]
    public async Task ManualCheck_KeepsTheReleaseKnownBeforeARestartWhenItFails()
    {
        await CreateService().CheckAsync();
        _handler.Fail = true;

        var result = await CreateService().CheckAsync();

        Assert.True(result is { Faulted: true, UpdateAvailable: true, LatestVersion: NewVersion });
        Assert.Equal("https://example.com/release", result.ReleaseUrl);
    }

    [Fact]
    public async Task Loop_KeepsAManualChecksFailureOnAWakeWithoutARequest()
    {
        _prefs.Update(p => p with { UpdateSnoozedUntilUtc = _now + TimeSpan.FromHours(3) });
        var sut = CreateService();
        var published = new List<UpdateCheckResult>();
        _runFor = TimeSpan.FromHours(3);
        _afterFirstStep = () =>
        {
            _handler.Fail = true;
            sut.CheckAsync().GetAwaiter().GetResult();
            published.Clear();
            sut.ResultChanged += published.Add;
        };

        await RunLoopAsync(sut);

        // Later has ended, so the wake refreshes the banner and sends the notice.
        Assert.Equal(2, _handler.Requests);
        Assert.True(Assert.Single(published) is { Faulted: true, UpdateAvailable: true, LatestVersion: NewVersion });
        Assert.Equal(published[0], sut.LastResult);
        Assert.Equal([NewVersion], _announced);
    }

    [Fact]
    public async Task Loop_TreatsACheckStampFromTheFutureAsDue()
    {
        _prefs.Update(p => p with { LastUpdateCheckUtc = _now + TimeSpan.FromDays(30) });
        var sut = CreateService();

        await RunLoopAsync(sut);

        Assert.Equal(1, _handler.Requests);
    }

    [Fact]
    public async Task Loop_RetriesAFailedCheckWhenTheClockWentBackwards()
    {
        _handler.Fail = true;
        _runFor = TimeSpan.FromMinutes(75);
        _afterFirstStep = () => _now -= TimeSpan.FromDays(30);
        var sut = CreateService();

        await RunLoopAsync(sut);

        Assert.Equal([TimeSpan.Zero, TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(75)], _requestTimes);
    }

    [Fact]
    public async Task Loop_ChecksWithinADayWhenTheClockWentBackwardsAfterACheck()
    {
        _runFor = TimeSpan.FromHours(24);
        _afterFirstStep = () => _now -= TimeSpan.FromDays(30);

        await RunLoopAsync(CreateService());

        Assert.Equal([TimeSpan.Zero, TimeSpan.FromMinutes(15)], _requestTimes);
    }

    [Fact]
    public void Skip_HidesOnlyThatVersion()
    {
        var sut = CreateService();

        sut.DismissUpdate(NewVersion);

        Assert.True(sut.IsSuppressed(NewVersion));
        Assert.False(sut.IsSuppressed("10000.0.0"));
    }

    [Fact]
    public async Task Loop_AnnouncesEachNewVersionOnce()
    {
        _runFor = TimeSpan.FromHours(48);
        var sut = CreateService();

        await RunLoopAsync(sut);

        Assert.Equal(3, _handler.Requests);
        Assert.Equal([NewVersion], _announced);
        Assert.Equal(NewVersion, _prefs.Current.LastNotifiedUpdateVersion);

        // A restart must not announce the same version again.
        _runFor = TimeSpan.Zero;
        _now += TimeSpan.FromDays(1);
        await RunLoopAsync(CreateService());
        Assert.Single(_announced);
    }

    [Fact]
    public async Task Loop_RetriesAnAnnouncementThatFailedToShow()
    {
        _runFor = TimeSpan.FromHours(48);
        _announceWorks = attempt => attempt > 1;
        var notifiedAfterFailure = "unset";
        _afterFirstStep = () => notifiedAfterFailure = _prefs.Current.LastNotifiedUpdateVersion;

        await RunLoopAsync(CreateService());

        Assert.Null(notifiedAfterFailure);
        Assert.Equal([NewVersion, NewVersion], _announced);
        Assert.Equal([TimeSpan.Zero, TimeSpan.FromHours(24)], _announceTimes);
        Assert.Equal(NewVersion, _prefs.Current.LastNotifiedUpdateVersion);
    }

    [Fact]
    public async Task Loop_DoesNotAnnounceASkippedOrSnoozedVersion()
    {
        var skipped = CreateService();
        skipped.DismissUpdate(NewVersion);
        await RunLoopAsync(skipped);

        _prefs.Update(p => p with { DismissedUpdateVersion = null, UpdateSnoozedUntilUtc = _now + TimeSpan.FromDays(2) });
        _now += TimeSpan.FromDays(1);
        await RunLoopAsync(CreateService());

        Assert.Empty(_announced);
        Assert.Null(_prefs.Current.LastNotifiedUpdateVersion);
    }

    private UpdateCheckService CreateService()
    {
        return new UpdateCheckService(_prefs, new HttpClient(_handler, disposeHandler: false), () => _now, Delay);
    }

    private async Task RunLoopAsync(UpdateCheckService sut, Func<bool>? isRecording = null)
    {
        _awake = TimeSpan.Zero;
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => sut.RunBackgroundChecksAsync(isRecording ?? (() => false), Announce)
        );
    }

    private Task<bool> Announce(string version)
    {
        _announced.Add(version);
        _announceTimes.Add(_awake);
        return Task.FromResult(_announceWorks(_announced.Count));
    }

    // Moves the clock instead of sleeping; the first delay that ends after _runFor ends the loop.
    private Task Delay(TimeSpan span, CancellationToken cancellationToken)
    {
        if (_awake + span > _runFor)
        {
            throw new OperationCanceledException();
        }

        _awake += span;
        _now += span;
        var afterFirstStep = _afterFirstStep;
        _afterFirstStep = null;
        afterFirstStep?.Invoke();
        _afterEveryStep?.Invoke();
        return Task.CompletedTask;
    }

    private sealed class ReleasesHandler : HttpMessageHandler
    {
        public bool Fail { get; set; }
        public int Requests { get; private set; }
        public Action? Requested { get; set; }
        public Task Hold { get; set; } = Task.CompletedTask;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests++;
            Requested?.Invoke();
            await Hold.WaitAsync(cancellationToken);
            if (Fail)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            const string body =
                $$"""[{"tag_name":"v{{NewVersion}}","html_url":"https://example.com/release","prerelease":false,"draft":false}]""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }
}

public sealed class UpdateNotificationServiceTests
{
    [Fact]
    public async Task Notify_SendsADesktopNotificationNamingTheVersion()
    {
        var runner = new FakeProcessRunner();

        await new UpdateNotificationService(runner).NotifyAsync("1.2.3");

        var call = Assert.Single(runner.Invocations);
        Assert.Equal("gdbus", call.FileName);
        Assert.Contains("org.freedesktop.Notifications.Notify", call.Args);
        Assert.Contains(Loc.Instance.GetString("Update.NotificationSummary", "1.2.3"), call.Args);
        Assert.Contains(Loc.Instance["Update.NotificationBody"], call.Args);
    }

    [Fact]
    public async Task Notify_ReportsWhetherTheNoticeWasShown()
    {
        Assert.True(await new UpdateNotificationService(new FakeProcessRunner()).NotifyAsync("1.2.3"));
        Assert.False(
            await new UpdateNotificationService(new FakeProcessRunner { Default = new ProcessRunResult(true, false, 1, "", "no daemon") })
                .NotifyAsync("1.2.3")
        );
    }
}
