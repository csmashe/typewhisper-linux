using System.IO.Pipelines;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading.Channels;
using TypeWhisper.Linux.Services;
using TypeWhisper.Plugin.Claude;
using TypeWhisper.Plugin.OpenAiCompatible;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>
///     A service that goes silent with the connection open. The clock only moves when a test moves it,
///     so the real limits apply and machine load does not matter.
/// </summary>
public sealed class SilentSseStreamTests
{
    private const string ClaudeStop = "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";
    private const string Thinking =
        "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"hm\"}}\n\n";
    private const string EmptyDelta =
        "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"\"}}\n\n";
    private const string Ping = "event: ping\ndata: {\"type\":\"ping\"}\n\n";
    private const string Comment = ": keep-alive\n\n";

    private static readonly TimeSpan s_firstText = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan s_betweenEvents = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan s_afterFinal = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_withoutRealEvent = TimeSpan.FromMinutes(10);

    [Fact]
    public async Task SilenceBeforeAnyText_TimesOut()
    {
        using var service = new Service();
        await using var answer = service.AskClaude();

        var next = MoveNext(answer);
        Assert.Equal(s_firstText, await service.Clock.NextWaitAsync());
        service.Clock.Advance(s_firstText);

        await AssertTimedOutAsync(next);
    }

    [Fact]
    public async Task SilenceAfterSomeText_TimesOutSooner()
    {
        using var service = new Service();
        await using var answer = service.AskClaude();
        await service.SendAsync(ClaudeText("partial"));
        Assert.True(await MoveNext(answer));

        var next = MoveNext(answer);
        Assert.Equal(s_betweenEvents, await service.Clock.NextWaitAsync());
        service.Clock.Advance(s_betweenEvents);

        await AssertTimedOutAsync(next);
    }

    [Theory]
    [InlineData(Ping, false)]
    [InlineData(Ping, true)]
    [InlineData(Comment, false)]
    [InlineData(Comment, true)]
    public async Task PingsAndComments_ExtendTheWaitUntilTheAnswer(string keepAlive, bool afterText)
    {
        using var service = new Service();
        await using var answer = service.AskClaude();
        var limit = await StartAsync(service, answer, afterText);
        var next = MoveNext(answer);
        for (var i = 0; i < 9; i++)
        {
            Assert.Equal(limit, await service.Clock.NextWaitAsync());
            service.Clock.Advance(TimeSpan.FromSeconds(50));
            await service.SendAsync(keepAlive);
        }

        await service.SendAsync(ClaudeText("done"));

        Assert.True(await next);
        Assert.Equal("done", answer.Current);
    }

    [Theory]
    [InlineData(Ping, false)]
    [InlineData(Ping, true)]
    [InlineData(Comment, false)]
    [InlineData(Comment, true)]
    public async Task SilenceAfterKeepAlives_TimesOut(string keepAlive, bool afterText)
    {
        using var service = new Service();
        await using var answer = service.AskClaude();
        var limit = await StartAsync(service, answer, afterText);
        var next = MoveNext(answer);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(limit, await service.Clock.NextWaitAsync());
            service.Clock.Advance(TimeSpan.FromSeconds(50));
            await service.SendAsync(keepAlive);
        }

        Assert.Equal(limit, await service.Clock.NextWaitAsync());
        service.Clock.Advance(limit);

        await AssertTimedOutAsync(next);
    }

    [Theory]
    [InlineData(Ping, false)]
    [InlineData(Ping, true)]
    [InlineData(Comment, false)]
    [InlineData(Comment, true)]
    public async Task KeepAlivesForever_TimeOutTenMinutesAfterTheLastEvent(string keepAlive, bool afterText)
    {
        using var service = new Service();
        await using var answer = service.AskClaude();
        var limit = await StartAsync(service, answer, afterText);
        var next = MoveNext(answer);
        var remaining = s_withoutRealEvent;
        while (remaining > TimeSpan.FromSeconds(50))
        {
            Assert.Equal(remaining < limit ? remaining : limit, await service.Clock.NextWaitAsync());
            service.Clock.Advance(TimeSpan.FromSeconds(50));
            remaining -= TimeSpan.FromSeconds(50);
            await service.SendAsync(keepAlive);
        }

        Assert.Equal(remaining, await service.Clock.NextWaitAsync());
        service.Clock.Advance(remaining);

        await AssertTimedOutAsync(next);
    }

    [Fact]
    public async Task ThinkingAndPingsThatArriveExactlyAtTheLimit_KeepTheRequestAlive()
    {
        using var service = new Service();
        await using var answer = service.AskClaude();
        var next = MoveNext(answer);
        for (var i = 0; i < 12; i++)
        {
            Assert.Equal(s_firstText, await service.Clock.NextWaitAsync());
            service.Clock.AdvanceBeforeTimerFires(s_firstText);
            await service.SendAsync(i % 2 == 0 ? Ping : Thinking);
        }

        await service.SendAsync(ClaudeText("done"));

        Assert.True(await next);
        Assert.Equal("done", answer.Current);
    }

    [Theory]
    [InlineData(Thinking)]
    [InlineData(EmptyDelta)]
    public async Task ThinkingAndEmptyDeltas_KeepTheRequestAlive(string frame)
    {
        using var service = new Service();
        await using var answer = service.AskClaude();
        var next = MoveNext(answer);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(s_firstText, await service.Clock.NextWaitAsync());
            service.Clock.Advance(TimeSpan.FromSeconds(100));
            await service.SendAsync(frame);
        }

        await service.SendAsync(ClaudeText("done"));

        Assert.True(await next);
        Assert.Equal("done", answer.Current);
    }

    [Fact]
    public async Task SteadyAnswerLongerThanTheLimits_Completes()
    {
        using var service = new Service();
        await using var answer = service.AskClaude();
        await service.SendAsync(ClaudeText("0"));
        Assert.True(await MoveNext(answer));
        for (var i = 1; i <= 10; i++)
        {
            var next = MoveNext(answer);
            Assert.Equal(s_betweenEvents, await service.Clock.NextWaitAsync());
            service.Clock.Advance(TimeSpan.FromSeconds(50));
            await service.SendAsync(ClaudeText($"{i}"));
            Assert.True(await next);
            Assert.Equal($"{i}", answer.Current);
        }

        await service.SendAsync(ClaudeStop);
        service.CloseConnection();

        Assert.False(await MoveNext(answer));
    }

    [Fact]
    public async Task SlowConsumer_IsNotCountedAsSilence()
    {
        using var service = new Service();
        await using var answer = service.AskClaude();
        await service.SendAsync(ClaudeText("one"));
        Assert.True(await MoveNext(answer));
        service.Clock.Advance(TimeSpan.FromMinutes(10));

        var next = MoveNext(answer);
        Assert.Equal(s_betweenEvents, await service.Clock.NextWaitAsync());
        await service.SendAsync(ClaudeText("two"));

        Assert.True(await next);
        Assert.Equal("two", answer.Current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinishedAnswerOnAnOpenConnection_Completes(bool pingAfterwards)
    {
        using var service = new Service();
        await using var answer = service.AskClaude();
        await service.SendAsync(ClaudeText("whole answer") + ClaudeStop + (pingAfterwards ? Ping : ""));
        Assert.True(await MoveNext(answer));
        Assert.Equal("whole answer", answer.Current);

        var next = MoveNext(answer);
        Assert.Equal(s_afterFinal, await service.Clock.NextWaitAsync());
        service.Clock.Advance(s_afterFinal);

        Assert.False(await next);
    }

    [Theory]
    [InlineData(Ping)]
    [InlineData(Comment)]
    public async Task KeepAlivesAfterTheFinalEvent_DoNotDelayCompletion(string keepAlive)
    {
        using var service = new Service();
        await using var answer = service.AskClaude();
        await service.SendAsync(ClaudeText("whole answer") + ClaudeStop);
        Assert.True(await MoveNext(answer));

        var next = MoveNext(answer);
        Assert.Equal(s_afterFinal, await service.Clock.NextWaitAsync());
        service.Clock.Advance(TimeSpan.FromSeconds(1.5));
        await service.SendAsync(keepAlive);
        Assert.Equal(TimeSpan.FromSeconds(0.5), await service.Clock.NextWaitAsync());
        service.Clock.Advance(TimeSpan.FromSeconds(0.5));

        Assert.False(await next);
    }

    [Fact]
    public async Task TimerCallbackThatRunsLate_DoesNotCancelTheNextWait()
    {
        using var service = new Service();
        await using var answer = service.AskClaude();
        var next = MoveNext(answer);
        await service.Clock.NextWaitAsync();
        var lateTimer = service.Clock.Timer!;
        await service.SendAsync(ClaudeText("one"));
        Assert.True(await next);

        next = MoveNext(answer);
        await service.Clock.NextWaitAsync();
        lateTimer.Fire();
        await service.SendAsync(ClaudeText("two"));

        Assert.True(await next);
        Assert.Equal("two", answer.Current);
    }

    [Fact]
    public async Task InlineReasoning_KeepsTheLongerLimitUntilVisibleText()
    {
        using var service = new Service();
        await using var answer = service.StreamChat(CancellationToken.None).GetAsyncEnumerator();
        var next = MoveNext(answer);
        await service.Clock.NextWaitAsync();
        await service.SendAsync(ChatText("<think>hm"));
        Assert.Equal(s_firstText, await service.Clock.NextWaitAsync());
        await service.SendAsync(ChatText("</think>answer"));
        Assert.True(await next);
        Assert.Equal("answer", answer.Current);

        next = MoveNext(answer);
        Assert.Equal(s_betweenEvents, await service.Clock.NextWaitAsync());
        service.Clock.Advance(s_betweenEvents);
        await AssertTimedOutAsync(next);
    }

    [Fact]
    public async Task PingWithoutProviderPayload_IsIgnoredByTheChatPolicy()
    {
        using var service = new Service();
        await using var answer = service.StreamChat(CancellationToken.None).GetAsyncEnumerator();
        await service.SendAsync("event: ping\ndata: {}\n\n" + ChatText("answer"));

        Assert.True(await MoveNext(answer));
        Assert.Equal("answer", answer.Current);
    }

    [Fact]
    public async Task UserCancellation_WinsOverAConnectionThatClosesNormally()
    {
        var clock = new ManualClock();
        SseSilenceLimits.Current = SseSilenceLimits.s_default with { Clock = clock };
        using var user = new CancellationTokenSource();
        var reader = new UncancellableReader();
        await using var answer = SseEventDecoder.ReadValidatedAsync(reader, new EchoPolicy(), user.Token)
            .GetAsyncEnumerator(CancellationToken.None);
        var next = MoveNext(answer);
        await clock.NextWaitAsync();

        await user.CancelAsync();
        reader.Lines.Writer.TryWrite(null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
    }

    [Theory]
    [InlineData(Ping, false)]
    [InlineData(Ping, true)]
    [InlineData(Comment, false)]
    [InlineData(Comment, true)]
    [InlineData(Thinking, false)]
    [InlineData(Thinking, true)]
    public async Task LineThatArrivesAsTheLimitExpires_TimesOutWithoutASecondRequest(string frame, bool afterText)
    {
        var clock = new ManualClock();
        SseSilenceLimits.Current = SseSilenceLimits.s_default with { Clock = clock };
        using var reader = new ClosedByCancellationReader();
        var requests = new List<string>();
        var run = RunWithFallbackAsync(reader, requests);
        var limit = await clock.NextWaitAsync();
        if (afterText)
        {
            reader.Send("data: text\n\n");
            do
                limit = await clock.NextWaitAsync();
            while (limit != s_betweenEvents);
        }

        clock.Advance(limit);
        reader.Send(frame);

        await AssertTimedOutAsync(run);
        Assert.Equal(["stream"], requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task ErrorOrEndThatArrivesAsTheLimitExpires_TimesOutWithoutASecondRequest(string? lastLine)
    {
        var clock = new ManualClock();
        SseSilenceLimits.Current = SseSilenceLimits.s_default with { Clock = clock };
        using var reader = new ClosedByCancellationReader();
        var requests = new List<string>();
        var run = RunWithFallbackAsync(reader, requests);
        await clock.NextWaitAsync();
        reader.SendLine("event: error");
        await clock.NextWaitAsync();
        reader.SendLine("data: overloaded");

        clock.Advance(await clock.NextWaitAsync());
        reader.SendLine(lastLine);

        await AssertTimedOutAsync(run);
        Assert.Equal(["stream"], requests);
    }

    [Fact]
    public async Task UserCancellation_DuringALongWaitWithPings_StaysACancellation()
    {
        using var service = new Service();
        using var user = new CancellationTokenSource();
        await using var answer = service.AskClaude(user.Token);
        var next = MoveNext(answer);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(s_firstText, await service.Clock.NextWaitAsync());
            service.Clock.Advance(TimeSpan.FromSeconds(50));
            await service.SendAsync(Ping);
        }

        await service.Clock.NextWaitAsync();
        await user.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Timeout_IsNeitherRetriedNorSentAgainAsBatch(bool afterText)
    {
        using var service = new Service();
        var batchCalls = 0;
        // ReSharper disable once AccessToDisposedClosure -- the run is awaited before the service is disposed.
        var run = DictationOrchestrator.RunPromptActionStreamWithFallbackAsync(
            LlmRequestRetryPolicy.ExecuteStreamingAsync(service.StreamChat, CancellationToken.None),
            () =>
            {
                batchCalls++;
                return Task.FromResult("batch");
            },
            _ => { },
            CancellationToken.None);
        var limit = await service.Clock.NextWaitAsync();
        if (afterText)
        {
            await service.SendAsync(ChatText("partial"));
            limit = await service.Clock.NextWaitAsync();
        }

        service.Clock.Advance(limit);

        await AssertTimedOutAsync(run);
        Assert.Equal(1, service.Requests);
        Assert.Equal(0, batchCalls);
    }

    [Fact]
    public async Task OpenAiCompatible_IsOnlyLimitedByItsOwnTimeout()
    {
        using var service = new Service(Timeout.InfiniteTimeSpan);
        using var plugin = new OpenAiCompatiblePlugin(service.Client);
        plugin.SetBaseUrl("http://localhost:7777");
        await using var answer = plugin
            .ProcessStreamingAsync("system", "user", "model", CancellationToken.None).GetAsyncEnumerator();
        var next = MoveNext(answer);
        await service.Requested.WaitAsync(TimeSpan.FromSeconds(30));
        service.Clock.Advance(TimeSpan.FromHours(1));
        await service.SendAsync(ChatText("slow"));

        Assert.True(await next);
        Assert.Equal("slow", answer.Current);
        Assert.Null(service.Clock.Timer);
    }

    [Fact]
    public async Task OpenAiCompatible_ItsOwnTimeoutIsNotSentAgain()
    {
        using var service = new Service(Timeout.InfiniteTimeSpan);
        using var plugin = new OpenAiCompatiblePlugin(service.Client);
        plugin.SetBaseUrl("http://localhost:7777");
        typeof(OpenAiCompatiblePlugin)
            .GetField("_llmRequestTimeoutSeconds", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(plugin, 1);

        // ReSharper disable AccessToDisposedClosure -- the run is awaited before the plugin is disposed.
        var run = DictationOrchestrator.RunPromptActionStreamWithFallbackAsync(
            LlmRequestRetryPolicy.ExecuteStreamingAsync(
                ct => plugin.ProcessStreamingAsync("system", "user", "model", ct), CancellationToken.None),
            () => plugin.ProcessAsync("system", "user", "model", CancellationToken.None),
            _ => { },
            CancellationToken.None);
        // ReSharper restore AccessToDisposedClosure

        var error = await Assert.ThrowsAsync<TimeoutException>(() => run.WaitAsync(TimeSpan.FromSeconds(30)));
        // Only the plugin's own timeout has a cause, the guard above has none.
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.Equal(1, service.Requests);
    }

    [Theory]
    [InlineData("_httpClient")]
    [InlineData("_loopbackHttpClient")]
    public void OpenAiCompatible_RealClientsHaveTheInfiniteTimeoutThatTurnsTheLimitOff(string field)
    {
        using var plugin = new OpenAiCompatiblePlugin();
        var client = (HttpClient)typeof(OpenAiCompatiblePlugin)
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(plugin)!;

        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UserCancellation_WinsOverTheTimeout(bool timerFiresToo)
    {
        using var service = new Service();
        using var user = new CancellationTokenSource();
        await using var answer = service.AskClaude(user.Token);
        var next = MoveNext(answer);
        await service.Clock.NextWaitAsync();

        await user.CancelAsync();
        if (timerFiresToo)
            service.Clock.Advance(s_firstText);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
    }

    // Cleanup, translation and "Stream responses" off ask for the whole answer.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WholeAnswer_SilenceTimesOut(bool afterText)
    {
        using var service = new Service();
        if (afterText)
            await service.SendAsync(ClaudeText("partial"));
        var answer = service.AskClaudeForWholeAnswer();
        var limit = afterText ? s_betweenEvents : s_firstText;
        while (await service.Clock.NextWaitAsync() != limit)
        {
            // Skip the waits before the one under test.
        }

        Assert.False(answer.IsCompleted);
        service.Clock.Advance(limit);

        await AssertTimedOutAsync(answer);
        Assert.Equal(1, service.Requests);
    }

    [Fact]
    public async Task WholeAnswer_OnlyPingsTimeOutAfterTenMinutes()
    {
        using var service = new Service();
        var answer = service.AskClaudeForWholeAnswer();
        for (var waited = TimeSpan.Zero; waited < s_withoutRealEvent - TimeSpan.FromSeconds(50); waited += TimeSpan.FromSeconds(50))
        {
            await service.Clock.NextWaitAsync();
            service.Clock.Advance(TimeSpan.FromSeconds(50));
            await service.SendAsync(Ping);
        }

        Assert.Equal(TimeSpan.FromSeconds(50), await service.Clock.NextWaitAsync());
        Assert.False(answer.IsCompleted);
        service.Clock.Advance(TimeSpan.FromSeconds(50));

        await AssertTimedOutAsync(answer);
    }

    [Fact]
    public async Task WholeAnswer_CancellationEndsTheWait()
    {
        using var service = new Service();
        using var user = new CancellationTokenSource();
        var answer = service.AskClaudeForWholeAnswer(user.Token);
        await service.Clock.NextWaitAsync();

        await user.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None));
    }

    private static string ClaudeText(string text) =>
        $"event: content_block_delta\ndata: {{\"type\":\"content_block_delta\",\"delta\":{{\"type\":\"text_delta\",\"text\":\"{text}\"}}}}\n\n";

    private static string ChatText(string text) =>
        $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{text}\"}}}}]}}\n\n";

    /// <summary>Receives a first text if asked to, and returns the limit that applies from then on.</summary>
    private static async Task<TimeSpan> StartAsync(Service service, IAsyncEnumerator<string> answer, bool afterText)
    {
        if (!afterText)
            return s_firstText;

        await service.SendAsync(ClaudeText("partial"));
        Assert.True(await MoveNext(answer));
        return s_betweenEvents;
    }

    /// <summary>Streams like a dictation does, with its retries and its fallback, and notes each request.</summary>
    private static Task<DictationOrchestrator.PromptActionStreamOutcome> RunWithFallbackAsync(
        TextReader reader, List<string> requests) =>
        DictationOrchestrator.RunPromptActionStreamWithFallbackAsync(
            LlmRequestRetryPolicy.ExecuteStreamingAsync(ct =>
            {
                requests.Add("stream");
                return SseEventDecoder.ReadValidatedAsync(reader, new TextPolicy(), ct);
            }, CancellationToken.None),
            () =>
            {
                requests.Add("batch");
                return Task.FromResult("batch");
            },
            _ => { },
            CancellationToken.None);

    // Bounded so that a missing limit fails the test instead of hanging it.
    private static Task<bool> MoveNext(IAsyncEnumerator<string> answer) =>
        answer.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

    private static async Task AssertTimedOutAsync(Task run)
    {
        var error = await Assert.ThrowsAsync<PluginRequestException>(() => run.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(PluginRequestFailureKind.Timeout, error.FailureKind);
        Assert.False(error.IsTransient);
        Assert.Equal("API response body timed out.", error.Message);
    }

    private sealed class Service : HttpMessageHandler
    {
        private readonly Pipe _body = new();
        private readonly TaskCompletionSource _requested = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Service(TimeSpan? clientTimeout = null)
        {
            Client = new HttpClient(this, false) { Timeout = clientTimeout ?? TimeSpan.FromSeconds(120) };
            SseSilenceLimits.Current = SseSilenceLimits.s_default with { Clock = Clock };
        }

        public HttpClient Client { get; }
        public ManualClock Clock { get; } = new();
        public int Requests { get; private set; }
        public Task Requested => _requested.Task;

        public IAsyncEnumerator<string> AskClaude(CancellationToken ct = default)
        {
            var plugin = new ClaudePlugin(Client);
            // Without a host there is nothing to save, so this completes synchronously.
            Assert.True(plugin.SetApiKeyAsync("key").IsCompletedSuccessfully);
            return plugin.ProcessStreamingAsync("system", "user", "claude", ct).GetAsyncEnumerator(ct);
        }

        public Task<string> AskClaudeForWholeAnswer(CancellationToken ct = default)
        {
            var plugin = new ClaudePlugin(Client);
            Assert.True(plugin.SetApiKeyAsync("key").IsCompletedSuccessfully);
            return plugin.ProcessAsync("system", "user", "claude", ct);
        }

        public IAsyncEnumerable<string> StreamChat(CancellationToken ct) =>
            OpenAiChatHelper.SendChatCompletionStreamingAsync(
                Client, "https://example.test", "key", "model", "system", "user", ct);

        public async Task SendAsync(string sse) => await _body.Writer.WriteAsync(Encoding.UTF8.GetBytes(sse));

        public void CloseConnection() => _body.Writer.Complete();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            _requested.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(_body.Reader.AsStream()),
            });
        }

        protected override void Dispose(bool disposing)
        {
            Client.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class EchoPolicy : ISseEventPolicy<string>
    {
        public string StreamName => "test stream";
        public string ExpectedTerminal => "nothing";
        public SsePolicyDecision<string> Evaluate(SseEvent sseEvent) => new(true, sseEvent.Data);
    }

    // Finishes a read even though its token was cancelled, as a read does that completes just before.
    private sealed class UncancellableReader : TextReader
    {
        public Channel<string?> Lines { get; } = Channel.CreateUnbounded<string?>();

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await Lines.Reader.ReadAsync(CancellationToken.None);
        }
    }

    private sealed class TextPolicy : ISseEventPolicy<string>
    {
        public string StreamName => "test stream";
        public string ExpectedTerminal => "nothing";
        public SsePolicyDecision<string> Evaluate(SseEvent sseEvent) => sseEvent.EventType switch
        {
            "message" => new SsePolicyDecision<string>(true, sseEvent.Data),
            "error" => new SsePolicyDecision<string>(Error: new PluginRequestException(
                sseEvent.Data, PluginRequestFailureKind.ServerError, 503, isTransient: true)),
            _ => default,
        };
    }

    // Like an HTTP connection: cancelling a read closes it, even when that read still gets its line.
    private sealed class ClosedByCancellationReader : TextReader
    {
        private readonly Channel<string?> _lines = Channel.CreateUnbounded<string?>();
        private volatile bool _closed;

        public void Send(string frame)
        {
            foreach (var line in frame[..^1].Split('\n'))
                SendLine(line);
        }

        /// <summary>Sends one line, or the end of the stream if it is null.</summary>
        public void SendLine(string? line) => _lines.Writer.TryWrite(line);

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_closed, this);
            await using var cancellation = cancellationToken.Register(() => _closed = true);
            return await _lines.Reader.ReadAsync(CancellationToken.None);
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly Channel<TimeSpan> _waits = Channel.CreateUnbounded<TimeSpan>();
        private TimeSpan _now;

        public ManualTimer? Timer { get; private set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp()
        {
            lock (_lock)
                return _now.Ticks;
        }

        /// <summary>Waits until the stream waits for the service, and returns how long it will.</summary>
        public Task<TimeSpan> NextWaitAsync() =>
            _waits.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        /// <summary>Lets a line that arrives now win against a timer that is due.</summary>
        public void AdvanceBeforeTimerFires(TimeSpan by)
        {
            lock (_lock)
                _now += by;
        }

        public void Advance(TimeSpan by)
        {
            bool due;
            lock (_lock)
            {
                _now += by;
                due = Timer?.DueAt <= _now;
                if (due)
                    Timer!.DueAt = null;
            }

            if (due)
                Timer!.Fire();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Timer = new ManualTimer(this, () => callback(state));
            Timer.Change(dueTime, period);
            return Timer;
        }

        public sealed class ManualTimer(ManualClock clock, Action fire) : ITimer
        {
            public TimeSpan? DueAt { get; set; }
            public void Fire() => fire();

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._lock)
                    DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                if (dueTime != Timeout.InfiniteTimeSpan)
                    clock._waits.Writer.TryWrite(dueTime);
                return true;
            }

            public void Dispose() => DueAt = null;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
