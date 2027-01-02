extern alias Gladia;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using Moq;
using TypeWhisper.Plugin.AssemblyAi;
using TypeWhisper.Plugin.Gladia;
using TypeWhisper.Plugin.Soniox;
using TypeWhisper.Plugin.Speechmatics;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.WebSockets;
using ProviderJob = Gladia::TypeWhisper.Plugins.Shared.Net.ProviderJob;
using ProviderJobCleanup = Gladia::TypeWhisper.Plugins.Shared.Net.ProviderJobCleanup;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>Background deletion of the jobs the plugins create, on a clock the tests move.</summary>
public class ProviderJobCleanupTests
{
    private const string AssemblyAi = "AssemblyAI";
    private const string Speechmatics = "Speechmatics";
    private const string Gladia = "Gladia";
    private const string Soniox = "Soniox";
    private const string FirstKey = "first-key";

    private static readonly TimeSpan s_firstRetry = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_tryLimit = TimeSpan.FromSeconds(4);

    public static TheoryData<string> Providers => new(AssemblyAi, Speechmatics, Gladia, Soniox);

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task AFinishedJobIsDeletedOnceWithoutAWarning(string provider)
    {
        using var run = await Run.StartAsync(provider);

        Assert.Equal("hello", (await run.TranscribeAsync()).Text);
        await run.FirstTriesAsync();

        Assert.Equal([run.DeleteUrl(1)], run.Server.Deletes);
        Assert.Empty(run.Server.Stored);
        Assert.DoesNotContain(run.Logs, log => log.Level == PluginLogLevel.Warning);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task AStalledDeletionDelaysNeitherTheTextNorAnError(string provider)
    {
        using var run = await Run.StartAsync(provider);
        run.Server.OnDelete = static (_, ct) => Hang(ct);

        Assert.Equal("hello", (await run.TranscribeAsync()).Text);
        run.Server.Status = "error";
        var ex = await Assert.ThrowsAsync<PluginRequestException>(() => run.TranscribeAsync());

        Assert.Contains("bad audio", ex.Message);
        Assert.Equal(2, run.Server.Stored.Count);
    }

    [Theory]
    [InlineData(AssemblyAi, HttpStatusCode.Unauthorized)]
    [InlineData(AssemblyAi, HttpStatusCode.NotFound)]
    [InlineData(Speechmatics, HttpStatusCode.Unauthorized)]
    [InlineData(Speechmatics, HttpStatusCode.NotFound)]
    [InlineData(Gladia, HttpStatusCode.Unauthorized)]
    [InlineData(Gladia, HttpStatusCode.NotFound)]
    [InlineData(Soniox, HttpStatusCode.Unauthorized)]
    [InlineData(Soniox, HttpStatusCode.NotFound)]
    public async Task AJobWhoseStatusCannotBeReadIsDeleted(string provider, HttpStatusCode status)
    {
        using var run = await Run.StartAsync(provider);
        run.Server.OnPoll = _ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{}") });

        await Assert.ThrowsAsync<PluginRequestException>(() => run.TranscribeAsync());
        await run.FirstTriesAsync();

        Assert.Single(run.Server.Deletes);
        Assert.Empty(run.Server.Stored);
    }

    [Theory]
    [InlineData(AssemblyAi, ".")]
    [InlineData(AssemblyAi, "..")]
    [InlineData(Speechmatics, ".")]
    [InlineData(Speechmatics, "..")]
    [InlineData(Gladia, ".")]
    [InlineData(Gladia, "..")]
    [InlineData(Soniox, ".")]
    [InlineData(Soniox, "..")]
    public async Task AJobIdThatLeadsToAnotherPathIsRefused(string provider, string id)
    {
        using var run = await Run.StartAsync(provider);
        run.Server.OnCreate = async _ => await Answer(201, $$"""{"id":"{{id}}"}""");
        run.Server.OnPoll = _ => throw new InvalidOperationException("No status check expected.");

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => run.TranscribeAsync());
        await run.FirstTriesAsync();

        Assert.DoesNotContain("No status check", ex.Message);
        Assert.Empty(run.Server.Deletes);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task AChangedKeyOrRegionDoesNotAffectARunningJob(string provider)
    {
        using var run = await Run.StartAsync(provider);
        run.Server.OnPoll = async _ =>
        {
            run.Server.OnPoll = null;
            await run.SetAsync("api-key", "second-key");
            if (provider is Speechmatics or Soniox)
                await run.SetAsync("region", provider == Speechmatics ? "us" : "eu");
            return run.Server.StatusAnswer("running");
        };

        Assert.Equal("hello", (await run.TranscribeAsync()).Text);
        await run.FirstTriesAsync();

        Assert.Equal([run.DeleteUrl(1)], run.Server.Deletes);
        Assert.All(run.Server.Keys, key => Assert.Contains(FirstKey, key));
    }

    [Theory]
    [InlineData(AssemblyAi, 404)]
    [InlineData(AssemblyAi, 410)]
    [InlineData(Speechmatics, 404)]
    [InlineData(Speechmatics, 410)]
    [InlineData(Gladia, 404)]
    [InlineData(Gladia, 410)]
    [InlineData(Soniox, 404)]
    [InlineData(Soniox, 410)]
    public async Task AMissingJobCountsAsDeleted(string provider, int status)
    {
        using var run = await Run.StartAsync(provider);
        run.Server.OnDelete = (_, _) => Answer(status);

        await run.TranscribeAsync();
        await run.FirstTriesAsync();
        await run.WaitUntilSettledAsync();

        Assert.Single(run.Server.Deletes);
        Assert.DoesNotContain(run.Logs, log => log.Level == PluginLogLevel.Warning);
    }

    [Theory]
    [InlineData(AssemblyAi, 400)]
    [InlineData(AssemblyAi, 401)]
    [InlineData(AssemblyAi, 403)]
    [InlineData(AssemblyAi, 409)]
    [InlineData(Speechmatics, 400)]
    [InlineData(Speechmatics, 401)]
    [InlineData(Speechmatics, 403)]
    [InlineData(Gladia, 400)]
    [InlineData(Gladia, 401)]
    [InlineData(Soniox, 401)]
    [InlineData(Soniox, 403)]
    public async Task ARefusalIsLoggedOnceWithoutSecretsAndEndsTheDeletion(string provider, int status)
    {
        using var run = await Run.StartAsync(provider);
        run.Server.OnDelete = (_, _) => Answer(status, $$"""{"error":"{{FirstKey}} job-1 hello"}""");

        await run.TranscribeAsync();
        await run.FirstTriesAsync();
        await run.WaitUntilSettledAsync();

        Assert.Single(run.Server.Deletes);
        Assert.Equal(
            $"{provider} cleanup could not delete a job: HTTP {status}.",
            Assert.Single(run.Logs, log => log.Level == PluginLogLevel.Warning).Message);
    }

    // The job has ended, but the service can still refuse for a moment.
    [Theory]
    [InlineData(Gladia, 403)]
    [InlineData(Soniox, 409)]
    public async Task ARefusalRightAfterTheEndIsRetried(string provider, int status)
    {
        using var run = await Run.StartAsync(provider);
        run.Server.OnDelete = (attempt, _) => Answer(attempt == 1 ? status : 200);

        await run.TranscribeAsync();
        await run.AdvancePastRetryAsync(s_firstRetry);
        await run.WaitUntilSettledAsync();

        Assert.Equal(2, run.Server.Deletes.Count(url => url == run.Server.Deletes.First()));
        Assert.Empty(run.Server.Stored);
    }

    [Theory]
    [InlineData(AssemblyAi, "408")]
    [InlineData(AssemblyAi, "429")]
    [InlineData(AssemblyAi, "503")]
    [InlineData(AssemblyAi, "network")]
    [InlineData(AssemblyAi, "stall")]
    [InlineData(Speechmatics, "423")]
    [InlineData(Speechmatics, "429")]
    [InlineData(Speechmatics, "500")]
    [InlineData(Speechmatics, "network")]
    [InlineData(Speechmatics, "stall")]
    [InlineData(Gladia, "429")]
    [InlineData(Gladia, "500")]
    [InlineData(Gladia, "network")]
    [InlineData(Gladia, "stall")]
    [InlineData(Soniox, "429")]
    [InlineData(Soniox, "500")]
    [InlineData(Soniox, "network")]
    [InlineData(Soniox, "stall")]
    public async Task APassingFailureIsRetriedAndLoggedOnce(string provider, string failure)
    {
        using var run = await Run.StartAsync(provider);
        if (failure != "stall")
            run.SeparateRetriesFromRequestLimits();
        run.Server.OnDelete = (attempt, ct) => attempt > 2 ? Answer(200) : failure switch
        {
            "network" => throw new HttpRequestException($"Invalid status line: {FirstKey} job-1"),
            "stall" => Hang(ct),
            _ => Answer(int.Parse(failure)),
        };

        await run.TranscribeAsync();
        foreach (var delay in new[] { 2, 4 })
        {
            if (failure == "stall")
                await run.AdvancePastAsync(s_tryLimit);
            await run.AdvancePastRetryAsync(TimeSpan.FromSeconds(delay));
        }

        await run.WaitUntilSettledAsync();

        Assert.Equal(3, run.Server.Deletes.Count);
        var warning = Assert.Single(run.Logs, log => log.Level == PluginLogLevel.Warning).Message;
        Assert.StartsWith($"{provider} cleanup could not delete a job yet, retrying: ", warning);
        Assert.DoesNotContain(FirstKey, warning);
        Assert.DoesNotContain("job-1", warning);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task RetryAfterIsHonoured(string provider)
    {
        using var run = await Run.StartAsync(provider);
        run.Server.OnDelete = static (attempt, _) => Answer(attempt == 1 ? 503 : 200, retryAfterSeconds: 90);

        await run.TranscribeAsync();
        await run.FirstTriesAsync();
        await run.WaitForTimerAsync(TimeSpan.FromSeconds(90));
        run.Clock.Advance(TimeSpan.FromSeconds(89));
        Assert.Single(run.Server.Deletes);
        run.Clock.Advance(TimeSpan.FromSeconds(1));
        await run.WaitUntilSettledAsync();

        Assert.Equal(2, run.Server.Deletes.Count);
    }

    [Fact]
    public async Task OneRateLimitAnswerHoldsBackEveryDeletion()
    {
        using var run = await Run.StartAsync(Speechmatics);
        run.Server.OnDelete = static (attempt, _) => Answer(attempt == 1 ? 429 : 200, retryAfterSeconds: 60);

        await run.TranscribeAsync();
        await run.FirstTriesAsync();
        await run.WaitForTimerAsync(TimeSpan.FromSeconds(60));
        await run.TranscribeAsync();
        await run.TranscribeAsync();
        Assert.Single(run.Server.Deletes);

        run.Clock.Advance(TimeSpan.FromSeconds(60));
        await WaitUntilAsync(() => run.Server.Stored.Count == 0);

        Assert.Equal(4, run.Server.Deletes.Count);
    }

    [Fact]
    public async Task ARateLimitAnswerHoldsBackADeletionThatAlreadyWaitsForItsTurn()
    {
        using var run = await Run.StartAsync(Speechmatics);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Server.OnDelete = async (attempt, ct) =>
        {
            if (attempt > 2)
                return await Answer(200);
            // The second request keeps its slot, so the third can only take the first one's.
            if (attempt == 2)
                await Hang(ct);
            await release.Task.WaitAsync(ct);
            return await Answer(429, retryAfterSeconds: 60);
        };

        await run.TranscribeTogetherAsync(3);
        await WaitUntilAsync(() => run.Server.Deletes.Count == 2);
        release.SetResult();
        await run.WaitForTimerAsync(TimeSpan.FromSeconds(60));
        // Real time for a request that would wrongly go out.
        await Task.Delay(50);

        Assert.Equal(2, run.Server.Deletes.Count);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task ManyDeletionsRunTwoAtATime(string provider)
    {
        using var run = await Run.StartAsync(provider);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int running = 0, most = 0;
        run.Server.OnDelete = async (_, ct) =>
        {
            lock (release)
                most = Math.Max(most, ++running);
            await release.Task.WaitAsync(ct);
            lock (release)
                running--;
            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        await run.TranscribeTogetherAsync(6);
        await WaitUntilAsync(() =>
        {
            lock (release)
                return running == 2;
        });
        release.SetResult();
        await run.FirstTriesAsync();

        Assert.Equal(2, most);
        Assert.Equal(6, run.Server.Deletes.Distinct().Count());
        Assert.Empty(run.Server.Stored);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task ItGivesUpAfterTheOverallLimit(string provider)
    {
        using var run = await Run.StartAsync(provider);
        run.Server.OnDelete = static (_, _) => Answer(500);

        await run.TranscribeAsync();
        await run.FirstTriesAsync();
        await run.WaitForTimerAsync(s_firstRetry);
        run.Clock.Advance(TimeSpan.FromMinutes(30));
        await run.WaitUntilSettledAsync();

        await WaitUntilAsync(() => run.Logs.Any(log =>
            log.Message == $"{provider} cleanup gave up on deleting a job after 30 minutes."));
    }

    [Fact]
    public async Task ACancelledSpeechmaticsJobIsDeletedWhileItRuns()
    {
        using var run = await Run.StartAsync(Speechmatics);

        await run.CancelAtPollAsync();
        await run.FirstTriesAsync();

        Assert.Equal([run.DeleteUrl(1)], run.Server.Deletes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelledSpeechmaticsUploadIsAbortedWithoutADeletion(bool onlyTheEndIsLeft)
    {
        using var run = await Run.StartAsync(Speechmatics);
        using var cts = new CancellationTokenSource();
        var stoppedAtOnce = false;
        run.Server.OnBody = (content, ct) => content.CopyToAsync(
            new StalledStream(
                () =>
                {
                    // ReSharper disable once AccessToDisposedClosure -- runs during TranscribeAsync, before cts is disposed.
                    cts.Cancel();
                    stoppedAtOnce = ct.IsCancellationRequested;
                },
                onlyTheEndIsLeft,
                ct),
            ct);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.TranscribeAsync(ct: cts.Token));
        // The clock stands still, so only an immediate stop lets this finish.
        await run.FirstTriesAsync();

        Assert.True(stoppedAtOnce);
        Assert.Equal(0, run.Server.Created);
        Assert.Empty(run.Server.Deletes);
    }

    [Theory]
    [InlineData(AssemblyAi)]
    [InlineData(Gladia)]
    [InlineData(Soniox)]
    public async Task ACancelledUploadIsAbortedAndCreatesNoJob(string provider)
    {
        using var run = await Run.StartAsync(provider);
        using var cts = new CancellationTokenSource();
        var uploadStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Server.OnUpload = async ct =>
        {
            await cts.CancelAsync();
            if (ct.IsCancellationRequested)
                uploadStopped.SetResult();
            await Hang(ct);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.TranscribeAsync(ct: cts.Token));
        await uploadStopped.Task.WaitAsync(HangGuard);
        await run.FirstTriesAsync();

        Assert.Equal(0, run.Server.Created);
        Assert.Empty(run.Server.Deletes);
    }

    // AssemblyAI leaves open whether a job deleted in progress still stores its text at the end.
    [Theory]
    [InlineData("completed")]
    [InlineData("error")]
    public async Task ACancelledAssemblyAiJobIsDeletedOnceItHasEnded(string end)
    {
        using var run = await Run.StartAsync(AssemblyAi);

        await run.CancelAtPollAsync();
        run.SeparateRetriesFromRequestLimits();
        await run.AdvancePastRetryAsync(s_firstRetry);
        await run.WaitForRetryAsync(TimeSpan.FromSeconds(4));
        Assert.Empty(run.Server.Deletes);
        run.Server.Status = end;
        run.Clock.Advance(TimeSpan.FromSeconds(4));
        await run.WaitUntilSettledAsync();

        Assert.Single(run.Server.Deletes);
        Assert.Empty(run.Server.Stored);
        Assert.DoesNotContain(run.Logs, log => log.Level == PluginLogLevel.Warning);
    }

    [Theory]
    [InlineData("<html>Bad gateway</html>")]
    [InlineData("""{"status":"paused"}""")]
    public async Task AnUnclearAssemblyAiStatusIsCheckedAgainBeforeTheDeletion(string answer)
    {
        using var run = await Run.StartAsync(AssemblyAi);
        await run.CancelAtPollAsync();
        run.SeparateRetriesFromRequestLimits();
        await run.WaitForRetryAsync(s_firstRetry);
        run.Server.OnPoll = _ => Answer(200, answer);
        run.Clock.Advance(s_firstRetry);
        await run.WaitForRetryAsync(TimeSpan.FromSeconds(4));
        Assert.Empty(run.Server.Deletes);

        run.Server.OnPoll = null;
        run.Server.Status = "completed";
        run.Clock.Advance(TimeSpan.FromSeconds(4));
        await run.WaitUntilSettledAsync();

        Assert.Single(run.Server.Deletes);
    }

    [Fact]
    public async Task AnAssemblyAiJobThatNeverEndsIsDeletedAnyway()
    {
        using var run = await Run.StartAsync(AssemblyAi);
        // Refused at first, which only stops the deletion of a job that has ended.
        run.Server.OnDelete = static (attempt, _) => Answer(attempt == 1 ? 400 : 200);

        await run.CancelAtPollAsync();
        run.SeparateRetriesFromRequestLimits();
        for (var i = 0; i < 20; i++)
        {
            Assert.Empty(run.Server.Deletes);
            await run.AdvancePastRetryAsync(TimeSpan.FromSeconds(Math.Min(2 << i, 30)));
        }

        await run.AdvancePastAsync(TimeSpan.FromSeconds(30));
        await run.WaitUntilSettledAsync();

        Assert.Equal(2, run.Server.Deletes.Count);
    }

    // Gladia answers 403 and Soniox 409 while a job runs.
    [Theory]
    [InlineData(Gladia, 403)]
    [InlineData(Soniox, 409)]
    public async Task ACancelledJobThatCannotBeDeletedYetIsDeletedOnceItHasEnded(string provider, int refusal)
    {
        using var run = await Run.StartAsync(provider);
        run.SeparateRetriesFromRequestLimits();
        run.Server.OnDelete = (_, _) => Answer(run.Server.Status == "running" ? refusal : 200);

        await run.CancelAtPollAsync();
        await run.AdvancePastRetryAsync(s_firstRetry);
        await run.WaitForRetryAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(2, run.Server.Deletes.Count);
        run.Server.Status = "completed";
        run.Clock.Advance(TimeSpan.FromSeconds(4));
        await run.WaitUntilSettledAsync();

        Assert.Empty(run.Server.Stored);
        Assert.Equal(
            $"{provider} cleanup could not delete a job yet, retrying: HTTP {refusal}.",
            Assert.Single(run.Logs, log => log.Level == PluginLogLevel.Warning).Message);
    }

    [Fact]
    public async Task ARefusedGladiaResultAddressStillDeletesTheJob()
    {
        using var run = await Run.StartAsync(Gladia);
        run.Server.ResultUrl = "https://evil.example/job";

        await Assert.ThrowsAsync<PluginRequestException>(() => run.TranscribeAsync());
        await run.FirstTriesAsync();

        Assert.Equal([run.DeleteUrl(1)], run.Server.Deletes);
    }

    [Fact]
    public async Task ASpeechmaticsStatusErrorIsLoggedWithoutTheJobIdOrServiceText()
    {
        using var run = await Run.StartAsync(Speechmatics);
        run.Server.OnPoll = static async _ =>
        {
            var answer = await Answer(404);
            answer.ReasonPhrase = "No hello";
            return answer;
        };

        var ex = await Assert.ThrowsAsync<PluginRequestException>(() => run.TranscribeAsync());

        Assert.DoesNotContain("job-1", ex.Message);
        Assert.Contains(run.Logs, log => log.Message == "Speechmatics status error 404");
        Assert.DoesNotContain(run.Logs, log => log.Message.Contains("job-1", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task ACancelWhileTheJobIsCreatedReturnsAtOnceAndDeletesItLater(string provider)
    {
        using var run = await Run.StartAsync(provider);
        using var cts = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Server.OnCreate = async ct =>
        {
            await cts.CancelAsync();
            await release.Task.WaitAsync(ct);
            return null;
        };

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.TranscribeAsync(ct: cts.Token));
        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Empty(run.Server.Stored);
        release.SetResult();
        await run.FirstTriesAsync();

        Assert.Equal([run.DeleteUrl(1)], run.Server.Deletes);
        Assert.Empty(run.Server.Stored);
    }

    [Fact]
    public async Task ACancelledCreationThatSucceedsIsDeletedWithoutTheCaller()
    {
        var server = new Server(Gladia);
        using var client = new HttpClient(server);
        var cleanup = new ProviderJobCleanup(Gladia, client, TimeProvider.System);
        using var cts = new CancellationTokenSource();
        var job = new ProviderJob("https://api.gladia.io/v2/pre-recorded/job-1", FirstKey) { HeaderName = "x-gladia-key" };

        var creation = cleanup.CreateAsync(
            _ =>
            {
                // ReSharper disable once AccessToDisposedClosure -- runs during CreateAsync, before cts is disposed.
                cts.Cancel();
                return Task.FromResult(job);
            },
            host: null,
            cts.Token);
        // The plugin goes away before the caller can react.
        // ReSharper disable once MethodSupportsCancellation -- cts is already cancelled here.
        await cleanup.DrainAsync().WaitAsync(HangGuard);
        cleanup.Stop();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creation);
        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Equal([job.Url], server.Deletes);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task ACancelledCreationEndsAfterAShortLimit(string provider)
    {
        using var run = await Run.StartAsync(provider);
        using var cts = new CancellationTokenSource();
        run.Server.OnCreate = async ct =>
        {
            await cts.CancelAsync();
            return await Hang(ct);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.TranscribeAsync(ct: cts.Token));
        await run.AdvancePastAsync(TimeSpan.FromSeconds(10));
        await run.FirstTriesAsync();

        Assert.Empty(run.Server.Deletes);
    }

    [Theory]
    [InlineData("live", null, "assemblyai-stt-3-7", false)]
    [InlineData("sync", null, "assemblyai-stt-3-7", false)]
    [InlineData("sync", "en", "universal-2", false)]
    [InlineData("sync", "en", "assemblyai-stt-3-7", true)]
    // The stand-in has no Sync API, so this request fails first.
    [InlineData("live", "en", "assemblyai-stt-3-7", false)]
    public async Task EveryAssemblyAiModeDeletesTheJobItCreates(string mode, string? language, string model, bool speakerLabels)
    {
        using var run = await Run.StartAsync(AssemblyAi);
        await run.SetAsync("transcriptionMode", mode);
        await run.SetAsync("selectedModel", model);
        await run.SetAsync("speakerLabels", speakerLabels ? "true" : "false");

        await run.TranscribeAsync(language);
        await run.FirstTriesAsync();

        Assert.Equal(1, run.Server.Created);
        Assert.Single(run.Server.Deletes);
    }

    [Fact]
    public async Task TheRetryWithoutDictionaryTermsDeletesBothJobs()
    {
        using var run = await Run.StartAsync(AssemblyAi);
        await run.SetAsync("useDictionaryTerms", "true");
        run.Server.OnPoll = _ =>
        {
            run.Server.OnPoll = null;
            return Answer(200, """{"status":"error","error":"The prompt is too long"}""");
        };

        var result = await run.TranscribeAsync(prompt: PluginTranscriptionPrompt.Encode(null, ["Acme"]));
        await run.FirstTriesAsync();

        Assert.Equal("hello", result.Text);
        Assert.Equal([run.DeleteUrl(1), run.DeleteUrl(2)], run.Server.Deletes.Order());
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task DeactivateWaitsForTheFirstTry(string provider)
    {
        using var run = await Run.StartAsync(provider);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Server.OnDelete = async (_, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        await run.TranscribeAsync();
        var deactivation = run.Plugin.DeactivateAsync();
        Assert.False(deactivation.IsCompleted);
        release.SetResult();
        await deactivation.WaitAsync(HangGuard);

        Assert.Empty(run.Server.Stored);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task DeactivateRightAfterACancelStillWaitsForTheJob(string provider)
    {
        using var run = await Run.StartAsync(provider);
        using var cts = new CancellationTokenSource();
        var creating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Server.OnCreate = async ct =>
        {
            creating.SetResult();
            await release.Task.WaitAsync(ct);
            return null;
        };
        var transcription = run.TranscribeAsync(ct: cts.Token);
        await creating.Task.WaitAsync(HangGuard);

        // ReSharper disable once MethodHasAsyncOverload -- nothing may run between the cancel and the drain.
        cts.Cancel();
        var deactivation = run.Plugin.DeactivateAsync();
        release.SetResult();
        await deactivation.WaitAsync(HangGuard);
        run.Plugin.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transcription);
        Assert.Equal([run.DeleteUrl(1)], run.Server.Deletes);
        Assert.Empty(run.Server.Stored);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task DeactivateWaitsAtMostFourSecondsForManyStalledDeletions(string provider)
    {
        using var run = await Run.StartAsync(provider);
        run.Server.OnDelete = static (_, ct) => Hang(ct);

        await run.TranscribeTogetherAsync(6);
        await WaitUntilAsync(() => run.Server.Deletes.Count == 2);
        var deactivation = run.Plugin.DeactivateAsync();
        run.Clock.Advance(TimeSpan.FromSeconds(3.9));
        Assert.False(deactivation.IsCompleted);
        run.Clock.Advance(TimeSpan.FromSeconds(0.1));

        await deactivation.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task DeactivateDeletesAnAssemblyAiJobThatStillRunsAtOnce()
    {
        using var run = await Run.StartAsync(AssemblyAi);
        await run.CancelAtPollAsync();
        await run.WaitForTimerAsync(s_firstRetry);

        await run.Plugin.DeactivateAsync().WaitAsync(HangGuard);

        Assert.Single(run.Server.Deletes);
        Assert.Empty(run.Server.Stored);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task DisposeStopsTheRetriesQuietly(string provider)
    {
        using var run = await Run.StartAsync(provider);
        run.Server.OnDelete = static (_, _) => Answer(500);
        await run.TranscribeAsync();
        await run.FirstTriesAsync();
        await run.WaitForTimerAsync(s_firstRetry);

        await run.Plugin.DeactivateAsync().WaitAsync(HangGuard);
        run.Plugin.Dispose();
        await run.WaitUntilSettledAsync();

        Assert.Single(run.Server.Deletes);
        Assert.Single(run.Logs, log => log.Level == PluginLogLevel.Warning);
    }

    // Each ending goes through the disposal the host always does.
    [Theory]
    [InlineData("finished")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task AGladiaLiveSessionIsDeletedOnceItIsOver(string end)
    {
        using var run = await Run.StartAsync(Gladia);
        var session = await run.LiveAsync();
        switch (end)
        {
            case "finished":
                var finalize = session.FinalizeAsync(CancellationToken.None);
                run.Live.Socket.EnqueueText("""{"type":"stop_recording","acknowledged":true}""");
                run.Live.Socket.EnqueueText("""{"type":"end_session"}""");
                await finalize.WaitAsync(HangGuard);
                break;
            case "failed":
                run.Live.Socket.EnqueueText("""{"type":"error","message":"broken"}""");
                await WaitUntilAsync(() => ((IStreamingSessionHealth)session).Fault is not null);
                break;
        }

        Assert.Empty(run.Server.Deletes);
        await session.DisposeAsync();
        await session.DisposeAsync();
        await run.FirstTriesAsync();

        Assert.Equal([LiveDeleteUrl], run.Server.Deletes);
        Assert.Empty(run.Server.Stored);
        Assert.DoesNotContain(run.Logs, log => log.Level == PluginLogLevel.Warning);
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("address")]
    public async Task AGladiaLiveSessionThatNeverOpenedIsDeleted(string failure)
    {
        using var run = await Run.StartAsync(Gladia);
        if (failure == "connect")
            run.Live.ConnectError = new WebSocketException("refused");
        else
            run.Server.SocketUrl = "https://api.gladia.io/not-a-socket";

        await Assert.ThrowsAnyAsync<Exception>(run.LiveAsync);
        await run.FirstTriesAsync();

        Assert.Equal([LiveDeleteUrl], run.Server.Deletes);
    }

    [Fact]
    public async Task AGladiaLiveSessionCancelledWhileItIsCreatedIsDeleted()
    {
        using var run = await Run.StartAsync(Gladia);
        using var cts = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Server.OnCreate = async ct =>
        {
            await cts.CancelAsync();
            await release.Task.WaitAsync(ct);
            return null;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => run.Plugin.StartStreamingAsync("en", cts.Token).WaitAsync(HangGuard, CancellationToken.None));
        release.SetResult();
        await run.FirstTriesAsync();

        Assert.Equal([LiveDeleteUrl], run.Server.Deletes);
    }

    [Fact]
    public async Task AGladiaLiveSessionThatIsStillProcessedIsDeletedLater()
    {
        using var run = await Run.StartAsync(Gladia);
        run.Server.OnDelete = static (attempt, _) => Answer(attempt == 1 ? 403 : 202);

        await (await run.LiveAsync()).DisposeAsync();
        await run.AdvancePastRetryAsync(s_firstRetry);
        await run.WaitUntilSettledAsync();

        Assert.Equal(2, run.Server.Deletes.Count);
        Assert.Empty(run.Server.Stored);
    }

    [Theory]
    [InlineData("""{"url":"wss://api.gladia.io/v2/live"}""")]
    [InlineData("""{"id":"..","url":"wss://api.gladia.io/v2/live"}""")]
    [InlineData("not json")]
    public async Task AGladiaLiveSessionThatCouldNotBeDeletedIsNotOpened(string answer)
    {
        using var run = await Run.StartAsync(Gladia);
        run.Server.OnCreate = async _ => await Answer(201, answer);

        await Assert.ThrowsAsync<PluginRequestException>(run.LiveAsync);

        Assert.Empty(run.Server.Deletes);
    }

    private const string LiveDeleteUrl = "https://api.gladia.io/v2/live/job-1";

    // Only guards against a hang; the plugins run on the stepping clock.
    private static TimeSpan HangGuard => TimeSpan.FromSeconds(30);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var guard = new CancellationTokenSource(HangGuard);
        while (!condition())
            await Task.Delay(5, guard.Token);
    }

    private static async Task<HttpResponseMessage> Hang(CancellationToken ct)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        throw new InvalidOperationException("The delay only ends by cancellation.");
    }

    private static Task<HttpResponseMessage> Answer(int status, string body = "{}", int? retryAfterSeconds = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (retryAfterSeconds is { } seconds)
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        return Task.FromResult(response);
    }

    /// <summary>A connection that stalls at the first write, or later with the end of the data in its buffer.</summary>
    private sealed class StalledStream(Action onStall, bool stallAtFlush, CancellationToken closed) : MemoryStream
    {
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            stallAtFlush ? Task.CompletedTask : StallAsync();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!stallAtFlush)
                await StallAsync();
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => StallAsync();

        private Task StallAsync()
        {
            onStall();
            return Hang(closed);
        }
    }

    private sealed class LiveTransport : IWebSocketTransportFactory
    {
        public Exception? ConnectError { get; set; }
        public ScriptedWebSocketTransport Socket { get; } = new();

        public IWebSocketTransport Create() => ConnectError is { } error ? throw error : Socket;
    }

    private sealed class Run : IDisposable
    {
        private static readonly TimeSpan s_poll = TimeSpan.FromSeconds(1);
        private readonly string _provider;
        private int _handled;

        private Run(string provider)
        {
            _provider = provider;
            Server = new Server(provider);
            var client = new HttpClient(Server);
            Plugin = provider switch
            {
                AssemblyAi => new AssemblyAiPlugin(client) { Clock = Clock },
                Gladia => new GladiaPlugin(client, s_poll) { Clock = Clock, LiveTransport = Live },
                Soniox => new SonioxPlugin(client, s_poll, timeProvider: Clock),
                _ => new SpeechmaticsPlugin(client) { Clock = Clock, PollInterval = s_poll },
            };
        }

        public Server Server { get; }
        public LiveTransport Live { get; } = new();
        public ITranscriptionEnginePlugin Plugin { get; }
        public SteppingClock Clock { get; } = new(new DateTimeOffset(2026, 12, 31, 9, 0, 0, TimeSpan.Zero));
        public ConcurrentQueue<(PluginLogLevel Level, string Message)> Logs { get; } = [];

        public static async Task<Run> StartAsync(string provider)
        {
            var run = new Run(provider);
            var host = new Mock<IPluginHostServices>();
            host.Setup(services => services.LoadSecretAsync("api-key")).ReturnsAsync(FirstKey);
            host.Setup(services => services.Log(It.IsAny<PluginLogLevel>(), It.IsAny<string>()))
                .Callback((PluginLogLevel level, string message) => run.Logs.Enqueue((level, message)));
            await run.Plugin.ActivateAsync(host.Object);
            if (provider == AssemblyAi)
                await run.SetAsync("transcriptionMode", "async");
            return run;
        }

        public Task SetAsync(string key, string value) => ((IPluginSettingsProvider)Plugin).SetSettingValueAsync(key, value);

        public string DeleteUrl(int job) => _provider switch
        {
            AssemblyAi => $"https://api.assemblyai.com/v2/transcript/job-{job}",
            Gladia => $"https://api.gladia.io/v2/pre-recorded/job-{job}",
            Soniox => $"https://api.soniox.com/v1/transcriptions/job-{job}",
            _ => $"https://eu1.asr.api.speechmatics.com/v2/jobs/job-{job}?force=true",
        };

        public async Task<PluginTranscriptionResult> TranscribeAsync(
            string? language = "en", string? prompt = null, CancellationToken ct = default)
        {
            var run = Plugin.TranscribeAsync([1, 2, 3], language, false, prompt, ct);
            using var guard = new CancellationTokenSource(HangGuard);
            while (!run.IsCompleted)
            {
                if (Clock.HasTimerDueIn(s_poll))
                    Clock.Advance(s_poll);
                await Task.Delay(1, guard.Token);
            }

            return await run;
        }

        public Task<IStreamingSession> LiveAsync() =>
            Plugin.StartStreamingAsync("en", CancellationToken.None).WaitAsync(HangGuard);

        /// <summary>Finishes all jobs at the same moment, so the clock stands still once deletions start.</summary>
        public async Task TranscribeTogetherAsync(int count)
        {
            var arrived = 0;
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Server.OnPoll = async _ =>
            {
                if (Interlocked.Increment(ref arrived) == count)
                    release.SetResult();
                await release.Task;
                return Server.StatusAnswer("completed");
            };
            await Task.WhenAll(Enumerable.Range(0, count).Select(_ => TranscribeAsync()));
        }

        /// <summary>Cancels at the first status check of a job that goes on running.</summary>
        public async Task CancelAtPollAsync()
        {
            using var cts = new CancellationTokenSource();
            Server.Status = "running";
            Server.OnPoll = _ =>
            {
                Server.OnPoll = null;
                // ReSharper disable once AccessToDisposedClosure -- runs during TranscribeAsync, before cts is disposed.
                cts.Cancel();
                return Task.FromResult(Server.StatusAnswer("running"));
            };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TranscribeAsync(ct: cts.Token));
        }

        public Task FirstTriesAsync() =>
            (Plugin switch
            {
                AssemblyAiPlugin assemblyAi => assemblyAi.FirstCleanupTries,
                GladiaPlugin gladia => gladia.FirstCleanupTries,
                SonioxPlugin soniox => soniox.LastCleanupTask,
                _ => ((SpeechmaticsPlugin)Plugin).FirstCleanupTries,
            }).WaitAsync(HangGuard);

        /// <summary>
        ///     A request limit and the second retry both take 4 s. Moving the clock a little during each request
        ///     tells them apart for <see cref="WaitForRetryAsync" />.
        /// </summary>
        public void SeparateRetriesFromRequestLimits() =>
            Server.OnRequest = () => Clock.Advance(TimeSpan.FromMilliseconds(1));

        /// <summary>Waits for the wait that follows a new request.</summary>
        public async Task WaitForRetryAsync(TimeSpan dueIn)
        {
            await WaitUntilAsync(() => Server.Handled > _handled && Clock.HasTimerDueIn(dueIn));
            _handled = Server.Handled;
        }

        public async Task AdvancePastRetryAsync(TimeSpan dueIn)
        {
            await WaitForRetryAsync(dueIn);
            Clock.Advance(dueIn);
        }

        public Task WaitForTimerAsync(TimeSpan dueIn) => WaitUntilAsync(() => Clock.HasTimerDueIn(dueIn));

        public async Task AdvancePastAsync(TimeSpan dueIn)
        {
            await WaitForTimerAsync(dueIn);
            Clock.Advance(dueIn);
        }

        public Task WaitUntilSettledAsync() => WaitUntilAsync(() => Clock.ActiveTimerCount == 0);

        public void Dispose() => Plugin.Dispose();
    }

    private sealed class Server(string provider) : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, byte> _stored = new();
        private volatile string _status = "completed";
        private int _created;
        private int _deletions;
        private int _handled;

        /// <summary>What a status check says: running, completed or error.</summary>
        public string Status
        {
            get => _status;
            set => _status = value;
        }

        public string SocketUrl { get; set; } = "wss://api.gladia.io/v2/live?token=secret-token";

        public int Created => _created;
        public ICollection<string> Stored => _stored.Keys;
        public ConcurrentQueue<string> Deletes { get; } = [];
        public ConcurrentQueue<string> Keys { get; } = [];

        public string ResultUrl { get; set; } = "https://api.gladia.io/v2/pre-recorded/job";

        public Action? OnRequest { get; set; }
        // Counted after OnRequest, so the clock has moved by then.
        public int Handled => _handled;

        public Func<CancellationToken, Task>? OnUpload { get; set; }
        // Receives the creation request, by default whole.
        public Func<HttpContent, CancellationToken, Task>? OnBody { get; set; }
        // The job exists once this has answered; null lets the server go on.
        public Func<CancellationToken, Task<HttpResponseMessage?>>? OnCreate { get; set; }
        public Func<CancellationToken, Task<HttpResponseMessage>>? OnPoll { get; set; }
        // Gets the number of the request, counted over all jobs.
        public Func<int, CancellationToken, Task<HttpResponseMessage>>? OnDelete { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            // Soniox's uploaded file is deleted like a second job, at the same time. SonioxPluginTests covers it.
            if (request.Method == HttpMethod.Delete && path == "/v1/files/file-1")
                return await Answer(204);

            OnRequest?.Invoke();
            Interlocked.Increment(ref _handled);
            Assert.Equal(provider != Gladia, request.Headers.Contains("Authorization"));
            Keys.Enqueue(request.Headers.GetValues(provider == Gladia ? "x-gladia-key" : "Authorization").Single());
            switch (request.Method.Method)
            {
                case "POST" when path == "/v1/transcribe":
                    return await Answer(503);
                case "POST" when path is "/v2/upload" or "/v1/files":
                    if (OnUpload is { } upload)
                        await upload(cancellationToken);
                    return await Answer(200, """
                        {"id":"file-1","upload_url":"https://cdn.example/audio","audio_url":"https://cdn.example/audio"}
                        """);
                case "POST":
                    await (OnBody ?? (static (content, ct) => content.CopyToAsync(Stream.Null, ct)))(
                        request.Content!, cancellationToken);
                    if (OnCreate is { } create && await create(cancellationToken) is { } created)
                        return created;
                    var id = $"job-{Interlocked.Increment(ref _created)}";
                    _stored[id] = 0;
                    return await Answer(201, $$"""{"id":"{{id}}","result_url":"{{ResultUrl}}","url":"{{SocketUrl}}"}""");
                case "DELETE":
                    Deletes.Enqueue(request.RequestUri.AbsoluteUri);
                    var attempt = Interlocked.Increment(ref _deletions);
                    var deleted = OnDelete is { } delete ? await delete(attempt, cancellationToken) : await Answer(200);
                    if (deleted.IsSuccessStatusCode)
                        _stored.TryRemove(path[(path.LastIndexOf('/') + 1)..], out _);
                    return deleted;
                default:
                    if (path.EndsWith("/transcript", StringComparison.Ordinal))
                        return await Answer(200, """
                            {"text":"hello","results":[{"type":"word","alternatives":[{"content":"hello"}]}]}
                            """);
                    return OnPoll is { } poll ? await poll(cancellationToken) : StatusAnswer(Status);
            }
        }

        public HttpResponseMessage StatusAnswer(string status) => Answer(200, (provider, status) switch
        {
            (AssemblyAi, "running") => """{"status":"processing"}""",
            (AssemblyAi, "error") => """{"status":"error","error":"bad audio"}""",
            (AssemblyAi, _) => """{"status":"completed","text":"hello"}""",
            (Gladia or Soniox, "running") => """{"status":"processing"}""",
            (Gladia or Soniox, "error") => """{"status":"error","error_message":"bad audio"}""",
            (Gladia, _) => """{"status":"done","result":{"transcription":{"full_transcript":"hello"}}}""",
            (Soniox, _) => """{"status":"completed"}""",
            (_, "running") => """{"job":{"status":"running"}}""",
            (_, "error") => """{"job":{"status":"rejected","errors":[{"message":"bad audio"}]}}""",
            _ => """{"job":{"status":"done"}}""",
        }).Result;
    }
}
