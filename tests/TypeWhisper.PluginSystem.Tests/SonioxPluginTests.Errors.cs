using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using TypeWhisper.Plugin.Soniox;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.PluginSystem.Tests;

// What a failed job and a failed key check tell the user.
public partial class SonioxPluginTests
{
    private const string NoCredit = "Your organization has no credit left. Add funds in the Soniox console.";

    public static TheoryData<string, string, string> FailedJobs => new()
    {
        { "error", NoCredit, NoCredit },
        { "failed", NoCredit, NoCredit },
        { "FAILED", NoCredit, NoCredit },
        { "error", "Key soniox-key\n is blocked", "Key [redacted] is blocked" },
        { "failed", new string('x', 5000), "xxx" },
        // The key sits across the cut, so it must go before the text is shortened.
        { "error", new string('x', 265) + "soniox-key" + new string('y', 100), new string('x', 265) + "[reda…" },
    };

    [Theory]
    [MemberData(nameof(FailedJobs))]
    public async Task TranscribeAsync_ReportsAFailedJobAsAReadableProviderError(string status, string message, string expected)
    {
        var requests = new List<string>();
        var handler = new CapturingHandler((request, _) =>
        {
            lock (requests)
                requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return (request.Method.Method, request.RequestUri!.AbsolutePath) switch
            {
                ("POST", "/v1/files") => JsonResponse("""{ "id": "file-1" }"""),
                ("POST", "/v1/transcriptions") => JsonResponse("""{ "id": "job-1", "status": "queued" }"""),
                ("GET", JobPath) => JsonResponse(JsonSerializer.Serialize(new { status, error_message = message })),
                ("DELETE", _) => NoContentResponse(),
                _ => throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}"),
            };
        });
        using var sut = new SonioxPlugin(new HttpClient(handler), pollDelay: TimeSpan.Zero, maxPollAttempts: 3);
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } });

        var ex = await Assert.ThrowsAsync<PluginRequestException>(() =>
            sut.TranscribeAsync([1, 2, 3], "en", translate: false, prompt: null, CancellationToken.None));
        await sut.LastCleanupTask;

        Assert.StartsWith($"Soniox transcription failed: {expected}", ex.Message);
        Assert.InRange(ex.Message.Length, 1, 300);
        Assert.DoesNotContain("soniox", ex.Message["Soniox".Length..].Replace(NoCredit, "", StringComparison.Ordinal));
        // Another kind, or a status, would make the host retry or split the recording and bill more jobs.
        Assert.Equal(PluginRequestFailureKind.InvalidRequest, ex.FailureKind);
        Assert.Null(ex.HttpStatusCode);
        Assert.False(ex.IsTransient);
        Assert.Equal(
            [$"DELETE {FilePath}", $"DELETE {JobPath}", $"GET {JobPath}", "POST /v1/files", "POST /v1/transcriptions"],
            requests.Order(StringComparer.Ordinal));
    }

    // One answer per region in probe order (us, eu, jp, in): a status, "denied" for a 403 that names
    // the missing permission, "network" or "timeout".
    [Theory]
    [InlineData("401 401 401 401", "Settings.ApiKeyRejected")]
    [InlineData("denied 401 401 401", "Settings.ApiKeyMissingModelListing")]
    [InlineData("401 401 401 denied", "Settings.ApiKeyMissingModelListing")]
    [InlineData("network denied 503 404", "Settings.ApiKeyMissingModelListing")]
    [InlineData("401 network 401 401", "Settings.ApiKeyUnavailable")]
    [InlineData("401 401 timeout 401", "Settings.ApiKeyUnavailable")]
    [InlineData("408 401 401 401", "Settings.ApiKeyUnavailable")]
    [InlineData("401 429 401 401", "Settings.ApiKeyUnavailable")]
    [InlineData("401 401 500 401", "Settings.ApiKeyUnavailable")]
    [InlineData("401 401 401 503", "Settings.ApiKeyUnavailable")]
    [InlineData("404 503 401 403", "Settings.ApiKeyUnavailable")]
    [InlineData("network network network network", "Settings.ApiKeyUnavailable")]
    [InlineData("403 401 401 401", "Settings.ApiKeyInvalid")]
    [InlineData("401 401 401 404", "Settings.ApiKeyInvalid")]
    [InlineData("denied network 401 200", "Settings.ApiKeyValidRegionSwitched")]
    [InlineData("403 401 401 200", "Settings.ApiKeyValidRegionSwitched")]
    public async Task ValidateAsync_ExplainsTheAnswersOfAllRegions(string answers, string expected)
    {
        var remaining = new Queue<string>(answers.Split(' '));
        var hosts = new List<string>();
        var handler = new AsyncCapturingHandler(async (request, _, ct) =>
        {
            hosts.Add(request.RequestUri!.Host);
            switch (remaining.Dequeue())
            {
                case "network":
                    throw new HttpRequestException("Connection refused");
                case "timeout":
                    await Task.Delay(Timeout.Infinite, ct);
                    throw new InvalidOperationException("Unreachable");
                case "denied":
                    return JsonResponse(
                        """{ "status_code": 403, "error_type": "permission_denied", "message": "Missing permission" }""",
                        HttpStatusCode.Forbidden);
                case "403":
                    var page = JsonResponse("<html>Forbidden</html>", HttpStatusCode.Forbidden);
                    page.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html") { CharSet = "unknown" };
                    return page;
                case var status:
                    return JsonResponse("{}", (HttpStatusCode)int.Parse(status));
            }
        });
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "soniox-key" } };
        using var sut = new SonioxPlugin(
            new HttpClient(handler),
            // Long enough for the other answers; only the "timeout" case waits for it.
            regionProbeTimeout: TimeSpan.FromSeconds(answers.Contains("timeout", StringComparison.Ordinal) ? 1 : 30));
        await sut.ActivateAsync(host);

        var result = await sut.ValidateAsync();

        var valid = expected == "Settings.ApiKeyValidRegionSwitched";
        Assert.Equal(expected, result?.Message);
        Assert.Equal(valid, result?.IsSuccess);
        Assert.Equal(["api.soniox.com", "api.eu.soniox.com", "api.jp.soniox.com", "api.in.soniox.com"], hosts);
        Assert.Equal(valid ? "in" : null, host.GetSetting<string>("region"));
        if (!valid)
            Assert.Equal(0, host.SetSettingCount);
    }

    [Fact]
    public void Localization_ExplainsAFailedKeyCheckInEveryLanguage()
    {
        string[] languages = ["en", "de", "es", "ja", "ru", "zh"];
        string[] keys = ["Settings.ApiKeyRejected", "Settings.ApiKeyMissingModelListing", "Settings.ApiKeyUnavailable"];
        foreach (var key in keys)
        {
            var texts = languages
                .Select(language => LoadLocalization(language).GetProperty(key).GetString())
                .ToList();
            Assert.Equal(6, texts.Distinct().Count());
            if (key == "Settings.ApiKeyMissingModelListing")
                Assert.All(texts, text => Assert.Contains("Model listing", text));
        }
    }
}
