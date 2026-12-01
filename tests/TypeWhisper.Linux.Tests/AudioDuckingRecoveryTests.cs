using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Linux.Services;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class AudioDuckingRecoveryTests
{
    private const string ServerCookie = "3922:700c";
    private const string Firefox = "sink-input-by-application-name:Firefox";
    private static readonly string[] s_list = ["list", "sink-inputs"];

    [Fact]
    public void RestoreAudio_leaves_a_stream_the_user_changed_while_ducked()
    {
        var runner = CreateRunner(Stream(10, 40000), Stream(10, 50000));
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>());

        service.DuckAudio(0.5f);
        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "10", "20000"));
        Assert.Equal(0, CountSets(runner, "10", "40000"));
    }

    [Fact]
    public void RestoreAudio_checks_each_stream_against_a_listing_taken_just_before_its_set()
    {
        // The user raises 11 while 10 is being restored.
        var runner = CreateRunner(
            Stream(10, 40000) + Stream(11, 30000),
            Stream(10, 20000) + Stream(11, 30000),
            Stream(10, 20000) + Stream(11, 15000),
            Stream(10, 40000) + Stream(11, 50000)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>());

        service.DuckAudio(0.5f);
        Assert.Equal(1, CountSets(runner, "11", "15000"));
        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "10", "40000"));
        Assert.Equal(0, CountSets(runner, "11", "30000"));
    }

    [Fact]
    public void RestoreAudio_keeps_the_entry_and_sets_nothing_when_the_listing_fails()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var runner = new FakeProcessRunner();
        var listCalls = 0;
        runner.RespondWith((_, args) => args.SequenceEqual(s_list) && listCalls++ == 0, Stream(10, 40000));
        runner.FailWhen((_, args) => args.SequenceEqual(s_list), "Connection failure");
        runner.RespondWith((_, args) => args.SequenceEqual(["info"]), $"Cookie: {ServerCookie}\n");
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);

        service.DuckAudio(0.5f);
        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "10", "20000"));
        Assert.Equal(0, CountSets(runner, "10", "40000"));
        Assert.Contains("\"10\"", File.ReadAllText(journal), StringComparison.Ordinal);
    }


    [Fact]
    public async Task A_restore_whose_listing_failed_is_retried_once_pactl_recovers()
    {
        var runner = new FakeProcessRunner();
        var listCalls = 0;
        runner.FailWhen((_, args) => args.SequenceEqual(s_list) && ++listCalls == 2, "Connection failure");
        runner.RespondWith((_, args) => args.SequenceEqual(s_list) && listCalls == 1, Stream(10, 40000));
        runner.RespondWith((_, args) => args.SequenceEqual(s_list), Stream(10, 20000));
        runner.RespondWith((_, args) => args.SequenceEqual(["info"]), $"Cookie: {ServerCookie}\n");
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>()) { RestoreRetryWait = () => Task.CompletedTask };

        service.DuckAudio(0.5f);
        service.RestoreAudio();
        await service.RestoreRetry.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(runner, "10", "40000"));
    }

    [Fact]
    public async Task A_failed_restore_waits_for_a_recording_that_started_before_its_retry()
    {
        var runner = new FakeProcessRunner();
        var listCalls = 0;
        runner.FailWhen((_, args) => args.SequenceEqual(s_list) && ++listCalls == 2, "Connection failure");
        runner.RespondWith((_, args) => args.SequenceEqual(s_list) && listCalls == 1, Stream(10, 40000));
        runner.RespondWith((_, args) => args.SequenceEqual(s_list), Stream(10, 20000));
        runner.RespondWith((_, args) => args.SequenceEqual(["info"]), $"Cookie: {ServerCookie}\n");
        var retryTrigger = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>()) { RestoreRetryWait = () => retryTrigger.Task };

        service.DuckAudio(0.5f);
        service.RestoreAudio();
        service.DuckAudio(0.5f);
        retryTrigger.SetResult();
        await service.RestoreRetry.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, CountSets(runner, "10", "40000"));

        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "10", "40000"));
    }

    [Fact]
    public async Task A_retry_that_lists_the_streams_as_a_recording_starts_leaves_them_to_its_stop()
    {
        var runner = new FakeProcessRunner();
        var listCalls = 0;
        runner.FailWhen((_, args) => args.SequenceEqual(s_list) && ++listCalls == 2, "Connection failure");
        runner.RespondWith((_, args) => args.SequenceEqual(s_list) && listCalls == 1, Stream(10, 40000));
        runner.RespondWith((_, args) => args.SequenceEqual(s_list), Stream(10, 20000));
        runner.RespondWith((_, args) => args.SequenceEqual(["info"]), $"Cookie: {ServerCookie}\n");
        var retryTrigger = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>()) { RestoreRetryWait = () => retryTrigger.Task };

        service.DuckAudio(0.5f);
        service.RestoreAudio();
        var retryListing = runner.Hold(s_list);
        retryTrigger.SetResult();
        try
        {
            Assert.True(retryListing.Launched.Wait(TimeSpan.FromSeconds(10)));
            service.DuckAudio(0.5f);
            retryListing.ExitWith(stdout: Stream(10, 20000));
        }
        finally
        {
            retryListing.TryExitWith();
            await service.RestoreRetry.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(0, CountSets(runner, "10", "40000"));

        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "10", "40000"));
    }

    [Fact]
    public async Task A_retry_that_listed_the_streams_before_a_later_recording_never_drops_that_recordings_restore()
    {
        var runner = new FakeProcessRunner();
        var listCalls = 0;
        runner.FailWhen((_, args) => args.SequenceEqual(s_list) && ++listCalls == 2, "Connection failure");
        runner.RespondWith((_, args) => args.SequenceEqual(s_list) && listCalls == 1, Stream(10, 40000));
        runner.RespondWith((_, args) => args.SequenceEqual(s_list) && listCalls <= 4, Stream(10, 50000));
        runner.RespondWith((_, args) => args.SequenceEqual(s_list), Stream(10, 25000));
        runner.RespondWith((_, args) => args.SequenceEqual(["info"]), $"Cookie: {ServerCookie}\n");
        var retryTrigger = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>()) { RestoreRetryWait = () => retryTrigger.Task };

        service.DuckAudio(0.5f);
        service.RestoreAudio();
        var retryListing = runner.Hold(s_list);
        retryTrigger.SetResult();
        try
        {
            Assert.True(retryListing.Launched.Wait(TimeSpan.FromSeconds(10)));
            // The user raises 10 to 50000; a recording's stop drops its entry, and a later recording lowers it again.
            service.DuckAudio(0.5f);
            service.RestoreAudio();
            service.DuckAudio(0.5f);
            Assert.Equal(1, CountSets(runner, "10", "25000"));
            retryListing.ExitWith(stdout: Stream(10, 50000));
        }
        finally
        {
            retryListing.TryExitWith();
            await service.RestoreRetry.WaitAsync(TimeSpan.FromSeconds(10));
        }

        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "10", "50000"));
    }

    [Fact]
    public void A_stream_listed_in_another_layout_at_restore_keeps_its_entry_until_it_can_be_compared()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(StereoStream(30, 40000, Firefox), Stream(30, 20000, Firefox), StereoStream(30, 20000, Firefox));
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);

        service.DuckAudio(0.5f);
        service.RestoreAudio();
        Assert.Contains(Firefox, File.ReadAllText(journal), StringComparison.Ordinal);

        watcher.RaiseNewStream();

        Assert.Single(runner.InvocationsSnapshot(), invocation => invocation.Args.SequenceEqual(["set-sink-input-volume", "30", "40000", "40000"]));
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public void A_recording_that_stops_before_its_planned_ducks_launch_leaves_them_out_of_the_journal()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var runner = CreateRunner(Stream(10, 40000));
        AudioDuckingService service = null!;
        service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal)
        {
            // ReSharper disable once AccessToModifiedClosure -- the seam only runs after service is assigned.
            DuckPlansJournaled = () => service.RestoreAudio(),
        };

        service.DuckAudio(0.5f);

        Assert.DoesNotContain(runner.InvocationsSnapshot(), invocation => invocation.Args[0] == "set-sink-input-volume");
        Assert.False(File.Exists(journal));
    }


    [Fact]
    public void A_recording_that_starts_while_an_earlier_ones_set_runs_lowers_the_rest_to_its_own_level()
    {
        var runner = CreateRunner(Stream(10, 40000) + Stream(11, 30000));
        var restarted = false;
        AudioDuckingService service = null!;
        service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>())
        {
            DuckCommandExited = () =>
            {
                if (restarted)
                {
                    return;
                }

                restarted = true;
                // ReSharper disable AccessToModifiedClosure -- the seam only runs after service is assigned.
                service.RestoreAudio();
                service.DuckAudio(0.8f);
                // ReSharper restore AccessToModifiedClosure
            },
        };

        service.DuckAudio(0.5f);

        Assert.Equal(1, CountSets(runner, "10", "20000"));
        Assert.Equal(0, CountSets(runner, "11", "15000"));
        Assert.Equal(1, CountSets(runner, "11", "24000"));
    }

    [Fact]
    public void A_stream_the_user_changes_while_an_earlier_set_runs_is_left_at_their_volume()
    {
        var runner = CreateRunner(
            Stream(10, 40000) + Stream(11, 30000),
            // The user raises 11 while 10 is being lowered.
            Stream(10, 20000) + Stream(11, 50000)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>());

        service.DuckAudio(0.5f);
        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "10", "40000"));
        Assert.DoesNotContain(runner.InvocationsSnapshot(), invocation => invocation.Args[0] == "set-sink-input-volume" && invocation.Args[1] == "11");
    }

    [Fact]
    public void A_stream_the_user_moves_to_a_siblings_ducked_level_mid_duck_never_takes_that_siblings_volume()
    {
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 64000, Firefox) + Stream(11, 50000, Firefox),
            // The user lowers 11 to 10's ducked level while 10 is being lowered.
            Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), newStreamWatcher: watcher);

        service.DuckAudio(0.5f);
        watcher.RaiseNewStream();
        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "10", "64000"));
        Assert.Equal(0, CountSets(runner, "11", "64000"));
    }

    [Fact]
    public void A_stream_the_user_moves_to_a_siblings_ducked_level_keeps_its_own_volume_when_the_next_recording_inherits_the_duck()
    {
        var runner = CreateRunner(
            Stream(10, 64000, Firefox) + Stream(11, 50000, Firefox) + Stream(12, 40000),
            // The user lowers 11 to 10's ducked level while 10 is being lowered.
            Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox) + Stream(12, 40000),
            Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox) + Stream(12, 40000),
            Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox) + Stream(12, 20000)
        );
        var restarted = false;
        AudioDuckingService service = null!;
        service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>())
        {
            DuckCommandExited = () =>
            {
                if (restarted || CountSets(runner, "12", "20000") == 0)
                {
                    return;
                }

                // The next recording starts while 12's set runs, so it inherits 10's duck.
                restarted = true;
                // ReSharper disable AccessToModifiedClosure -- the seam only runs after service is assigned.
                service.RestoreAudio();
                service.DuckAudio(0.5f);
                // ReSharper restore AccessToModifiedClosure
            },
        };

        service.DuckAudio(0.5f);
        service.RestoreAudio();

        Assert.True(restarted);
        Assert.Equal(1, CountSets(runner, "10", "64000"));
        Assert.Equal(0, CountSets(runner, "11", "64000"));
    }

    [Fact]
    public async Task A_stream_the_user_moves_to_a_siblings_ducked_level_mid_duck_is_never_raised_after_that_sibling_ends()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashJournal = Path.Join(directory.Path, "crash.json");
        var runner = CreateRunner(
            Stream(10, 64000, Firefox) + Stream(11, 50000, Firefox),
            // The user lowers 11 to 10's ducked level while 10 is being lowered.
            Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox),
            // 10 ends before the restore, so its entry waits for Firefox's next stream.
            Stream(11, 32000, Firefox)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);

        service.DuckAudio(0.5f);
        // The journal a crash before the restore leaves behind.
        File.Copy(journal, crashJournal);
        service.RestoreAudio();

        Assert.Equal(0, CountSets(runner, "11", "64000"));

        var nextRunner = CreateRunner(Stream(11, 32000, Firefox));
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), crashJournal);
        await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, CountSets(nextRunner, "11", "64000"));
    }

    [Fact]
    public async Task A_stream_the_user_moves_to_an_older_entrys_ducked_level_mid_duck_is_never_raised_by_that_entry()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashJournal = Path.Join(directory.Path, "crash.json");
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(9, 64000, Firefox),
            // 9 ends while ducked, so its entry waits for Firefox's next stream.
            string.Empty,
            string.Empty,
            // A stereo stream keeps the entry pending.
            Stream(10, 40000) + Stream(11, 50000, Firefox) + StereoStream(30, 40000, Firefox),
            // The user lowers 11 to the entry's ducked level while 10 is being lowered.
            Stream(10, 20000) + Stream(11, 32000, Firefox) + StereoStream(30, 40000, Firefox)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);
        service.DuckAudio(0.5f);
        service.RestoreAudio();

        service.DuckAudio(0.5f);
        // The journal a crash right after 11's plan was dropped leaves behind.
        File.Copy(journal, crashJournal);
        watcher.RaiseNewStream();
        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "10", "40000"));
        Assert.Equal(0, CountSets(runner, "11", "64000"));

        var nextRunner = CreateRunner(Stream(11, 32000, Firefox) + StereoStream(30, 40000, Firefox));
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), crashJournal);
        await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, CountSets(nextRunner, "11", "64000"));
    }

    [Fact]
    public void A_listing_that_fails_between_two_sets_is_retried_before_the_next_set()
    {
        var runner = new FakeProcessRunner();
        var listCalls = 0;
        runner.FailWhen((_, args) => args.SequenceEqual(s_list) && ++listCalls == 2, "Connection failure");
        runner.RespondWith((_, args) => args.SequenceEqual(s_list) && listCalls == 1, Stream(10, 40000) + Stream(11, 30000));
        runner.RespondWith((_, args) => args.SequenceEqual(s_list), Stream(10, 20000) + Stream(11, 30000));
        runner.RespondWith((_, args) => args.SequenceEqual(["info"]), $"Cookie: {ServerCookie}\n");
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>());

        service.DuckAudio(0.5f);

        Assert.Equal(1, CountSets(runner, "11", "15000"));
    }

    [Fact]
    public void A_stream_that_starts_mid_recording_is_lowered_and_restored()
    {
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 40000),
            Stream(10, 20000) + Stream(11, 30000),
            Stream(10, 20000) + Stream(11, 15000)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), newStreamWatcher: watcher);

        service.DuckAudio(0.5f);
        watcher.RaiseNewStream();
        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "11", "15000"));
        Assert.Equal(1, CountSets(runner, "10", "40000"));
        Assert.Equal(1, CountSets(runner, "11", "30000"));
        Assert.Equal(0, CountSets(runner, "10", "10000"));
    }

    [Fact]
    public void A_new_stream_event_outside_a_recording_runs_nothing()
    {
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(Stream(10, 40000));
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), newStreamWatcher: watcher);

        service.DuckAudio(0.5f);
        service.RestoreAudio();
        var invocations = runner.InvocationsSnapshot().Length;
        watcher.RaiseNewStream();

        Assert.Equal(invocations, runner.InvocationsSnapshot().Length);
    }

    [Fact]
    public void TypeWhispers_own_streams_are_never_lowered()
    {
        // 10 plays in-process, 11 through a helper TypeWhisper launched, 12 is another app.
        var runner = CreateRunner(
            Stream(10, 40000, processId: 4242) + Stream(11, 30000, processId: 5000) + Stream(12, 30000, processId: 7)
        );
        var service = new AudioDuckingService(
            runner,
            Mock.Of<IErrorLogService>(),
            ownProcessId: 4242,
            parentProcessId: processId => processId == "5000" ? "4242" : "1"
        );

        service.DuckAudio(0.5f);

        Assert.Equal(0, CountSets(runner, "10", "20000"));
        Assert.Equal(0, CountSets(runner, "11", "15000"));
        Assert.Equal(1, CountSets(runner, "12", "15000"));
    }

    [Fact]
    public void A_ducked_apps_next_stream_starting_at_the_ducked_level_is_not_lowered_twice()
    {
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 40000, Firefox),
            Stream(10, 20000, Firefox) + Stream(11, 20000, Firefox),
            Stream(10, 20000, Firefox) + Stream(11, 20000, Firefox)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), newStreamWatcher: watcher);

        service.DuckAudio(0.5f);
        watcher.RaiseNewStream();
        service.RestoreAudio();

        Assert.Equal(0, CountSets(runner, "11", "10000"));
        Assert.Equal(1, CountSets(runner, "10", "40000"));
        Assert.Equal(1, CountSets(runner, "11", "40000"));
    }

    [Fact]
    public void Two_streams_of_a_ducked_app_starting_in_one_pass_are_both_restored()
    {
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 40000, Firefox),
            Stream(10, 20000, Firefox) + Stream(11, 20000, Firefox) + Stream(12, 20000, Firefox)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), newStreamWatcher: watcher);

        service.DuckAudio(0.5f);
        watcher.RaiseNewStream();
        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "11", "40000"));
        Assert.Equal(1, CountSets(runner, "12", "40000"));
    }

    [Fact]
    public void A_stream_that_ends_while_ducked_is_restored_when_its_app_plays_again()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(Stream(10, 40000, Firefox), string.Empty, string.Empty, Stream(12, 20000, Firefox));
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);

        service.DuckAudio(0.5f);
        Assert.Contains(Firefox, File.ReadAllText(journal), StringComparison.Ordinal);
        service.RestoreAudio();

        // The server will start Firefox's next stream at the ducked level, so the entry is kept.
        Assert.Contains(Firefox, File.ReadAllText(journal), StringComparison.Ordinal);
        watcher.RaiseNewStream();

        Assert.Equal(1, CountSets(runner, "12", "40000"));
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public void An_apps_replacement_stream_already_playing_at_restore_is_repaired_without_waiting_for_an_event()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var runner = CreateRunner(Stream(10, 40000, Firefox), Stream(12, 20000, Firefox));
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);

        service.DuckAudio(0.5f);
        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "12", "40000"));
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public async Task Two_streams_of_one_app_still_playing_after_a_crash_each_get_their_own_volume_back()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(
            CreateRunner(Stream(10, 40000, Firefox) + Stream(11, 60000, Firefox)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.5f);

        var runner = CreateRunner(Stream(10, 20000, Firefox) + Stream(11, 30000, Firefox));
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(runner, "10", "40000"));
        Assert.Equal(1, CountSets(runner, "11", "60000"));
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public async Task A_set_volume_still_running_when_shutdown_returns_stays_in_the_journal()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var runner = CreateRunner(Stream(10, 40000) + Stream(11, 30000));
        var duck11 = runner.Hold(["set-sink-input-volume", "11", "15000"]);
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);

        var duck = Task.Run(() => service.DuckAudio(0.5f));
        try
        {
            Assert.True(duck11.Launched.Wait(TimeSpan.FromSeconds(10)));
            await Task.Run(() => service.RestoreAudioForShutdown(TimeSpan.Zero)).WaitAsync(TimeSpan.FromSeconds(10));

            // The app may exit before the late set lands and is undone, so the next run must know.
            var entries = await File.ReadAllTextAsync(journal);
            Assert.Contains("\"11\"", entries, StringComparison.Ordinal);
            Assert.DoesNotContain("\"10\"", entries, StringComparison.Ordinal);
        }
        finally
        {
            duck11.ExitWith();
            await duck.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void A_stream_that_inherited_the_ducked_level_is_journaled()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(Stream(10, 40000, Firefox), Stream(10, 20000, Firefox) + Stream(11, 20000, Firefox));
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);

        service.DuckAudio(0.5f);
        watcher.RaiseNewStream();

        Assert.Contains("\"11\"", File.ReadAllText(journal), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_ended_streams_entry_never_claims_a_live_stream_that_has_its_own_entry()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(
            CreateRunner(Stream(10, 40000, Firefox) + Stream(11, 60000, Firefox)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.5f);

        // Stream 10 ended; the user moved 11 to exactly the level 10 was ducked to.
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(Stream(11, 20000, Firefox));
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        // 11's entry is gone now; the next pass must still leave 11 alone.
        watcher.RaiseNewStream();

        Assert.DoesNotContain(runner.InvocationsSnapshot(), invocation => invocation.Args[0] == "set-sink-input-volume");
        Assert.Contains(Firefox, await File.ReadAllTextAsync(journal), StringComparison.Ordinal);
    }

    [Fact]
    public void A_stream_whose_restore_keeps_failing_stays_in_the_journal()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var runner = CreateRunner(Stream(10, 40000), Stream(10, 20000));
        runner.FailWhen((_, args) => args.SequenceEqual(["set-sink-input-volume", "10", "40000"]), "restore denied");
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);

        service.DuckAudio(0.5f);
        service.RestoreAudio();
        service.RestoreAudio();
        service.RestoreAudio();

        // Three restores, then the repair pass that follows giving up.
        Assert.Equal(4, CountSets(runner, "10", "40000"));
        Assert.Contains("\"10\"", File.ReadAllText(journal), StringComparison.Ordinal);
    }

    [Fact]
    public void An_apps_replacement_stream_already_playing_when_its_restore_gives_up_is_repaired_without_waiting_for_an_event()
    {
        var runner = CreateRunner(Stream(10, 40000, Firefox), Stream(10, 20000, Firefox) + Stream(11, 20000, Firefox));
        runner.FailWhen((_, args) => args.SequenceEqual(["set-sink-input-volume", "10", "40000"]), "restore denied");
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>());

        service.DuckAudio(0.5f);
        service.RestoreAudio();
        service.RestoreAudio();
        Assert.Equal(0, CountSets(runner, "11", "40000"));
        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "11", "40000"));
    }

    [Fact]
    public async Task A_replacement_stream_is_repaired_once_even_when_its_restored_level_matches_another_entry()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(
            CreateRunner(Stream(10, 64000, Firefox) + Stream(11, 80000, Firefox)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.8f);

        var watcher = new FakeStreamWatcher();
        var runner = CreateRunnerOnServer(
            "296a:0996",
            Stream(20, 51200, Firefox),
            // The repair lists again just before its set.
            Stream(20, 51200, Firefox),
            Stream(20, 64000, Firefox)
        );
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        watcher.RaiseNewStream();

        Assert.Equal(1, CountSets(runner, "20", "64000"));
        Assert.Equal(0, CountSets(runner, "20", "80000"));
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public async Task A_replacement_adopted_during_a_recording_is_not_restored_twice_afterwards()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(
            CreateRunner(Stream(10, 64000, Firefox) + Stream(11, 80000, Firefox)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.8f);

        var watcher = new FakeStreamWatcher();
        var runner = CreateRunnerOnServer(
            "296a:0996",
            string.Empty,
            Stream(20, 51200, Firefox),
            Stream(20, 51200, Firefox),
            Stream(20, 64000, Firefox)
        );
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        restarted.DuckAudio(0.8f);
        restarted.RestoreAudio();
        watcher.RaiseNewStream();

        Assert.Equal(1, CountSets(runner, "20", "64000"));
        Assert.Equal(0, CountSets(runner, "20", "80000"));
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public async Task A_replacement_adopted_while_another_entry_stays_pending_is_never_claimed_by_that_entry()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(
            CreateRunner(Stream(10, 64000, Firefox) + Stream(11, 80000, Firefox)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.8f);

        // The stereo sibling can't be compared with either entry, so both stay pending after the recording, and it isn't lowered.
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunnerOnServer(
            "296a:0996",
            string.Empty,
            Stream(20, 51200, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(20, 51200, Firefox) + StereoStream(30, 40000, Firefox),
            // Stream 20 is back at 64000, the other entry's ducked level; 21 is a new stream of the app.
            Stream(20, 64000, Firefox) + Stream(21, 64000, Firefox) + StereoStream(30, 40000, Firefox)
        );
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        restarted.DuckAudio(0.8f);
        restarted.RestoreAudio();
        watcher.RaiseNewStream();

        Assert.Equal(1, CountSets(runner, "20", "64000"));
        Assert.Equal(0, CountSets(runner, "20", "80000"));
        Assert.Equal(1, CountSets(runner, "21", "80000"));
    }

    [Fact]
    public async Task A_stream_ducked_again_after_its_adoption_is_restored_by_its_own_entry_after_a_crash()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(
            CreateRunner(Stream(10, 64000, Firefox) + Stream(11, 80000, Firefox)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.8f);

        // Adopted by one recording and restored, then ducked by the next one, which crashes.
        var runner = CreateRunnerOnServer(
            "296a:0996",
            string.Empty,
            Stream(20, 51200, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(20, 51200, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(20, 64000, Firefox) + StereoStream(30, 40000, Firefox)
        );
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        restarted.DuckAudio(0.8f);
        restarted.RestoreAudio();
        restarted.DuckAudio(0.5f);
        Assert.Equal(1, CountSets(runner, "20", "32000"));

        // 51200 is a level the user set after the duck; it equals the adopting entry's ducked level.
        foreach (var (volume, expectedRepairs) in new[] { (32000, 1), (51200, 0) })
        {
            var nextJournal = Path.Join(directory.Path, $"next-{volume}.json");
            File.Copy(journal, nextJournal);
            var nextRunner = CreateRunnerOnServer(
                "296a:0996",
                Stream(20, volume, Firefox) + StereoStream(30, 40000, Firefox)
            );
            var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), nextJournal);
            await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(expectedRepairs, CountSets(nextRunner, "20", "64000"));
            Assert.Equal(0, CountSets(nextRunner, "20", "80000"));
        }
    }

    [Fact]
    public async Task A_replacement_whose_adoption_cannot_be_journaled_is_left_for_the_next_run_to_repair()
    {
        using var directory = new TempDirectory();
        var state = Path.Join(directory.Path, "state");
        var journal = Path.Join(state, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(
            CreateRunner(Stream(10, 64000, Firefox) + Stream(11, 80000, Firefox)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.8f);

        // Only the adoption's write fails: the reported failure clears the blocker for every later write.
        // A failed write keeps the old journal, so it is put back with the directory.
        var oldJournal = Path.Join(directory.Path, "old-journal.json");
        var errorLog = new Mock<IErrorLogService>();
        errorLog
            .Setup(log => log.AddEntry(It.IsAny<string>(), It.IsAny<string>()))
            .Callback(() =>
            {
                if (!File.Exists(state))
                {
                    return;
                }

                File.Delete(state);
                Directory.CreateDirectory(state);
                File.Copy(oldJournal, journal);
            });
        var runner = CreateRunnerOnServer("296a:0996", string.Empty, Stream(20, 51200, Firefox));
        var restarted = new AudioDuckingService(runner, errorLog.Object, journal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        File.Copy(journal, oldJournal);
        Directory.Delete(state, recursive: true);
        await File.WriteAllTextAsync(state, string.Empty);
        restarted.DuckAudio(0.8f);
        restarted.RestoreAudioForShutdown(TimeSpan.Zero);

        // Stream 20 sits at an earlier duck's level: raising it at shutdown or ducking it again would both lose that.
        Assert.DoesNotContain(runner.InvocationsSnapshot(), invocation => invocation.Args[0] == "set-sink-input-volume");

        var nextRunner = CreateRunnerOnServer("296a:0996", Stream(20, 51200, Firefox));
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
        await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(nextRunner, "20", "64000"));
        Assert.Equal(0, CountSets(nextRunner, "20", "80000"));
    }

    [Fact]
    public async Task A_replacement_whose_repair_claim_cannot_be_journaled_is_not_lowered_by_a_recording_that_starts_mid_pass()
    {
        using var directory = new TempDirectory();
        var state = Path.Join(directory.Path, "state");
        var journal = Path.Join(state, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(
            CreateRunner(Stream(10, 64000, Firefox) + Stream(11, 80000, Firefox)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.8f);

        // The claim's write fails; the recording starts while that pass still runs.
        AudioDuckingService? restarted = null;
        var errorLog = new Mock<IErrorLogService>();
        errorLog
            .Setup(log => log.AddEntry(It.IsAny<string>(), It.IsAny<string>()))
            .Callback(() =>
            {
                if (!File.Exists(state))
                {
                    return;
                }

                File.Delete(state);
                Directory.CreateDirectory(state);
                // ReSharper disable once AccessToModifiedClosure -- writes only fail after startup, so restarted is assigned by then.
                restarted!.DuckAudio(0.8f);
            });
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunnerOnServer("296a:0996", string.Empty, Stream(20, 51200, Firefox));
        restarted = new AudioDuckingService(runner, errorLog.Object, journal, watcher);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        Directory.Delete(state, recursive: true);
        await File.WriteAllTextAsync(state, string.Empty);
        watcher.RaiseNewStream();
        Assert.Equal(0, CountSets(runner, "20", "64000"));
        restarted.RestoreAudio();

        Assert.Equal(0, CountSets(runner, "20", "40960"));
        Assert.Equal(1, CountSets(runner, "20", "64000"));
        Assert.Equal(0, CountSets(runner, "20", "80000"));
    }

    [Fact]
    public async Task A_replacement_whose_repair_fails_is_not_lowered_by_a_recording_that_starts_mid_pass()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 64000, Firefox)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.8f);

        // The recording starts while the repair's set runs, and that set fails.
        var runner = CreateRunnerOnServer("296a:0996", Stream(20, 51200, Firefox));
        var repair = runner.Hold(["set-sink-input-volume", "20", "64000"]);
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        try
        {
            Assert.True(repair.Launched.Wait(TimeSpan.FromSeconds(10)));
            restarted.DuckAudio(0.8f);
        }
        finally
        {
            repair.ExitWith(1);
            await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        }

        restarted.RestoreAudio();

        Assert.Equal(0, CountSets(runner, "20", "40960"));
        Assert.Equal(0, CountSets(runner, "20", "51200"));
        Assert.Equal(2, CountSets(runner, "20", "64000"));
    }

    [Fact]
    public async Task A_replacement_whose_listing_before_its_repair_fails_is_not_lowered_by_a_recording_that_starts_mid_pass()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 64000, Firefox)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.8f);

        // The recording starts while the repair lists again before its set, and that listing fails.
        var runner = CreateRunnerOnServer("296a:0996", Stream(20, 51200, Firefox));
        var listing = runner.Hold(s_list);
        var relisting = runner.Hold(s_list);
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        try
        {
            Assert.True(listing.Launched.Wait(TimeSpan.FromSeconds(10)));
            listing.ExitWith(stdout: Stream(20, 51200, Firefox));
            Assert.True(relisting.Launched.Wait(TimeSpan.FromSeconds(10)));
            restarted.DuckAudio(0.8f);
        }
        finally
        {
            listing.TryExitWith(1);
            relisting.TryExitWith(1);
            await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        }

        restarted.RestoreAudio();

        Assert.Equal(0, CountSets(runner, "20", "40960"));
        Assert.Equal(0, CountSets(runner, "20", "51200"));
        Assert.Equal(1, CountSets(runner, "20", "64000"));
    }

    [Fact]
    public async Task A_stream_ducked_again_while_its_old_entry_stays_pending_is_restored_from_the_later_duck_after_a_crash()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 64000, Firefox)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.8f);

        // Stream 10 is repaired, but the stereo sibling keeps its entry pending; the next recording ducks 10 and crashes.
        var runner = CreateRunner(
            Stream(10, 51200, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 51200, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 64000, Firefox) + StereoStream(30, 40000, Firefox)
        );
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        restarted.DuckAudio(0.5f);
        Assert.Equal(1, CountSets(runner, "10", "64000"));
        Assert.Equal(1, CountSets(runner, "10", "32000"));

        var nextRunner = CreateRunner(Stream(10, 32000, Firefox) + StereoStream(30, 40000, Firefox));
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
        await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(nextRunner, "10", "64000"));
    }

    [Fact]
    public async Task An_old_entry_still_repairs_its_apps_next_stream_after_a_later_duck_of_its_own_stream_ends()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 64000, Firefox)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.8f);

        // As above, but stream 10 ends before the recording's restore, which leaves an entry for its later duck.
        var runner = CreateRunner(
            Stream(10, 51200, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 51200, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 64000, Firefox) + StereoStream(30, 40000, Firefox),
            StereoStream(30, 40000, Firefox)
        );
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        restarted.DuckAudio(0.5f);
        restarted.RestoreAudio();
        Assert.Equal(1, CountSets(runner, "10", "32000"));

        // The app's next stream can come back at either duck's level.
        foreach (var volume in new[] { 32000, 51200 })
        {
            var nextJournal = Path.Join(directory.Path, $"next-{volume}.json");
            File.Copy(journal, nextJournal);
            var nextRunner = CreateRunner(Stream(40, volume, Firefox));
            var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), nextJournal);
            await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, CountSets(nextRunner, "40", "64000"));
        }
    }

    [Fact]
    public async Task A_replacement_close_to_both_ducks_levels_gets_the_later_ducks_volume_back()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 64000, Firefox)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        // Stream 10 is repaired, the user raises it, and a later recording ducks it to within tolerance of the old level; it ends before the restore.
        var runner = CreateRunner(
            Stream(10, 32000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 32000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 80100, Firefox) + StereoStream(30, 40000, Firefox),
            StereoStream(30, 40000, Firefox)
        );
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        restarted.DuckAudio(0.4f);
        restarted.RestoreAudio();
        Assert.Equal(1, CountSets(runner, "10", "32040"));

        var nextRunner = CreateRunner(Stream(40, 32040, Firefox));
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
        await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(nextRunner, "40", "80100"));
        Assert.Equal(0, CountSets(nextRunner, "40", "64000"));
    }

    [Fact]
    public async Task A_replacement_close_to_two_taken_over_entries_gets_the_later_ducks_volume_back()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 64000, Firefox)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        // Stream 10 is repaired and raised, then ducked again; its restore fails until it leaves an entry for its own stream,
        // which the next recording takes over too. Stream 10 ends, and a replacement sits close to both entries' levels.
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 32000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 32000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 80100, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 32040, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 32040, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 32040, Firefox) + StereoStream(30, 40000, Firefox),
            // The repair pass that follows the last failed restore lists twice and fails its set too.
            Stream(10, 32040, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 32040, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 50000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 25000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(40, 32020, Firefox)
        );
        runner.FailWhen((_, args) => args.SequenceEqual(["set-sink-input-volume", "10", "80100"]), "denied");
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        restarted.DuckAudio(0.4f);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            restarted.RestoreAudio();
        }

        restarted.DuckAudio(0.5f);
        restarted.RestoreAudio();
        Assert.Equal(1, CountSets(runner, "10", "25000"));
        Assert.Equal(1, CountSets(runner, "10", "50000"));

        watcher.RaiseNewStream();

        Assert.Equal(1, CountSets(runner, "40", "80100"));
        Assert.Equal(0, CountSets(runner, "40", "64000"));
    }

    [Fact]
    public async Task A_later_ducks_entry_still_claims_a_shared_replacement_first_after_a_crash()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 64000, Firefox)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        // Stream 10 is repaired and raised, then ducked again by a recording that crashes.
        var interrupted = new AudioDuckingService(
            CreateRunner(
                Stream(10, 32000, Firefox) + StereoStream(30, 40000, Firefox),
                Stream(10, 32000, Firefox) + StereoStream(30, 40000, Firefox),
                Stream(10, 80100, Firefox) + StereoStream(30, 40000, Firefox)
            ),
            Mock.Of<IErrorLogService>(),
            journal
        );
        await interrupted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        interrupted.DuckAudio(0.4f);

        // The next run repairs stream 10 again, a recording takes it over, and it ends; a replacement sits close to both entries' levels.
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 32040, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 32040, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 50000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 25000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(40, 32020, Firefox)
        );
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, CountSets(runner, "10", "80100"));
        restarted.DuckAudio(0.5f);
        restarted.RestoreAudio();
        Assert.Equal(1, CountSets(runner, "10", "50000"));

        watcher.RaiseNewStream();

        Assert.Equal(1, CountSets(runner, "40", "80100"));
        Assert.Equal(0, CountSets(runner, "40", "64000"));
    }

    [Fact]
    public async Task A_later_ducks_entry_claims_a_shared_replacement_first_when_its_stream_was_taken_over_earlier()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 64000, Firefox)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        // Stream 10's repair fails, so a recording keeps it at the older duck's level and ducks stream 11; it crashes.
        var interruptedRunner = CreateRunner(Stream(10, 32000, Firefox) + Stream(11, 80100, Firefox) + StereoStream(30, 40000, Firefox));
        interruptedRunner.FailWhen((_, args) => args.SequenceEqual(["set-sink-input-volume", "10", "64000"]), "denied");
        var interrupted = new AudioDuckingService(interruptedRunner, Mock.Of<IErrorLogService>(), journal);
        await interrupted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        interrupted.DuckAudio(0.4f);
        Assert.Equal(1, CountSets(interruptedRunner, "11", "32040"));

        // The next recording takes over stream 11 while it keeps 10 at the older level; the one after it takes over 10.
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 32000, Firefox) + Stream(11, 50000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 32000, Firefox) + Stream(11, 50000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 32000, Firefox) + Stream(11, 50000, Firefox) + StereoStream(30, 40000, Firefox),
            // The restore lists once for each stream.
            Stream(10, 32000, Firefox) + Stream(11, 20000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 64000, Firefox) + Stream(11, 20000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 64000, Firefox) + Stream(11, 50000, Firefox) + StereoStream(30, 40000, Firefox),
            // The duck lists again before each set after the first.
            Stream(10, 25600, Firefox) + Stream(11, 50000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 25600, Firefox) + Stream(11, 20000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 64000, Firefox) + Stream(11, 20000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(40, 32020, Firefox)
        );
        var startupRepairs = 0;
        runner.FailWhen(
            (_, args) => args.SequenceEqual(["set-sink-input-volume", "10", "64000"]) && startupRepairs++ == 0,
            "denied"
        );
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        restarted.DuckAudio(0.4f);
        restarted.RestoreAudio();
        restarted.DuckAudio(0.4f);
        restarted.RestoreAudio();
        Assert.Equal(1, CountSets(runner, "10", "25600"));
        Assert.Equal(2, CountSets(runner, "11", "20000"));

        watcher.RaiseNewStream();

        Assert.Equal(1, CountSets(runner, "40", "80100"));
        Assert.Equal(0, CountSets(runner, "40", "64000"));
    }

    [Fact]
    public async Task A_later_ducks_ended_stream_claims_a_shared_replacement_before_an_older_one()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);

        // Streams 10 and 11 each end while ducked by one recording; the stereo sibling keeps both entries pending.
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 64000, Firefox),
            StereoStream(30, 40000, Firefox),
            StereoStream(30, 40000, Firefox),
            Stream(11, 80100, Firefox) + StereoStream(30, 40000, Firefox),
            StereoStream(30, 40000, Firefox),
            StereoStream(30, 40000, Firefox),
            Stream(40, 32020, Firefox)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);
        service.DuckAudio(0.5f);
        service.RestoreAudio();
        service.DuckAudio(0.4f);
        service.RestoreAudio();
        Assert.Equal(1, CountSets(runner, "11", "32040"));
        var restartJournal = Path.Join(directory.Path, "restart.json");
        File.Copy(journal, restartJournal);

        watcher.RaiseNewStream();

        Assert.Equal(1, CountSets(runner, "40", "80100"));
        Assert.Equal(0, CountSets(runner, "40", "64000"));

        var nextRunner = CreateRunnerOnServer("296a:0996", Stream(40, 32020, Firefox));
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), restartJournal);
        await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(nextRunner, "40", "80100"));
        Assert.Equal(0, CountSets(nextRunner, "40", "64000"));
    }

    [Fact]
    public void An_entry_of_another_layout_stays_pending_when_a_later_ducks_entry_repairs_the_replacement()
    {
        // Mono 10 ends while ducked; a later recording ducks stereo 11, which ends too. A stereo replacement comes back, then a mono one.
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 64000, Firefox) + StereoStream(11, 80000, Firefox),
            // The duck lists again before each set after the first.
            Stream(10, 32000, Firefox) + StereoStream(11, 80000, Firefox),
            // The restore lists once for each stream.
            StereoStream(11, 40000, Firefox),
            StereoStream(11, 40000, Firefox),
            StereoStream(11, 80000, Firefox),
            StereoStream(11, 80000, Firefox),
            string.Empty,
            string.Empty,
            StereoStream(40, 40000, Firefox),
            StereoStream(40, 40000, Firefox),
            Stream(50, 32000, Firefox)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), newStreamWatcher: watcher);
        service.DuckAudio(0.5f);
        service.RestoreAudio();
        service.DuckAudio(0.5f);
        service.RestoreAudio();
        Assert.Equal(2, runner.InvocationsSnapshot().Count(invocation => invocation.Args.SequenceEqual(["set-sink-input-volume", "11", "40000", "40000"])));

        watcher.RaiseNewStream();
        Assert.Single(runner.InvocationsSnapshot(), invocation => invocation.Args.SequenceEqual(["set-sink-input-volume", "40", "80000", "80000"]));

        watcher.RaiseNewStream();
        Assert.Equal(1, CountSets(runner, "50", "64000"));
    }

    [Fact]
    public async Task An_entry_of_another_layout_stays_pending_when_a_later_ducks_repair_was_interrupted_by_a_crash()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);

        // Mono 10 ends while ducked; a later recording ducks stereo 11, which ends too.
        var runner = CreateRunner(
            Stream(10, 64000, Firefox) + StereoStream(11, 80000, Firefox),
            // The duck lists again before each set after the first.
            Stream(10, 32000, Firefox) + StereoStream(11, 80000, Firefox),
            // The restore lists once for each stream.
            StereoStream(11, 40000, Firefox),
            StereoStream(11, 40000, Firefox),
            StereoStream(11, 80000, Firefox),
            StereoStream(11, 80000, Firefox),
            string.Empty
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        service.DuckAudio(0.5f);
        service.RestoreAudio();
        service.DuckAudio(0.5f);
        service.RestoreAudio();

        // The next run claims a stereo replacement for 11 and dies while it sets it back.
        var interruptedRunner = CreateRunner(StereoStream(40, 40000, Firefox));
        var repair = interruptedRunner.Hold(["set-sink-input-volume", "40", "80000", "80000"]);
        var interrupted = new AudioDuckingService(interruptedRunner, Mock.Of<IErrorLogService>(), journal);
        var crashJournal = Path.Join(directory.Path, "crash.json");
        try
        {
            Assert.True(repair.Launched.Wait(TimeSpan.FromSeconds(10)));
            File.Copy(journal, crashJournal);
        }
        finally
        {
            repair.ExitWith();
            await interrupted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        }

        var watcher = new FakeStreamWatcher();
        var nextRunner = CreateRunner(
            StereoStream(40, 40000, Firefox),
            StereoStream(40, 40000, Firefox),
            Stream(50, 32000, Firefox) + StereoStream(40, 80000, Firefox)
        );
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), crashJournal, watcher);
        await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(nextRunner.InvocationsSnapshot(), invocation => invocation.Args.SequenceEqual(["set-sink-input-volume", "40", "80000", "80000"]));

        watcher.RaiseNewStream();

        Assert.Equal(1, CountSets(nextRunner, "50", "64000"));
    }

    [Fact]
    public void A_later_ducks_taken_over_entry_claims_a_shared_replacement_before_an_older_entry()
    {
        // Stream 10 ends while ducked. A later recording ducks stream 11, whose restore keeps failing until it
        // leaves an entry; the user raises 11 and the next recording takes it over. A replacement sits close to both levels.
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 64000, Firefox),
            StereoStream(30, 40000, Firefox),
            StereoStream(30, 40000, Firefox),
            Stream(11, 80100, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(11, 32040, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(11, 32040, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(11, 32040, Firefox) + StereoStream(30, 40000, Firefox),
            // The repair pass that follows the last failed restore lists twice and fails its set too.
            Stream(11, 32040, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(11, 32040, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(11, 50000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(11, 25000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(40, 32020, Firefox) + StereoStream(30, 40000, Firefox)
        );
        runner.FailWhen((_, args) => args.SequenceEqual(["set-sink-input-volume", "11", "80100"]), "denied");
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), newStreamWatcher: watcher);
        service.DuckAudio(0.5f);
        service.RestoreAudio();
        service.DuckAudio(0.4f);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            service.RestoreAudio();
        }

        service.DuckAudio(0.5f);
        service.RestoreAudio();
        Assert.Equal(1, CountSets(runner, "11", "25000"));
        Assert.Equal(1, CountSets(runner, "11", "50000"));

        watcher.RaiseNewStream();

        Assert.Equal(1, CountSets(runner, "40", "80100"));
        Assert.Equal(0, CountSets(runner, "40", "64000"));
    }

    [Fact]
    public void Two_streams_of_an_app_ducked_in_one_pass_give_a_shared_replacement_the_later_ones_volume()
    {
        // Both streams end while ducked; the server remembers the level set last.
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 80000, Firefox) + Stream(11, 80100, Firefox),
            // The duck lists again before each set after the first.
            Stream(10, 32000, Firefox) + Stream(11, 80100, Firefox),
            string.Empty,
            string.Empty,
            string.Empty,
            Stream(40, 32040, Firefox)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), newStreamWatcher: watcher);
        service.DuckAudio(0.4f);
        service.RestoreAudio();
        Assert.Equal(1, CountSets(runner, "11", "32040"));

        watcher.RaiseNewStream();

        Assert.Equal(1, CountSets(runner, "40", "80100"));
        Assert.Equal(0, CountSets(runner, "40", "80000"));
    }

    [Fact]
    public void A_stream_starting_mid_recording_at_a_level_two_ducks_share_takes_the_later_ones_volume()
    {
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 80000, Firefox) + Stream(11, 80100, Firefox),
            // The duck lists again before each set after the first.
            Stream(10, 32000, Firefox) + Stream(11, 80100, Firefox),
            Stream(10, 32000, Firefox) + Stream(11, 32040, Firefox) + Stream(40, 32040, Firefox)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), newStreamWatcher: watcher);
        service.DuckAudio(0.4f);
        watcher.RaiseNewStream();
        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "40", "80100"));
        Assert.Equal(0, CountSets(runner, "40", "80000"));
    }

    [Fact]
    public void A_stream_starting_mid_recording_never_takes_the_volume_of_a_duck_whose_set_never_started()
    {
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 80000, Firefox) + Stream(11, 80100, Firefox),
            // The duck lists again before each set after the first.
            Stream(10, 32000, Firefox) + Stream(11, 80100, Firefox),
            Stream(10, 32000, Firefox) + Stream(11, 80100, Firefox) + Stream(40, 32000, Firefox)
        );
        runner.Hold(["set-sink-input-volume", "11", "32040"]).Exit.SetResult(FakeProcessRunner.NotStarted());
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), newStreamWatcher: watcher);
        service.DuckAudio(0.4f);
        watcher.RaiseNewStream();
        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "40", "80000"));
        Assert.Equal(0, CountSets(runner, "40", "80100"));
    }

    [Fact]
    public async Task A_stream_that_inherited_a_later_ducks_volume_is_never_raised_by_an_older_entry()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 64000, Firefox) + Stream(11, 32050, Firefox),
            // The duck lists again before each set after the first.
            Stream(10, 32000, Firefox) + Stream(11, 32050, Firefox),
            // Stream 10 ends before the restore, so its entry waits for Firefox's next stream.
            Stream(11, 16025, Firefox),
            Stream(11, 16025, Firefox),
            Stream(11, 32050, Firefox),
            // A recording lowers 11 a little; 12 starts at that level, and a stereo stream keeps the old entry pending.
            Stream(11, 32050, Firefox),
            Stream(11, 32018, Firefox) + Stream(12, 32018, Firefox) + StereoStream(30, 40000, Firefox)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);
        service.DuckAudio(0.5f);
        service.RestoreAudio();
        service.DuckAudio(0.999f);
        watcher.RaiseNewStream();
        service.RestoreAudio();
        Assert.Equal(1, CountSets(runner, "12", "32050"));

        // 12 now sits within tolerance of the old entry's ducked level; 13 shows the entry still repairs other streams.
        var nextRunner = CreateRunner(
            Stream(11, 32050, Firefox) + Stream(12, 32050, Firefox) + Stream(13, 31960, Firefox) + StereoStream(30, 40000, Firefox)
        );
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
        await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(nextRunner, "13", "64000"));
        Assert.DoesNotContain(nextRunner.InvocationsSnapshot(), invocation => invocation.Args is ["set-sink-input-volume", "12", ..]);
    }

    [Fact]
    public async Task A_stream_that_inherited_a_later_ducks_volume_is_never_raised_by_another_older_entry_its_restored_level_matches()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 64000, Firefox) + Stream(13, 64200, Firefox) + Stream(11, 32050, Firefox),
            // The duck lists again before each set after the first.
            Stream(10, 32000, Firefox) + Stream(13, 64200, Firefox) + Stream(11, 32050, Firefox),
            Stream(10, 32000, Firefox) + Stream(13, 32100, Firefox) + Stream(11, 32050, Firefox),
            // Streams 10 and 13 end before the restore, so their entries wait for Firefox's next stream.
            Stream(11, 16025, Firefox),
            Stream(11, 16025, Firefox),
            Stream(11, 16025, Firefox),
            Stream(11, 32050, Firefox),
            // A recording lowers 11 a little; 12 starts at that level, which only 10's entry matches.
            Stream(11, 32050, Firefox),
            Stream(11, 32018, Firefox) + Stream(12, 32018, Firefox) + StereoStream(30, 40000, Firefox)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);
        service.DuckAudio(0.5f);
        service.RestoreAudio();
        service.DuckAudio(0.999f);
        watcher.RaiseNewStream();
        service.RestoreAudio();
        Assert.Equal(1, CountSets(runner, "12", "32050"));

        // 12 now sits within tolerance of 13's entry; 14 shows that entry still repairs other streams.
        var nextRunner = CreateRunner(
            Stream(11, 32050, Firefox) + Stream(12, 32050, Firefox) + Stream(14, 32100, Firefox) + StereoStream(30, 40000, Firefox)
        );
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
        await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(nextRunner, "14", "64200"));
        Assert.DoesNotContain(nextRunner.InvocationsSnapshot(), invocation => invocation.Args is ["set-sink-input-volume", "12", ..]);
    }

    [Fact]
    public async Task A_stream_that_inherited_a_later_ducks_volume_from_a_level_no_entry_matches_is_never_raised_by_an_older_entry()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 64000, Firefox) + Stream(11, 32050, Firefox),
            // The duck lists again before each set after the first.
            Stream(10, 32000, Firefox) + Stream(11, 32050, Firefox),
            // Stream 10 ends before the restore, so its entry waits for Firefox's next stream.
            Stream(11, 16025, Firefox),
            Stream(11, 16025, Firefox),
            Stream(11, 32050, Firefox),
            // A recording lowers 11 out of the old entry's reach; 12 starts at that level, and a stereo stream keeps the old entry pending.
            Stream(11, 32050, Firefox),
            Stream(11, 31730, Firefox) + Stream(12, 31730, Firefox) + StereoStream(30, 40000, Firefox)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);
        service.DuckAudio(0.5f);
        service.RestoreAudio();
        service.DuckAudio(0.99f);
        watcher.RaiseNewStream();
        service.RestoreAudio();
        Assert.Equal(1, CountSets(runner, "12", "32050"));

        // 12 now sits within tolerance of the old entry's ducked level; 13 shows the entry still repairs other streams.
        var nextRunner = CreateRunner(
            Stream(11, 32050, Firefox) + Stream(12, 32050, Firefox) + Stream(13, 31960, Firefox) + StereoStream(30, 40000, Firefox)
        );
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
        await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(nextRunner, "13", "64000"));
        Assert.DoesNotContain(nextRunner.InvocationsSnapshot(), invocation => invocation.Args is ["set-sink-input-volume", "12", ..]);
    }

    [Fact]
    public async Task A_stream_whose_inheritance_shutdown_interrupts_gets_the_later_ducks_volume_from_the_next_run()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 64000, Firefox) + Stream(11, 32050, Firefox),
            // The duck lists again before each set after the first.
            Stream(10, 32000, Firefox) + Stream(11, 32050, Firefox),
            // Stream 10 ends before the restore, so its entry waits for Firefox's next stream.
            Stream(11, 16025, Firefox),
            Stream(11, 16025, Firefox),
            Stream(11, 32050, Firefox),
            // A recording lowers 11 a little; 12 starts at that level, and a stereo stream keeps the old entry pending.
            Stream(11, 32050, Firefox),
            Stream(11, 32018, Firefox) + Stream(12, 32018, Firefox) + StereoStream(30, 40000, Firefox)
        );
        AudioDuckingService service = null!;
        var shutDown = false;
        service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher)
        {
            InheritedRestoreJournaled = () =>
            {
                // ReSharper disable once AccessToModifiedClosure -- the seam only runs after service is assigned.
                service.RestoreAudioForShutdown(TimeSpan.FromSeconds(1));
                shutDown = true;
            },
        };
        service.DuckAudio(0.5f);
        service.RestoreAudio();
        service.DuckAudio(0.999f);
        watcher.RaiseNewStream();
        Assert.True(shutDown);
        Assert.Equal(0, CountSets(runner, "12", "32050"));

        var nextRunner = CreateRunner(Stream(11, 32050, Firefox) + Stream(12, 32018, Firefox) + StereoStream(30, 40000, Firefox));
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
        await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(nextRunner, "12", "32050"));
        Assert.Equal(0, CountSets(nextRunner, "12", "64000"));
    }

    [Fact]
    public void A_stream_whose_set_never_started_never_takes_a_siblings_volume_on_a_later_pass()
    {
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 64000, Firefox) + Stream(11, 32000, Firefox),
            // The duck lists again before each set after the first; 11 stays where it was, at 10's ducked level.
            Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox)
        );
        runner.Hold(["set-sink-input-volume", "11", "16000"]).Exit.SetResult(FakeProcessRunner.NotStarted());
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), newStreamWatcher: watcher);
        service.DuckAudio(0.5f);
        watcher.RaiseNewStream();
        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "10", "64000"));
        Assert.Equal(0, CountSets(runner, "11", "64000"));
    }

    [Fact]
    public async Task A_stream_whose_set_never_started_is_never_taken_for_a_siblings_replacement_after_a_crash()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var runner = CreateRunner(
            Stream(10, 64000, Firefox) + Stream(11, 32000, Firefox),
            // The duck lists again before each set after the first; 11 stays where it was, at 10's ducked level.
            Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox)
        );
        runner.Hold(["set-sink-input-volume", "11", "16000"]).Exit.SetResult(FakeProcessRunner.NotStarted());
        var crashed = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        var nextRunner = CreateRunner(Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox));
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
        await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(nextRunner, "10", "64000"));
        Assert.DoesNotContain(nextRunner.InvocationsSnapshot(), invocation => invocation.Args is ["set-sink-input-volume", "11", ..]);
    }

    [Fact]
    public async Task A_stream_whose_set_never_started_keeps_its_journal_entry_when_the_restore_cannot_read_the_cookie()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var runner = new FakeProcessRunner();
        var infoCalls = 0;
        // The duck reads the cookie twice; the restore at stop can't read it, and the app exits before a retry.
        runner.FailWhen((_, args) => args.SequenceEqual(["info"]) && ++infoCalls == 3, "Connection failure");
        var listCalls = 0;
        runner.RespondWith((_, args) => args.SequenceEqual(s_list) && listCalls++ == 0, Stream(10, 64000, Firefox) + Stream(11, 32000, Firefox));
        // 11 stays where it was, at 10's ducked level.
        runner.RespondWith((_, args) => args.SequenceEqual(s_list), Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox));
        runner.RespondWith((_, args) => args.SequenceEqual(["info"]), $"Cookie: {ServerCookie}\n");
        runner.Hold(["set-sink-input-volume", "11", "16000"]).Exit.SetResult(FakeProcessRunner.NotStarted());
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        service.DuckAudio(0.5f);
        service.RestoreAudio();

        var nextRunner = CreateRunner(Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox));
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
        await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(nextRunner, "10", "64000"));
        Assert.DoesNotContain(nextRunner.InvocationsSnapshot(), invocation => invocation.Args is ["set-sink-input-volume", "11", ..]);
    }

    [Fact]
    public void A_stream_whose_set_never_started_is_never_claimed_by_the_entry_a_siblings_failed_restore_leaves()
    {
        var watcher = new FakeStreamWatcher();
        var runner = new FakeProcessRunner();
        var listCalls = 0;
        var newStreamStarted = false;
        runner.RespondWith((_, args) => args.SequenceEqual(s_list) && listCalls++ == 0, Stream(10, 64000, Firefox) + Stream(11, 32000, Firefox));
        // ReSharper disable once AccessToModifiedClosure -- 12 starts once the restores have given up.
        runner.RespondWith((_, args) => args.SequenceEqual(s_list) && newStreamStarted, Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox) + Stream(12, 32000, Firefox));
        // 11 stays where it was, at 10's ducked level.
        runner.RespondWith((_, args) => args.SequenceEqual(s_list), Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox));
        runner.RespondWith((_, args) => args.SequenceEqual(["info"]), $"Cookie: {ServerCookie}\n");
        runner.FailWhen((_, args) => args.SequenceEqual(["set-sink-input-volume", "10", "64000"]), "restore denied");
        runner.Hold(["set-sink-input-volume", "11", "16000"]).Exit.SetResult(FakeProcessRunner.NotStarted());
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), newStreamWatcher: watcher);
        service.DuckAudio(0.5f);
        service.RestoreAudio();
        service.RestoreAudio();
        service.RestoreAudio();

        newStreamStarted = true;
        watcher.RaiseNewStream();

        Assert.Equal(1, CountSets(runner, "12", "64000"));
        Assert.Equal(0, CountSets(runner, "11", "64000"));
    }

    [Fact]
    public void A_stream_whose_set_never_started_moved_to_a_siblings_ducked_level_is_never_claimed_by_the_entry_its_failed_restore_leaves()
    {
        var watcher = new FakeStreamWatcher();
        var runner = new FakeProcessRunner();
        var listCalls = 0;
        runner.RespondWith((_, args) => args.SequenceEqual(s_list) && listCalls++ == 0, Stream(10, 64000, Firefox) + Stream(11, 50000, Firefox));
        // The duck lists again before 11's set.
        runner.RespondWith((_, args) => args.SequenceEqual(s_list) && listCalls == 2, Stream(10, 32000, Firefox) + Stream(11, 50000, Firefox));
        // The user then moves 11 to 10's ducked level.
        runner.RespondWith((_, args) => args.SequenceEqual(s_list), Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox));
        runner.RespondWith((_, args) => args.SequenceEqual(["info"]), $"Cookie: {ServerCookie}\n");
        runner.FailWhen((_, args) => args.SequenceEqual(["set-sink-input-volume", "10", "64000"]), "restore denied");
        runner.Hold(["set-sink-input-volume", "11", "25000"]).Exit.SetResult(FakeProcessRunner.NotStarted());
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), newStreamWatcher: watcher);
        service.DuckAudio(0.5f);
        service.RestoreAudio();
        service.RestoreAudio();
        service.RestoreAudio();

        watcher.RaiseNewStream();

        Assert.Equal(0, CountSets(runner, "11", "64000"));
    }

    [Fact]
    public async Task A_stream_whose_set_never_started_keeps_its_own_volume_when_a_recording_starts_during_startup_repair()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var runner = CreateRunner(
            Stream(10, 64000, Firefox) + Stream(11, 32000, Firefox),
            // The duck lists again before each set after the first; 11 stays where it was, at 10's ducked level.
            Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox)
        );
        runner.Hold(["set-sink-input-volume", "11", "16000"]).Exit.SetResult(FakeProcessRunner.NotStarted());
        var crashed = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        // A recording starts while the startup repair runs; 12 starts at 10's ducked level in its next pass.
        var nextRunner = CreateRunner(
            Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox),
            Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox) + Stream(12, 32000, Firefox)
        );
        var startupCookie = nextRunner.Hold(["info"]);
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
        try
        {
            Assert.True(startupCookie.Launched.Wait(TimeSpan.FromSeconds(10)));
            next.DuckAudio(0.5f);
            startupCookie.ExitWith(stdout: $"Cookie: {ServerCookie}\n");
        }
        finally
        {
            startupCookie.TryExitWith();
            await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        }

        next.RestoreAudio();

        Assert.Equal(1, CountSets(nextRunner, "10", "64000"));
        Assert.Equal(1, CountSets(nextRunner, "11", "16000"));
        Assert.Equal(0, CountSets(nextRunner, "11", "64000"));
        Assert.Equal(1, CountSets(nextRunner, "12", "64000"));
    }

    [Fact]
    public async Task A_stream_the_user_moved_to_a_siblings_ducked_level_before_a_crash_keeps_its_own_volume_when_a_recording_starts_during_startup_repair()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(
            CreateRunner(Stream(10, 64000, Firefox) + Stream(11, 80000, Firefox)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.5f);

        // Before the crash the user set 11 to 10's ducked level.
        var nextRunner = CreateRunner(Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox));
        var startupCookie = nextRunner.Hold(["info"]);
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
        try
        {
            Assert.True(startupCookie.Launched.Wait(TimeSpan.FromSeconds(10)));
            next.DuckAudio(0.5f);
            startupCookie.ExitWith(stdout: $"Cookie: {ServerCookie}\n");
        }
        finally
        {
            startupCookie.TryExitWith();
            await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        }

        next.RestoreAudio();

        Assert.Equal(1, CountSets(nextRunner, "10", "64000"));
        Assert.Equal(1, CountSets(nextRunner, "11", "16000"));
        Assert.Equal(0, CountSets(nextRunner, "11", "64000"));
    }

    [Fact]
    public async Task A_stream_the_user_moves_to_a_siblings_ducked_level_during_its_repair_keeps_its_own_volume_when_a_recording_starts_then()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        // 11 is ducked first, so its entry is repaired before 10's.
        var crashed = new AudioDuckingService(
            CreateRunner(Stream(11, 80000, Firefox) + Stream(10, 64000, Firefox)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.5f);

        var nextRunner = CreateRunner(Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox));
        var listing = nextRunner.Hold(s_list);
        var relisting = nextRunner.Hold(s_list);
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
        try
        {
            Assert.True(listing.Launched.Wait(TimeSpan.FromSeconds(10)));
            listing.ExitWith(stdout: Stream(10, 32000, Firefox) + Stream(11, 40000, Firefox));
            // The recording starts while 11's repair lists again, and the user has set 11 to 10's ducked level.
            Assert.True(relisting.Launched.Wait(TimeSpan.FromSeconds(10)));
            next.DuckAudio(0.5f);
            relisting.ExitWith(stdout: Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox));
        }
        finally
        {
            listing.TryExitWith(1);
            relisting.TryExitWith(1);
            await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        }

        next.RestoreAudio();

        Assert.Equal(1, CountSets(nextRunner, "10", "64000"));
        Assert.Equal(1, CountSets(nextRunner, "11", "16000"));
        Assert.Equal(0, CountSets(nextRunner, "11", "64000"));
    }

    [Fact]
    public async Task A_replacement_the_user_changes_during_its_repair_keeps_its_own_volume_when_a_recording_starts_then()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        // 10 is ducked first, so its entry is repaired before 11's.
        var crashed = new AudioDuckingService(
            CreateRunner(Stream(10, 64000, Firefox) + Stream(11, 80000, Firefox)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.5f);

        // 20 replaces 10 at its ducked level.
        var nextRunner = CreateRunner(Stream(20, 40000, Firefox) + Stream(11, 40000, Firefox));
        var listing = nextRunner.Hold(s_list);
        var relisting = nextRunner.Hold(s_list);
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
        try
        {
            Assert.True(listing.Launched.Wait(TimeSpan.FromSeconds(10)));
            listing.ExitWith(stdout: Stream(20, 32000, Firefox) + Stream(11, 40000, Firefox));
            // The recording starts while 20's repair lists again, and the user has set 20 to 11's ducked level.
            Assert.True(relisting.Launched.Wait(TimeSpan.FromSeconds(10)));
            next.DuckAudio(0.5f);
            relisting.ExitWith(stdout: Stream(20, 40000, Firefox) + Stream(11, 40000, Firefox));
        }
        finally
        {
            listing.TryExitWith(1);
            relisting.TryExitWith(1);
            await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        }

        next.RestoreAudio();

        Assert.Equal(1, CountSets(nextRunner, "11", "80000"));
        Assert.Equal(1, CountSets(nextRunner, "20", "40000"));
        Assert.Equal(0, CountSets(nextRunner, "20", "80000"));
    }

    [Fact]
    public async Task A_stream_whose_set_never_started_listed_in_another_layout_is_not_lowered_by_a_recording_during_startup_repair()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var runner = CreateRunner(
            Stream(10, 64000, Firefox) + StereoStream(11, 32000, Firefox),
            // The duck lists again before each set after the first.
            Stream(10, 32000, Firefox) + StereoStream(11, 32000, Firefox)
        );
        runner.Hold(["set-sink-input-volume", "11", "16000", "16000"]).Exit.SetResult(FakeProcessRunner.NotStarted());
        var crashed = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        // After the restart 11 is listed mono, at 10's ducked level; a recording starts while the startup repair runs.
        var nextRunner = CreateRunner(Stream(10, 32000, Firefox) + Stream(11, 32000, Firefox));
        var startupCookie = nextRunner.Hold(["info"]);
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
        try
        {
            Assert.True(startupCookie.Launched.Wait(TimeSpan.FromSeconds(10)));
            next.DuckAudio(0.5f);
            startupCookie.ExitWith(stdout: $"Cookie: {ServerCookie}\n");
        }
        finally
        {
            startupCookie.TryExitWith();
            await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        }

        next.RestoreAudio();

        Assert.Equal(1, CountSets(nextRunner, "10", "64000"));
        Assert.DoesNotContain(nextRunner.InvocationsSnapshot(), invocation => invocation.Args is ["set-sink-input-volume", "11", ..]);
    }

    [Fact]
    public async Task Shutdown_journals_a_set_that_never_started_before_the_duck_does()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var runner = CreateRunner(Stream(11, 80100, Firefox));
        runner.Hold(["set-sink-input-volume", "11", "32040"]).Exit.SetResult(FakeProcessRunner.NotStarted());
        using var shutDown = new ManualResetEventSlim();
        using var exited = new ManualResetEventSlim();
        AudioDuckingService service = null!;
        service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal)
        {
            // The app exits once shutdown returns, before the duck journals the dropped set.
            DuckSettled = () =>
            {
                // ReSharper disable once AccessToModifiedClosure -- the seam only runs after service is assigned.
                service.RestoreAudioForShutdown(TimeSpan.FromSeconds(1));
                // ReSharper disable AccessToDisposedClosure -- the duck is awaited below, before the usings dispose these events.
                shutDown.Set();
                exited.Wait(TimeSpan.FromSeconds(10));
                // ReSharper restore AccessToDisposedClosure
            },
        };
        var duck = Task.Run(() => service.DuckAudio(0.4f));
        try
        {
            Assert.True(shutDown.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal(0, CountSets(runner, "11", "80100"));

            var nextRunner = CreateRunner(Stream(40, 32040, Firefox));
            var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
            await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.DoesNotContain(nextRunner.InvocationsSnapshot(), invocation => invocation.Args[0] == "set-sink-input-volume");
        }
        finally
        {
            exited.Set();
            await duck.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task A_set_that_never_started_never_gives_a_replacement_its_volume_after_a_crash()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var runner = CreateRunner(
            Stream(10, 80000, Firefox) + Stream(11, 80100, Firefox),
            // The duck lists again before each set after the first.
            Stream(10, 32000, Firefox) + Stream(11, 80100, Firefox)
        );
        runner.Hold(["set-sink-input-volume", "11", "32040"]).Exit.SetResult(FakeProcessRunner.NotStarted());
        var crashed = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.4f);

        var nextRunner = CreateRunner(Stream(40, 32000, Firefox));
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
        await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(nextRunner, "40", "80000"));
        Assert.Equal(0, CountSets(nextRunner, "40", "80100"));
    }

    [Fact]
    public async Task A_stream_starting_mid_recording_at_this_recordings_level_takes_its_volume_over_an_older_entrys()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 64000, Firefox)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        // Stream 10 is gone and the stereo sibling keeps its entry pending; the recording ducks stream 11, then 12 starts at that level.
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            StereoStream(30, 40000, Firefox),
            Stream(11, 80100, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(11, 32040, Firefox) + Stream(12, 32040, Firefox) + StereoStream(30, 40000, Firefox)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);
        await service.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        service.DuckAudio(0.4f);
        watcher.RaiseNewStream();
        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "12", "80100"));
        Assert.Equal(0, CountSets(runner, "12", "64000"));
    }

    [Fact]
    public async Task An_older_entry_stays_pending_while_a_later_ducks_repair_of_a_shared_replacement_fails()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 64000, Firefox)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        // Stream 10 is repaired, the user raises it, and a later recording ducks it to within tolerance of the old level; it ends before the restore.
        var runner = CreateRunner(
            Stream(10, 32000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 32000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 80100, Firefox) + StereoStream(30, 40000, Firefox),
            StereoStream(30, 40000, Firefox)
        );
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        restarted.DuckAudio(0.4f);
        restarted.RestoreAudio();
        Assert.Equal(1, CountSets(runner, "10", "32040"));

        // Both entries match the replacement; the later duck's repair of it fails twice.
        var watcher = new FakeStreamWatcher();
        var failingRunner = CreateRunner(Stream(40, 32020, Firefox));
        failingRunner.FailWhen((_, args) => args.SequenceEqual(["set-sink-input-volume", "40", "80100"]), "denied");
        var failing = new AudioDuckingService(failingRunner, Mock.Of<IErrorLogService>(), journal, watcher);
        await failing.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        watcher.RaiseNewStream();
        Assert.Equal(2, CountSets(failingRunner, "40", "80100"));
        Assert.Equal(0, CountSets(failingRunner, "40", "64000"));

        // Only the older duck's level matches the next replacement.
        var nextRunner = CreateRunner(Stream(50, 31960, Firefox));
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
        await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(nextRunner, "50", "64000"));
    }

    [Fact]
    public async Task An_older_taken_over_entrys_repair_is_set_before_a_later_ducks_repair()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 64000, Firefox)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        // Stream 10 is repaired, but the stereo sibling keeps its entry pending. The next recording takes 10 over and
        // ducks stream 11, which ends before the restore. Each entry then gets its own replacement.
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 32000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 32000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 64000, Firefox) + Stream(11, 80000, Firefox) + StereoStream(30, 40000, Firefox),
            // The duck lists again before each set after the first.
            Stream(10, 32000, Firefox) + Stream(11, 80000, Firefox) + StereoStream(30, 40000, Firefox),
            // The restore lists once for each stream.
            Stream(10, 32000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 64000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(10, 64000, Firefox) + StereoStream(30, 40000, Firefox),
            Stream(40, 32000, Firefox) + Stream(41, 40000, Firefox) + StereoStream(30, 40000, Firefox)
        );
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        restarted.DuckAudio(0.5f);
        restarted.RestoreAudio();
        Assert.Equal(1, CountSets(runner, "11", "40000"));

        watcher.RaiseNewStream();

        // The server remembers the app's last set volume, so the later duck's original must be set last.
        var repairs = runner.InvocationsSnapshot()
            .Where(invocation => invocation.Args[0] == "set-sink-input-volume" && invocation.Args[1] is "40" or "41")
            .Select(invocation => string.Join(' ', invocation.Args.Skip(1)));
        Assert.Equal(["40 64000", "41 80000"], repairs);
    }

    [Fact]
    public async Task Repairs_of_an_apps_streams_set_the_later_ducks_volume_last()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 64000, Firefox)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        // Stream 10's repair fails and the stereo sibling keeps its entry pending; a later recording ducks stream 11 and crashes.
        var interruptedRunner = CreateRunner(Stream(10, 32000, Firefox) + Stream(11, 80100, Firefox) + StereoStream(30, 40000, Firefox));
        interruptedRunner.FailWhen((_, args) => args.SequenceEqual(["set-sink-input-volume", "10", "64000"]), "denied");
        var interrupted = new AudioDuckingService(interruptedRunner, Mock.Of<IErrorLogService>(), journal);
        await interrupted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        interrupted.DuckAudio(0.4f);
        Assert.Equal(1, CountSets(interruptedRunner, "11", "32040"));

        // The server remembers the app's last set volume, so the later duck's original must be set last.
        var runner = CreateRunner(Stream(10, 32000, Firefox) + Stream(11, 32040, Firefox) + StereoStream(30, 40000, Firefox));
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        var repairs = runner.InvocationsSnapshot()
            .Where(invocation => invocation.Args[0] == "set-sink-input-volume" && invocation.Args[1] is "10" or "11")
            .Select(invocation => string.Join(' ', invocation.Args.Skip(1)));
        Assert.Equal(["10 64000", "11 80100"], repairs);
    }

    [Fact]
    public async Task A_crashed_recordings_duck_claims_a_shared_replacement_before_an_older_entry_of_the_app()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);

        // Stream 10 ends while ducked, the stereo sibling keeps its entry pending, and a later recording ducks stream 11 and crashes.
        var crashedRunner = CreateRunner(
            Stream(10, 64000, Firefox),
            StereoStream(30, 40000, Firefox),
            StereoStream(30, 40000, Firefox),
            Stream(11, 80100, Firefox) + StereoStream(30, 40000, Firefox)
        );
        var crashed = new AudioDuckingService(crashedRunner, Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);
        crashed.RestoreAudio();
        crashed.DuckAudio(0.4f);
        Assert.Equal(1, CountSets(crashedRunner, "11", "32040"));

        var runner = CreateRunnerOnServer("296a:0996", Stream(40, 32020, Firefox));
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(runner, "40", "80100"));
        Assert.Equal(0, CountSets(runner, "40", "64000"));
    }

    [Fact]
    public async Task A_sibling_that_inherited_the_ducked_level_before_a_crash_is_repaired_with_its_app()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 65536, Firefox)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        var runner = CreateRunner(Stream(10, 32768, Firefox) + Stream(11, 32768, Firefox));
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(runner, "10", "65536"));
        Assert.Equal(1, CountSets(runner, "11", "65536"));
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public async Task A_replacement_repair_interrupted_by_a_crash_is_finished_once_by_the_next_run()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(
            CreateRunner(Stream(10, 64000, Firefox) + Stream(11, 80000, Firefox)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.8f);

        // The next run dies while it sets the replacement back, before it can drop the entries.
        var interruptedRunner = CreateRunnerOnServer("296a:0996", Stream(20, 51200, Firefox));
        var repair = interruptedRunner.Hold(["set-sink-input-volume", "20", "64000"]);
        var interrupted = new AudioDuckingService(interruptedRunner, Mock.Of<IErrorLogService>(), journal);
        var crashJournal = Path.Join(directory.Path, "crash.json");
        try
        {
            Assert.True(repair.Launched.Wait(TimeSpan.FromSeconds(10)));
            File.Copy(journal, crashJournal);
        }
        finally
        {
            repair.ExitWith();
            await interrupted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        }

        foreach (var (volume, expectedRepairs) in new[] { (64000, 0), (51200, 1) })
        {
            var nextJournal = Path.Join(directory.Path, $"next-{volume}.json");
            File.Copy(crashJournal, nextJournal);
            var runner = CreateRunnerOnServer("296a:0996", Stream(20, volume, Firefox));
            var next = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), nextJournal);
            await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(expectedRepairs, CountSets(runner, "20", "64000"));
            Assert.Equal(0, CountSets(runner, "20", "80000"));
            Assert.False(File.Exists(nextJournal));
        }
    }

    [Fact]
    public async Task A_repaired_replacement_is_not_raised_again_while_a_failed_one_retries()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(
            CreateRunner(Stream(10, 64000, Firefox) + Stream(11, 80000, Firefox)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.8f);

        var watcher = new FakeStreamWatcher();
        var runner = CreateRunnerOnServer(
            "296a:0996",
            Stream(20, 51200, Firefox) + Stream(21, 64000, Firefox),
            // The repair lists again just before each set.
            Stream(20, 51200, Firefox) + Stream(21, 64000, Firefox),
            Stream(20, 64000, Firefox) + Stream(21, 64000, Firefox)
        );
        runner.FailWhen((_, args) => args.SequenceEqual(["set-sink-input-volume", "21", "80000"]), "denied");
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        watcher.RaiseNewStream();

        Assert.Equal(1, CountSets(runner, "20", "64000"));
        Assert.Equal(2, CountSets(runner, "21", "80000"));
        Assert.Equal(0, CountSets(runner, "20", "80000"));

        var nextRunner = CreateRunnerOnServer("296a:0996", Stream(20, 64000, Firefox) + Stream(21, 64000, Firefox));
        var next = new AudioDuckingService(nextRunner, Mock.Of<IErrorLogService>(), journal);
        await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(nextRunner, "21", "80000"));
        Assert.Equal(0, CountSets(nextRunner, "20", "80000"));
    }

    [Fact]
    public async Task A_finished_repair_stays_journaled_until_the_pass_ends()
    {
        const string chrome = "sink-input-by-application-name:Chrome";
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(
            CreateRunner(Stream(10, 64000, Firefox) + Stream(11, 40000, chrome) + Stream(12, 80000, Firefox)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.8f);

        // The next run repairs Firefox's replacement, then dies while it repairs Chrome's.
        var interruptedRunner = CreateRunnerOnServer("296a:0996", Stream(20, 51200, Firefox) + Stream(21, 32000, chrome));
        var repair = interruptedRunner.Hold(["set-sink-input-volume", "21", "40000"]);
        var interrupted = new AudioDuckingService(interruptedRunner, Mock.Of<IErrorLogService>(), journal);
        var crashJournal = Path.Join(directory.Path, "crash.json");
        try
        {
            Assert.True(repair.Launched.Wait(TimeSpan.FromSeconds(10)));
            File.Copy(journal, crashJournal);
        }
        finally
        {
            repair.ExitWith();
            await interrupted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        }

        var runner = CreateRunnerOnServer("296a:0996", Stream(20, 64000, Firefox) + Stream(21, 40000, chrome));
        var next = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), crashJournal);
        await next.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.DoesNotContain(runner.InvocationsSnapshot(), invocation => invocation.Args[0] == "set-sink-input-volume");
        Assert.False(File.Exists(crashJournal));
    }

    [Fact]
    public void A_sibling_restored_with_its_own_volume_is_not_taken_for_an_ended_streams_replacement()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 80000, Firefox) + Stream(11, 40000, Firefox),
            // The duck lists again before each set after the first.
            Stream(10, 40000, Firefox) + Stream(11, 40000, Firefox),
            // The restore lists once for each stream.
            Stream(11, 20000, Firefox),
            Stream(11, 20000, Firefox),
            Stream(11, 40000, Firefox),
            Stream(11, 40000, Firefox) + Stream(12, 40000, Firefox)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, watcher);

        service.DuckAudio(0.5f);
        service.RestoreAudio();

        Assert.Equal(1, CountSets(runner, "11", "40000"));
        Assert.Equal(0, CountSets(runner, "11", "80000"));
        Assert.Contains(Firefox, File.ReadAllText(journal), StringComparison.Ordinal);

        // Stream 10's real replacement still gets its volume back.
        watcher.RaiseNewStream();

        Assert.Equal(1, CountSets(runner, "12", "80000"));
        Assert.Equal(0, CountSets(runner, "11", "80000"));
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public async Task A_replacement_with_another_channel_layout_leaves_the_entry_pending()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(
            CreateRunner(StereoStream(10, 40000, Firefox)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.5f);

        var runner = CreateRunnerOnServer("296a:0996", Stream(20, 20000, Firefox));
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.DoesNotContain(runner.InvocationsSnapshot(), invocation => invocation.Args[0] == "set-sink-input-volume");
        Assert.Contains(Firefox, await File.ReadAllTextAsync(journal), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_replacement_with_another_channel_layout_is_not_lowered_by_a_recording()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(
            CreateRunner(StereoStream(10, 40000, Firefox)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.5f);

        // Its level can't be compared with the entry's, so it may still sit at the duck's level.
        var runner = CreateRunnerOnServer("296a:0996", Stream(20, 20000, Firefox));
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        restarted.DuckAudio(0.5f);
        restarted.RestoreAudio();

        Assert.DoesNotContain(runner.InvocationsSnapshot(), invocation => invocation.Args[0] == "set-sink-input-volume");
    }

    [Fact]
    public async Task A_replacement_whose_channel_layout_changes_before_its_repair_is_not_lowered_by_a_recording_that_starts_mid_pass()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 64000, Firefox)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.8f);

        // The recording starts while the repair lists again before its set, and that listing shows another layout.
        var runner = CreateRunnerOnServer("296a:0996", StereoStream(20, 51200, Firefox));
        var listing = runner.Hold(s_list);
        var relisting = runner.Hold(s_list);
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        try
        {
            Assert.True(listing.Launched.Wait(TimeSpan.FromSeconds(10)));
            listing.ExitWith(stdout: Stream(20, 51200, Firefox));
            Assert.True(relisting.Launched.Wait(TimeSpan.FromSeconds(10)));
            restarted.DuckAudio(0.8f);
            relisting.ExitWith(stdout: StereoStream(20, 51200, Firefox));
        }
        finally
        {
            listing.TryExitWith(1);
            relisting.TryExitWith(1);
            await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        }

        restarted.RestoreAudio();

        Assert.DoesNotContain(runner.InvocationsSnapshot(), invocation => invocation.Args[0] == "set-sink-input-volume");
    }

    [Fact]
    public async Task Shutdown_drops_planned_ducks_that_never_launched_from_the_journal()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var runner = CreateRunner(Stream(10, 40000) + Stream(11, 30000));
        var plansJournaled = 0;
        using var plan11Journaled = new ManualResetEventSlim();
        using var releaseDuck = new ManualResetEventSlim();
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal)
        {
            // The duck waits right after 11's plan is journaled, before its set launches.
            DuckPlansJournaled = () =>
            {
                if (Interlocked.Increment(ref plansJournaled) != 2)
                {
                    return;
                }

                // ReSharper disable AccessToDisposedClosure -- runs once, inside the duck task the finally awaits before disposal.
                plan11Journaled.Set();
                releaseDuck.Wait();
                // ReSharper restore AccessToDisposedClosure
            },
        };

        var duck = Task.Run(() => service.DuckAudio(0.5f));
        try
        {
            Assert.True(plan11Journaled.Wait(TimeSpan.FromSeconds(10)));
            Assert.Contains("\"11\"", await File.ReadAllTextAsync(journal), StringComparison.Ordinal);
            Assert.Equal(0, CountSets(runner, "11", "15000"));

            await Task.Run(() => service.RestoreAudioForShutdown(TimeSpan.Zero)).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(File.Exists(journal) && (await File.ReadAllTextAsync(journal)).Contains("\"11\"", StringComparison.Ordinal));
        }
        finally
        {
            releaseDuck.Set();
            await duck.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(0, CountSets(runner, "11", "15000"));
    }

    [Fact]
    public async Task A_crash_before_a_planned_duck_launches_leaves_that_plan_out_of_a_replacements_repair()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashJournal = Path.Join(directory.Path, "crash.json");
        var runner = CreateRunner(Stream(10, 80000, Firefox) + Stream(11, 80100, Firefox));
        var duck10 = runner.Hold(["set-sink-input-volume", "10", "32000"]);
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);

        var duck = Task.Run(() => service.DuckAudio(0.4f));
        try
        {
            Assert.True(duck10.Launched.Wait(TimeSpan.FromSeconds(10)));
            // The journal a crash during 10's set leaves behind, before 11's set launches.
            File.Copy(journal, crashJournal);
        }
        finally
        {
            duck10.ExitWith();
            await duck.WaitAsync(TimeSpan.FromSeconds(10));
        }

        var replacementRunner = CreateRunner(Stream(12, 32000, Firefox));
        var restarted = new AudioDuckingService(replacementRunner, Mock.Of<IErrorLogService>(), crashJournal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(replacementRunner, "12", "80000"));
        Assert.Equal(0, CountSets(replacementRunner, "12", "80100"));
    }

    [Fact]
    public void Every_duck_restarts_a_stream_watcher_that_stopped()
    {
        var watcher = new FakeStreamWatcher();
        var runner = CreateRunner(
            Stream(10, 40000),
            Stream(10, 20000),
            Stream(10, 40000),
            Stream(10, 20000) + Stream(11, 30000)
        );
        var service = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), newStreamWatcher: watcher);

        service.DuckAudio(0.5f);
        service.RestoreAudio();
        watcher.Stop();
        service.DuckAudio(0.5f);
        watcher.RaiseNewStream();

        Assert.Equal(2, watcher.StartCount);
        Assert.Equal(1, CountSets(runner, "11", "15000"));
    }

    [Fact]
    public async Task A_run_that_ended_while_ducked_is_repaired_by_the_next_run_after_a_server_restart()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashedRunner = CreateRunner(Stream(10, 40000, Firefox));
        var crashed = new AudioDuckingService(crashedRunner, Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        var runner = CreateRunnerOnServer("296a:0996", Stream(77, 20000, Firefox) + Stream(10, 20000));
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(runner, "77", "40000"));
        // The new server reused id 10 for a stream without an identity; it is not ours.
        Assert.DoesNotContain(runner.InvocationsSnapshot(), invocation => invocation.Args[0] == "set-sink-input-volume" && invocation.Args[1] == "10");
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public async Task A_stream_still_playing_after_a_crash_is_repaired_by_id()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 40000)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        var runner = CreateRunner(Stream(10, 20000));
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(runner, "10", "40000"));
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public async Task A_startup_repair_whose_first_cookie_read_fails_is_retried()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 40000)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        var runner = new FakeProcessRunner();
        var infoCalls = 0;
        runner.FailWhen((_, args) => args.SequenceEqual(["info"]) && ++infoCalls == 1, "Connection failure");
        runner.RespondWith((_, args) => args.SequenceEqual(s_list), Stream(10, 20000));
        runner.RespondWith((_, args) => args.SequenceEqual(["info"]), $"Cookie: {ServerCookie}\n");
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, restoreRetryWait: () => Task.CompletedTask);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitForRepairRetries(restarted);

        Assert.Equal(1, CountSets(runner, "10", "40000"));
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public async Task A_startup_repair_that_cannot_reach_the_server_stops_retrying()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 40000)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        var runner = new FakeProcessRunner();
        runner.FailWhen((_, args) => args.SequenceEqual(["info"]), "Connection failure");
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, restoreRetryWait: () => Task.Delay(10));
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitForRepairRetries(restarted);

        Assert.Equal(4, runner.InvocationsSnapshot().Count(invocation => invocation.Args.SequenceEqual(["info"])));
        Assert.True(File.Exists(journal));
    }

    [Fact]
    public async Task A_startup_repair_whose_listing_before_its_set_fails_is_retried()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 40000)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        var runner = new FakeProcessRunner();
        var listCalls = 0;
        runner.FailWhen((_, args) => args.SequenceEqual(s_list) && Interlocked.Increment(ref listCalls) == 2, "Connection failure");
        runner.RespondWith((_, args) => args.SequenceEqual(s_list), Stream(10, 20000));
        runner.RespondWith((_, args) => args.SequenceEqual(["info"]), $"Cookie: {ServerCookie}\n");
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, restoreRetryWait: () => Task.CompletedTask);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitForRepairRetries(restarted);

        Assert.Equal(1, CountSets(runner, "10", "40000"));
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public async Task A_startup_repair_whose_set_fails_is_retried()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 40000)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        var runner = CreateRunner(Stream(10, 20000));
        var setCalls = 0;
        runner.FailWhen(
            (_, args) => args.SequenceEqual(["set-sink-input-volume", "10", "40000"]) && Interlocked.Increment(ref setCalls) == 1,
            "Connection failure"
        );
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, restoreRetryWait: () => Task.CompletedTask);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitForRepairRetries(restarted);

        Assert.Equal(2, CountSets(runner, "10", "40000"));
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public async Task A_startup_repair_that_lists_no_streams_is_not_retried()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 40000)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        var runner = CreateRunner(string.Empty);
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal, restoreRetryWait: () => Task.CompletedTask);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitForRepairRetries(restarted);

        Assert.Single(runner.InvocationsSnapshot(), invocation => invocation.Args.SequenceEqual(["info"]));
        Assert.True(File.Exists(journal));
    }

    [Fact]
    public async Task A_repair_leaves_a_stream_the_user_changed_after_the_pass_listed_it()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(
            CreateRunner(Stream(10, 40000) + Stream(11, 30000)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.5f);

        // The user raises 11 while 10 is being repaired.
        var runner = CreateRunner(
            Stream(10, 20000) + Stream(11, 15000),
            Stream(10, 20000) + Stream(11, 15000),
            Stream(10, 40000) + Stream(11, 50000)
        );
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, CountSets(runner, "10", "40000"));
        Assert.Equal(0, CountSets(runner, "11", "30000"));
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public async Task A_repair_keeps_the_entry_and_sets_nothing_when_the_listing_before_its_set_fails()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(CreateRunner(Stream(10, 40000)), Mock.Of<IErrorLogService>(), journal);
        crashed.DuckAudio(0.5f);

        var runner = new FakeProcessRunner();
        var listCalls = 0;
        runner.RespondWith((_, args) => args.SequenceEqual(s_list) && listCalls++ == 0, Stream(10, 20000));
        runner.FailWhen((_, args) => args.SequenceEqual(s_list), "Connection failure");
        runner.RespondWith((_, args) => args.SequenceEqual(["info"]), $"Cookie: {ServerCookie}\n");
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.DoesNotContain(runner.InvocationsSnapshot(), invocation => invocation.Args[0] == "set-sink-input-volume");
        Assert.Contains("\"10\"", await File.ReadAllTextAsync(journal), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_remembered_level_the_user_changed_is_dropped_without_touching_the_stream()
    {
        using var directory = new TempDirectory();
        var journal = Path.Join(directory.Path, AudioDuckingService.JournalFileName);
        var crashed = new AudioDuckingService(
            CreateRunner(Stream(10, 40000, Firefox)),
            Mock.Of<IErrorLogService>(),
            journal
        );
        crashed.DuckAudio(0.5f);

        var runner = CreateRunnerOnServer("296a:0996", Stream(77, 50000, Firefox));
        var restarted = new AudioDuckingService(runner, Mock.Of<IErrorLogService>(), journal);
        await restarted.StartupRepair.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.DoesNotContain(runner.InvocationsSnapshot(), invocation => invocation.Args[0] == "set-sink-input-volume");
        Assert.False(File.Exists(journal));
    }

    [Fact]
    public void Nothing_is_lowered_when_the_journal_cannot_be_written()
    {
        using var directory = new TempDirectory();
        var blocker = Path.Join(directory.Path, "not-a-directory");
        File.WriteAllText(blocker, string.Empty);
        var runner = CreateRunner(Stream(10, 40000));
        var errorLog = new Mock<IErrorLogService>();
        var service = new AudioDuckingService(
            runner,
            errorLog.Object,
            Path.Join(blocker, AudioDuckingService.JournalFileName)
        );

        service.DuckAudio(0.5f);

        Assert.DoesNotContain(runner.InvocationsSnapshot(), invocation => invocation.Args[0] == "set-sink-input-volume");
        errorLog.Verify(
            log => log.AddEntry(It.Is<string>(message => message.Contains("journal", StringComparison.Ordinal)), It.IsAny<string>()),
            Times.Once
        );
    }

    [Theory]
    [InlineData("Event 'new' on sink-input #93", true)]
    [InlineData("Event 'change' on sink-input #93", false)]
    [InlineData("Event 'remove' on sink-input #93", false)]
    [InlineData("Event 'new' on source-output #12", false)]
    [InlineData(null, false)]
    public void Only_new_sink_inputs_wake_the_ducking_service(string? line, bool relevant)
    {
        Assert.Equal(relevant, AudioDuckingService.IsNewSinkInputEvent(line));
    }

    private static string Stream(int id, int volume, string? identity = null, int? processId = null)
    {
        var properties = processId is null ? string.Empty : $"        application.process.id = \"{processId}\"\n";
        if (identity is not null)
        {
            properties += $"        module-stream-restore.id = \"{identity}\"\n";
        }

        return $"Sink Input #{id}\n    Volume: mono: {volume} / 61% / -12.00 dB\n    Properties:\n{properties}";
    }

    private static string StereoStream(int id, int volume, string identity)
    {
        return $"Sink Input #{id}\n    Volume: front-left: {volume} / 61% / -12.00 dB,   front-right: {volume} / 61% / -12.00 dB\n"
            + $"    Properties:\n        module-stream-restore.id = \"{identity}\"\n";
    }

    private static FakeProcessRunner CreateRunner(params string[] listings)
    {
        return CreateRunnerOnServer(ServerCookie, listings);
    }

    // Each listing answers one `pactl list sink-inputs` call in order; the last one repeats.
    private static FakeProcessRunner CreateRunnerOnServer(string cookie, params string[] listings)
    {
        var runner = new FakeProcessRunner();
        var listCalls = 0;
        for (var index = 0; index < listings.Length; index++)
        {
            var call = index;
            var last = index == listings.Length - 1;
            runner.RespondWith(
                (_, args) =>
                {
                    if (!args.SequenceEqual(s_list) || (listCalls != call && !last))
                    {
                        return false;
                    }

                    listCalls++;
                    return true;
                },
                listings[index]
            );
        }

        runner.RespondWith((_, args) => args.SequenceEqual(["info"]), $"Cookie: {cookie}\n");
        return runner;
    }

    // Each retry's pass schedules the next one before the retry completes.
    private static async Task WaitForRepairRetries(AudioDuckingService service)
    {
        Task retry;
        do
        {
            retry = service.RepairRetry;
            await retry.WaitAsync(TimeSpan.FromSeconds(10));
        }
        while (retry != service.RepairRetry);
    }

    private static int CountSets(FakeProcessRunner runner, string inputId, string volume)
    {
        return runner.InvocationsSnapshot()
            .Count(invocation => invocation.Args.SequenceEqual(["set-sink-input-volume", inputId, volume]));
    }

    private sealed class FakeStreamWatcher : IDefaultDeviceChangeWatcher
    {
        private Action? _onNewStream;

        public int StartCount { get; private set; }

        public void Start(Action onDefaultDeviceChanged)
        {
            if (_onNewStream is not null)
            {
                return;
            }

            StartCount++;
            _onNewStream = onDefaultDeviceChanged;
        }

        public void Stop()
        {
            _onNewStream = null;
        }

        public void Dispose()
        {
            Stop();
        }

        public void RaiseNewStream()
        {
            Assert.NotNull(_onNewStream);
            _onNewStream();
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = TestPaths.CreateTempDirectory("audio-ducking");

        public void Dispose()
        {
            try
            {
                TestPaths.DeleteDirectory(Path);
            }
            catch
            {
                // Best-effort cleanup for a temp test directory.
            }
        }
    }
}
