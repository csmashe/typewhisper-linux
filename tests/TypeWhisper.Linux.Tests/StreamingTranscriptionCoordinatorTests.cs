using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using TypeWhisper.Linux.Services;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class StreamingTranscriptionCoordinatorTests
{
    [Theory]
    [InlineData("de")]
    [InlineData("DE")]
    [InlineData("German")]
    public async Task DetectedLanguage_IsLatchedFromAgreeingFinalSegments(string secondLanguage)
    {
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };
        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });
        await coord.StartAsync(CancellationToken.None);

        session.RaiseFinal("Hallo", "de");
        session.RaiseFinal("Welt", secondLanguage);
        session.RaisePartial("Hello", "en");
        session.RaiseFinal(" ", "en");

        Assert.Equal("Hallo Welt", await coord.FinalizeAsync(CancellationToken.None));
        Assert.Equal("de", coord.DetectedLanguage);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("TypeWhisper.TranscriptionPrompt/1\n{\"dictionaryTerms\":[\"Washington, D.C.\"]}")]
    public async Task StartAsync_OpensAPromptAwareSessionOnlyWithAPrompt(string? prompt)
    {
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };
        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { }, prompt: prompt);

        await coord.StartAsync(CancellationToken.None);
        session.RaiseFinal("done", "en");

        Assert.Equal("done", await coord.FinalizeAsync(CancellationToken.None));
        Assert.Equal(prompt is null ? [] : [prompt], plugin.PromptedStarts);
    }

    [Theory]
    [InlineData(false, 1)]
    // A preview's final text is never used, so disposal must not wait on the provider's finals.
    [InlineData(true, 0)]
    public async Task DisposeAsync_FinalizesTheSessionOnlyWhenTheStreamIsNotAPreview(
        bool isPreviewOnly,
        int expectedFinalizeCalls)
    {
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };
        var partials = new List<string>();
        var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, text) => partials.Add(text), _ => { },
            isPreviewOnly: isPreviewOnly);
        await coord.StartAsync(CancellationToken.None);
        coord.AcceptAudioFrame(new float[160], 16000);
        session.RaisePartial("live text");

        await coord.DisposeAsync();

        Assert.Equal(isPreviewOnly, coord.IsPreviewOnly);
        Assert.Equal(["live text"], partials);
        Assert.Equal(expectedFinalizeCalls, session.FinalizeCallCount);
        Assert.True(session.Disposed);
        Assert.False(coord.Faulted);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task StartAsync_ConnectionAfterDispose_FinalizesOnlyWhenNotAPreview(
        bool isPreviewOnly,
        int expectedFinalizeCalls)
    {
        var session = new FakeStreamingSession();
        var connect = new TaskCompletionSource<IStreamingSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new FakePlugin { OnStartStreaming = _ => connect.Task };
        var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { },
            isPreviewOnly: isPreviewOnly);
        var start = coord.StartAsync(CancellationToken.None);

        await coord.DisposeAsync();
        connect.SetResult(session);
        await start;

        Assert.Equal(expectedFinalizeCalls, session.FinalizeCallCount);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task DetectedLanguage_IsNullWhenFinalSegmentsDisagree()
    {
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };
        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });
        await coord.StartAsync(CancellationToken.None);

        session.RaiseFinal("Hallo", "de");
        Assert.Equal("de", coord.DetectedLanguage);
        session.RaiseFinal("world", "en");
        session.RaiseFinal("Ende", "de");

        Assert.Equal("Hallo world Ende", await coord.FinalizeAsync(CancellationToken.None));
        Assert.Null(coord.DetectedLanguage);
    }

    [Fact]
    public async Task DetectedLanguage_IsNullWhenAFinalSegmentReportsNoLanguage()
    {
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };
        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });
        await coord.StartAsync(CancellationToken.None);

        session.RaiseFinal("Hallo", "de");
        // Deepgram reports no language for a segment it heard as multilingual, so "de" must not
        // stand for the whole transcript — that would let translation skip the other language.
        session.RaiseFinal("but not this part", null);

        Assert.Equal("Hallo but not this part", await coord.FinalizeAsync(CancellationToken.None));
        Assert.Null(coord.DetectedLanguage);
    }

    [Fact]
    public async Task DetectedLanguage_IgnoresPartialsAndIsNullWithoutLanguage()
    {
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };
        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });
        await coord.StartAsync(CancellationToken.None);

        Assert.Null(coord.DetectedLanguage);
        session.RaisePartial("Hallo", "de");
        session.RaiseFinal("Hallo", null);
        session.RaiseFinal("Welt", " ");

        Assert.Equal("Hallo Welt", await coord.FinalizeAsync(CancellationToken.None));
        Assert.Null(coord.DetectedLanguage);
    }

    [Fact]
    public async Task AcceptAudioFrame_BeforeStartAsync_QueuesInPendingBuffer()
    {
        var session = new FakeStreamingSession();
        var connectTcs = new TaskCompletionSource<IStreamingSession>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new FakePlugin
        {
            OnStartStreaming = _ => connectTcs.Task,
        };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Explicit("en"), [], 1, (_, _) => { }, _ => { });

        var startTask = coord.StartAsync(CancellationToken.None);

        coord.AcceptAudioFrame(MakeMarkedFrame(1), 16000);
        coord.AcceptAudioFrame(MakeMarkedFrame(2), 16000);
        coord.AcceptAudioFrame(MakeMarkedFrame(3), 16000);

        Assert.Empty(session.SentChunks);

        connectTcs.SetResult(session);
        await startTask;

        await WaitForAsync(() => session.SentChunks.Count == 3, TimeSpan.FromSeconds(2));

        Assert.Equal(3, session.SentChunks.Count);
        Assert.Equal(1, ReadMarker(session.SentChunks[0]));
        Assert.Equal(2, ReadMarker(session.SentChunks[1]));
        Assert.Equal(3, ReadMarker(session.SentChunks[2]));
    }

    [Fact]
    public async Task AcceptAudioFrame_AfterStartAsync_TryWritesIntoChannel()
    {
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });

        await coord.StartAsync(CancellationToken.None);

        coord.AcceptAudioFrame(MakeMarkedFrame(10), 16000);
        coord.AcceptAudioFrame(MakeMarkedFrame(11), 16000);

        await WaitForAsync(() => session.SentChunks.Count == 2, TimeSpan.FromSeconds(2));
        Assert.Equal(10, ReadMarker(session.SentChunks[0]));
        Assert.Equal(11, ReadMarker(session.SentChunks[1]));
    }

    [Fact]
    public async Task FinalizeAsync_TwoResampledFrames_SendBatchEquivalentPcm16()
    {
        const int sourceSampleRate = 48000;
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin
        {
            OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session),
        };
        var input = CreateSignal(1024, sourceSampleRate);
        var expectedSamples = AudioRecordingService.ResampleToSampleRate(
            input,
            sourceSampleRate,
            16000
        );
        var expectedPcm16 = ToPcm16(expectedSamples);

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });

        await coord.StartAsync(CancellationToken.None);
        coord.AcceptAudioFrame(input[..512], sourceSampleRate);
        coord.AcceptAudioFrame(input[512..], sourceSampleRate);
        await coord.FinalizeAsync(CancellationToken.None);

        var actualPcm16 = session.SentChunks.SelectMany(static chunk => chunk).ToArray();
        Assert.Equal(expectedPcm16, actualPcm16);
    }

    // Twenty seconds of 512-sample frames at 48 kHz, more than any slow connect or profile match.
    [Fact]
    public async Task AudioQueuedBeforeTheConnect_IsSentCompleteAndInOrder()
    {
        var session = new FakeStreamingSession();
        var connect = new TaskCompletionSource<IStreamingSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new FakePlugin { OnStartStreaming = _ => connect.Task };
        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });
        var startTask = coord.StartAsync(CancellationToken.None);

        for (var i = 0; i < 900; i++)
        {
            coord.AcceptAudioFrame(MakeMarkedFrame(i, 341), 16000);
        }

        connect.SetResult(session);
        await startTask;
        coord.AcceptAudioFrame(MakeMarkedFrame(900, 341), 16000);
        await coord.FinalizeAsync(CancellationToken.None);

        Assert.False(coord.Faulted);
        Assert.Equal(Enumerable.Range(0, 901), session.SentChunks.Select(ReadMarker));
    }

    [Fact]
    public async Task SlowSender_LosesNoAudio()
    {
        var session = new FakeStreamingSession();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnSendAudio = _ => gate.Task;
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };
        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });
        await coord.StartAsync(CancellationToken.None);

        for (var i = 0; i < 200; i++)
        {
            coord.AcceptAudioFrame(MakeMarkedFrame(i, 16), 16000);
        }

        gate.SetResult();
        await coord.FinalizeAsync(CancellationToken.None);

        Assert.Equal(Enumerable.Range(0, 200), session.SentChunks.Select(ReadMarker));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FullQueue_FaultsInsteadOfDroppingAudio(bool connected)
    {
        var session = new FakeStreamingSession();
        session.OnSendAudioWithCancellation = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        var plugin = new FakePlugin
        {
            OnStartStreaming = async ct =>
            {
                if (!connected)
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }

                return session;
            },
        };
        var faults = new List<Exception>();
        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, faults.Add);
        var startTask = coord.StartAsync(CancellationToken.None);
        if (connected)
        {
            await startTask;
        }

        // 200 frames of 8 KB pass the 1 MB cap.
        for (var i = 0; i < 200; i++)
        {
            coord.AcceptAudioFrame(MakeMarkedFrame(i, 4096), 16000);
        }

        Assert.True(coord.Faulted);
        await startTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Single(faults);
        Assert.Equal(0, session.FinalizeCallCount);
        await WaitForAsync(() => session.Disposed == connected, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task WithdrawnBeforeTheConnect_NeverContactsTheService()
    {
        var connects = 0;
        var plugin = new FakePlugin
        {
            OnStartStreaming = _ =>
            {
                connects++;
                return Task.FromResult<IStreamingSession>(new FakeStreamingSession());
            },
        };
        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { }, mayStream: () => false);
        coord.AcceptAudioFrame(MakeMarkedFrame(0), 16000);

        await coord.StartAsync(CancellationToken.None);

        Assert.True(coord.Faulted);
        Assert.Equal(0, connects);
    }

    // The text heard so far belongs to a model that no longer transcribes the dictation, so the
    // stream stays unusable even when the setting changes back.
    [Fact]
    public async Task WithdrawnWhileStreaming_SendsNothingMoreAndStaysFaulted()
    {
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };
        var allowed = true;
        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { },
            // ReSharper disable once AccessToModifiedClosure -- the test withdraws the permission later.
            mayStream: () => Volatile.Read(ref allowed));
        await coord.StartAsync(CancellationToken.None);
        coord.AcceptAudioFrame(MakeMarkedFrame(0), 16000);
        await WaitForAsync(() => session.SentChunks.Count == 1, TimeSpan.FromSeconds(2));

        Volatile.Write(ref allowed, false);
        coord.AcceptAudioFrame(MakeMarkedFrame(1), 16000);
        await WaitForAsync(() => coord.Faulted && session.Disposed, TimeSpan.FromSeconds(2));
        Volatile.Write(ref allowed, true);
        coord.AcceptAudioFrame(MakeMarkedFrame(2), 16000);
        await coord.FinalizeAsync(CancellationToken.None);

        Assert.Equal([0], session.SentChunks.Select(ReadMarker));
        Assert.Equal(0, session.FinalizeCallCount);
        Assert.True(coord.Faulted);
    }

    // Some providers upload their last buffered audio when the session is finalized.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithdrawnAfterTheLastChunk_IsNotFinalized(bool finalize)
    {
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };
        var allowed = true;
        var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { },
            // ReSharper disable once AccessToModifiedClosure -- the test withdraws the permission later.
            mayStream: () => Volatile.Read(ref allowed));
        await coord.StartAsync(CancellationToken.None);
        coord.AcceptAudioFrame(MakeMarkedFrame(0), 16000);
        await WaitForAsync(() => session.SentChunks.Count == 1, TimeSpan.FromSeconds(2));

        Volatile.Write(ref allowed, false);
        if (finalize)
        {
            await coord.FinalizeAsync(CancellationToken.None);
            Assert.True(coord.Faulted);
        }

        await coord.DisposeAsync();
        await WaitForAsync(() => session.Disposed, TimeSpan.FromSeconds(2));

        Assert.Equal(0, session.FinalizeCallCount);
    }

    [Fact]
    public async Task WithdrawnDuringASend_CancelsIt()
    {
        var canceled = false;
        var session = new FakeStreamingSession
        {
            OnSendAudioWithCancellation = async (_, ct) =>
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                finally
                {
                    Volatile.Write(ref canceled, true);
                }
            },
        };
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };
        var allowed = true;
        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { },
            // ReSharper disable once AccessToModifiedClosure -- the test withdraws the permission later.
            mayStream: () => Volatile.Read(ref allowed));
        await coord.StartAsync(CancellationToken.None);
        coord.AcceptAudioFrame(MakeMarkedFrame(0), 16000);
        await WaitForAsync(() => session.SentChunks.Count == 1, TimeSpan.FromSeconds(2));

        Volatile.Write(ref allowed, false);
        coord.AcceptAudioFrame(MakeMarkedFrame(1), 16000);

        await WaitForAsync(() => Volatile.Read(ref canceled) && session.Disposed, TimeSpan.FromSeconds(2));
        Assert.True(coord.Faulted);
        Assert.Equal(0, session.FinalizeCallCount);
    }

    [Fact]
    public async Task WithdrawnDuringTheConnect_DisposesTheLateSessionWithoutFinalizing()
    {
        var session = new FakeStreamingSession();
        var connected = new TaskCompletionSource<IStreamingSession>();
        var plugin = new FakePlugin { OnStartStreaming = _ => connected.Task };
        var allowed = true;
        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { },
            // ReSharper disable once AccessToModifiedClosure -- the test withdraws the permission later.
            mayStream: () => Volatile.Read(ref allowed));
        var start = coord.StartAsync(CancellationToken.None);

        Volatile.Write(ref allowed, false);
        coord.AcceptAudioFrame(MakeMarkedFrame(0), 16000);
        Assert.True(coord.Faulted);
        connected.SetResult(session);
        await start;

        Assert.True(session.Disposed);
        Assert.Empty(session.SentChunks);
        Assert.Equal(0, session.FinalizeCallCount);
    }

    [Fact]
    public async Task Sender_SerializesChunks_A9Regression()
    {
        var session = new FakeStreamingSession();
        // Small per-send delay to maximize concurrency-violation probability.
        session.OnSendAudio = async _ => await Task.Delay(1);
        Exception? observedFault = null;
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, ex => observedFault = ex);

        await coord.StartAsync(CancellationToken.None);

        for (var i = 0; i < 100; i++)
        {
            coord.AcceptAudioFrame(MakeMarkedFrame(i), 16000);
        }

        await coord.FinalizeAsync(CancellationToken.None);

        // The FakeStreamingSession's SemaphoreSlim throws on concurrent entry and the
        // sender catches it as InvalidOperationException → HandleFault. So if A9
        // ever broke, observedFault would be non-null with the A9 message.
        Assert.Null(observedFault);
        Assert.False(coord.Faulted);
        Assert.True(session.SentChunks.Count > 0);
    }

    [Fact]
    public async Task AcceptAudioFrame_DoesNotBlockSender_A10Regression()
    {
        var session = new FakeStreamingSession();
        session.OnSendAudio = async _ => await Task.Delay(200);
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });

        await coord.StartAsync(CancellationToken.None);

        // Warm up to avoid JIT cost in the timed loop.
        coord.AcceptAudioFrame(MakeMarkedFrame(0), 16000);

        var sw = Stopwatch.StartNew();
        for (var i = 1; i <= 10; i++)
        {
            coord.AcceptAudioFrame(MakeMarkedFrame(i), 16000);
        }
        sw.Stop();

        // Writer must not block even while a 200 ms send is in flight.
        // 50 ms upper bound: tolerant to CI noise but well below the 200 ms send.
        Assert.True(sw.ElapsedMilliseconds < 50,
            $"AcceptAudioFrame should not block on sender; took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Fault_OnSendException_CallsOnFault_AndSetsFaultedTrue()
    {
        var session = new FakeStreamingSession();
        session.OnSendAudio = _ => throw new WebSocketException("simulated transport failure");
        var faultTcs = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, ex => faultTcs.TrySetResult(ex));

        await coord.StartAsync(CancellationToken.None);
        coord.AcceptAudioFrame(MakeMarkedFrame(1), 16000);

        var observed = await faultTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsType<WebSocketException>(observed);
        Assert.True(coord.Faulted);
    }

    [Fact]
    public async Task Fault_OnSendException_GenericException_RoutesViaOnFault()
    {
        // Regression: plugin SendAudioAsync implementations can throw arbitrary
        // exception types (HttpRequestException from REST-style streamers,
        // plugin-internal exceptions, etc.). The sender must route ALL non-cancel
        // failures through HandleFault so Phase 4's batch fallback fires.
        var session = new FakeStreamingSession();
        session.OnSendAudio = _ => throw new HttpRequestException("simulated REST failure");
        var faultTcs = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, ex => faultTcs.TrySetResult(ex));

        await coord.StartAsync(CancellationToken.None);
        coord.AcceptAudioFrame(MakeMarkedFrame(1), 16000);

        var observed = await faultTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsType<HttpRequestException>(observed);
        Assert.True(coord.Faulted);
    }

    [Fact]
    public async Task Sender_ProviderCancellationWithLiveToken_RoutesViaOnFault()
    {
        var session = new FakeStreamingSession
        {
            OnSendAudio = _ => throw new OperationCanceledException("provider canceled"),
        };
        var faultTcs = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var plugin = new FakePlugin
        {
            OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session),
        };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, ex => faultTcs.TrySetResult(ex));
        await coord.StartAsync(CancellationToken.None);
        coord.AcceptAudioFrame(MakeMarkedFrame(1), 16000);

        var observed = await faultTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsType<OperationCanceledException>(observed);
        Assert.True(coord.Faulted);
    }

    [Fact]
    public async Task Sender_PrivateTimeout_RoutesViaOnFault()
    {
        var session = new FakeStreamingSession
        {
            OnSendAudio = _ => throw new TimeoutException("provider deadline"),
        };
        var faultTcs = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var plugin = new FakePlugin
        {
            OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session),
        };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, ex => faultTcs.TrySetResult(ex));
        await coord.StartAsync(CancellationToken.None);
        coord.AcceptAudioFrame(MakeMarkedFrame(1), 16000);

        var observed = await faultTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsType<TimeoutException>(observed);
        Assert.True(coord.Faulted);
    }

    [Fact]
    public async Task Sender_DisposeCancellation_DoesNotFault()
    {
        var sendEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var session = new FakeStreamingSession
        {
            OnSendAudioWithCancellation = async (_, ct) =>
            {
                sendEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            },
        };
        var faults = new ConcurrentBag<Exception>();
        var plugin = new FakePlugin
        {
            OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session),
        };
        var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, faults.Add);

        await coord.StartAsync(CancellationToken.None);
        coord.AcceptAudioFrame(MakeMarkedFrame(1), 16000);
        await sendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await coord.DisposeAsync();

        Assert.Empty(faults);
        Assert.False(coord.Faulted);
    }

    [Fact]
    public async Task Sender_DependencyFaultRacingCallerCancellation_CancellationWins()
    {
        using var callerCts = new CancellationTokenSource();
        var session = new FakeStreamingSession
        {
            OnSendAudioWithCancellation = async (_, _) =>
            {
                // ReSharper disable once AccessToDisposedClosure -- the coordinator is declared after
                // callerCts, so it is disposed (stopping the sender) before callerCts goes away.
                await callerCts.CancelAsync();
                await Task.Yield();
                throw new HttpRequestException("provider failed during cancellation");
            },
        };
        var faults = new ConcurrentBag<Exception>();
        var plugin = new FakePlugin
        {
            OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session),
        };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, faults.Add);
        await coord.StartAsync(callerCts.Token);
        coord.AcceptAudioFrame(MakeMarkedFrame(1), 16000);
        // ReSharper disable once MethodSupportsCancellation -- callerCts is cancelled by the send
        // hook, so passing it here would abort the very wait that lets the sender settle.
        await Task.Delay(100);

        Assert.Empty(faults);
        Assert.False(coord.Faulted);
    }

    [Fact]
    public async Task Fault_OnConnectException_PropagatesViaOnFault()
    {
        var faultTcs = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new FakePlugin
        {
            OnStartStreaming = _ => Task.FromException<IStreamingSession>(
                new HttpRequestException("auth failed (simulated)")),
        };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, ex => faultTcs.TrySetResult(ex));

        // StartAsync swallows the connect exception and routes it via onFault.
        await coord.StartAsync(CancellationToken.None);

        var observed = await faultTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsType<HttpRequestException>(observed);
        Assert.True(coord.Faulted);

        // Verify no audio is delivered after fault.
        coord.AcceptAudioFrame(MakeMarkedFrame(1), 16000);
        await Task.Delay(50);
        // No fake session was ever returned, so SentChunks doesn't apply here.
        // Faulted alone guards the path.
    }

    [Fact]
    public async Task FinalizeAsync_RethrowsSessionFinalizeFault_ForOrchestratorFallback()
    {
        // Regression: the coordinator used to swallow exceptions from
        // session.FinalizeAsync, which left DictationOrchestrator unable to
        // detect provider errors that arrive AFTER the last audio chunk is
        // sent (no more SendAudioAsync calls trigger the sender-side fault
        // path). The orchestrator's TeardownStreamingSessionAsync ORs
        // coordinator.Faulted with finalizeThrew — rethrowing here lights
        // finalizeThrew so batch fallback runs.
        var session = new FakeStreamingSession();
        session.OnFinalize = _ => throw new InvalidOperationException("simulated provider error event");
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });

        await coord.StartAsync(CancellationToken.None);
        coord.AcceptAudioFrame(MakeMarkedFrame(1), 16000);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => coord.FinalizeAsync(CancellationToken.None));
        Assert.Contains("faulted during finalize", ex.Message);
        Assert.NotNull(ex.InnerException);
        Assert.Contains("simulated provider error event", ex.InnerException!.Message);
    }

    [Fact]
    public async Task FinalizeAsync_ProviderCancellationWithLiveCaller_IsProviderFault()
    {
        var session = new FakeStreamingSession
        {
            OnFinalize = _ => throw new OperationCanceledException("provider canceled finalize"),
        };
        var plugin = new FakePlugin
        {
            OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session),
        };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });
        await coord.StartAsync(CancellationToken.None);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coord.FinalizeAsync(CancellationToken.None));
        Assert.IsType<OperationCanceledException>(ex.InnerException);
        Assert.Contains("provider canceled finalize", ex.InnerException!.Message);
    }

    [Fact]
    public async Task FinalizeAsync_SenderDrainTimeout_WithEarlierFinal_ThrowsWithoutConcurrentFinalize()
    {
        var session = new FakeStreamingSession();
        var sendEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnSendAudio = async _ =>
        {
            sendEntered.TrySetResult();
            await releaseSend.Task;
        };
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        var coord = new StreamingTranscriptionCoordinator(
            plugin,
            LanguageSelection.Automatic, [],
            1,
            (_, _) => { },
            _ => { },
            finalizeSenderTimeout: TimeSpan.FromMilliseconds(100)
        );

        // ReSharper disable once RedundantAssignment
        // Initializer is required for definite assignment: observed is read at the
        // Assert below (outside the try) but only assigned inside it.
        Exception? observed = null;
        try
        {
            await coord.StartAsync(CancellationToken.None);
            session.RaiseFinal("earlier final");
            coord.AcceptAudioFrame(MakeMarkedFrame(1), 16000);
            await sendEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));

            observed = await Record.ExceptionAsync(
                () => coord.FinalizeAsync(CancellationToken.None));
        }
        finally
        {
            releaseSend.TrySetResult();
            await coord.DisposeAsync();
        }

        var timeout = Assert.IsType<TimeoutException>(observed);
        Assert.Contains("sender-drain deadline", timeout.Message);
        Assert.True(coord.HasFinalText, "The timeout path must reject even a nonempty snapshot.");
        Assert.False(coord.Faulted);
        Assert.Equal(0, session.FinalizeCallCount);
        Assert.False(session.FinalizeObservedDuringSend);
    }

    [Fact]
    public async Task DisposeAsync_StuckSenderAndBlockedDispose_BoundedByDeadline()
    {
        // After FinalizeAsync times out a sender that ignores cancellation, the
        // orchestrator awaits DisposeAsync before the complete-WAV batch fallback.
        // A never-draining sender AND a blocked provider DisposeAsync must still
        // let teardown finish within the deadline. Neither blocked task is
        // released before dispose.
        var session = new FakeStreamingSession();
        var sendEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var neverReleased = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnSendAudio = async _ =>
        {
            sendEntered.TrySetResult();
            await neverReleased.Task;
        };
        session.OnDispose = () => neverReleased.Task;
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        var timeout = TimeSpan.FromMilliseconds(100);
        var coord = new StreamingTranscriptionCoordinator(
            plugin,
            LanguageSelection.Automatic, [],
            1,
            (_, _) => { },
            _ => { },
            finalizeSenderTimeout: timeout,
            finalizeSessionTimeout: timeout
        );

        try
        {
            await coord.StartAsync(CancellationToken.None);
            session.RaiseFinal("earlier final");
            coord.AcceptAudioFrame(MakeMarkedFrame(1), 16000);
            await sendEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));

            _ = await Record.ExceptionAsync(
                () => coord.FinalizeAsync(CancellationToken.None));

            // The stuck sender already set _skipSessionFinalize, so DisposeAsync
            // must neither re-wait the sender for a full deadline nor block on the
            // provider's non-returning DisposeAsync. The bound absorbs one
            // dispose-timeout plus scheduling slack, well under a regression's ~4s.
            var sw = Stopwatch.StartNew();
            await coord.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 1000,
                $"DisposeAsync must be bounded when sender and dispose block; took {sw.ElapsedMilliseconds} ms");
        }
        finally
        {
            neverReleased.TrySetResult();
        }
    }

    [Fact]
    public async Task FinalizeAsync_SenderFaultDuringDrain_UsesExistingFaultSemantics()
    {
        var session = new FakeStreamingSession();
        var sendEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnSendAudio = async _ =>
        {
            sendEntered.TrySetResult();
            await releaseSend.Task;
            throw new HttpRequestException("sender failed while draining");
        };
        var faultTcs = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, ex => faultTcs.TrySetResult(ex));

        await coord.StartAsync(CancellationToken.None);
        session.RaiseFinal("earlier final");
        coord.AcceptAudioFrame(MakeMarkedFrame(1), 16000);
        await sendEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));

        var finalizeTask = coord.FinalizeAsync(CancellationToken.None);
        releaseSend.TrySetResult();

        var text = await finalizeTask;
        var fault = await faultTcs.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal("earlier final", text);
        Assert.IsType<HttpRequestException>(fault);
        Assert.True(coord.Faulted);
    }

    [Fact]
    public async Task FinalizeAsync_SessionFinalizeTimeout_WithEarlierFinal_Throws()
    {
        var session = new FakeStreamingSession();
        var releaseFinalize = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        // Deliberately ignore the token: the coordinator's hard wait must still
        // reject the partial transcript once the session-finalize deadline expires.
        session.OnFinalize = _ => releaseFinalize.Task;
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        var coord = new StreamingTranscriptionCoordinator(
            plugin,
            LanguageSelection.Automatic, [],
            1,
            (_, _) => { },
            _ => { },
            finalizeSessionTimeout: TimeSpan.FromMilliseconds(100)
        );

        // ReSharper disable once RedundantAssignment
        // Initializer is required for definite assignment: observed is read at the
        // Assert below (outside the try) but only assigned inside it.
        Exception? observed = null;
        try
        {
            await coord.StartAsync(CancellationToken.None);
            session.RaiseFinal("earlier final");

            observed = await Record.ExceptionAsync(
                () => coord.FinalizeAsync(CancellationToken.None));
        }
        finally
        {
            releaseFinalize.TrySetResult();
            await coord.DisposeAsync();
        }

        var timeout = Assert.IsType<TimeoutException>(observed);
        Assert.Contains("session-finalize deadline", timeout.Message);
        Assert.True(coord.HasFinalText, "The timeout path must reject even a nonempty snapshot.");
        Assert.False(coord.Faulted);
    }

    [Theory]
    [InlineData(400, true)]
    // A request below the default never shortens it.
    [InlineData(50, false)]
    // A session whose request throws keeps the default.
    [InlineData(-1, false)]
    public async Task FinalizeAsync_SessionRequestedFinalizeTimeout_ExtendsTheDeadline(
        int requestedMs, bool succeeds)
    {
        var inner = new FakeStreamingSession { OnFinalize = ct => Task.Delay(250, ct) };
        var session = new FinalizeTimeoutSession(
            inner,
            requestedMs < 0 ? null : TimeSpan.FromMilliseconds(requestedMs));
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };
        await using var coord = new StreamingTranscriptionCoordinator(
            plugin,
            LanguageSelection.Automatic, [],
            1,
            (_, _) => { },
            _ => { },
            finalizeSessionTimeout: TimeSpan.FromMilliseconds(100)
        );
        await coord.StartAsync(CancellationToken.None);
        inner.RaiseFinal("complete");

        var observed = await Record.ExceptionAsync(() => coord.FinalizeAsync(CancellationToken.None));

        if (succeeds)
            Assert.Null(observed);
        else
            Assert.IsType<TimeoutException>(observed);
    }

    [Fact]
    public async Task FinalizeAsync_SessionFinalizeDeadline_CancellationHonoringPlugin_StillThrows()
    {
        // Race regression: the bundled provider sessions (Soniox, Speechmatics,
        // Gladia, xAI) honor the cancellation token and return NORMALLY the instant
        // the session-finalize deadline cancels them. If the coordinator trusted the
        // WhenAny winner, that normal completion would look like clean success and
        // admit a truncated transcript. The deadline must win regardless.
        var session = new FakeStreamingSession();
        var deadlineReached = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnFinalize = async ct =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                // Swallow like the real provider sessions do: return normally.
            }

            deadlineReached.TrySetResult();
        };
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        var coord = new StreamingTranscriptionCoordinator(
            plugin,
            LanguageSelection.Automatic, [],
            1,
            (_, _) => { },
            _ => { },
            finalizeSessionTimeout: TimeSpan.FromMilliseconds(100)
        );

        // ReSharper disable once RedundantAssignment
        // Initializer is required for definite assignment: observed is read at the
        // Assert below (outside the try) but only assigned inside it.
        Exception? observed = null;
        try
        {
            await coord.StartAsync(CancellationToken.None);
            session.RaiseFinal("earlier final");

            observed = await Record.ExceptionAsync(
                () => coord.FinalizeAsync(CancellationToken.None));
        }
        finally
        {
            await coord.DisposeAsync();
        }

        var timeout = Assert.IsType<TimeoutException>(observed);
        Assert.Contains("session-finalize deadline", timeout.Message);
        Assert.True(coord.HasFinalText, "A deadline-cancelled finalize must not admit the partial snapshot.");
        Assert.False(coord.Faulted);
    }

    [Fact]
    public async Task FinalizeAsync_DrainsChannel_BeforeSessionFinalize()
    {
        var session = new FakeStreamingSession();
        var sentMarks = new List<long>();
        var sendLock = new object();
        session.OnSendAudio = async _ =>
        {
            await Task.Delay(20);
            lock (sendLock) sentMarks.Add(Stopwatch.GetTimestamp());
        };
        long? finalizeMark = null;
        session.OnFinalize = _ =>
        {
            finalizeMark = Stopwatch.GetTimestamp();
            return Task.CompletedTask;
        };

        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });

        await coord.StartAsync(CancellationToken.None);

        for (var i = 0; i < 5; i++)
        {
            coord.AcceptAudioFrame(MakeMarkedFrame(i), 16000);
        }

        await coord.FinalizeAsync(CancellationToken.None);

        Assert.Equal(5, sentMarks.Count);
        Assert.NotNull(finalizeMark);
        Assert.All(sentMarks, m => Assert.True(m < finalizeMark!.Value,
            "session.FinalizeAsync must run AFTER all SendAudioAsync calls"));
    }

    [Fact]
    public async Task FinalizeAsync_PreConnectQueuedAudio_DrainedBeforeSessionFinalize()
    {
        // Regression for the StartAsync publish race: audio queued in the
        // pre-connect pending buffer must be flushed AND sent before
        // session.FinalizeAsync runs. The fix folds the sender-task assignment
        // and the pending-queue flush into the same publishing lock so that no
        // observer (FinalizeAsync, AcceptAudioFrame, Dispose) can see a
        // half-initialized coordinator with pending PCM still in the queue.
        var session = new FakeStreamingSession();
        var sendStamps = new List<long>();
        var sendLock = new object();
        session.OnSendAudio = async _ =>
        {
            await Task.Delay(20);
            lock (sendLock) sendStamps.Add(Stopwatch.GetTimestamp());
        };
        long? finalizeStamp = null;
        session.OnFinalize = _ =>
        {
            finalizeStamp = Stopwatch.GetTimestamp();
            return Task.CompletedTask;
        };

        var connectTcs = new TaskCompletionSource<IStreamingSession>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new FakePlugin { OnStartStreaming = _ => connectTcs.Task };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });

        var startTask = coord.StartAsync(CancellationToken.None);

        // Queue 5 chunks while connect is pending: they land in the pending buffer.
        for (var i = 0; i < 5; i++)
        {
            coord.AcceptAudioFrame(MakeMarkedFrame(i), 16000);
        }

        connectTcs.SetResult(session);
        await startTask;

        await coord.FinalizeAsync(CancellationToken.None);

        Assert.Equal(5, sendStamps.Count);
        Assert.NotNull(finalizeStamp);
        Assert.All(sendStamps, m => Assert.True(m < finalizeStamp!.Value,
            "Pending-queued audio must be sent before session.FinalizeAsync runs."));
    }

    [Fact]
    public async Task FinalizeAsync_ReturnsJoinedIsFinalSegments()
    {
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });

        await coord.StartAsync(CancellationToken.None);

        session.RaiseFinal("hello");
        session.RaiseFinal("world");

        var result = await coord.FinalizeAsync(CancellationToken.None);
        Assert.Equal("hello world", result);
        Assert.False(coord.Faulted);
    }

    [Theory]
    [InlineData(true, "First line\nsecond line, then more. 你好，世界！")]
    // Speaker labels: each segment is a speaker's turn.
    [InlineData(false, "First line\nsecond line\n, then more.\n你好，\n世界！")]
    public async Task FinalizeAsync_StartsANewLinePerSegmentOnlyForEnginesThatLabelSpeakers(
        bool supportsHostSplitting,
        string expected)
    {
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin
        {
            OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session),
            SupportsHostSplitting = supportsHostSplitting,
        };
        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });
        await coord.StartAsync(CancellationToken.None);

        session.RaiseFinal("First line\nsecond line ");
        session.RaiseFinal("");
        session.RaiseFinal(" \n");
        session.RaiseFinal("\n, then more.");
        session.RaiseFinal("你好，");
        session.RaiseFinal("世界！");

        Assert.Equal(expected, await coord.FinalizeAsync(CancellationToken.None));
    }

    [Fact]
    public async Task FinalizeAsync_GraceWindow_WaitsForLateTrailingFinal()
    {
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });

        await coord.StartAsync(CancellationToken.None);

        // ReSharper disable once AccessToDisposedClosure — finalizeTask is awaited
        // below (before this method's await-using disposes coord); the WaitAsync
        // timeout is only a deadlock guard.
        var finalizeTask = Task.Run(() => coord.FinalizeAsync(CancellationToken.None));

        // Give FinalizeAsync ~150 ms to reach the grace window.
        await Task.Delay(150);
        session.RaiseFinal("late");

        var result = await finalizeTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Contains("late", result);
    }

    [Fact]
    public async Task FinalizeAsync_GraceWindow_DebouncesMultipleLateFinals()
    {
        // Regression: a provider can flush more than one final segment at EOF
        // (Deepgram, AssemblyAI, Soniox all do this for multi-utterance audio).
        // The first late final must NOT short-circuit the grace window; finals
        // arriving within the quiet-period debounce must all be appended before
        // FinalizeAsync returns.
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });

        await coord.StartAsync(CancellationToken.None);

        // ReSharper disable once AccessToDisposedClosure — finalizeTask is awaited
        // below (before this method's await-using disposes coord); the WaitAsync
        // timeout is only a deadlock guard.
        var finalizeTask = Task.Run(() => coord.FinalizeAsync(CancellationToken.None));

        // Give FinalizeAsync time to reach its grace-window debounce loop.
        await Task.Delay(50);

        // Provider flushes two finals ~80 ms apart — within the quiet period,
        // so the second must reset the debounce and land in the result.
        session.RaiseFinal("hello");
        await Task.Delay(80);
        session.RaiseFinal("world");

        var result = await finalizeTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("hello world", result);
    }

    [Fact]
    public async Task FinalizeAsync_GraceWindow_TimesOutAt500ms()
    {
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });

        await coord.StartAsync(CancellationToken.None);

        var sw = Stopwatch.StartNew();
        var result = await coord.FinalizeAsync(CancellationToken.None);
        sw.Stop();

        Assert.Equal(string.Empty, result);
        Assert.True(sw.ElapsedMilliseconds < 1500,
            $"FinalizeAsync grace window must time out near 500 ms, took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task FinalizeAsync_CallerCancellationDuringSessionFinalize_ReturnsSnapshotWithoutFault()
    {
        // Regression: caller-supplied ct must collapse each phase's wait — sender
        // drain, session.FinalizeAsync, and the grace window — instead of forcing
        // the caller to block for the full timeout sum (up to ~4.5s) when an
        // aborted shutdown needs to tear down quickly.
        var session = new FakeStreamingSession();
        // session.FinalizeAsync honors ct: blocks until ct fires.
        var finalizeCalls = 0;
        session.OnFinalize = ct => Interlocked.Increment(ref finalizeCalls) == 1
            ? Task.Delay(Timeout.Infinite, ct)
            : Task.CompletedTask;
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });

        await coord.StartAsync(CancellationToken.None);
        session.RaiseFinal("earlier final");

        using var cts = new CancellationTokenSource();
        cts.CancelAfter(100);

        var sw = Stopwatch.StartNew();
        var result = await coord.FinalizeAsync(cts.Token);
        sw.Stop();

        // Without ct propagation this would block ~2s (sessionTimeout) + 500ms grace.
        Assert.True(sw.ElapsedMilliseconds < 1000,
            $"FinalizeAsync should honor caller's cancellation; took {sw.ElapsedMilliseconds} ms");
        Assert.Equal("earlier final", result);
        Assert.False(coord.Faulted);
    }

    [Fact]
    public async Task Dispose_BeforeStartAsync_DoesNotThrow()
    {
        var plugin = new FakePlugin();
        var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });

        await coord.DisposeAsync();
        // Second dispose should also be safe.
        await coord.DisposeAsync();
    }

    [Fact]
    public async Task Dispose_AfterFault_DoesNotThrow()
    {
        var plugin = new FakePlugin
        {
            OnStartStreaming = _ => Task.FromException<IStreamingSession>(
                new HttpRequestException("simulated")),
        };
        var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });

        await coord.StartAsync(CancellationToken.None);
        Assert.True(coord.Faulted);

        await coord.DisposeAsync();
    }

    [Fact]
    public async Task FinalizeAsync_WhileConnectPending_DisposesLateArrivingSession()
    {
        // Regression: FinalizeAsync runs while StartAsync is still awaiting the
        // plugin's connect. The plugin ignores cancellation and resolves anyway.
        // The coordinator must NOT publish that late session — FinalizeAsync
        // already returned, so a published session would silently keep running
        // and accept audio with no one to receive the transcript or finalize it.
        var session = new FakeStreamingSession();
        var connectTcs = new TaskCompletionSource<IStreamingSession>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new FakePlugin { OnStartStreaming = _ => connectTcs.Task };

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });

        var startTask = coord.StartAsync(CancellationToken.None);

        // Queue audio while connect is pending — it lands in the pending buffer.
        coord.AcceptAudioFrame(MakeMarkedFrame(1), 16000);

        // Finalize before connect resolves.
        var finalizeResult = await coord.FinalizeAsync(CancellationToken.None);

        // Now the plugin's connect resolves with a real session.
        connectTcs.SetResult(session);

        await startTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(string.Empty, finalizeResult);
        Assert.True(session.Disposed,
            "Late-arriving session must be disposed when FinalizeAsync already returned.");
        Assert.Empty(session.SentChunks);
    }

    [Fact]
    public async Task Dispose_WhileConnectPending_PluginHonorsCancellation_DoesNotFault()
    {
        // Regression: a well-behaved plugin that observes the cancellation token
        // from StartStreamingAsync throws OperationCanceledException when Dispose
        // cancels _cts mid-handshake. That must be treated as normal teardown,
        // NOT routed through HandleFault — otherwise Phase 4 would interpret the
        // dispose-cancel as a streaming transport failure and trigger spurious
        // batch fallback.
        var faultCalled = false;
        var plugin = new FakePlugin
        {
            OnStartStreaming = ct => Task.Run<IStreamingSession>(async () =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException("unreachable");
            }, ct),
        };

        var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => faultCalled = true);

        var startTask = coord.StartAsync(CancellationToken.None);

        // Give the plugin a moment to enter its cancellable wait, then dispose.
        await Task.Delay(50);
        await coord.DisposeAsync();

        await startTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(faultCalled, "Cancellation during connect must not be reported as a fault.");
        Assert.False(coord.Faulted, "Cancellation during connect must not set Faulted.");
    }

    [Fact]
    public async Task Dispose_WhileConnectPending_DisposesLateArrivingSession()
    {
        // Regression: DisposeAsync runs while StartAsync is still awaiting the
        // plugin's connect. The plugin then ignores cancellation and resolves
        // anyway. The coordinator must NOT publish that late session, and must
        // dispose it locally — otherwise the WebSocket/session leaks because
        // DisposeAsync already snapshotted nulls and won't come back for it.
        var session = new FakeStreamingSession();
        var connectTcs = new TaskCompletionSource<IStreamingSession>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new FakePlugin
        {
            // Deliberately ignore cancellation — simulate a misbehaving plugin
            // or a native WebSocket that resolves just before honoring cancel.
            OnStartStreaming = _ => connectTcs.Task,
        };

        var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });

        var startTask = coord.StartAsync(CancellationToken.None);

        // Dispose before connect resolves.
        await coord.DisposeAsync();

        // Now the plugin's connect resolves with a real session (cancellation ignored).
        connectTcs.SetResult(session);

        // StartAsync's continuation runs on the thread pool; it must observe
        // _disposed and tear the late session down rather than publish it.
        await startTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(session.Disposed,
            "Late-arriving session must be disposed when coordinator was already disposed.");
    }

    [Fact]
    public async Task Dispose_DuringFinalize_DoesNotThrow()
    {
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };

        var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1, (_, _) => { }, _ => { });

        await coord.StartAsync(CancellationToken.None);

        coord.AcceptAudioFrame(MakeMarkedFrame(1), 16000);

        var finalizeTask = Task.Run(() => coord.FinalizeAsync(CancellationToken.None));
        await Task.Delay(50);
        await coord.DisposeAsync();

        // FinalizeAsync should complete without throwing observable to the caller.
        var result = await finalizeTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.NotNull(result);
    }

    [Fact]
    public async Task OnPartial_FiresWithCorrectSessionVersion()
    {
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };
        (int Version, string Text)? observed = null;

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 42, (v, t) => observed = (v, t), _ => { });

        await coord.StartAsync(CancellationToken.None);
        session.RaisePartial("ping");

        await WaitForAsync(() => observed is not null, TimeSpan.FromSeconds(1));

        Assert.NotNull(observed);
        Assert.Equal(42, observed!.Value.Version);
        Assert.Equal("ping", observed.Value.Text);
    }

    [Fact]
    public async Task OnPartial_CallbackThrow_DoesNotCrashSession()
    {
        var session = new FakeStreamingSession();
        var plugin = new FakePlugin { OnStartStreaming = _ => Task.FromResult<IStreamingSession>(session) };
        var partialCount = 0;

        await using var coord = new StreamingTranscriptionCoordinator(
            plugin, LanguageSelection.Automatic, [], 1,
            (_, _) =>
            {
                Interlocked.Increment(ref partialCount);
                throw new InvalidOperationException("callback intentionally throws");
            },
            _ => Assert.Fail("Callback-throw must not propagate as a fault"));

        await coord.StartAsync(CancellationToken.None);

        session.RaisePartial("one");
        session.RaisePartial("two");
        session.RaisePartial("three");

        await WaitForAsync(() => partialCount == 3, TimeSpan.FromSeconds(1));

        Assert.Equal(3, partialCount);
        Assert.False(coord.Faulted);
    }

    // ---- helpers ----

    private static float[] MakeMarkedFrame(int marker, int sampleCount = 32)
    {
        var arr = new float[sampleCount];
        // Encode marker in first sample so we can recover it from the PCM16 output.
        // (marker + 1)/1000 stays well within [-1, 1] for marker up to ~900 and
        // round-trips through ToPcm16 to within ±1.
        arr[0] = (marker + 1) / 1000f;
        return arr;
    }

    private static int ReadMarker(byte[] chunk)
    {
        var lo = chunk[0];
        var hi = chunk[1];
        var s = (short)(lo | (hi << 8));
        return (int)Math.Round(s / 32767f * 1000f) - 1;
    }

    private static float[] CreateSignal(int sampleCount, int sampleRate)
    {
        var samples = new float[sampleCount];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(
                0.55 * Math.Sin(2 * Math.PI * 997 * i / sampleRate)
                + 0.25 * Math.Sin(2 * Math.PI * 5107 * i / sampleRate)
                + 0.0001 * (i % 29)
            );
        }

        return samples;
    }

    private static byte[] ToPcm16(float[] samples)
    {
        var pcm16 = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            var sample = AudioRecordingService.ToPcm16(samples[i]);
            pcm16[i * 2] = (byte)(sample & 0xFF);
            pcm16[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
        }

        return pcm16;
    }

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        if (!condition())
        {
            throw new TimeoutException($"Condition not met within {timeout.TotalMilliseconds} ms");
        }
    }

    // ---- test doubles ----

    private sealed class FakeStreamingSession : IStreamingSession
    {
        public event Action<StreamingTranscriptEvent>? TranscriptReceived;
        public readonly List<byte[]> SentChunks = [];
        private readonly SemaphoreSlim _sendConcurrencyGuard = new(1, 1);
        public Func<byte[], Task>? OnSendAudio;
        public Func<byte[], CancellationToken, Task>? OnSendAudioWithCancellation;
        public Func<CancellationToken, Task>? OnFinalize;
        public Func<Task>? OnDispose;
        public bool Disposed;
        private int _finalizeCallCount;
        private int _finalizeObservedDuringSend;
        private int _sendInFlight;

        public int FinalizeCallCount => Volatile.Read(ref _finalizeCallCount);
        public bool FinalizeObservedDuringSend =>
            Volatile.Read(ref _finalizeObservedDuringSend) == 1;

        public async Task SendAudioAsync(ReadOnlyMemory<byte> pcm16, CancellationToken ct)
        {
            // A9 regression: any concurrent caller throws.
            if (!await _sendConcurrencyGuard.WaitAsync(0, ct))
            {
                throw new InvalidOperationException("Concurrent SendAudioAsync (A9 violation)");
            }
            try
            {
                Interlocked.Increment(ref _sendInFlight);
                var copy = pcm16.ToArray();
                lock (SentChunks) SentChunks.Add(copy);
                if (OnSendAudioWithCancellation is not null)
                {
                    await OnSendAudioWithCancellation(copy, ct);
                }
                if (OnSendAudio is not null) await OnSendAudio(copy);
            }
            finally
            {
                Interlocked.Decrement(ref _sendInFlight);
                _sendConcurrencyGuard.Release();
            }
        }

        public Task FinalizeAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _finalizeCallCount);
            if (Volatile.Read(ref _sendInFlight) > 0)
            {
                Volatile.Write(ref _finalizeObservedDuringSend, 1);
            }

            return OnFinalize?.Invoke(ct) ?? Task.CompletedTask;
        }

        public void RaisePartial(string text) => RaisePartial(text, null);

        public void RaisePartial(string text, string? language) =>
            TranscriptReceived?.Invoke(new StreamingTranscriptEvent(text, false) { DetectedLanguage = language });

        public void RaiseFinal(string text) => RaiseFinal(text, null);

        public void RaiseFinal(string text, string? language) =>
            TranscriptReceived?.Invoke(new StreamingTranscriptEvent(text, true) { DetectedLanguage = language });

        public async ValueTask DisposeAsync()
        {
            Disposed = true;
            if (OnDispose is not null) await OnDispose();
        }
    }

    private sealed class FinalizeTimeoutSession(FakeStreamingSession inner, TimeSpan? requested)
        : IStreamingSession, IStreamingSessionFinalizeTimeout
    {
        public TimeSpan FinalizeTimeout =>
            requested ?? throw new InvalidOperationException("No finalize timeout.");

        public event Action<StreamingTranscriptEvent>? TranscriptReceived
        {
            add => inner.TranscriptReceived += value;
            remove => inner.TranscriptReceived -= value;
        }

        public Task SendAudioAsync(ReadOnlyMemory<byte> pcm16, CancellationToken ct) =>
            inner.SendAudioAsync(pcm16, ct);

        public Task FinalizeAsync(CancellationToken ct) => inner.FinalizeAsync(ct);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class FakePlugin : ITranscriptionEnginePlugin
    {
        public Func<CancellationToken, Task<IStreamingSession>>? OnStartStreaming;

        public string PluginId => "com.test.fake.streaming";
        public string PluginName => "Fake Streaming";
        public string PluginVersion => "1.0.0";
        public string ProviderId => "fake-stream";
        public string ProviderDisplayName => "Fake Streaming";
        public bool IsConfigured => true;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels => [];
        public string? SelectedModelId => null;
        public bool SupportsTranslation => false;
        public bool SupportsStreaming => true;
        public bool SupportsHostSplitting { get; init; } = true;

        public Task ActivateAsync(IPluginHostServices host) => Task.CompletedTask;
        public Task DeactivateAsync() => Task.CompletedTask;
        public void SelectModel(string modelId) { }
        public void Dispose() { }

        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio,
            string? language,
            bool translate,
            string? prompt,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct) =>
            (OnStartStreaming ?? throw new NotSupportedException())(ct);

        public Task<IStreamingSession> StartStreamingWithLanguageHintsAndPromptAsync(
            IReadOnlyList<string> languageHints, string? prompt, CancellationToken ct)
        {
            PromptedStarts.Add(prompt);
            return StartStreamingAsync(null, ct);
        }

        public List<string?> PromptedStarts { get; } = [];
    }
}
