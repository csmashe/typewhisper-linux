using System.Collections.Concurrent;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class SpeechFeedbackServiceTests
{
    // A hang guard, not a timing assertion: thread-pool hops stall for seconds when
    // the whole solution builds and tests alongside, and 2 s failed exactly then.
    private static readonly TimeSpan s_testGuard = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Reservation_stops_active_manual_readback()
    {
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        var session = new ControlledPlaybackSession(completeOnStop: true);
        var provider = new ControlledTtsProvider(session);
        using var sut = new SpeechFeedbackService(
            settings.Object,
            TestPluginManagerFactory.Create(),
            provider
        );
        sut.ReadBack("read me", "de");
        await session.HandlerAttached.Task.WaitAsync(s_testGuard);

        using var reservation = sut.ReserveStartupFeedback();
        await reservation.StopPriorPlaybackAsync().WaitAsync(s_testGuard);

        Assert.Equal(1, session.StopCount);
        Assert.False(session.IsActive);
    }

    [Fact]
    public async Task StartReadBack_handle_stops_only_its_own_request()
    {
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        var firstSession = new ControlledPlaybackSession();
        var secondSession = new ControlledPlaybackSession();
        var provider = new ControlledTtsProvider(firstSession, secondSession);
        using var sut = new SpeechFeedbackService(
            settings.Object,
            TestPluginManagerFactory.Create(),
            provider
        );
        var first = Assert.IsType<IManualReadback>(sut.StartReadBack("first", "de"), exactMatch: false);
        await firstSession.HandlerAttached.Task.WaitAsync(s_testGuard);
        var second = Assert.IsType<IManualReadback>(sut.StartReadBack("second", "es"), exactMatch: false);
        await secondSession.HandlerAttached.Task.WaitAsync(s_testGuard);
        await first.Completion.WaitAsync(s_testGuard);

        Assert.False(first.IsActive);
        Assert.Equal(1, firstSession.StopCount);
        first.Stop();
        Assert.True(second.IsActive);
        Assert.Equal(0, secondSession.StopCount);

        second.Stop();
        Assert.False(second.IsActive);
        Assert.True(second.Completion.IsCompletedSuccessfully);
        await secondSession.StopCalled.Task.WaitAsync(s_testGuard);
        Assert.Equal(1, secondSession.StopCount);
        second.Stop();
        Assert.Equal(1, secondSession.StopCount);
    }

    [Fact]
    public async Task StartReadBack_completion_task_completes_when_session_completes()
    {
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        var session = new ControlledPlaybackSession();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            TestPluginManagerFactory.Create(),
            new ControlledTtsProvider(session)
        );
        var handle = Assert.IsType<IManualReadback>(sut.StartReadBack("read me", null), exactMatch: false);
        Assert.True(handle.IsActive);
        Assert.False(handle.Completion.IsCompleted);
        await session.HandlerAttached.Task.WaitAsync(s_testGuard);

        session.Complete();
        await handle.Completion.WaitAsync(s_testGuard);
        Assert.False(handle.IsActive);
    }

    [Fact]
    public async Task StartReadBack_reports_provider_failure_message()
    {
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        var provider = new ControlledTtsProvider(controlResponses: true);
        using var sut = new SpeechFeedbackService(
            settings.Object,
            TestPluginManagerFactory.Create(),
            provider
        );
        var handle = Assert.IsType<IManualReadback>(sut.StartReadBack("read me", "en"), exactMatch: false);
        var call = await provider.NextRequestAsync();

        call.Session.TrySetException(new PluginRequestException(
            "Speech API error 400: Language en is not available.",
            PluginRequestFailureKind.InvalidRequest,
            400));
        await handle.Completion.WaitAsync(s_testGuard);

        Assert.False(handle.IsActive);
        Assert.Equal("Speech API error 400: Language en is not available.", handle.FailureMessage);
    }

    [Fact]
    public async Task StartReadBack_reports_uncanceled_provider_timeout()
    {
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        var provider = new ControlledTtsProvider(controlResponses: true);
        using var sut = new SpeechFeedbackService(
            settings.Object,
            TestPluginManagerFactory.Create(),
            provider
        );
        var handle = Assert.IsType<IManualReadback>(sut.StartReadBack("read me", "en"), exactMatch: false);
        var call = await provider.NextRequestAsync();

        // HttpClient reports its own timeout as a TaskCanceledException nobody requested.
        call.Session.TrySetException(new TaskCanceledException("The request timed out."));
        await handle.Completion.WaitAsync(s_testGuard);

        Assert.Equal("The request timed out.", handle.FailureMessage);
    }

    [Fact]
    public void StartReadBack_rejects_blank_reserved_and_disposed_requests()
    {
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        var provider = new ControlledTtsProvider();
        // Not a using: the test disposes explicitly to check the disposed path.
        var sut = new SpeechFeedbackService(
            settings.Object,
            TestPluginManagerFactory.Create(),
            provider
        );
        try
        {
            Assert.Null(sut.StartReadBack(" ", null));
            using (sut.ReserveStartupFeedback())
            {
                Assert.Null(sut.StartReadBack("reserved", null));
            }
        }
        finally
        {
            sut.Dispose();
        }

        Assert.Null(sut.StartReadBack("disposed", null));
        Assert.Empty(provider.Requests);
    }

    [Fact]
    public void AvailableProviders_includes_system_and_plugin_tts()
    {
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        var plugin = new FakeTtsProvider("cloud", "Cloud Voice", true);
        var manager = TestPluginManagerFactory.Create(ttsProviders: [plugin]);
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            new FakeTtsProvider("linux-system", "Linux system", true)
        );

        var providers = sut.AvailableProviders.Select(provider => provider.Id).ToArray();

        Assert.Equal(["linux-system", "cloud"], providers);
    }

    [Fact]
    public void SelectVoice_passes_default_voice_as_null()
    {
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        var manager = TestPluginManagerFactory.Create();
        var systemProvider = new FakeTtsProvider("linux-system", "Linux system", true);
        using var sut = new SpeechFeedbackService(settings.Object, manager, systemProvider);

        sut.SelectVoice("linux-system", SpeechFeedbackService.DefaultVoiceOptionId);

        Assert.Null(systemProvider.SelectedVoiceId);
    }

    [Fact]
    public void EffectiveProvider_falls_back_to_system_when_selected_plugin_is_not_configured()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackProviderId = "cloud" }
        );
        var plugin = new FakeTtsProvider("cloud", "Cloud Voice", false);
        var manager = TestPluginManagerFactory.Create(ttsProviders: [plugin]);
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            new FakeTtsProvider("linux-system", "Linux system", true)
        );

        Assert.Equal("linux-system", sut.EffectiveProviderId);
    }

    [Fact]
    public async Task SpeakAutomaticTranscription_substitutes_configured_language_when_request_has_none()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings
            {
                Language = "de",
                SpokenFeedbackEnabled = true,
                SpokenFeedbackProviderId = "cloud",
            }
        );
        var plugin = new FakeTtsProvider("cloud", "Cloud Voice", true);
        var manager = TestPluginManagerFactory.Create(ttsProviders: [plugin]);
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            new FakeTtsProvider("linux-system", "Linux system", true)
        );

        sut.SpeakAutomaticTranscription("Hallo Welt");

        await plugin.RequestReceived.Task.WaitAsync(s_testGuard);

        var request = Assert.Single(plugin.Requests);
        Assert.Equal("de", request.Language);
        Assert.Equal(TtsPurpose.Transcription, request.Purpose);
    }

    [Fact]
    public async Task SpeakAutomaticTranscription_keeps_explicit_request_language()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings
            {
                Language = "de",
                SpokenFeedbackEnabled = true,
                SpokenFeedbackProviderId = "cloud",
            }
        );
        var plugin = new FakeTtsProvider("cloud", "Cloud Voice", true);
        var manager = TestPluginManagerFactory.Create(ttsProviders: [plugin]);
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            new FakeTtsProvider("linux-system", "Linux system", true)
        );

        sut.SpeakAutomaticTranscription("Hallo Welt", "fr");

        await plugin.RequestReceived.Task.WaitAsync(s_testGuard);

        var request = Assert.Single(plugin.Requests);
        Assert.Equal("fr", request.Language);
    }

    [Fact]
    public async Task SpeakAutomaticTranscription_skips_configured_language_fallback_when_disabled()
    {
        // Callers that have already resolved the readback language opt out of
        // the configured-language fallback; a null language must stay null.
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings
            {
                Language = "de",
                SpokenFeedbackEnabled = true,
                SpokenFeedbackProviderId = "cloud",
            }
        );
        var plugin = new FakeTtsProvider("cloud", "Cloud Voice", true);
        var manager = TestPluginManagerFactory.Create(ttsProviders: [plugin]);
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            new FakeTtsProvider("linux-system", "Linux system", true)
        );

        sut.SpeakAutomaticTranscription(
            "Hallo Welt",
            language: null,
            useConfiguredLanguageFallback: false
        );

        await plugin.RequestReceived.Task.WaitAsync(s_testGuard);

        var request = Assert.Single(plugin.Requests);
        Assert.Null(request.Language);
        Assert.Equal(TtsPurpose.Transcription, request.Purpose);
    }

    [Fact]
    public async Task Reserve_does_not_run_prior_stop_inline()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var priorSession = new ControlledPlaybackSession(
            completeOnStop: true,
            blockStop: true
        );
        var provider = new ControlledTtsProvider(priorSession);
        var delay = new ControlledDelay();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            delay.WaitAsync
        );
        sut.SpeakAutomaticTranscription("prior playback");
        await priorSession.HandlerAttached.Task.WaitAsync(s_testGuard);

        var reserveTask = Task.Run(sut.ReserveStartupFeedback);
        IStartupFeedbackReservation? reservation = null;
        Task? stop;
        try
        {
            reservation = await reserveTask.WaitAsync(s_testGuard);
            Assert.Equal(0, priorSession.StopCount);

            stop = Task.Run(reservation.StopPriorPlaybackAsync);
            await priorSession.StopCalled.Task.WaitAsync(s_testGuard);

            Assert.True(reserveTask.IsCompletedSuccessfully);
            Assert.False(stop.IsCompleted);
        }
        finally
        {
            priorSession.ReleaseStop();
            reservation ??= await reserveTask.WaitAsync(s_testGuard);
            reservation.Dispose();
        }

        await stop.WaitAsync(s_testGuard);
    }

    [Fact]
    public async Task Prior_stop_returns_at_500ms_while_Stop_is_blocked()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var priorSession = new ControlledPlaybackSession(blockStop: true);
        var provider = new ControlledTtsProvider(priorSession);
        var delay = new ControlledDelay();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            delay.WaitAsync
        );
        sut.SpeakAutomaticTranscription("prior playback");
        await priorSession.HandlerAttached.Task.WaitAsync(s_testGuard);

        var reserveTask = Task.Run(sut.ReserveStartupFeedback);
        IStartupFeedbackReservation? reservation = null;
        try
        {
            reservation = await reserveTask.WaitAsync(s_testGuard);
            var stop = Task.Run(reservation.StopPriorPlaybackAsync);
            await priorSession.StopCalled.Task.WaitAsync(s_testGuard);
            var timeout = await delay.NextRequestAsync();

            Assert.Equal(SpeechFeedbackService.s_stopPlaybackTimeout, timeout.Duration);
            Assert.Equal(1, priorSession.StopCount);
            Assert.False(stop.IsCompleted);

            timeout.Complete();
            await stop.WaitAsync(s_testGuard);
            Assert.False(priorSession.StopReturned.Task.IsCompleted);
        }
        finally
        {
            priorSession.ReleaseStop();
            priorSession.Complete();
            reservation ??= await reserveTask.WaitAsync(s_testGuard);
            reservation.Dispose();
        }
    }

    [Fact]
    public async Task Prior_stop_returns_at_500ms_while_cancellation_callback_is_blocked()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var provider = new ControlledTtsProvider(
            controlResponses: true,
            blockCancellationCallback: true
        );
        var delay = new ControlledDelay();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            delay.WaitAsync
        );
        sut.SpeakAutomaticTranscription("pending playback");
        var pendingCall = await provider.NextRequestAsync();

        var reserveTask = Task.Run(sut.ReserveStartupFeedback);
        IStartupFeedbackReservation? reservation = null;
        try
        {
            reservation = await reserveTask.WaitAsync(s_testGuard);
            var stop = Task.Run(reservation.StopPriorPlaybackAsync);
            await provider.CancellationCallbackEntered.Task.WaitAsync(s_testGuard);
            var timeout = await delay.NextRequestAsync();

            Assert.True(pendingCall.CancellationToken.IsCancellationRequested);
            Assert.Equal(SpeechFeedbackService.s_stopPlaybackTimeout, timeout.Duration);
            Assert.False(stop.IsCompleted);

            timeout.Complete();
            await stop.WaitAsync(s_testGuard);
            Assert.False(provider.CancellationCallbackReturned.Task.IsCompleted);
        }
        finally
        {
            provider.ReleaseCancellationCallback();
            reservation ??= await reserveTask.WaitAsync(s_testGuard);
            reservation.Dispose();
        }

        var lateSession = new ControlledPlaybackSession();
        pendingCall.Return(lateSession);
        await lateSession.StopCalled.Task.WaitAsync(s_testGuard);
        lateSession.Complete();
    }

    [Fact]
    public async Task Prior_stop_still_stops_session_when_cancellation_callback_throws()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var priorSession = new ControlledPlaybackSession(completeOnStop: true);
        var provider = new ControlledTtsProvider(priorSession)
        {
            ThrowFromCancellationCallback = true,
        };
        var delay = new ControlledDelay();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            delay.WaitAsync
        );
        sut.SpeakAutomaticTranscription("prior playback");
        await priorSession.HandlerAttached.Task.WaitAsync(s_testGuard);

        var reservation = sut.ReserveStartupFeedback();
        try
        {
            var stop = Task.Run(reservation.StopPriorPlaybackAsync);

            // The throwing plugin callback must not abort the stop worker before it
            // reaches the session: the prior speech still has to be stopped.
            await priorSession.StopCalled.Task.WaitAsync(s_testGuard);
            await provider.CancellationCallbackReturned.Task.WaitAsync(s_testGuard);
            Assert.Equal(1, priorSession.StopCount);
            await stop.WaitAsync(s_testGuard);
        }
        finally
        {
            reservation.Dispose();
        }
    }

    [Fact]
    public async Task Recording_start_announcement_awaits_session_completion()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var session = new ControlledPlaybackSession();
        var provider = new ControlledTtsProvider(session);
        var delay = new ControlledDelay();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            delay.WaitAsync
        );

        using var reservation = sut.ReserveStartupFeedback();
        var announcement = sut.AnnounceRecordingStartedAsync(
            spokenFeedbackEnabled: true,
            reservation: reservation
        );
        await session.HandlerAttached.Task.WaitAsync(s_testGuard);

        Assert.False(announcement.IsCompleted);
        session.Complete();
        await announcement.WaitAsync(s_testGuard);
        Assert.Single(provider.Requests);
    }

    [Fact]
    public async Task Recording_start_announcement_timeout_stops_session_before_returning()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var session = new ControlledPlaybackSession(completeOnStop: true);
        var provider = new ControlledTtsProvider(session);
        var delay = new ControlledDelay();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            delay.WaitAsync
        );

        using var reservation = sut.ReserveStartupFeedback();
        var announcement = sut.AnnounceRecordingStartedAsync(
            spokenFeedbackEnabled: true,
            reservation: reservation
        );
        await session.HandlerAttached.Task.WaitAsync(s_testGuard);
        var timeout = await delay.NextRequestAsync();

        Assert.Equal(SpeechFeedbackService.s_recordingAnnouncementTimeout, timeout.Duration);
        Assert.Equal(0, session.StopCount);
        timeout.Complete();

        await announcement.WaitAsync(s_testGuard);
        Assert.Equal(1, session.StopCount);
    }

    [Fact]
    public async Task Announcement_cleanup_returns_at_500ms_while_Stop_is_blocked()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var announcementSession = new ControlledPlaybackSession(blockStop: true);
        var newerSession = new ControlledPlaybackSession();
        var provider = new ControlledTtsProvider(announcementSession, newerSession);
        var delay = new ControlledDelay();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            delay.WaitAsync
        );
        var reservation = sut.ReserveStartupFeedback();

        try
        {
            var announcement = sut.AnnounceRecordingStartedAsync(
                spokenFeedbackEnabled: true,
                reservation: reservation
            );
            await announcementSession.HandlerAttached.Task.WaitAsync(s_testGuard);
            var announcementTimeout = await delay.NextRequestAsync();
            Assert.Equal(
                SpeechFeedbackService.s_recordingAnnouncementTimeout,
                announcementTimeout.Duration
            );

            announcementTimeout.Complete();
            await announcementSession.StopCalled.Task.WaitAsync(s_testGuard);
            var cleanupTimeout = await delay.NextRequestAsync();

            Assert.Equal(
                SpeechFeedbackService.s_stopPlaybackTimeout,
                cleanupTimeout.Duration
            );
            Assert.False(announcement.IsCompleted);

            cleanupTimeout.Complete();
            await announcement.WaitAsync(s_testGuard);
            Assert.False(announcementSession.StopReturned.Task.IsCompleted);

            reservation.Dispose();
            sut.ReadBack("newer readback");
            await newerSession.HandlerAttached.Task.WaitAsync(s_testGuard);
            Assert.Equal(2, provider.Requests.Length);
        }
        finally
        {
            announcementSession.ReleaseStop();
            announcementSession.Complete();
            newerSession.Complete();
            reservation.Dispose();
        }
    }

    [Fact]
    public async Task Late_stop_completion_cannot_clear_newer_request()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var olderSession = new ControlledPlaybackSession(
            completeOnStop: true,
            blockStop: true
        );
        var newerSession = new ControlledPlaybackSession();
        var provider = new ControlledTtsProvider(olderSession, newerSession);
        var delay = new ControlledDelay();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            delay.WaitAsync
        );
        sut.SpeakAutomaticTranscription("older playback");
        await olderSession.HandlerAttached.Task.WaitAsync(s_testGuard);

        var reserveTask = Task.Run(sut.ReserveStartupFeedback);
        IStartupFeedbackReservation? reservation = null;
        try
        {
            reservation = await reserveTask.WaitAsync(s_testGuard);
            var stopOlder = Task.Run(reservation.StopPriorPlaybackAsync);
            await olderSession.StopCalled.Task.WaitAsync(s_testGuard);
            var timeout = await delay.NextRequestAsync();
            Assert.Equal(SpeechFeedbackService.s_stopPlaybackTimeout, timeout.Duration);
            timeout.Complete();
            await stopOlder.WaitAsync(s_testGuard);

            reservation.Dispose();
            sut.ReadBack("newer readback");
            await newerSession.HandlerAttached.Task.WaitAsync(s_testGuard);

            olderSession.ReleaseStop();
            await olderSession.StopReturned.Task.WaitAsync(s_testGuard);
            sut.ReadBack("toggle newer readback");
            await newerSession.StopCalled.Task.WaitAsync(s_testGuard);

            Assert.Equal(1, newerSession.StopCount);
            Assert.Equal(2, provider.Requests.Length);
        }
        finally
        {
            olderSession.ReleaseStop();
            olderSession.Complete();
            newerSession.Complete();
            reservation ??= await reserveTask.WaitAsync(s_testGuard);
            reservation.Dispose();
        }
    }

    [Fact]
    public async Task Older_completion_cannot_clear_or_complete_newer_request()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var olderSession = new ControlledPlaybackSession();
        var newerSession = new ControlledPlaybackSession();
        var provider = new ControlledTtsProvider(olderSession, newerSession);
        var delay = new ControlledDelay();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            delay.WaitAsync
        );
        sut.SpeakAutomaticTranscription("older playback");
        await olderSession.HandlerAttached.Task.WaitAsync(s_testGuard);

        using var reservation = sut.ReserveStartupFeedback();
        var stopOlder = reservation.StopPriorPlaybackAsync();
        var newerAnnouncement = sut.AnnounceRecordingStartedAsync(
            spokenFeedbackEnabled: true,
            reservation: reservation
        );
        await newerSession.HandlerAttached.Task.WaitAsync(s_testGuard);
        await olderSession.StopCalled.Task.WaitAsync(s_testGuard);
        Assert.Equal(1, olderSession.StopCount);

        olderSession.Complete();
        await stopOlder.WaitAsync(s_testGuard);
        using var replacementReservation = sut.ReserveStartupFeedback();
        var stopNewer = replacementReservation.StopPriorPlaybackAsync();

        await newerSession.StopCalled.Task.WaitAsync(s_testGuard);
        Assert.Equal(1, newerSession.StopCount);
        Assert.False(newerAnnouncement.IsCompleted);
        newerSession.Complete();
        await Task.WhenAll(newerAnnouncement, stopNewer).WaitAsync(s_testGuard);
    }

    [Fact]
    public async Task Concurrent_starts_serialize_version_allocation_and_publication()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var provider = new ControlledTtsProvider(controlResponses: true);
        var allocations = new ConcurrentQueue<(long Version, bool LockHeld)>();
        var firstAllocationReached = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseFirstAllocation = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            playbackVersionAllocated: (version, lockHeld) =>
            {
                allocations.Enqueue((version, lockHeld));
                if (version != 1)
                {
                    return;
                }

                firstAllocationReached.TrySetResult();
                releaseFirstAllocation.Task.WaitAsync(s_testGuard).GetAwaiter().GetResult();
            }
        );

        var olderStart = Task.Run(() =>
            // ReSharper disable once AccessToDisposedClosure -- Task.WhenAll below awaits completion before sut disposal
            sut.SpeakAutomaticTranscription("older playback")
        );
        await firstAllocationReached.Task.WaitAsync(s_testGuard);

        var newerStartAttempted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var newerStart = Task.Run(() =>
        {
            newerStartAttempted.TrySetResult();
            // ReSharper disable once AccessToDisposedClosure -- Task.WhenAll below awaits completion before sut disposal
            sut.SpeakAutomaticTranscription("newer playback");
        });
        await newerStartAttempted.Task.WaitAsync(s_testGuard);

        releaseFirstAllocation.TrySetResult();
        await Task.WhenAll(olderStart, newerStart).WaitAsync(s_testGuard);

        Assert.Equal([(1, true), (2, true)], allocations.ToArray());

        // Both starts reach the provider synchronously, so every call has arrived. The
        // newer start may supersede the older one before it reaches the provider; it is
        // then dropped instead of cancelled there. Both outcomes are correct.
        var providerCalls = new List<ControlledProviderCall>();
        for (var i = 0; i < provider.Requests.Length; i++)
        {
            providerCalls.Add(await provider.NextRequestAsync());
        }

        var calls = providerCalls.ToDictionary(call => call.Request.Text);
        var newerCall = calls["newer playback"];
        Assert.False(newerCall.CancellationToken.IsCancellationRequested);
        var olderCall = calls.GetValueOrDefault("older playback");
        if (olderCall is not null)
        {
            Assert.True(olderCall.CancellationToken.IsCancellationRequested);
        }

        var newerSession = new ControlledPlaybackSession();
        newerCall.Return(newerSession);
        await newerSession.HandlerAttached.Task.WaitAsync(s_testGuard);

        ControlledPlaybackSession? olderSession = null;
        if (olderCall is not null)
        {
            olderSession = new ControlledPlaybackSession();
            olderCall.Return(olderSession);
            await olderSession.StopCalled.Task.WaitAsync(s_testGuard);
            Assert.Equal(0, olderSession.SubscriberCount);
        }

        Assert.True(newerSession.IsActive);
        Assert.Equal(0, newerSession.StopCount);
        sut.ReadBack("toggle newer playback");
        Assert.Equal(1, newerSession.StopCount);
        Assert.Equal(providerCalls.Count, provider.Requests.Length);

        newerSession.Complete();

        sut.ReadBack("subsequent readback");
        var readBackCall = await provider.NextRequestAsync();
        Assert.Equal("subsequent readback", readBackCall.Request.Text);
        Assert.Equal(TtsPurpose.ManualReadback, readBackCall.Request.Purpose);

        var readBackSession = new ControlledPlaybackSession();
        readBackCall.Return(readBackSession);
        await readBackSession.HandlerAttached.Task.WaitAsync(s_testGuard);

        olderSession?.Complete();
        sut.ReadBack("toggle current readback");

        Assert.Equal(1, readBackSession.StopCount);
        Assert.Equal(providerCalls.Count + 1, provider.Requests.Length);
        readBackSession.Complete();
    }

    [Fact]
    public async Task Recording_timeout_releases_late_cancellation_ignoring_request()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var provider = new ControlledTtsProvider(controlResponses: true);
        var delay = new ControlledDelay();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            delay.WaitAsync
        );

        var reservation = sut.ReserveStartupFeedback();
        var announcement = sut.AnnounceRecordingStartedAsync(
            spokenFeedbackEnabled: true,
            reservation: reservation
        );
        var announcementCall = await provider.NextRequestAsync();
        var announcementTimeout = await delay.NextRequestAsync();

        Assert.Equal(
            SpeechFeedbackService.s_recordingAnnouncementTimeout,
            announcementTimeout.Duration
        );
        announcementTimeout.Complete();

        var cleanupTimeout = await delay.NextRequestAsync();
        Assert.Equal(
            SpeechFeedbackService.s_stopPlaybackTimeout,
            cleanupTimeout.Duration
        );
        Assert.True(announcementCall.CancellationToken.IsCancellationRequested);

        var lateSession = new ControlledPlaybackSession();
        announcementCall.Return(lateSession);
        await lateSession.StopCalled.Task.WaitAsync(s_testGuard);
        Assert.Equal(1, lateSession.StopCount);
        Assert.Equal(0, lateSession.SubscriberCount);

        cleanupTimeout.Complete();
        await announcement.WaitAsync(s_testGuard);
        reservation.Dispose();

        sut.ReadBack("manual readback");
        var readBackCall = await provider.NextRequestAsync();
        Assert.Equal("manual readback", readBackCall.Request.Text);
        Assert.Equal(TtsPurpose.ManualReadback, readBackCall.Request.Purpose);

        var readBackSession = new ControlledPlaybackSession();
        readBackCall.Return(readBackSession);
        await readBackSession.HandlerAttached.Task.WaitAsync(s_testGuard);

        lateSession.Complete();
        readBackSession.Complete();
    }

    [Fact]
    public async Task Recording_timeout_releases_hung_provider_request()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var provider = new ControlledTtsProvider(controlResponses: true);
        var delay = new ControlledDelay();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            delay.WaitAsync
        );

        var reservation = sut.ReserveStartupFeedback();
        var announcement = sut.AnnounceRecordingStartedAsync(
            spokenFeedbackEnabled: true,
            reservation: reservation
        );
        var announcementCall = await provider.NextRequestAsync();
        var announcementTimeout = await delay.NextRequestAsync();

        Assert.Equal(
            SpeechFeedbackService.s_recordingAnnouncementTimeout,
            announcementTimeout.Duration
        );
        announcementTimeout.Complete();

        var cleanupTimeout = await delay.NextRequestAsync();
        Assert.Equal(
            SpeechFeedbackService.s_stopPlaybackTimeout,
            cleanupTimeout.Duration
        );
        Assert.True(announcementCall.CancellationToken.IsCancellationRequested);
        cleanupTimeout.Complete();
        await announcement.WaitAsync(s_testGuard);
        reservation.Dispose();

        Assert.Single(provider.Requests);
        sut.ReadBack("manual readback after hung announcement");
        var readBackCall = await provider.NextRequestAsync();
        Assert.Equal(2, provider.Requests.Length);
        Assert.Equal("manual readback after hung announcement", readBackCall.Request.Text);
        Assert.Equal(TtsPurpose.ManualReadback, readBackCall.Request.Purpose);

        var readBackSession = new ControlledPlaybackSession();
        readBackCall.Return(readBackSession);
        await readBackSession.HandlerAttached.Task.WaitAsync(s_testGuard);
        readBackSession.Complete();
    }

    [Fact]
    public async Task Reservation_cancels_pending_provider_and_waits_only_to_the_stop_bound()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var provider = new ControlledTtsProvider(controlResponses: true);
        var delay = new ControlledDelay();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            delay.WaitAsync
        );
        sut.SpeakAutomaticTranscription("pending readback");
        var pendingCall = await provider.NextRequestAsync();

        using var reservation = sut.ReserveStartupFeedback();
        var stop = reservation.StopPriorPlaybackAsync();
        await provider.CancellationCallbackEntered.Task.WaitAsync(s_testGuard);
        var timeout = await delay.NextRequestAsync();

        Assert.True(pendingCall.CancellationToken.IsCancellationRequested);
        Assert.Equal(SpeechFeedbackService.s_stopPlaybackTimeout, timeout.Duration);
        timeout.Complete();
        await stop.WaitAsync(s_testGuard);

        var lateSession = new ControlledPlaybackSession();
        pendingCall.Return(lateSession);
        await lateSession.StopCalled.Task.WaitAsync(s_testGuard);
        Assert.Equal(1, lateSession.StopCount);
        Assert.Equal(0, lateSession.SubscriberCount);
        lateSession.Complete();
    }

    [Fact]
    public async Task Reservation_blocks_publication_reentered_from_prior_session_stop()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var provider = new ControlledTtsProvider(controlResponses: true);
        var allocations = new ConcurrentQueue<(long Version, bool LockHeld)>();
        SpeechFeedbackService? service = null;
        var priorSession = new ControlledPlaybackSession(
            // ReSharper disable once AccessToModifiedClosure -- deliberate late binding: the session must call back into the service that is constructed below it.
            onStop: () => service!.AnnounceError("reentered during stop")
        );
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            playbackVersionAllocated: (version, lockHeld) =>
                allocations.Enqueue((version, lockHeld))
        );
        service = sut;
        sut.SpeakAutomaticTranscription("prior playback");
        var priorCall = await provider.NextRequestAsync();
        priorCall.Return(priorSession);
        await priorSession.HandlerAttached.Task.WaitAsync(s_testGuard);

        using var reservation = sut.ReserveStartupFeedback();
        var stop = reservation.StopPriorPlaybackAsync();
        await priorSession.StopCalled.Task.WaitAsync(s_testGuard);

        Assert.Equal(1, priorSession.StopCount);
        Assert.Single(provider.Requests);
        Assert.Equal([(1, true)], allocations.ToArray());

        priorSession.Complete();
        await stop.WaitAsync(s_testGuard);
    }

    [Fact]
    public void Ordinary_readback_and_error_are_rejected_without_allocating_while_reserved()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var provider = new ControlledTtsProvider(controlResponses: true);
        var allocations = new ConcurrentQueue<(long Version, bool LockHeld)>();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            playbackVersionAllocated: (version, lockHeld) =>
                allocations.Enqueue((version, lockHeld))
        );
        using var reservation = sut.ReserveStartupFeedback();

        sut.SpeakAutomaticTranscription("late readback");
        sut.AnnounceError("late error");
        sut.ReadBack("late manual readback");

        Assert.Empty(provider.Requests);
        Assert.Empty(allocations);
    }

    [Fact]
    public async Task Only_matching_current_lease_can_bypass_reservation_for_start_cue()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var session = new ControlledPlaybackSession();
        var provider = new ControlledTtsProvider(session);
        var delay = new ControlledDelay();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            delay.WaitAsync
        );
        var reservation = sut.ReserveStartupFeedback();

        var matchingAnnouncement = sut.AnnounceRecordingStartedAsync(
            spokenFeedbackEnabled: true,
            reservation: reservation
        );
        await session.HandlerAttached.Task.WaitAsync(s_testGuard);

        sut.AnnounceError("must not supersede start cue");
        sut.ReadBack("must not stop start cue");
        var foreignAnnouncement = sut.AnnounceRecordingStartedAsync(
            spokenFeedbackEnabled: true,
            reservation: new ForeignStartupFeedbackReservation()
        );

        Assert.True(foreignAnnouncement.IsCompletedSuccessfully);
        Assert.Single(provider.Requests);
        Assert.Equal(0, session.StopCount);

        session.Complete();
        await matchingAnnouncement.WaitAsync(s_testGuard);
        reservation.Dispose();

        var staleAnnouncement = sut.AnnounceRecordingStartedAsync(
            spokenFeedbackEnabled: true,
            reservation: reservation
        );

        Assert.True(staleAnnouncement.IsCompletedSuccessfully);
        Assert.Single(provider.Requests);
    }

    [Fact]
    public async Task Release_does_not_replay_suppressed_speech_and_later_request_plays()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var provider = new FakeTtsProvider("linux-system", "Linux system", true);
        using var sut = new SpeechFeedbackService(settings.Object, manager, provider);
        var reservation = sut.ReserveStartupFeedback();

        sut.AnnounceError("suppressed");
        reservation.Dispose();

        Assert.Empty(provider.Requests);

        sut.AnnounceError("explicit later request");
        await provider.RequestReceived.Task.WaitAsync(s_testGuard);

        var request = Assert.Single(provider.Requests);
        Assert.Contains("explicit later request", request.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dispose_does_not_block_on_a_hanging_plugin_stop()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var session = new ControlledPlaybackSession(blockStop: true);
        var provider = new ControlledTtsProvider(session);
        var sut = new SpeechFeedbackService(settings.Object, manager, provider);
        sut.AnnounceError("playing");

        try
        {
            // The blocking Stop() crosses the plugin trust boundary; Dispose
            // must hand it to the stop worker instead of hanging app shutdown.
            await Task.Run(sut.Dispose).WaitAsync(s_testGuard);
            await session.StopCalled.Task.WaitAsync(s_testGuard);
        }
        finally
        {
            session.ReleaseStop();
        }
    }

    [Fact]
    public async Task Capture_wait_completes_a_prior_request_whose_session_never_completes()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var provider = new ControlledTtsProvider(controlResponses: true);
        using var sut = new SpeechFeedbackService(settings.Object, manager, provider);

        sut.AnnounceError("prior");
        var call = await provider.NextRequestAsync();
        var reservation = sut.ReserveStartupFeedback();

        await reservation.StopPriorPlaybackAsync().WaitAsync(s_testGuard);

        // Completing the detached request lets its CTS dispose once the stop
        // worker finishes — observable as the provider's captured token dying.
        // Without the completion the CTS (and every ct.Register) leaks per toggle.
        var disposed = false;
        for (var attempt = 0; attempt < 100 && !disposed; attempt++)
        {
            try
            {
                _ = call.CancellationToken.WaitHandle;
                await Task.Delay(20);
            }
            catch (ObjectDisposedException)
            {
                disposed = true;
            }
        }

        Assert.True(disposed, "The prior request's CancellationTokenSource was never disposed.");
        reservation.Dispose();
    }

    [Fact]
    public async Task BeginAnnounce_registers_only_and_defers_provider_calls_until_launch()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var firstSession = new ControlledPlaybackSession();
        var secondSession = new ControlledPlaybackSession();
        var provider = new ControlledTtsProvider(firstSession, secondSession);
        using var sut = new SpeechFeedbackService(settings.Object, manager, provider);

        sut.AnnounceError("first");
        await firstSession.HandlerAttached.Task.WaitAsync(s_testGuard);
        Assert.Single(provider.Requests);

        // Begin must not cross the provider trust boundary: no SpeakAsync call
        // and no Stop() of the superseded session — both belong to the launch
        // continuation, which the orchestrator invokes outside its session lock.
        var launch = sut.BeginAnnounceTranscriptionComplete("second");

        Assert.NotNull(launch);
        Assert.Single(provider.Requests);
        Assert.Equal(0, firstSession.StopCount);

        launch();
        await secondSession.HandlerAttached.Task.WaitAsync(s_testGuard);

        Assert.Equal(2, provider.Requests.Length);
        Assert.True(firstSession.StopCount >= 1);
        Assert.Contains("second", provider.Requests[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void BeginAnnounce_is_rejected_without_allocating_while_reserved()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var provider = new ControlledTtsProvider(controlResponses: true);
        var allocations = new ConcurrentQueue<(long Version, bool LockHeld)>();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            playbackVersionAllocated: (version, lockHeld) =>
                allocations.Enqueue((version, lockHeld))
        );
        using var reservation = sut.ReserveStartupFeedback();

        Assert.Null(sut.BeginAnnounceError("late error"));
        Assert.Null(sut.BeginAnnounceTranscriptionComplete("late readback"));
        Assert.Empty(provider.Requests);
        Assert.Empty(allocations);
    }

    [Fact]
    public async Task Begun_but_unlaunched_request_is_captured_and_stopped_by_a_reservation()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var provider = new ControlledTtsProvider(controlResponses: true);
        using var sut = new SpeechFeedbackService(settings.Object, manager, provider);

        // Registration happened, launch has not: this models the orchestrator
        // being preempted between releasing its session lock and launching.
        var launch = sut.BeginAnnounceError("stale");
        Assert.NotNull(launch);

        using var reservation = sut.ReserveStartupFeedback();
        launch();

        // The reservation detached the registered request, so SpeakAsync's
        // acceptance check discards the session instead of letting it own the
        // slot — the late launch cannot speak over the startup lane.
        var call = await provider.NextRequestAsync();
        var session = new ControlledPlaybackSession();
        call.Return(session);
        await session.StopCalled.Task.WaitAsync(s_testGuard);
        Assert.True(session.StopCount >= 1);
    }

    [Fact]
    public async Task Stale_dispose_cannot_release_newer_reservation_and_dispose_is_idempotent()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var provider = new FakeTtsProvider("linux-system", "Linux system", true);
        using var sut = new SpeechFeedbackService(settings.Object, manager, provider);
        var staleReservation = sut.ReserveStartupFeedback();
        var currentReservation = sut.ReserveStartupFeedback();

        staleReservation.Dispose();
        staleReservation.Dispose();
        sut.AnnounceError("still suppressed");

        Assert.Empty(provider.Requests);

        currentReservation.Dispose();
        currentReservation.Dispose();
        sut.AnnounceError("released");
        await provider.RequestReceived.Task.WaitAsync(s_testGuard);

        Assert.Single(provider.Requests);
    }

    [Fact]
    public async Task Concurrent_allocation_and_reservation_are_linearized_by_same_lock()
    {
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { SpokenFeedbackEnabled = true }
        );
        var manager = TestPluginManagerFactory.Create();
        var provider = new ControlledTtsProvider(controlResponses: true);
        var allocations = new ConcurrentQueue<(long Version, bool LockHeld)>();
        var allocationReached = NewSignal();
        var releaseAllocation = NewSignal();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            provider,
            playbackVersionAllocated: (version, lockHeld) =>
            {
                allocations.Enqueue((version, lockHeld));
                allocationReached.TrySetResult();
                releaseAllocation.Task.WaitAsync(s_testGuard).GetAwaiter().GetResult();
            }
        );

        var ordinaryStart = Task.Run(() =>
            // ReSharper disable once AccessToDisposedClosure -- both tasks finish before sut disposal
            sut.SpeakAutomaticTranscription("allocation winner")
        );
        await allocationReached.Task.WaitAsync(s_testGuard);

        var reserveAttempted = NewSignal();
        var reserveTask = Task.Run(() =>
        {
            reserveAttempted.TrySetResult();
            // ReSharper disable once AccessToDisposedClosure -- both tasks finish before sut disposal
            return sut.ReserveStartupFeedback();
        });
        await reserveAttempted.Task.WaitAsync(s_testGuard);

        releaseAllocation.TrySetResult();
        var reservation = await reserveTask.WaitAsync(s_testGuard);
        await ordinaryStart.WaitAsync(s_testGuard);
        var stop = reservation.StopPriorPlaybackAsync();
        await provider.CancellationCallbackEntered.Task.WaitAsync(s_testGuard);

        Assert.Equal([(1, true)], allocations.ToArray());
        var providerCall = await provider.NextRequestAsync();
        Assert.True(providerCall.CancellationToken.IsCancellationRequested);

        sut.AnnounceError("reserved loser");
        Assert.Equal([(1, true)], allocations.ToArray());
        Assert.Single(provider.Requests);

        var lateSession = new ControlledPlaybackSession();
        providerCall.Return(lateSession);
        await lateSession.StopCalled.Task.WaitAsync(s_testGuard);
        reservation.Dispose();
        lateSession.Complete();
        await stop.WaitAsync(s_testGuard);
    }

    [Fact]
    public void Terminal_feedback_is_suppressed_during_reservation_and_released_on_dispose()
    {
        // start.wav's bypass is structural — it never enters TryRunOrdinaryFeedback —
        // and is pinned by the orchestrator helper tests, not simulated here.
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings());
        var manager = TestPluginManagerFactory.Create();
        using var sut = new SpeechFeedbackService(
            settings.Object,
            manager,
            new FakeTtsProvider("linux-system", "Linux system", true)
        );
        var reservation = sut.ReserveStartupFeedback();
        var terminalCount = 0;

        Assert.False(sut.TryRunOrdinaryFeedback(() => terminalCount++));
        Assert.Equal(0, terminalCount);

        reservation.Dispose();
        Assert.True(sut.TryRunOrdinaryFeedback(() => terminalCount++));
        Assert.Equal(1, terminalCount);
    }

    private static TaskCompletionSource NewSignal()
    {
        return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ControlledDelay
    {
        private readonly Queue<DelayRequest> _requests = new();
        private readonly SemaphoreSlim _requestAvailable = new(0);

        public Task WaitAsync(TimeSpan duration)
        {
            var request = new DelayRequest(duration);
            lock (_requests)
            {
                _requests.Enqueue(request);
            }

            _requestAvailable.Release();
            return request.Completion.Task;
        }

        public async Task<DelayRequest> NextRequestAsync()
        {
            await _requestAvailable.WaitAsync().WaitAsync(s_testGuard);
            lock (_requests)
            {
                return _requests.Dequeue();
            }
        }
    }

    private sealed class DelayRequest(TimeSpan duration)
    {
        public TimeSpan Duration { get; } = duration;
        public TaskCompletionSource Completion { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public void Complete()
        {
            Completion.TrySetResult();
        }
    }

    internal sealed class ControlledTtsProvider : ITtsProviderPlugin
    {
        private readonly bool _blockCancellationCallback;
        private readonly bool _controlResponses;
        private readonly TaskCompletionSource _releaseCancellationCallback = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly Lock _sync = new();
        private readonly Queue<ControlledProviderCall> _calls = new();
        private readonly SemaphoreSlim _callAvailable = new(0);
        private readonly List<TtsSpeakRequest> _requests = [];
        private readonly Queue<ITtsPlaybackSession> _sessions;

        public ControlledTtsProvider(params ITtsPlaybackSession[] sessions)
        {
            _sessions = new Queue<ITtsPlaybackSession>(sessions);
        }

        public ControlledTtsProvider(
            bool controlResponses,
            bool blockCancellationCallback = false
        )
        {
            _blockCancellationCallback = blockCancellationCallback;
            _controlResponses = controlResponses;
            _sessions = new Queue<ITtsPlaybackSession>();
        }

        public bool ThrowFromCancellationCallback;

        public string PluginId => "plugin.controlled";
        public string PluginName => "Controlled";
        public string PluginVersion => "1.0.0";
        public string ProviderId => "controlled";
        public string ProviderDisplayName => "Controlled";
        public bool IsConfigured => true;
        public IReadOnlyList<PluginVoiceInfo> AvailableVoices => [];
        public string? SelectedVoiceId => null;
        public TaskCompletionSource CancellationCallbackEntered { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        public TaskCompletionSource CancellationCallbackReturned { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        public TtsSpeakRequest[] Requests
        {
            get
            {
                lock (_sync)
                {
                    return _requests.ToArray();
                }
            }
        }

        public Task ActivateAsync(IPluginHostServices host)
        {
            return Task.CompletedTask;
        }

        public Task DeactivateAsync()
        {
            return Task.CompletedTask;
        }

        public void SelectVoice(string? voiceId) { }

        public Task<ITtsPlaybackSession> SpeakAsync(
            TtsSpeakRequest request,
            CancellationToken ct
        )
        {
            _ = ct.Register(() =>
            {
                CancellationCallbackEntered.TrySetResult();
                try
                {
                    if (ThrowFromCancellationCallback)
                    {
                        throw new InvalidOperationException("Cancellation callback failure.");
                    }

                    if (_blockCancellationCallback)
                    {
                        _releaseCancellationCallback.Task.GetAwaiter().GetResult();
                    }
                }
                finally
                {
                    CancellationCallbackReturned.TrySetResult();
                }
            });

            ControlledProviderCall call;
            ITtsPlaybackSession? session = null;
            lock (_sync)
            {
                _requests.Add(request);
                call = new ControlledProviderCall(request, ct);
                _calls.Enqueue(call);
                if (!_controlResponses)
                {
                    Assert.True(
                        _sessions.TryDequeue(out session),
                        $"No playback session was queued for the SpeakAsync request '{request.Text}'."
                    );
                }
            }

            _callAvailable.Release();
            if (session is not null)
            {
                call.Return(session);
            }

            return call.Session.Task;
        }

        public void ReleaseCancellationCallback()
        {
            _releaseCancellationCallback.TrySetResult();
        }

        public async Task<ControlledProviderCall> NextRequestAsync()
        {
            await _callAvailable.WaitAsync().WaitAsync(s_testGuard);
            lock (_sync)
            {
                return _calls.Dequeue();
            }
        }

        public void Dispose() { }
    }

    internal sealed class ControlledProviderCall(
        TtsSpeakRequest request,
        CancellationToken cancellationToken
    )
    {
        public TtsSpeakRequest Request { get; } = request;
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public TaskCompletionSource<ITtsPlaybackSession> Session { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public void Return(ITtsPlaybackSession session)
        {
            Session.TrySetResult(session);
        }
    }

    internal sealed class ControlledPlaybackSession(
        bool completeOnStop = false,
        Action? onStop = null,
        bool blockStop = false
    )
        : ITtsPlaybackSession
    {
        private readonly TaskCompletionSource _releaseStop = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly Lock _sync = new();
        private EventHandler? _completed;
        private bool _isActive = true;
        private int _stopCount;

        public bool IsActive
        {
            get
            {
                lock (_sync)
                {
                    return _isActive;
                }
            }
        }

        public int StopCount => Volatile.Read(ref _stopCount);
        public int SubscriberCount
        {
            get
            {
                lock (_sync)
                {
                    return _completed?.GetInvocationList().Length ?? 0;
                }
            }
        }
        public TaskCompletionSource HandlerAttached { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        public TaskCompletionSource StopCalled { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        public TaskCompletionSource StopReturned { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public event EventHandler? Completed
        {
            add
            {
                if (value is null)
                {
                    return;
                }

                var alreadyCompleted = false;
                lock (_sync)
                {
                    if (_isActive)
                    {
                        _completed += value;
                    }
                    else
                    {
                        alreadyCompleted = true;
                    }
                }

                HandlerAttached.TrySetResult();
                if (alreadyCompleted)
                {
                    value(this, EventArgs.Empty);
                }
            }
            remove
            {
                lock (_sync)
                {
                    _completed -= value;
                }
            }
        }

        public void Stop()
        {
            Interlocked.Increment(ref _stopCount);
            StopCalled.TrySetResult();
            try
            {
                if (blockStop)
                {
                    _releaseStop.Task.GetAwaiter().GetResult();
                }

                onStop?.Invoke();
                if (completeOnStop)
                {
                    Complete();
                }
            }
            finally
            {
                StopReturned.TrySetResult();
            }
        }

        public void ReleaseStop()
        {
            _releaseStop.TrySetResult();
        }

        public void Complete()
        {
            EventHandler? handlers;
            lock (_sync)
            {
                if (!_isActive)
                {
                    return;
                }

                _isActive = false;
                handlers = _completed;
                _completed = null;
            }

            handlers?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class ForeignStartupFeedbackReservation : IStartupFeedbackReservation
    {
        public Task StopPriorPlaybackAsync()
        {
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }

    private sealed class FakeTtsProvider(string providerId, string displayName, bool configured)
        : ITtsProviderPlugin
    {
        public string PluginId => $"plugin.{providerId}";
        public string PluginName => displayName;
        public string PluginVersion => "1.0.0";
        public string ProviderId => providerId;
        public string ProviderDisplayName => displayName;
        public bool IsConfigured => configured;
        public IReadOnlyList<PluginVoiceInfo> AvailableVoices { get; } = [new("voice", "Voice")];
        public string? SelectedVoiceId { get; private set; }
        public List<TtsSpeakRequest> Requests { get; } = [];
        public TaskCompletionSource RequestReceived { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public Task ActivateAsync(IPluginHostServices host)
        {
            return Task.CompletedTask;
        }

        public Task DeactivateAsync()
        {
            return Task.CompletedTask;
        }

        public void SelectVoice(string? voiceId)
        {
            SelectedVoiceId = voiceId;
        }

        public Task<ITtsPlaybackSession> SpeakAsync(
            TtsSpeakRequest request,
            CancellationToken ct
        )
        {
            Requests.Add(request);
            RequestReceived.TrySetResult();
            return Task.FromResult<ITtsPlaybackSession>(InactiveSession.Instance);
        }

        public void Dispose() { }
    }

    private sealed class InactiveSession : ITtsPlaybackSession
    {
        public static InactiveSession Instance { get; } = new();
        public bool IsActive => false;

        public event EventHandler? Completed
        {
            add { value?.Invoke(this, EventArgs.Empty); }
            remove { }
        }

        public void Stop() { }
    }
}
