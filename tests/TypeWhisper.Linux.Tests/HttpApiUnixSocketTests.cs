using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting.Internal;
using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.HistorySearch;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Vocabulary;
using TypeWhisper.Linux.Tests.Vocabulary;
using TypeWhisper.PluginSDK.Processes;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed partial class HttpApiUnixSocketTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"terms\":null}")]
    [InlineData("{\"term\":\"x\"}")]
    [InlineData("{\"terms\":[null]}")]
    [InlineData("{\"terms\":[\"first\",null],\"replace\":true}")]
    public async Task PutDictionaryTerms_RejectsMissingOrNullTermsWithoutChangingDictionary(string body)
    {
        var dictionary = new Mock<IDictionaryService>(MockBehavior.Strict);
        using var fixture = new ApiFixture(dictionary: dictionary.Object);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await client.PutAsync("/v1/dictionary/terms", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains("terms", json.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        dictionary.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task TextProcessRoute_IsListedAndRequiresBearer()
    {
        Assert.True(HttpApiRoutes.Contains("POST", "/v1/text/process"));
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: false);
        using var content = new StringContent("""{"text":"hello"}""", Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/v1/text/process", content);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("", "Missing JSON body")]
    [InlineData("{not json", "Invalid JSON body")]
    [InlineData("{}", "Missing required field: text")]
    [InlineData("""{"text":"   "}""", "Missing required field: text")]
    public async Task TextProcessRoute_RejectsInvalidBodiesBeforeProcessing(string body, string error)
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/v1/text/process", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(error, json.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task TextProcessRoute_RejectsInvalidLanguageSelection()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = new StringContent("""{"text":"twenty one","language":"not-a-tag"}""", Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/v1/text/process", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_language_selection", json.RootElement.GetProperty("reason").GetString());
    }

    private static readonly string[] s_helloWorld = ["Hello", "World"];

    [Fact]
    public async Task RecorderRoutesRoundTripWithFakeCapture()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        var startSources = new List<RecorderStartSource>();
        fixture.Recorder.RecordingStarted += args => startSources.Add(args.Source);
        using var start = await client.PostAsync("/v1/recorder/start", null);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        Assert.Equal([RecorderStartSource.Api], startSources);
        using var started = JsonDocument.Parse(await start.Content.ReadAsStringAsync());
        Assert.Equal("recording", started.RootElement.GetProperty("status").GetString());
        var id = started.RootElement.GetProperty("id").GetString();
        Assert.True(Guid.TryParse(id, out _));
        fixture.Audio.ProcessAudioBufferForTest([0.1f, -0.1f, 0.2f, -0.2f]);
        using var active = JsonDocument.Parse(await client.GetStringAsync("/v1/recorder/status"));
        Assert.True(active.RootElement.GetProperty("recording").GetBoolean());
        Assert.Equal("recording", active.RootElement.GetProperty("state").GetString());
        using var stop = await client.PostAsync("/v1/recorder/stop", null);
        Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
        using var stopped = JsonDocument.Parse(await stop.Content.ReadAsStringAsync());
        var output = stopped.RootElement.GetProperty("output_file").GetString();
        Assert.True(File.Exists(output));
        using var session = JsonDocument.Parse(await client.GetStringAsync($"/v1/recorder/session?id={id}"));
        Assert.Equal("completed", session.RootElement.GetProperty("status").GetString());
        Assert.Equal(output, session.RootElement.GetProperty("output_file").GetString());
        Assert.False(session.RootElement.TryGetProperty("error", out _));
        using var idle = JsonDocument.Parse(await client.GetStringAsync("/v1/recorder/status"));
        Assert.False(idle.RootElement.GetProperty("recording").GetBoolean());
    }

    [Theory]
    [InlineData("POST", "start")]
    [InlineData("POST", "stop")]
    [InlineData("GET", "status")]
    [InlineData("GET", "session")]
    public async Task RecorderRoutesRequireBearer(string method, string route)
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: false);
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/v1/recorder/{route}");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task RecorderStartWhileSessionActiveReturns409()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var first = await client.PostAsync("/v1/recorder/start", null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var second = await client.PostAsync("/v1/recorder/start", null);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        fixture.Audio.ProcessAudioBufferForTest([0.1f]);
        using var stop = await client.PostAsync("/v1/recorder/stop", null);
        Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
        using var again = await client.PostAsync("/v1/recorder/stop", null);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

#pragma warning disable CA1416 // TypeWhisper.Linux is a Linux-only assembly.
    [Fact]
    public async Task RecorderSaveFailure_IsExplainedAndBlocksStartUntilItIsSaved()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var start = await client.PostAsync("/v1/recorder/start", null);
        using var started = JsonDocument.Parse(await start.Content.ReadAsStringAsync());
        var id = started.RootElement.GetProperty("id").GetString();
        fixture.Audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        File.SetUnixFileMode(fixture.RecordingDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            using var stop = await client.PostAsync("/v1/recorder/stop", null);
            Assert.Equal(HttpStatusCode.InternalServerError, stop.StatusCode);
            using var stopped = JsonDocument.Parse(await stop.Content.ReadAsStringAsync());
            Assert.Equal("Failed to save recording", stopped.RootElement.GetProperty("error").GetString());
            Assert.Equal("failed", stopped.RootElement.GetProperty("status").GetString());
            Assert.Equal("no_permission", stopped.RootElement.GetProperty("reason").GetString());

            using var status = JsonDocument.Parse(await client.GetStringAsync("/v1/recorder/status"));
            Assert.False(status.RootElement.GetProperty("recording").GetBoolean());
            Assert.Equal("idle", status.RootElement.GetProperty("state").GetString());
            Assert.True(status.RootElement.GetProperty("unsaved_recording").GetBoolean());

            using var refused = await client.PostAsync("/v1/recorder/start", null);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("could not be saved", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(
                fixture.RecordingDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        }

        using var next = await client.PostAsync("/v1/recorder/start", null);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        using var session = JsonDocument.Parse(await client.GetStringAsync($"/v1/recorder/session?id={id}"));
        Assert.Equal("completed", session.RootElement.GetProperty("status").GetString());
        Assert.True(File.Exists(session.RootElement.GetProperty("output_file").GetString()));
        using var active = JsonDocument.Parse(await client.GetStringAsync("/v1/recorder/status"));
        Assert.False(active.RootElement.GetProperty("unsaved_recording").GetBoolean());
    }
#pragma warning restore CA1416

    [Theory]
    [InlineData("", HttpStatusCode.BadRequest)]
    [InlineData("?id=invalid", HttpStatusCode.BadRequest)]
    [InlineData("?id=12345678-1234-1234-1234-123456789abc", HttpStatusCode.NotFound)]
    [InlineData("?id=12345678-1234-1234-1234-123456789abc&extra=1", HttpStatusCode.BadRequest)]
    [InlineData("?id=12345678-1234-1234-1234-123456789abc&id=12345678-1234-1234-1234-123456789abc", HttpStatusCode.BadRequest)]
    public async Task RecorderSessionValidation(string query, HttpStatusCode expected)
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var response = await client.GetAsync("/v1/recorder/session" + query);
        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData("?mic=true", "")]
    [InlineData("", "{}")]
    [InlineData("", " ")]
    public async Task RecorderStartRejectsParameters(string query, string body)
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = new StringContent(body);
        using var response = await client.PostAsync("/v1/recorder/start" + query, content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(fixture.Recorder.IsSessionActive);
    }

    [Fact]
    public async Task ModelLoadActivatesWithoutChangingSelection()
    {
        var engine = new DownloadableTranscriptionEngine();
        using var fixture = new ApiFixture(transcriptionEngine: engine);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = new StringContent("""{"engine":"DOWNLOADABLE","model":"other"}""", Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/v1/models/load", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var fullId = ModelManagerService.GetPluginModelId(engine.PluginId, "other");
        Assert.Equal("ready", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(engine.ProviderId, json.RootElement.GetProperty("engine").GetString());
        Assert.Equal("other", json.RootElement.GetProperty("model").GetString());
        Assert.Equal(fullId, json.RootElement.GetProperty("fullId").GetString());
        Assert.Equal(1, engine.LoadCount);
        using var statusResponse = await client.GetAsync("/v1/status");
        using var status = JsonDocument.Parse(await statusResponse.Content.ReadAsStringAsync());
        Assert.Equal(fullId, status.RootElement.GetProperty("active_model").GetString());
        using var modelsResponse = await client.GetAsync("/v1/models");
        using var models = JsonDocument.Parse(await modelsResponse.Content.ReadAsStringAsync());
        Assert.Equal("test", Assert.Single(models.RootElement.GetProperty("models").EnumerateArray(),
            model => model.GetProperty("selected").GetBoolean()).GetProperty("id").GetString());
    }

    [Theory]
    [InlineData("", HttpStatusCode.BadRequest)]
    [InlineData("{", HttpStatusCode.BadRequest)]
    [InlineData("{}", HttpStatusCode.BadRequest)]
    [InlineData("{\"engine\":\"\"}", HttpStatusCode.BadRequest)]
    [InlineData("[]", HttpStatusCode.BadRequest)]
    [InlineData("null", HttpStatusCode.BadRequest)]
    [InlineData("{\"engine\":123}", HttpStatusCode.BadRequest)]
    [InlineData("{\"engine\":\"downloadable\",\"model\":false}", HttpStatusCode.BadRequest)]
    [InlineData("{\"engine\":\"downloadable\",\"engine\":\"downloadable\"}", HttpStatusCode.BadRequest)]
    [InlineData("{\"engine\":\"missing\"}", HttpStatusCode.NotFound)]
    [InlineData("{\"engine\":\"downloadable\",\"model\":\"missing\"}", HttpStatusCode.NotFound)]
    public async Task ModelLoadRejectsInvalidRequests(string body, HttpStatusCode expected)
    {
        var engine = new DownloadableTranscriptionEngine();
        using var fixture = new ApiFixture(transcriptionEngine: engine);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/v1/models/load", content);
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(0, engine.LoadCount);
    }

    [Theory]
    [InlineData("", HttpStatusCode.Conflict, 0)]
    [InlineData("?await_download=YES", HttpStatusCode.OK, 1)]
    [InlineData("?await_download=invalid", HttpStatusCode.BadRequest, 0)]
    public async Task ModelLoadOnlyDownloadsWhenRequested(string query, HttpStatusCode expected, int downloads)
    {
        var engine = new DownloadableTranscriptionEngine { Downloaded = false };
        using var fixture = new ApiFixture(transcriptionEngine: engine);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = new StringContent("""{"engine":"downloadable"}""", Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/v1/models/load" + query, content);
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(downloads, engine.DownloadCount);
        Assert.Equal(downloads, engine.LoadCount);
        if (expected == HttpStatusCode.Conflict)
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("Model is not downloaded", json.RootElement.GetProperty("error").GetString());
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("?await_download=1")]
    public async Task ModelLoadReportsUnconfiguredCloudEngine(string query)
    {
        var engine = new UnconfiguredCloudTranscriptionEngine();
        using var fixture = new ApiFixture(transcriptionEngine: engine);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = new StringContent("""{"engine":"test-cloud"}""", Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/v1/models/load" + query, content);

        await AssertProviderNotConfiguredAsync(response);
        Assert.Null(fixture.Models.ActiveModelId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalFileEndpointReportsUnconfiguredCloudEngine(bool awaitDownload)
    {
        var engine = new UnconfiguredCloudTranscriptionEngine();
        using var fixture = new ApiFixture(
            transcriptionEngine: engine,
            audioProbeResult: new ProcessRunOutcome(
                ProcessRunStatus.Exited, 0, [0, 1, 2, 3], [], ProcessOutputStatus.Complete, null));
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = new StringContent(
            JsonSerializer.Serialize(new
            {
                path = fixture.CreateSupportedAudioFile(),
                engine = engine.ProviderId,
                await_download = awaitDownload,
            }),
            Encoding.UTF8,
            "application/json");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        await AssertProviderNotConfiguredAsync(response);
        Assert.Equal(0, engine.Calls);
    }

    public static TheoryData<string, string> ModelDownloadFailures => new()
    {
        { "not-found", "The model download failed: the server answered HTTP 404." },
        { "unreachable", "The model download failed: the connection to the server failed or was interrupted." },
        { "cut", "The model download failed: the connection to the server failed or was interrupted." },
        { "reset", "The model download failed: the connection to the server failed or was interrupted." },
        { "incomplete", "The model download failed: the connection to the server failed or was interrupted." },
        { "stalled", "The model download failed: the server stopped responding." },
        { "http-timeout", "The model download failed: the server stopped responding." },
        { "rejected", "The model download failed: the downloaded files did not pass verification. Please retry the download." },
        { "disk-full", "The model download failed: there is not enough disk space." },
        { "stopped", "The model download was stopped before it finished." },
    };

    // The messages name a path and a URL so a response that echoes one fails the exact comparison.
    private static Exception CreateDownloadFailure(string kind)
    {
        const string detail = "/home/someone/model.bin from https://models.example/?token=secret";
        return kind switch
        {
            "not-found" => new HttpRequestException(detail, null, HttpStatusCode.NotFound),
            "unreachable" => new HttpRequestException(detail),
            "cut" => new HttpIOException(HttpRequestError.ResponseEnded, detail),
            "reset" => new IOException(detail, new SocketException((int)SocketError.ConnectionReset)),
            "incomplete" => new EndOfStreamException(detail),
            "stalled" => new TimeoutException(detail),
            "http-timeout" => new TaskCanceledException(detail, new TimeoutException()),
            "rejected" => new InvalidDataException(detail),
            "disk-full" => new IOException(detail, 28),
            "stopped" => new OperationCanceledException(detail),
            "local-io" => new IOException(detail),
            "bug" => new InvalidOperationException(detail),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    [Theory]
    [MemberData(nameof(ModelDownloadFailures))]
    public async Task ModelLoadReportsDownloadFailure(string kind, string expectedError)
    {
        var engine = new DownloadableTranscriptionEngine
        {
            Downloaded = false,
            DownloadFailure = CreateDownloadFailure(kind),
        };
        using var fixture = new ApiFixture(transcriptionEngine: engine);
        fixture.Start();

        using var response = await PostModelLoadAsync(fixture);

        await AssertModelDownloadFailedAsync(response, expectedError);
        Assert.Equal(1, engine.DownloadCount);
        Assert.Equal(0, engine.LoadCount);
    }

    [Theory]
    [MemberData(nameof(ModelDownloadFailures))]
    public async Task LocalFileEndpointReportsDownloadFailure(string kind, string expectedError)
    {
        var engine = new DownloadableTranscriptionEngine
        {
            Downloaded = false,
            DownloadFailure = CreateDownloadFailure(kind),
        };
        using var fixture = CreateDecodingFixture(engine);
        fixture.Start();

        using var response = await PostLocalFileAsync(fixture, engine);

        await AssertModelDownloadFailedAsync(response, expectedError);
        Assert.Equal(1, engine.DownloadCount);
        Assert.Equal(0, engine.LoadCount);
    }

    [Fact]
    public async Task LocalFileEndpointReportsDownloadFailureWhenAQueuedDeleteRunsFirst()
    {
        var engine = new DownloadableTranscriptionEngine { DownloadFailure = CreateDownloadFailure("not-found") };
        using var fixture = CreateDecodingFixture(engine);
        fixture.Start();
        var lease = await fixture.Models.AcquireTranscriptionAsync(
            ModelManagerService.GetPluginModelId(engine.PluginId, "other"));
        var delete = fixture.Models.DeleteModelAsync(ModelManagerService.GetPluginModelId(engine.PluginId, "test"));
        engine.FilesChecked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var request = PostLocalFileAsync(fixture, engine);
        // The request has seen the files that the delete, ahead of it in the queue, then removes.
        await engine.FilesChecked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await lease.DisposeAsync();
        await delete;

        using var response = await request;
        await AssertModelDownloadFailedAsync(response, "The model download failed: the server answered HTTP 404.");
    }

    [Theory]
    [InlineData("local-io", false)]
    [InlineData("local-io", true)]
    [InlineData("bug", false)]
    [InlineData("bug", true)]
    public async Task UnknownDownloadExceptionStaysAGenericInternalError(string kind, bool transcribe)
    {
        var engine = new DownloadableTranscriptionEngine
        {
            Downloaded = false,
            DownloadFailure = CreateDownloadFailure(kind),
        };
        using var fixture = CreateDecodingFixture(engine);
        fixture.Start();

        using var response = transcribe
            ? await PostLocalFileAsync(fixture, engine)
            : await PostModelLoadAsync(fixture);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("""{"error":"Internal server error"}""", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task LoadFailureAfterADownloadIsNotReportedAsADownloadFailure()
    {
        var engine = new DownloadableTranscriptionEngine
        {
            Downloaded = false,
            LoadFailure = CreateDownloadFailure("rejected"),
        };
        using var fixture = new ApiFixture(transcriptionEngine: engine);
        fixture.Start();

        using var response = await PostModelLoadAsync(fixture);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(1, engine.DownloadCount);
        Assert.Equal(1, engine.LoadCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientCancellationIsNotReportedAsADownloadFailure(bool transcribe)
    {
        var marker = Guid.NewGuid().ToString("N");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Some plugins surface a cancelled transfer as a network error.
        var engine = new DownloadableTranscriptionEngine
        {
            Downloaded = false,
            Download = async ct =>
            {
                started.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    throw new HttpRequestException(marker);
                }
            },
        };
        using var fixture = CreateDecodingFixture(engine);
        fixture.Start();
        using var log = new MarkerTraceListener(marker);
        Trace.Listeners.Add(log);
        try
        {
            using var client = new CancellationTokenSource();
            var request = transcribe
                ? PostLocalFileAsync(fixture, engine, client.Token)
                : PostModelLoadAsync(fixture, client.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            await client.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

            var logged = await log.FirstMatch.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            Assert.StartsWith("[HttpApiService] Request failed:", logged, StringComparison.Ordinal);
        }
        finally
        {
            Trace.Listeners.Remove(log);
        }
    }

    private sealed class MarkerTraceListener(string marker) : TraceListener
    {
        private readonly TaskCompletionSource<string> _firstMatch =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> FirstMatch => _firstMatch.Task;

        public override void Write(string? message) => WriteLine(message);

        public override void WriteLine(string? message)
        {
            if (message?.Contains(marker, StringComparison.Ordinal) == true)
            {
                _firstMatch.TrySetResult(message);
            }
        }
    }

    [Fact]
    public async Task UploadMissingModelExplainsTheDownloadQueryParameter()
    {
        var engine = new DownloadableTranscriptionEngine { Downloaded = false };
        using var fixture = CreateDecodingFixture(engine);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = new ByteArrayContent([1, 2, 3]);
        content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");

        using var response = await client.PostAsync("/v1/transcribe", content);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains("await_download=1 to the URL query string", json.RootElement.GetProperty("error").GetString());
        Assert.Equal(0, engine.LoadCount);
    }

    [Fact]
    public async Task LocalFileMissingModelExplainsBothJsonAndCliDownloadOptions()
    {
        var engine = new DownloadableTranscriptionEngine { Downloaded = false };
        using var fixture = CreateDecodingFixture(engine);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = new StringContent(
            JsonSerializer.Serialize(new { path = fixture.CreateSupportedAudioFile(), engine = engine.ProviderId }),
            Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = json.RootElement.GetProperty("error").GetString();
        Assert.Contains("\"await_download\": true", error);
        Assert.Contains("--await-download", error);
        Assert.DoesNotContain("await_download=1", error);
        Assert.Equal(0, engine.LoadCount);
    }

    private static ApiFixture CreateDecodingFixture(ITranscriptionEngineRole engine) =>
        new(
            transcriptionEngine: engine,
            audioProbeResult: new ProcessRunOutcome(
                ProcessRunStatus.Exited, 0, [0, 1, 2, 3], [], ProcessOutputStatus.Complete, null));

    private static async Task<HttpResponseMessage> PostModelLoadAsync(ApiFixture fixture, CancellationToken ct = default)
    {
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = new StringContent("""{"engine":"downloadable"}""", Encoding.UTF8, "application/json");
        return await client.PostAsync("/v1/models/load?await_download=true", content, ct);
    }

    private static async Task<HttpResponseMessage> PostLocalFileAsync(
        ApiFixture fixture, ITranscriptionEngineRole engine, CancellationToken ct = default)
    {
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = new StringContent(
            JsonSerializer.Serialize(new
            {
                path = fixture.CreateSupportedAudioFile(),
                engine = engine.ProviderId,
                await_download = true,
            }),
            Encoding.UTF8,
            "application/json");
        return await client.PostAsync("/v1/transcribe/local-file", content, ct);
    }

    private static async Task AssertModelDownloadFailedAsync(HttpResponseMessage response, string expectedError)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("model_download_failed", json.RootElement.GetProperty("reason").GetString());
        Assert.Equal(expectedError, json.RootElement.GetProperty("error").GetString());
    }

    private static async Task AssertProviderNotConfiguredAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("provider_not_configured", json.RootElement.GetProperty("reason").GetString());
        Assert.Equal(
            "Test cloud is not configured. Add its credentials in the plugin settings.",
            json.RootElement.GetProperty("error").GetString());
    }

    private sealed class UnconfiguredCloudTranscriptionEngine : ITranscriptionEngineRole
    {
        public int Calls { get; private set; }
        public string PluginId => "test-cloud";
        public string ProviderId => "test-cloud";
        public string ProviderDisplayName => "Test cloud";
        public bool IsConfigured => false;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels => [new(SelectedModelId, "Test")];
        public string SelectedModelId => "test";
        public bool SupportsTranslation => false;

        public void SelectModel(string modelId) { }
        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new PluginTranscriptionResult("transcribed", "en", 1));
        }
    }

    [Fact]
    public async Task ModelUnloadThenDeleteRemovesOnlyUnloadedFiles()
    {
        var engine = new DownloadableTranscriptionEngine();
        using var fixture = new ApiFixture(transcriptionEngine: engine);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = new StringContent("""{"engine":"downloadable","model":"other"}""", Encoding.UTF8, "application/json");
        using var load = await client.PostAsync("/v1/models/load", content);
        Assert.Equal(HttpStatusCode.OK, load.StatusCode);
        using var loadedDelete = await client.DeleteAsync("/v1/models?engine=downloadable&model=other");
        Assert.Equal(HttpStatusCode.Conflict, loadedDelete.StatusCode);
        using var error = JsonDocument.Parse(await loadedDelete.Content.ReadAsStringAsync());
        Assert.Equal("Unload the model first", error.RootElement.GetProperty("error").GetString());
        Assert.Equal(0, engine.UnloadCount);
        Assert.Equal(0, engine.DeleteCount);
        using var unload = await client.PostAsync("/v1/models/unload", null);
        Assert.Equal(HttpStatusCode.OK, unload.StatusCode);
        using var unloaded = JsonDocument.Parse(await unload.Content.ReadAsStringAsync());
        Assert.Equal("unloaded", unloaded.RootElement.GetProperty("status").GetString());
        Assert.Equal("other", unloaded.RootElement.GetProperty("model").GetString());
        Assert.Equal(engine.ProviderId, unloaded.RootElement.GetProperty("engine").GetString());
        Assert.Equal(1, engine.UnloadCount);
        Assert.Null(fixture.Models.ActiveModelId);
        using var delete = await client.DeleteAsync("/v1/models?engine=downloadable&model=other");
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        using var deleted = JsonDocument.Parse(await delete.Content.ReadAsStringAsync());
        Assert.Equal("deleted", deleted.RootElement.GetProperty("status").GetString());
        Assert.Equal("other", deleted.RootElement.GetProperty("model").GetString());
        Assert.Equal(engine.ProviderId, deleted.RootElement.GetProperty("engine").GetString());
        Assert.Equal(1, engine.DeleteCount);
    }

    [Theory]
    [InlineData("", HttpStatusCode.OK)]
    [InlineData("{}", HttpStatusCode.OK)]
    [InlineData("{\"engine\":\"downloadable\"}", HttpStatusCode.OK)]
    [InlineData("{\"engine\":\"missing\"}", HttpStatusCode.NotFound)]
    [InlineData("[]", HttpStatusCode.BadRequest)]
    [InlineData("{\"engine\":\"downloadable\",\"engine\":\"downloadable\"}", HttpStatusCode.BadRequest)]
    public async Task ModelUnloadWhenNothingLoaded(string body, HttpStatusCode expected)
    {
        using var fixture = new ApiFixture(transcriptionEngine: new DownloadableTranscriptionEngine());
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/v1/models/unload", content);
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("model").ValueKind);
            Assert.Equal("unloaded", json.RootElement.GetProperty("status").GetString());
        }
    }

    [Fact]
    public async Task ModelUnloadRejectsDifferentEngine()
    {
        var engine = new DownloadableTranscriptionEngine();
        var other = new SegmentedTranscriptionEngine();
        using var fixture = new ApiFixture(transcriptionEngines: [engine, other]);
        await fixture.Models.LoadModelAsync(ModelManagerService.GetPluginModelId(engine.PluginId, "test"));
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = new StringContent(JsonSerializer.Serialize(new { engine = other.ProviderId }), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/v1/models/unload", content);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("That engine has no loaded model", json.RootElement.GetProperty("error").GetString());
        Assert.Equal(0, engine.UnloadCount);
    }

    [Fact]
    public async Task ModelLoadWithAFormerModelIdLoadsTheCurrentModel()
    {
        var engine = new DownloadableTranscriptionEngine();
        using var fixture = new ApiFixture(transcriptionEngine: engine);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = new StringContent("""{"engine":"downloadable","model":"other-retired"}""", Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/v1/models/load", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("other", json.RootElement.GetProperty("model").GetString());
        Assert.Equal(ModelManagerService.GetPluginModelId(engine.PluginId, "other"), fixture.Models.ActiveModelId);
    }

    [Theory]
    [InlineData(null, "other-retired", "plugin:test.downloadable:other")]
    [InlineData(null, "plugin:test.downloadable:other-retired", "plugin:test.downloadable:other")]
    [InlineData("downloadable", "other-retired", "plugin:test.downloadable:other")]
    // A provider that offers the ID now wins over one that lists it as former.
    [InlineData(null, "shared-id", "plugin:test-shared:shared-id")]
    public void RequestedFormerModelIdsResolveToTheCurrentModel(string? engine, string model, string expected)
    {
        using var fixture = new ApiFixture(
            transcriptionEngines: [new DownloadableTranscriptionEngine(), new SharedIdTranscriptionEngine()]);

        Assert.Equal(expected, fixture.Service.ResolveRequestedModelId(engine, model));
    }

    [Fact]
    public async Task ARetiredGlobalSelectionCountsAsItsCurrentModel()
    {
        var engine = new DownloadableTranscriptionEngine();
        using var fixture = new ApiFixture(transcriptionEngine: engine);
        fixture.Settings.Object.Update(settings => settings with
        {
            SelectedModelId = ModelManagerService.GetPluginModelId(engine.PluginId, "other-retired"),
        });
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);

        Assert.Equal(
            ModelManagerService.GetPluginModelId(engine.PluginId, "other"),
            fixture.Service.ResolveRequestedModelId(null, null)
        );
        using var list = JsonDocument.Parse(await client.GetStringAsync("/v1/models"));
        Assert.True(list.RootElement.GetProperty("models").EnumerateArray()
            .Single(model => model.GetProperty("id").GetString() == "other").GetProperty("selected").GetBoolean());
        using var response = await client.DeleteAsync("/v1/models?engine=downloadable&model=other");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(0, engine.DeleteCount);
    }

    private sealed class SharedIdTranscriptionEngine : ITranscriptionEngineRole
    {
        public string PluginId => "test-shared";
        public string ProviderId => "test-shared";
        public string ProviderDisplayName => "Test shared";
        public bool IsConfigured => true;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels => [new("shared-id", "Shared")];
        public string SelectedModelId => "shared-id";
        public bool SupportsTranslation => false;

        public void SelectModel(string modelId) { }

        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct) =>
            Task.FromResult(new PluginTranscriptionResult("shared", "en", 1));
    }

    [Theory]
    [InlineData("?engine=downloadable&model=test", true, HttpStatusCode.Conflict, "The selected model cannot be deleted")]
    [InlineData("?engine=downloadable&model=other", false, HttpStatusCode.NotFound, "Downloaded model not found")]
    [InlineData("?engine=downloadable", true, HttpStatusCode.BadRequest, "Both 'engine' and 'model' are required.")]
    [InlineData("?model=other", true, HttpStatusCode.BadRequest, "Both 'engine' and 'model' are required.")]
    [InlineData("?engine=missing&model=other", true, HttpStatusCode.NotFound, "Unknown engine: missing")]
    [InlineData("?engine=downloadable&model=missing", true, HttpStatusCode.NotFound, "Unknown model for engine downloadable: missing")]
    public async Task ModelDeleteRejectsProtectedOrMissingModels(string query, bool downloaded, HttpStatusCode expected, string message)
    {
        var engine = new DownloadableTranscriptionEngine { Downloaded = downloaded };
        using var fixture = new ApiFixture(transcriptionEngine: engine);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var response = await client.DeleteAsync("/v1/models" + query);
        Assert.Equal(expected, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(message, json.RootElement.GetProperty("error").GetString());
        Assert.Equal(0, engine.DeleteCount);
    }

    [Theory]
    [InlineData("POST", "/v1/models/load")]
    [InlineData("POST", "/v1/models/unload")]
    [InlineData("DELETE", "/v1/models?engine=downloadable&model=other")]
    public async Task ModelOperationsReturnBusyWhileTranscriptionLeaseIsHeld(string method, string path)
    {
        var engine = new DownloadableTranscriptionEngine();
        using var fixture = new ApiFixture(transcriptionEngine: engine);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        await using (await fixture.Models.AcquireTranscriptionAsync())
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            request.Content = new StringContent("""{"engine":"downloadable"}""", Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("A transcription or model operation is in progress", json.RootElement.GetProperty("error").GetString());
        }
        Assert.Equal(1, engine.LoadCount);
        Assert.Equal(0, engine.UnloadCount);
        Assert.Equal(0, engine.DeleteCount);
    }

    [Fact]
    public async Task ModelUnloadReportsFailedTeardownAndKeepsModelActive()
    {
        var engine = new DownloadableTranscriptionEngine { UnloadFails = true };
        using var fixture = new ApiFixture(transcriptionEngine: engine);
        var fullId = ModelManagerService.GetPluginModelId(engine.PluginId, "other");
        await fixture.Models.LoadModelAsync(fullId);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var response = await client.PostAsync("/v1/models/unload", null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("This engine cannot unload the model", json.RootElement.GetProperty("error").GetString());
        Assert.Equal(1, engine.UnloadCount);
        Assert.Equal(fullId, fixture.Models.ActiveModelId);
    }

    [Fact]
    public async Task ModelDeleteReportsFilesLeftBehind()
    {
        var engine = new DownloadableTranscriptionEngine { DeleteFails = true };
        using var fixture = new ApiFixture(transcriptionEngine: engine);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var response = await client.DeleteAsync("/v1/models?engine=downloadable&model=other");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Model files could not be deleted", json.RootElement.GetProperty("error").GetString());
        Assert.Equal(1, engine.DeleteCount);
        Assert.True(fixture.Models.IsDownloaded(ModelManagerService.GetPluginModelId(engine.PluginId, "other")));
    }

    [Fact]
    public async Task ModelDeleteRejectsEngineWithoutFileManagement()
    {
        var engine = new SegmentedTranscriptionEngine();
        using var fixture = new ApiFixture(transcriptionEngines: [engine]);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var response = await client.DeleteAsync($"/v1/models?engine={engine.ProviderId}&model=test");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("This engine does not support deleting model files", json.RootElement.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("/v1/models/load")]
    [InlineData("/v1/models/unload")]
    public async Task ModelRequestsRespectJsonBodyLimit(string path)
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = new StringContent(new string(' ', (int)HttpApiService.MaxJsonRequestBytes + 1), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(path, content);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    private sealed class DownloadableTranscriptionEngine : ITranscriptionEngineRole
    {
        public string PluginId => "test.downloadable";
        public string ProviderId => "downloadable";
        public string ProviderDisplayName => "Downloadable";
        public bool IsConfigured => true;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels =>
            [new("test", "Test"), new("other", "Other") { FormerIds = ["other-retired", "shared-id"] }];
        public string SelectedModelId => "test";
        public bool SupportsTranslation => false;
        public bool SupportsModelDownload => true;
        public bool Downloaded { get; set; } = true;
        public bool UnloadFails { get; init; }
        public bool DeleteFails { get; init; }
        public int LoadCount { get; private set; }
        public int UnloadCount { get; private set; }
        public int DeleteCount { get; private set; }
        public int DownloadCount { get; private set; }
        public void SelectModel(string modelId) { }
        /// <summary>Completes when the host next checks for the files.</summary>
        public TaskCompletionSource? FilesChecked { get; set; }
        public bool IsModelDownloaded(string modelId)
        {
            var downloaded = Downloaded;
            FilesChecked?.TrySetResult();
            return downloaded;
        }
        public Exception? DownloadFailure { get; init; }
        public Exception? LoadFailure { get; init; }
        public Func<CancellationToken, Task>? Download { get; init; }
        public async Task DownloadModelAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
        {
            DownloadCount++;
            if (Download is not null)
            {
                await Download(ct);
            }
            if (DownloadFailure is not null)
            {
                throw DownloadFailure;
            }
            Downloaded = true;
        }
        public Task LoadModelAsync(string modelId, CancellationToken ct)
        {
            LoadCount++;
            return LoadFailure is null ? Task.CompletedTask : Task.FromException(LoadFailure);
        }
        public Task UnloadModelAsync()
        {
            UnloadCount++;
            return UnloadFails ? Task.FromException(new InvalidOperationException("teardown failed")) : Task.CompletedTask;
        }
        public Task DeleteModelAsync(string modelId, CancellationToken ct)
        {
            DeleteCount++;
            // DeleteFails mirrors plugins that swallow filesystem errors and leave the file behind.
            if (!DeleteFails)
            {
                Downloaded = false;
            }
            return Task.CompletedTask;
        }
        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct) =>
            Task.FromResult(new PluginTranscriptionResult("test", "en", 1));
    }

    [Fact]
    public async Task VerboseTranslationPreservesSegmentTimingsAndReportsTargetLanguage()
    {
        var translation = CreateTranslationMock();
        using var fixture = CreateSegmentFixture(translation.Object);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, "verbose_json", "de");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Hallo Welt", json.RootElement.GetProperty("text").GetString());
        Assert.Equal("de", json.RootElement.GetProperty("language").GetString());
        AssertSegments(json.RootElement, "Hallo", "Welt");
        translation.Verify(service => service.TranslateSegmentsAsync(
            It.Is<IReadOnlyList<string>>(texts => texts.SequenceEqual(s_helloWorld)),
            "en", "de", null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SegmentTranslationMismatchReturnsBadGateway()
    {
        var translation = CreateTranslationMock();
        translation.Setup(service => service.TranslateSegmentsAsync(
                It.IsAny<IReadOnlyList<string>>(), "en", "de", null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SegmentTranslationMismatchException());
        using var fixture = CreateSegmentFixture(translation.Object);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, "verbose_json", "de");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("translation_mismatch", json.RootElement.GetProperty("reason").GetString());
        Assert.Equal(
            "Translation did not preserve the subtitle segments. Retry with another LLM model.",
            json.RootElement.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("srt")]
    [InlineData("vtt")]
    [InlineData("verbose_json")]
    public async Task UntranslatableSegmentKeepsItsTextAndIsReported(string format)
    {
        var translation = CreateFailingTranslationMock("Hallo", null);
        using var fixture = CreateSegmentFixture(translation.Object);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, format, "de");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Hallo", body);
        Assert.Contains("World", body);
        Assert.Equal("1", Assert.Single(response.Headers.GetValues("X-Untranslated-Segments")));
        if (format == "verbose_json")
        {
            using var json = JsonDocument.Parse(body);
            Assert.Equal("Hallo World", json.RootElement.GetProperty("text").GetString());
        }
    }

    [Theory]
    [InlineData("srt")]
    [InlineData("vtt")]
    [InlineData("verbose_json")]
    [InlineData("json")]
    [InlineData("text")]
    public async Task NothingTranslatedIsAnError(string format)
    {
        var translation = CreateFailingTranslationMock(null, null);
        using var fixture = CreateSegmentFixture(translation.Object);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, format, "de");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("could not translate", body);
        Assert.Contains("\"translation_failed\"", body);
    }

    [Fact]
    public async Task BlankSegmentsDoNotReplaceAFailedTranslation()
    {
        using var fixture = CreateSegmentFixture(
            CreateFailingTranslationMock(" ").Object, [new PluginTranscriptionSegment(" ", 0, 1)]);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, "verbose_json", "de");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("\"translation_failed\"", await response.Content.ReadAsStringAsync());
    }

    private static Mock<ITranslationService> CreateFailingTranslationMock(params string?[] segments)
    {
        var translation = new Mock<ITranslationService>(MockBehavior.Strict);
        translation.Setup(service => service.EnsureCanTranslate(null, "de"));
        translation.Setup(service => service.TranslateAsync(
                "Hello World", "en", "de", null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UnusableTranslationException("en", "de"));
        translation.Setup(service => service.TranslateSegmentsAsync(
                It.IsAny<IReadOnlyList<string>>(), "en", "de", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(segments);
        return translation;
    }

    [Fact]
    public async Task JsonTranslationDoesNotTranslateSegments()
    {
        var translation = CreateTranslationMock();
        using var fixture = CreateSegmentFixture(translation.Object);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, "json", "de");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Hallo Welt", json.RootElement.GetProperty("text").GetString());
        Assert.Equal("de", json.RootElement.GetProperty("language").GetString());
        translation.Verify(service => service.TranslateSegmentsAsync(
            It.IsAny<IReadOnlyList<string>>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<LlmCallCapture?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("en_us", "en")]
    [InlineData("en", "en-US")]
    [InlineData("en", "EN")]
    public async Task TargetInTheSpokenLanguageKeepsTextSegmentsAndDetectedTag(string detected, string target)
    {
        using var plugins = TestPluginManagerFactory.Create();
        using var translation = new TranslationService(plugins);
        using var fixture = CreateSegmentFixture(translation, detectedLanguage: detected);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, "verbose_json", target);

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Hello World", json.RootElement.GetProperty("text").GetString());
        Assert.Equal(detected, json.RootElement.GetProperty("language").GetString());
        AssertSegments(json.RootElement, "Hello", "World");
    }

    [Theory]
    [InlineData("json", "plugin:chosen:second", HttpStatusCode.OK)]
    [InlineData("verbose_json", "plugin:chosen:second", HttpStatusCode.OK)]
    [InlineData("srt", "plugin:chosen:second", HttpStatusCode.OK)]
    [InlineData("vtt", "plugin:chosen:second", HttpStatusCode.OK)]
    [InlineData("json", "plugin:chosen:retired", HttpStatusCode.ServiceUnavailable)]
    [InlineData("srt", "plugin:chosen:retired", HttpStatusCode.ServiceUnavailable)]
    public async Task FileTranslationUsesOnlyTheDefaultLlm(string format, string defaultLlm, HttpStatusCode expected)
    {
        var models = new List<string>();
        var first = new Mock<ILlmProviderRole>(MockBehavior.Strict);
        first.SetupGet(provider => provider.PluginId).Returns("first");
        first.SetupGet(provider => provider.IsAvailable).Returns(true);
        var chosen = new Mock<ILlmProviderRole> { CallBase = true };
        chosen.SetupGet(provider => provider.PluginId).Returns("chosen");
        chosen.SetupGet(provider => provider.ProviderName).Returns("Chosen");
        chosen.SetupGet(provider => provider.IsAvailable).Returns(true);
        chosen.SetupGet(provider => provider.SupportedModels)
            .Returns([new PluginModelInfo("default", "Default"), new PluginModelInfo("second", "Second")]);
        chosen.Setup(provider => provider.ProcessAsync(
                It.IsAny<string>(), It.IsAny<string>(), Moq.Capture.In(models), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string text, string _, CancellationToken _) =>
                text.StartsWith('[') ? text.Replace("Hello", "Hallo") : "Hallo Welt");
        using var plugins = TestPluginManagerFactory.Create(llmProviders: [first.Object, chosen.Object]);
        var settings = TestPluginManagerFactory.CreateSettings(new AppSettings { DefaultLlmProvider = defaultLlm }).Object;
        using var translation = new TranslationService(plugins, settings,
            new PromptProcessingService(plugins, settings, new MemoryService(plugins)));
        using var fixture = CreateSegmentFixture(translation);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, format, "de");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            Assert.Contains("Hallo", body);
            Assert.All(models, model => Assert.Equal("second", model));
            Assert.NotEmpty(models);
        }
        else
        {
            Assert.Contains("retired", body);
            Assert.Empty(models);
        }
    }

    [Fact]
    public async Task EnglishFromATranslatingEngineIsNotTranslatedAgain()
    {
        using var plugins = TestPluginManagerFactory.Create();
        var settings = TestPluginManagerFactory.CreateSettings(
            new AppSettings { DefaultLlmProvider = "plugin:missing:model" }).Object;
        using var translation = new TranslationService(plugins, settings);
        using var fixture = CreateSegmentFixture(translation, detectedLanguage: "de", translates: true);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, "verbose_json", "en", task: "translate");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Hello World", json.RootElement.GetProperty("text").GetString());
        Assert.Equal("en", json.RootElement.GetProperty("language").GetString());
        AssertSegments(json.RootElement, "Hello", "World");
    }

    [Theory]
    [InlineData("srt", "en")]
    [InlineData("vtt", "en-GB")]
    [InlineData("verbose_json", "en")]
    [InlineData("srt", null)]
    public async Task SegmentsFromATranslatingEngineGetTheChosenSpelling(string format, string? target)
    {
        var dictionary = new Mock<IDictionaryService>();
        dictionary.Setup(service => service.PreviewSegmentCorrections(It.IsAny<IReadOnlyList<string>>()))
            .Returns((IReadOnlyList<string> texts) =>
                texts.Select(text => text.Replace("Acme", "Acme Color")).ToList());
        using var plugins = TestPluginManagerFactory.Create();
        using var translation = new TranslationService(plugins);
        using var fixture = CreateSegmentFixture(
            translation,
            [new PluginTranscriptionSegment("The color", 0, 1), new PluginTranscriptionSegment("of Acme", 1, 2)],
            dictionary: dictionary,
            detectedLanguage: "de",
            translates: true);
        fixture.Settings.Object.Update(current =>
            current with { EnglishOutputVariant = EnglishOutputVariant.UnitedKingdom });
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, format, target, applyCorrections: true, task: "translate");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("The colour", body);
        Assert.Contains("of Acme Color", body);
    }

    [Fact]
    public async Task RegionalSourceWithoutATranslationModelIsStillAnError()
    {
        using var plugins = TestPluginManagerFactory.Create();
        using var translation = new TranslationService(plugins);
        using var fixture = CreateSegmentFixture(translation, detectedLanguage: "qaa_us");
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, "json", "en");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
    }

    [Fact]
    public async Task WithoutTargetLanguageSegmentsAndDetectedLanguageAreUntouched()
    {
        var translation = new Mock<ITranslationService>(MockBehavior.Strict);
        using var fixture = CreateSegmentFixture(translation.Object);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, "verbose_json", null);

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Hello World", json.RootElement.GetProperty("text").GetString());
        Assert.Equal("en", json.RootElement.GetProperty("language").GetString());
        AssertSegments(json.RootElement, "Hello", "World");
        translation.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EveryCatalogRouteReachesAHandler()
    {
        var dictionary = new Mock<IDictionaryService>();
        dictionary.Setup(service => service.GetEnabledTerms()).Returns([]);
        dictionary.Setup(service => service.GetCorrections()).Returns([]);
        using var fixture = new ApiFixture(dictionary: dictionary.Object);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);

        Assert.Equal(HttpApiRoutes.All.Count, HttpApiRoutes.All.Distinct().Count());
        foreach (var (method, path) in HttpApiRoutes.All)
        {
            Assert.True(HttpApiRoutes.Contains(method, path));
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            using var response = await client.SendAsync(request);
            Assert.True(response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed),
                $"{method} {path}: {response.StatusCode}");
        }
    }

    [Fact]
    public async Task KnownPathRejectsWrongMethodWithAllowAndUnknownPathRemainsNotFound()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var wrongMethod = await client.PutAsync("/v1/status", null);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, wrongMethod.StatusCode);
        Assert.Equal("GET", Assert.Single(wrongMethod.Content.Headers.Allow));
        using var error = JsonDocument.Parse(await wrongMethod.Content.ReadAsStringAsync());
        Assert.Equal("Method not allowed", error.RootElement.GetProperty("error").GetString());
        using var unknown = await client.GetAsync("/v1/nope");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task CapabilitiesDescribeCatalogAndLimits()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var response = await client.GetAsync("/v1/capabilities");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        using var statusResponse = await client.GetAsync("/v1/status");
        using var status = JsonDocument.Parse(await statusResponse.Content.ReadAsStringAsync());
        Assert.Equal(status.RootElement.GetProperty("api_version").GetString(), root.GetProperty("api_version").GetString());
        Assert.Equal(HttpApiRoutes.All.Select(route => route.Path).Distinct(),
            root.GetProperty("endpoints").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(HttpApiRoutes.All, root.GetProperty("routes").EnumerateArray()
            .Select(route => (route.GetProperty("method").GetString()!, route.GetProperty("path").GetString()!)).ToArray());
        Assert.Equal(["json", "verbose_json", "text", "srt", "vtt"],
            root.GetProperty("response_formats").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(HttpApiService.MaxTranscribeRequestBytes, root.GetProperty("max_upload_bytes").GetInt64());
        Assert.Equal("request-scoped engine/model overrides; await_download supported", root.GetProperty("model_selection").GetString());
        foreach (var route in new[] { ("POST", "/v1/models/load"), ("POST", "/v1/models/unload"), ("DELETE", "/v1/models") })
        {
            Assert.Contains(root.GetProperty("routes").EnumerateArray(), value =>
                value.GetProperty("method").GetString() == route.Item1 && value.GetProperty("path").GetString() == route.Item2);
        }
        Assert.True(root.GetProperty("supports_dictation_control").GetBoolean());
        Assert.True(root.GetProperty("supports_recorder_control").GetBoolean());
        Assert.True(root.GetProperty("requires_authentication").GetBoolean());
    }

    [Theory]
    [InlineData("/docs")]
    [InlineData("/docs/")]
    public async Task DocsArePublicButStillCheckOriginAndHost(string path)
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: false);
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType.CharSet);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains($"http://127.0.0.1:{fixture.Port}", html);
        foreach (var route in HttpApiRoutes.Descriptions)
        {
            Assert.Contains(route.Path, html);
            Assert.Contains(route.Description, html);
        }
        Assert.DoesNotContain("{{", html);
        Assert.DoesNotContain("queue is full", html);
        Assert.Contains("typewhisper-cli models", html);
        Assert.Contains("translation_unsupported", html);
        Assert.Contains("deleting a loaded model", html);
        Assert.Contains("501</td><td>Requested target language", html);
        Assert.Contains("typewhisper-cli transcribe &lt;file&gt;", html);
        Assert.DoesNotContain("typewhisper models", html);
        Assert.Contains("Settings → General → Services", html);
        Assert.DoesNotContain("Advanced", html);
        Assert.DoesNotContain("cannot be combined with language hints", html);
        using var forbiddenOrigin = new HttpRequestMessage(HttpMethod.Get, path);
        forbiddenOrigin.Headers.Add("Origin", "https://example.com");
        using var forbidden = await client.SendAsync(forbiddenOrigin);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var forbiddenHost = new HttpRequestMessage(HttpMethod.Get, path);
        forbiddenHost.Headers.Host = "example.com";
        using var hostResponse = await client.SendAsync(forbiddenHost);
        Assert.Equal(HttpStatusCode.Forbidden, hostResponse.StatusCode);
        using var status = await client.GetAsync("/v1/status");
        Assert.Equal(HttpStatusCode.Unauthorized, status.StatusCode);
    }

    [Theory]
    [InlineData("chrome-extension://abcdefghijklmnopabcdefghijklmnop", HttpStatusCode.OK)]
    [InlineData("moz-extension://8d1f0c2e-1111-2222-3333-444455556666", HttpStatusCode.OK)]
    [InlineData("safari-web-extension://ABC", HttpStatusCode.Forbidden)]
    [InlineData("https://example.com", HttpStatusCode.Forbidden)]
    [InlineData("http://127.0.0.1:1", HttpStatusCode.Forbidden)]
    [InlineData("null", HttpStatusCode.Forbidden)]
    [InlineData("chrome-extension:abc", HttpStatusCode.Forbidden)]
    public async Task BrowserExtensionOriginsMayCallTheApiButWebPagesMayNot(string origin, HttpStatusCode expected)
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/status");
        request.Headers.Add("Origin", origin);

        using var response = await client.SendAsync(request);

        Assert.Equal(expected, response.StatusCode);
        // Extensions call with host permission and need no CORS headers, so none are sent.
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task BrowserExtensionOriginStillNeedsTheToken()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: false);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/status");
        request.Headers.Add("Origin", "chrome-extension://abcdefghijklmnopabcdefghijklmnop");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.OK)]
    [InlineData("none", HttpStatusCode.OK)]
    [InlineData("same-origin", HttpStatusCode.OK)]
    [InlineData("Same-Origin", HttpStatusCode.OK)]
    [InlineData("same-site", HttpStatusCode.Forbidden)]
    [InlineData("cross-site", HttpStatusCode.Forbidden)]
    [InlineData("bogus", HttpStatusCode.Forbidden)]
    [InlineData("", HttpStatusCode.Forbidden)]
    public async Task RequestsOtherPagesTriggerAreForbidden(string? fetchSite, HttpStatusCode expected)
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/status");
        if (fetchSite is not null)
        {
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", fetchSite);
        }

        using var response = await client.SendAsync(request);

        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("OPTIONS")]
    public async Task CrossSiteRequestsAreForbiddenBeforeAuthAndPreflight(string method)
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: false);
        using var request = new HttpRequestMessage(new HttpMethod(method), "/v1/status");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task DocsStayReachableFromALinkOnAnotherSite()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: false);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/docs");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task BrowserExtensionWithCrossSiteFetchMetadataIsStillAdmitted()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/status");
        request.Headers.Add("Origin", "moz-extension://8d1f0c2e-1111-2222-3333-444455556666");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task StatusAndCapabilitiesReportBrowserContextSupport()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);

        using var status = JsonDocument.Parse(await client.GetStringAsync("/v1/status"));
        using var capabilities = JsonDocument.Parse(await client.GetStringAsync("/v1/capabilities"));

        Assert.True(status.RootElement.GetProperty("supports_browser_context").GetBoolean());
        Assert.True(capabilities.RootElement.GetProperty("supports_browser_context").GetBoolean());
    }

    [Fact]
    public async Task BrowserContextReportIsStoredForTheWindowInFront()
    {
        var firefox = new ActiveWindowSnapshot("firefox", "Docs", "0x1", null, "xdotool", 4242);
        var activeWindow = new Mock<IActiveWindowService>();
        activeWindow
            .Setup(service => service.GetActiveWindowSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(firefox);
        var store = new BrowserExtensionContextStore();
        using var fixture = new ApiFixture(activeWindow: activeWindow.Object, browserContext: store);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);

        using var active = await PutBrowserContextAsync(
            client,
            """{"client_id":" ext-1 ","focused":true,"url":"https://docs.example.com/page","title":"Docs"}"""
        );
        Assert.Equal(HttpStatusCode.OK, active.StatusCode);
        using (var body = JsonDocument.Parse(await active.Content.ReadAsStringAsync()))
        {
            Assert.Equal("active", body.RootElement.GetProperty("status").GetString());
            Assert.Equal("firefox", body.RootElement.GetProperty("process_name").GetString());
            Assert.Equal("https://docs.example.com/page", body.RootElement.GetProperty("url").GetString());
        }

        var report = store.Current(firefox);
        Assert.NotNull(report);
        Assert.Equal("ext-1", report.ClientId);
        Assert.Equal("Docs", report.Title);

        using var newTab = await PutBrowserContextAsync(
            client,
            """{"client_id":"ext-1","focused":true,"url":"chrome://newtab/","title":null}"""
        );
        using (var body = JsonDocument.Parse(await newTab.Content.ReadAsStringAsync()))
        {
            Assert.Equal("active", body.RootElement.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("url").ValueKind);
        }

        Assert.Null(store.Current(firefox)!.Url);

        using var cleared = await PutBrowserContextAsync(client, """{"client_id":"ext-1","focused":false}""");
        using (var body = JsonDocument.Parse(await cleared.Content.ReadAsStringAsync()))
        {
            Assert.Equal("cleared", body.RootElement.GetProperty("status").GetString());
        }

        Assert.Null(store.Current(firefox));
    }

    [Fact]
    public async Task ClearArrivingDuringTheForegroundLookupWinsOverTheEarlierReport()
    {
        var firefox = new ActiveWindowSnapshot("firefox", "Docs", "0x1", null, "xdotool", 4242);
        var lookupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLookup = new TaskCompletionSource<ActiveWindowSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeWindow = new Mock<IActiveWindowService>();
        activeWindow
            .Setup(service => service.GetActiveWindowSnapshotAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                lookupStarted.TrySetResult();
                return releaseLookup.Task;
            });
        var store = new BrowserExtensionContextStore();
        using var fixture = new ApiFixture(activeWindow: activeWindow.Object, browserContext: store);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);

        var focusedTask = PutBrowserContextAsync(
            client,
            """{"client_id":"ext-1","focused":true,"url":"https://docs.example.com/"}"""
        );
        await lookupStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using (var cleared = await PutBrowserContextAsync(client, """{"client_id":"ext-1","focused":false}"""))
        {
            Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        }

        releaseLookup.SetResult(firefox);
        using var focused = await focusedTask;

        using var body = JsonDocument.Parse(await focused.Content.ReadAsStringAsync());
        Assert.Equal("ignored", body.RootElement.GetProperty("status").GetString());
        Assert.Null(store.Current(firefox));
    }

    [Fact]
    public async Task BrowserContextReportIsIgnoredWithoutAWindowInFront()
    {
        var activeWindow = new Mock<IActiveWindowService>();
        activeWindow
            .Setup(service => service.GetActiveWindowSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((ActiveWindowSnapshot?)null);
        using var fixture = new ApiFixture(
            activeWindow: activeWindow.Object,
            browserContext: new BrowserExtensionContextStore()
        );
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);

        using var response = await PutBrowserContextAsync(
            client,
            """{"client_id":"ext-1","focused":true,"url":"https://example.com/"}"""
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("ignored", body.RootElement.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("""{"client_id":"a","focused":true,"extra":1}""", "Unknown or duplicate JSON field")]
    [InlineData("""{"client_id":"a","client_id":"b","focused":true}""", "Unknown or duplicate JSON field")]
    [InlineData("""{"focused":true}""", "Missing or invalid client_id")]
    [InlineData("""{"client_id":"   ","focused":true}""", "Missing or invalid client_id")]
    [InlineData("""{"client_id":42,"focused":true}""", "Missing or invalid client_id")]
    [InlineData("""{"client_id":"a"}""", "focused must be a boolean")]
    [InlineData("""{"client_id":"a","focused":"true"}""", "focused must be a boolean")]
    [InlineData("""{"client_id":"a","focused":true,"url":5}""", "url and title must be strings or null")]
    [InlineData("""{"client_id":"a","focused":true,"title":[]}""", "url and title must be strings or null")]
    [InlineData("""{"client_id":"\ud800","focused":true}""", "Invalid JSON string value")]
    [InlineData("""{"client_id":"a","focused":true,"url":"\ud800"}""", "Invalid JSON string value")]
    [InlineData("""{"client_id":"a","focused":true,"title":"x\udc00"}""", "Invalid JSON string value")]
    [InlineData("[]", "Invalid JSON body")]
    [InlineData("{", "Invalid JSON body")]
    [InlineData("", "Invalid JSON body")]
    public async Task BrowserContextRejectsInvalidBodies(string json, string error)
    {
        using var fixture = new ApiFixture(browserContext: new BrowserExtensionContextStore());
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);

        using var response = await PutBrowserContextAsync(client, json);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(error, body.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task BrowserContextRejectsQueryParametersAndOtherMethods()
    {
        using var fixture = new ApiFixture(browserContext: new BrowserExtensionContextStore());
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);

        using var withQuery = await PutBrowserContextAsync(
            client,
            """{"client_id":"a","focused":false}""",
            "/v1/browser/context?x=1"
        );
        using var get = await client.GetAsync("/v1/browser/context");

        Assert.Equal(HttpStatusCode.BadRequest, withQuery.StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, get.StatusCode);
        Assert.Equal("PUT", Assert.Single(get.Content.Headers.Allow));
    }

    private static async Task<HttpResponseMessage> PutBrowserContextAsync(
        HttpClient client,
        string json,
        string path = "/v1/browser/context"
    )
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await client.PutAsync(path, content);
    }

    [Fact]
    public async Task RulesAliasProfilesForListingAndToggling()
    {
        using var fixture = new ApiFixture();
        fixture.Profiles.AddProfile(new Profile { Id = "alias", Name = "Alias", IsEnabled = true });
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        var rules = await client.GetStringAsync("/v1/rules");
        Assert.Equal(await client.GetStringAsync("/v1/profiles"), rules);
        using var json = JsonDocument.Parse(rules);
        Assert.Equal(json.RootElement.GetProperty("rules").GetRawText(), json.RootElement.GetProperty("profiles").GetRawText());
        Assert.Single(json.RootElement.GetProperty("rules").EnumerateArray());
        foreach (var path in new[] { "/v1/rules/toggle", "/v1/profiles/toggle" })
        {
            using var response = await client.PutAsync(path + "?id=alias", null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var toggle = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("alias", toggle.RootElement.GetProperty("id").GetString());
            Assert.Equal("Alias", toggle.RootElement.GetProperty("name").GetString());
            Assert.Equal(path == "/v1/profiles/toggle", toggle.RootElement.GetProperty("is_enabled").GetBoolean());
        }
    }

    [Theory]
    [InlineData("text", "text/plain", "Hello World")]
    [InlineData("srt", "application/x-subrip", "00:00:00,200 --> 00:00:01,300")]
    [InlineData("vtt", "text/vtt", "WEBVTT")]
    public async Task TranscriptionSupportsTextAndSubtitles(string format, string mediaType, string expected)
    {
        using var fixture = CreateSegmentFixture(Mock.Of<ITranslationService>());
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, format, null);
        using var response = await client.PostAsync("/v1/transcribe/local-file", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(mediaType, response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType.CharSet);
        var body = await response.Content.ReadAsStringAsync();
        switch (format)
        {
            case "text":
                Assert.Equal(expected, body);
                break;
            case "vtt":
                Assert.StartsWith(expected, body);
                break;
            default:
                Assert.Contains(expected, body);
                break;
        }
    }

    [Theory]
    [InlineData("text")]
    [InlineData("srt")]
    [InlineData("vtt")]
    public async Task TranslationRunsForSubtitleSegmentsButNotPlainText(string format)
    {
        var translation = CreateTranslationMock();
        using var fixture = CreateSegmentFixture(translation.Object);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, format, "de");
        using var response = await client.PostAsync("/v1/transcribe/local-file", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Hallo", body);
        Assert.Contains("Welt", body);
        switch (format)
        {
            case "srt":
                Assert.Contains("00:00:00,200 --> 00:00:01,300", body);
                break;
            case "vtt":
                Assert.Contains("00:00:00.200 --> 00:00:01.300", body);
                break;
        }
        translation.Verify(service => service.TranslateSegmentsAsync(
            It.IsAny<IReadOnlyList<string>>(), "en", "de", null, It.IsAny<CancellationToken>()),
            format == "text" ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(-1, 1)]
    [InlineData(double.NaN, 1)]
    [InlineData(0, double.PositiveInfinity)]
    [InlineData(1.0001, 1.0002)]
    public async Task SubtitlesRejectInvalidTimestamps(double start, double end)
    {
        using var fixture = CreateSegmentFixture(Mock.Of<ITranslationService>(), [new PluginTranscriptionSegment("Invalid", start, end)]);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        foreach (var format in new[] { "srt", "vtt" })
        {
            using var content = CreateSegmentRequest(fixture, format, null);
            using var response = await client.PostAsync("/v1/transcribe/local-file", content);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("Subtitle output requires valid segment timestamps.", json.RootElement.GetProperty("error").GetString());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubtitlesRequireSegmentsInStartOrder(bool empty)
    {
        using var fixture = CreateSegmentFixture(Mock.Of<ITranslationService>(),
            empty ? [] : [new PluginTranscriptionSegment("First", 1, 2), new PluginTranscriptionSegment("Second", 0, 1)]);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, "srt", null);
        using var response = await client.PostAsync("/v1/transcribe/local-file", content);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task SubtitlesNormalizeTextAndRoundTimestamps()
    {
        using var fixture = CreateSegmentFixture(Mock.Of<ITranslationService>(),
            [new PluginTranscriptionSegment("  Héllo\r\nWorld\rAgain  ", 0.2006, 1.3006), new PluginTranscriptionSegment("Tick", 1.3006, 1.3016)]);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, "srt", null);
        using var response = await client.PostAsync("/v1/transcribe/local-file", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("00:00:00,201 --> 00:00:01,301", body);
        // A one-millisecond cue must not collapse to zero duration on export.
        Assert.Contains("00:00:01,301 --> 00:00:01,302", body);
        Assert.Contains("Héllo\nWorld\nAgain", body);
        Assert.DoesNotContain("\r", body);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, null)]
    [InlineData(true, false)]
    [InlineData(true, null)]
    public async Task ApplyCorrectionsControlsPipelineForUploadAndLocalFile(bool upload, bool? applyCorrections)
    {
        var pipeline = new Mock<IPostProcessingPipeline>();
        using var fixture = CreateSegmentFixture(Mock.Of<ITranslationService>(), pipeline: pipeline);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        var payload = new Dictionary<string, object> { ["path"] = fixture.CreateSupportedAudioFile() };
        if (applyCorrections.HasValue)
        {
            payload["apply_corrections"] = applyCorrections.Value;
        }
        using HttpContent content = upload
            ? new ByteArrayContent([1, 2, 3])
            : new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        if (upload && applyCorrections.HasValue)
        {
            content.Headers.Add("x-apply-corrections", "false");
        }
        using var response = await client.PostAsync(upload ? "/v1/transcribe" : "/v1/transcribe/local-file", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        pipeline.Verify(service => service.ProcessAsync("Hello World",
            It.Is<PipelineOptions>(options => options.DictionaryCorrector != null == (applyCorrections ?? true)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task LocalFileRejectsStringCorrectionBooleanWith400()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = new StringContent("""{"path":"/tmp/clip.wav","apply_corrections":"false"}""", Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/v1/transcribe/local-file", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerboseSegmentsRespectApplyCorrections(bool applyCorrections)
    {
        var dictionary = CreateCorrectingDictionaryMock();
        using var fixture = CreateSegmentFixture(Mock.Of<ITranslationService>(), dictionary: dictionary);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, "verbose_json", null, applyCorrections);

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertSegments(json.RootElement, applyCorrections ? "Hallo" : "Hello", "World");
        dictionary.Verify(service => service.PreviewSegmentCorrections(It.IsAny<IReadOnlyList<string>>()),
            applyCorrections ? Times.Once() : Times.Never());
        dictionary.Verify(service => service.ApplyCorrections(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task SrtSegmentsContainDictionaryCorrections()
    {
        using var fixture = CreateSegmentFixture(Mock.Of<ITranslationService>(), dictionary: CreateCorrectingDictionaryMock());
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, "srt", null);

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("00:00:00,200 --> 00:00:01,300\nHallo\n", body);
        Assert.DoesNotContain("Hello", body);
    }

    [Fact]
    public async Task VerboseTranslationReceivesCorrectedSegments()
    {
        var correctedTexts = new[] { "Hallo", "World" };
        var translation = new Mock<ITranslationService>(MockBehavior.Strict);
        translation.Setup(service => service.EnsureCanTranslate(null, "de"));
        translation.Setup(service => service.TranslateAsync(
                "Hello World", "en", "de", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync("Hallo Welt");
        translation.Setup(service => service.TranslateSegmentsAsync(
                It.Is<IReadOnlyList<string>>(texts => texts.SequenceEqual(correctedTexts)),
                "en", "de", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(["Hallo", "Welt"]);
        using var fixture = CreateSegmentFixture(translation.Object, dictionary: CreateCorrectingDictionaryMock());
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, "verbose_json", "de");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertSegments(json.RootElement, "Hallo", "Welt");
        translation.Verify(service => service.TranslateSegmentsAsync(
            It.Is<IReadOnlyList<string>>(texts => texts.SequenceEqual(correctedTexts)),
            "en", "de", null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("verbose_json", 1)]
    [InlineData("srt", 1)]
    [InlineData("vtt", 1)]
    [InlineData("json", 0)]
    [InlineData("text", 0)]
    public async Task SlowCorrectionTimesOutAtMostOncePerRequest(string format, int expectedTimeouts)
    {
        // Unique per case: first-chance exceptions are process-wide.
        var slowPattern = $"(?<{format}>a+)+$";
        var directory = TestPaths.CreateTempDirectory("TypeWhisper.SlowCorrection");
        var timeouts = 0;
        AppDomain.CurrentDomain.FirstChanceException += CountTimeouts;
        try
        {
            var dictionary = new DictionaryService(Path.Join(directory, "dictionary.json"));
            dictionary.AddEntries(
            [
                new DictionaryEntry
                {
                    Id = "slow", EntryType = DictionaryEntryType.Correction,
                    Original = slowPattern, Replacement = "b", IsRegex = true, Priority = 1,
                },
                new DictionaryEntry
                {
                    Id = "fast", EntryType = DictionaryEntryType.Correction,
                    Original = "teh", Replacement = "the",
                },
            ]);
            var pipeline = new Mock<IPostProcessingPipeline>();
            pipeline.Setup(service => service.ProcessAsync(
                    It.IsAny<string>(), It.IsAny<PipelineOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PostProcessingResult { Text = "Hello World" });
            using var fixture = new ApiFixture(
                transcriptionEngine: new SegmentedTranscriptionEngine(
                    [.. Enumerable.Range(0, 5).Select(index =>
                        new PluginTranscriptionSegment("teh " + new string('a', 40) + "!", index, index + 0.9))]),
                dictionary: dictionary,
                pipeline: pipeline.Object,
                audioProbeResult: new ProcessRunOutcome(
                    ProcessRunStatus.Exited, 0, [0, 1, 2, 3], [], ProcessOutputStatus.Complete, null));
            fixture.Start();
            using var client = fixture.CreateTcpClient(withBearer: true);
            using var content = CreateSegmentRequest(fixture, format, null);

            using var response = await client.PostAsync("/v1/transcribe/local-file", content);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal(expectedTimeouts, timeouts);
            Assert.Equal(expectedTimeouts * 5, body.Split("the aaa").Length - 1);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= CountTimeouts;
            Directory.Delete(directory, recursive: true);
        }

        return;

        void CountTimeouts(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (args.Exception is RegexMatchTimeoutException timeout && timeout.Pattern == slowPattern)
            {
                timeouts++;
            }
        }
    }

    private static Mock<IDictionaryService> CreateCorrectingDictionaryMock()
    {
        var dictionary = new Mock<IDictionaryService>(MockBehavior.Strict);
        dictionary.Setup(service => service.PreviewSegmentCorrections(It.IsAny<IReadOnlyList<string>>()))
            .Returns((IReadOnlyList<string> texts) => texts.Select(text => text.Replace("Hello", "Hallo")).ToList());
        return dictionary;
    }

    private static Mock<ITranslationService> CreateTranslationMock()
    {
        var translation = new Mock<ITranslationService>(MockBehavior.Strict);
        translation.Setup(service => service.EnsureCanTranslate(null, "de"));
        translation.Setup(service => service.TranslateAsync(
                "Hello World", "en", "de", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync("Hallo Welt");
        translation.Setup(service => service.TranslateSegmentsAsync(
                It.IsAny<IReadOnlyList<string>>(), "en", "de", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(["Hallo", "Welt"]);
        return translation;
    }

    [Fact]
    public async Task EligibleRescorer_RefinesPipelineAndSkipsBoosterWithoutCorrections()
    {
        var dictionary = new Mock<IDictionaryService>();
        dictionary
            .SetupGet(d => d.Entries)
            .Returns([
                new DictionaryEntry
                {
                    Id = "term",
                    Original = "TypeWhisper",
                    EntryType = DictionaryEntryType.Term,
                },
            ]);
        dictionary.Setup(d => d.GetEnabledTerms()).Returns(["TypeWhisper"]);
        var pipeline = new Mock<IPostProcessingPipeline>();
        pipeline
            .Setup(p =>
                p.ProcessAsync(
                    It.IsAny<string>(),
                    It.IsAny<PipelineOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns(
                (string text, PipelineOptions _, CancellationToken _) =>
                    Task.FromResult(new PostProcessingResult { Text = text })
            );
        using var fixture = new ApiFixture(
            transcriptionEngine: new SegmentedTranscriptionEngine(
                timings: [new VocabularyTokenTiming("Hello World", 0, 1)],
                parakeet: true
            ),
            dictionary: dictionary.Object,
            pipeline: pipeline.Object,
            vocabularyBoostingEnabled: true,
            audioProbeResult: new ProcessRunOutcome(
                ProcessRunStatus.Exited,
                0,
                PcmWavTests.CreateWav([0, 123, -123], list: true, dataSize: uint.MaxValue),
                [],
                ProcessOutputStatus.Complete,
                null
            )
        );
        var rescorer = new FakeVocabularyRescorerPlugin();
        PluginManagerTestAccess.SetVocabularyRescorers(fixture.Models.PluginManager, [rescorer]);
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);
        using var content = CreateSegmentRequest(fixture, "json", null, applyCorrections: false);
        using var response = await client.PostAsync("/v1/transcribe/local-file", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        pipeline.Verify(
            p =>
                p.ProcessAsync(
                    "TypeWhisper",
                    It.Is<PipelineOptions>(o =>
                        o.VocabularyBooster == null && o.DictionaryCorrector == null
                    ),
                    It.IsAny<CancellationToken>()
                ),
            Times.Once
        );
        Assert.Equal(1, rescorer.CallCount);
    }

    private static ApiFixture CreateSegmentFixture(
        ITranslationService translation,
        IReadOnlyList<PluginTranscriptionSegment>? segments = null,
        Mock<IPostProcessingPipeline>? pipeline = null,
        Mock<IDictionaryService>? dictionary = null,
        string detectedLanguage = "en",
        bool translates = false)
    {
        if (dictionary is null)
        {
            dictionary = new Mock<IDictionaryService>();
            dictionary.Setup(service => service.PreviewSegmentCorrections(It.IsAny<IReadOnlyList<string>>()))
                .Returns((IReadOnlyList<string> texts) => texts);
        }
        dictionary.Setup(service => service.GetEnabledTerms()).Returns([]);
        pipeline ??= new Mock<IPostProcessingPipeline>();
        pipeline.Setup(service => service.ProcessAsync(
                "Hello World", It.IsAny<PipelineOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PostProcessingResult { Text = "Hello World" });
        return new ApiFixture(
            transcriptionEngine: new SegmentedTranscriptionEngine(
                segments, detectedLanguage: detectedLanguage, translates: translates),
            dictionary: dictionary.Object,
            pipeline: pipeline.Object,
            translation: translation,
            audioProbeResult: new ProcessRunOutcome(
                ProcessRunStatus.Exited, 0, [0, 1, 2, 3], [], ProcessOutputStatus.Complete, null));
    }

    private static StringContent CreateSegmentRequest(ApiFixture fixture, string format, string? target, bool? applyCorrections = null, string? task = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["path"] = fixture.CreateSupportedAudioFile(),
            ["response_format"] = format,
            ["target_language"] = target,
        };
        if (applyCorrections.HasValue)
            payload["apply_corrections"] = applyCorrections.Value;
        if (task is not null)
            payload["task"] = task;
        return new StringContent(
            JsonSerializer.Serialize(payload),
            Encoding.UTF8,
            "application/json");
    }

    private static void AssertSegments(JsonElement response, string firstText, string secondText)
    {
        var segments = response.GetProperty("segments").EnumerateArray().ToList();
        Assert.Equal(2, segments.Count);
        Assert.Equal(firstText, segments[0].GetProperty("text").GetString());
        Assert.Equal(0.2, segments[0].GetProperty("start").GetDouble());
        Assert.Equal(1.3, segments[0].GetProperty("end").GetDouble());
        Assert.Equal(0.1f, segments[0].GetProperty("no_speech_probability").GetSingle());
        Assert.Equal(secondText, segments[1].GetProperty("text").GetString());
        Assert.Equal(2.1, segments[1].GetProperty("start").GetDouble());
        Assert.Equal(3.8, segments[1].GetProperty("end").GetDouble());
        Assert.Equal(0.2f, segments[1].GetProperty("no_speech_probability").GetSingle());
    }

    private sealed class SegmentedTranscriptionEngine(
        IReadOnlyList<PluginTranscriptionSegment>? segments = null,
        IReadOnlyList<VocabularyTokenTiming>? timings = null,
        bool parakeet = false,
        string detectedLanguage = "en",
        bool translates = false
    ) : ITranscriptionEngineRole
    {
        public string PluginId => "test-segments";
        public string ProviderId => parakeet ? "sherpa-onnx" : "test-segments";
        public string ProviderDisplayName => "Test segments";
        public bool IsConfigured => true;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels => [new(SelectedModelId, "Test")];
        public string SelectedModelId => parakeet ? "parakeet-tdt-0.6b" : "test";
        public bool SupportsTranslation => translates;

        public void SelectModel(string modelId) { }
        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct)
        {
            return Task.FromResult(new PluginTranscriptionResult("Hello World", detectedLanguage, 4)
            {
                TokenTimings = timings ?? [],
                Segments = segments ??
                [
                    new PluginTranscriptionSegment("Hello", 0.2, 1.3) { NoSpeechProbability = 0.1f },
                    new PluginTranscriptionSegment("World", 2.1, 3.8) { NoSpeechProbability = 0.2f },
                ],
            });
        }
    }

    [Theory]
    [InlineData(PluginRequestFailureKind.Network, HttpStatusCode.ServiceUnavailable, "provider_unavailable", 3)]
    [InlineData(PluginRequestFailureKind.Timeout, HttpStatusCode.ServiceUnavailable, "provider_unavailable", 3)]
    [InlineData(PluginRequestFailureKind.ServerError, HttpStatusCode.ServiceUnavailable, "provider_unavailable", 3)]
    [InlineData(PluginRequestFailureKind.RateLimit, HttpStatusCode.ServiceUnavailable, "provider_rate_limited", 3)]
    [InlineData(PluginRequestFailureKind.Configuration, HttpStatusCode.ServiceUnavailable, "provider_not_configured", 1)]
    [InlineData(PluginRequestFailureKind.Authentication, HttpStatusCode.BadGateway, "provider_authentication_failed", 1)]
    [InlineData(PluginRequestFailureKind.Permission, HttpStatusCode.BadGateway, "provider_authentication_failed", 1)]
    [InlineData(PluginRequestFailureKind.InvalidRequest, HttpStatusCode.BadGateway, "provider_rejected_request", 1)]
    [InlineData(PluginRequestFailureKind.RequestTooLarge, HttpStatusCode.BadGateway, "provider_rejected_request", 1)]
    [InlineData(PluginRequestFailureKind.EmptyResponse, HttpStatusCode.BadGateway, "provider_failed", 1)]
    [InlineData(PluginRequestFailureKind.Unknown, HttpStatusCode.BadGateway, "provider_failed", 1)]
    [InlineData(PluginRequestFailureKind.OutputIncomplete, HttpStatusCode.BadGateway, "provider_failed", 1)]
    public async Task LocalFileEndpointReportsProviderFailureInsteadOfInternalError(
        PluginRequestFailureKind kind, HttpStatusCode expectedStatus, string expectedReason, int expectedAttempts)
    {
        var dictionary = new Mock<IDictionaryService>();
        dictionary.Setup(service => service.GetEnabledTerms()).Returns([]);
        // A zero Retry-After keeps the transient kinds' two retries instant.
        var engine = new FailingTranscriptionEngine(
            new PluginRequestException("Network error: Connection refused (127.0.0.1:19991)", kind, retryAfter: TimeSpan.Zero));
        using var fixture = new ApiFixture(
            transcriptionEngine: engine,
            dictionary: dictionary.Object,
            audioProbeResult: new ProcessRunOutcome(
                ProcessRunStatus.Exited, 0, [0, 1, 2, 3], [], ProcessOutputStatus.Complete, null));
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = new StringContent(
            JsonSerializer.Serialize(new { path = fixture.CreateSupportedAudioFile() }),
            Encoding.UTF8,
            "application/json");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(expectedStatus, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(expectedReason, json.RootElement.GetProperty("reason").GetString());
        Assert.Equal(
            "Network error: Connection refused (127.0.0.1:19991)",
            json.RootElement.GetProperty("error").GetString());
        Assert.Equal(expectedAttempts, engine.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TranscriptionTimeoutOrShutdownReturnsACompleteServiceUnavailableResponse(bool shutdown)
    {
        var dictionary = new Mock<IDictionaryService>();
        dictionary.Setup(service => service.GetEnabledTerms()).Returns([]);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new FailingTranscriptionEngine(new TimeoutException("private endpoint"), shutdown ? entered : null);
        using var fixture = new ApiFixture(
            transcriptionEngine: engine,
            dictionary: dictionary.Object,
            audioProbeResult: new ProcessRunOutcome(
                ProcessRunStatus.Exited, 0, [0, 1, 2, 3], [], ProcessOutputStatus.Complete, null));
        fixture.Start();
        var request = PostLocalFileAsync(fixture, engine);
        if (shutdown)
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(await fixture.Service.QuiesceAsync(TimeSpan.FromSeconds(5)));
        }

        using var response = await request.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = json.RootElement.GetProperty("error").GetString();
        Assert.Equal(shutdown ? "Service unavailable" : "Transcription provider timed out", error);
        if (!shutdown)
            Assert.Equal("provider_unavailable", json.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task ShutdownLetsAResponseThatIsBeingWrittenFinish()
    {
        // Larger than the socket and Kestrel buffers, so the write waits for the client to read.
        var term = new string('a', 16 * 1024 * 1024);
        var dictionary = new Mock<IDictionaryService>();
        dictionary.Setup(service => service.GetEnabledTerms()).Returns([term]);
        using var fixture = new ApiFixture(dictionary: dictionary.Object);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var response = await client.GetAsync("/v1/dictionary/terms", HttpCompletionOption.ResponseHeadersRead);

        var discoveryPath = fixture.DiscoveryPath;
        var quiesce = fixture.Service.QuiesceAsync(TimeSpan.FromSeconds(5));
        // Quiesce deletes the discovery file once the requests are cancelled.
        Assert.True(SpinWait.SpinUntil(() => !File.Exists(discoveryPath), TimeSpan.FromSeconds(5)));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(term, json.RootElement.GetProperty("terms")[0].GetString());
        Assert.True(await quiesce);
    }

    private sealed class FailingTranscriptionEngine(Exception failure, TaskCompletionSource? waitForShutdown = null) : ITranscriptionEngineRole
    {
        public int Calls { get; private set; }
        public string PluginId => "test-failing";
        public string ProviderId => "test-failing";
        public string ProviderDisplayName => "Test failing";
        public bool IsConfigured => true;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels => [new(SelectedModelId, "Test")];
        public string SelectedModelId => "test";
        public bool SupportsTranslation => false;

        public void SelectModel(string modelId) { }
        public async Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct)
        {
            Calls++;
            if (waitForShutdown is null)
                throw failure;

            waitForShutdown.TrySetResult();
            var pending = new TaskCompletionSource<PluginTranscriptionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            return await pending.Task.WaitAsync(ct);
        }
    }

    [Theory]
    [InlineData("test-fallback", "retired", "Unknown model for engine test-fallback: retired")]
    [InlineData(null, "retired", "Unknown model: retired")]
    [InlineData(null, "plugin:test-fallback:retired", "Unknown model: plugin:test-fallback:retired")]
    public async Task LocalFileEndpointRejectsAnUnlistedModelTheEngineWouldReplace(
        string? engineId, string model, string expected)
    {
        var engine = new FallbackTranscriptionEngine();
        using var fixture = new ApiFixture(
            transcriptionEngine: engine,
            audioProbeResult: new ProcessRunOutcome(
                ProcessRunStatus.Exited, 0, [0, 1, 2, 3], [], ProcessOutputStatus.Complete, null));
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = new StringContent(
            JsonSerializer.Serialize(new { path = fixture.CreateSupportedAudioFile(), engine = engineId, model }),
            Encoding.UTF8,
            "application/json");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(expected, json.RootElement.GetProperty("error").GetString());
        Assert.Equal(0, engine.Calls);
    }

    [Fact]
    public async Task LocalFileEndpointRunsAnUnlistedModelTheEngineAccepts()
    {
        var engine = new FallbackTranscriptionEngine { RunsUnlistedModels = true };
        var dictionary = new Mock<IDictionaryService>();
        dictionary.Setup(service => service.GetEnabledTerms()).Returns([]);
        var pipeline = new Mock<IPostProcessingPipeline>();
        pipeline.Setup(service => service.ProcessAsync(It.IsAny<string>(), It.IsAny<PipelineOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PostProcessingResult { Text = "transcribed" });
        using var fixture = new ApiFixture(
            transcriptionEngine: engine,
            dictionary: dictionary.Object,
            pipeline: pipeline.Object,
            audioProbeResult: new ProcessRunOutcome(
                ProcessRunStatus.Exited, 0, [0, 1, 2, 3], [], ProcessOutputStatus.Complete, null));
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = new StringContent(
            JsonSerializer.Serialize(
                new { path = fixture.CreateSupportedAudioFile(), language = "en", model = "plugin:test-fallback:custom" }),
            Encoding.UTF8,
            "application/json");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("custom", engine.SelectedModelId);
        Assert.Equal(1, engine.Calls);
    }

    // Accepts any model. It runs its only listed one instead, like the cloud plugins whose lists refresh
    // themselves, or the named one, like a custom server.
    private sealed class FallbackTranscriptionEngine : ITranscriptionEngineRole
    {
        public int Calls { get; private set; }
        public string PluginId => "test-fallback";
        public string ProviderId => "test-fallback";
        public string ProviderDisplayName => "Test fallback";
        public bool IsConfigured => true;
        public bool RunsUnlistedModels { get; init; }
        public IReadOnlyList<PluginModelInfo> TranscriptionModels => [new("test", "Test")];
        public string SelectedModelId { get; private set; } = "test";
        public bool SupportsTranslation => false;

        public void SelectModel(string modelId)
        {
            if (RunsUnlistedModels)
                SelectedModelId = modelId;
        }
        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new PluginTranscriptionResult("transcribed", "en", 1));
        }
    }

    [Fact]
    public async Task LocalFileEndpointClipsDictionaryPromptToEngineBudget()
    {
        var engine = new BudgetTranscriptionEngine();
        var dictionary = new Mock<IDictionaryService>();
        dictionary.Setup(service => service.GetEnabledTerms())
            .Returns(["too many words", "Alpha", "Beta", "Gamma"]);
        var pipeline = new Mock<IPostProcessingPipeline>();
        pipeline.Setup(service => service.ProcessAsync(It.IsAny<string>(), It.IsAny<PipelineOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PostProcessingResult { Text = "transcribed" });
        using var fixture = new ApiFixture(
            transcriptionEngine: engine,
            dictionary: dictionary.Object,
            pipeline: pipeline.Object,
            audioProbeResult: new ProcessRunOutcome(ProcessRunStatus.Exited, 0, [0, 1, 2, 3], [], ProcessOutputStatus.Complete, null));
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        var path = fixture.CreateSupportedAudioFile();
        using var content = new StringContent(
            $$"""{"path":{{JsonSerializer.Serialize(path)}},"language":"en"}""",
            Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Alpha, Beta", engine.LastPrompt);
        dictionary.Verify(service => service.GetEnabledTerms(), Times.Once);
    }

    [Fact]
    public async Task LocalFileEndpointSendsStructuredTermsApartFromThePrompt()
    {
        var engine = new BudgetTranscriptionEngine(structured: true);
        var dictionary = new Mock<IDictionaryService>();
        dictionary.Setup(service => service.GetEnabledTerms())
            .Returns(["too many words", "D.C.", "Öl,Fa", "Gamma"]);
        var pipeline = new Mock<IPostProcessingPipeline>();
        pipeline.Setup(service => service.ProcessAsync(It.IsAny<string>(), It.IsAny<PipelineOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PostProcessingResult { Text = "transcribed" });
        using var fixture = new ApiFixture(
            transcriptionEngine: engine,
            dictionary: dictionary.Object,
            pipeline: pipeline.Object,
            audioProbeResult: new ProcessRunOutcome(ProcessRunStatus.Exited, 0, [0, 1, 2, 3], [], ProcessOutputStatus.Complete, null));
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        var path = fixture.CreateSupportedAudioFile();
        using var content = new StringContent(
            $$"""{"path":{{JsonSerializer.Serialize(path)}},"language":"en","prompt":"Alpha, Beta"}""",
            Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var parsed = PluginTranscriptionPrompt.Parse(engine.LastPrompt);
        Assert.Equal("Alpha, Beta", parsed.Text);
        Assert.Equal(["D.C.", "Öl,Fa"], parsed.DictionaryTerms);
    }

    private sealed class BudgetTranscriptionEngine(bool structured = false) : ITranscriptionEngineRole
    {
        public bool SupportsStructuredDictionaryTerms => structured;
        public string PluginId => "test-budget";
        public string ProviderId => "test-budget";
        public string ProviderDisplayName => "Test budget";
        public bool IsConfigured => true;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels => [new("test", "Test")];
        public string SelectedModelId => "test";
        public bool SupportsTranslation => false;
        // ReSharper disable once ReturnTypeCanBeNotNullable -- matches the nullable interface contract.
        public DictionaryTermsBudget? DictionaryTermsBudget => new(MaxTerms: 2, MaxCharsPerTerm: 5, MaxWordsPerTerm: 1, MaxTotalChars: 11);
        public string? LastPrompt { get; private set; }
        public void SelectModel(string modelId) { }
        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct)
        {
            LastPrompt = prompt;
            return Task.FromResult(new PluginTranscriptionResult("transcribed", "en", 1));
        }
    }

    private const string Token =
        "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";

    [Fact]
    public async Task TcpAndUnixEndpointsServeStatusWithBearer()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var tcp = fixture.CreateTcpClient(withBearer: true);
        using var uds = fixture.CreateUnixClient(withBearer: true);

        using var tcpResponse = await tcp.GetAsync("/v1/status");
        using var udsResponse = await uds.GetAsync("/v1/status");

        Assert.Equal(HttpStatusCode.OK, tcpResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, udsResponse.StatusCode);
        using var tcpBody = JsonDocument.Parse(await tcpResponse.Content.ReadAsStringAsync());
        using var udsBody = JsonDocument.Parse(await udsResponse.Content.ReadAsStringAsync());
        Assert.Equal("1.0", tcpBody.RootElement.GetProperty("api_version").GetString());
        Assert.Equal("1.0", udsBody.RootElement.GetProperty("api_version").GetString());

        using var discovery = JsonDocument.Parse(
            await File.ReadAllTextAsync(fixture.DiscoveryPath)
        );
        Assert.Equal(2, discovery.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(
            fixture.SocketPath,
            discovery.RootElement.GetProperty("socket_path").GetString()
        );
        Assert.Equal(Token, discovery.RootElement.GetProperty("token").GetString());
    }

    [Fact]
    public void UnixSocketIsOwnerReadWriteOnly()
    {
        using var fixture = new ApiFixture();
        fixture.Start();

#pragma warning disable CA1416 // TypeWhisper.Linux is a Linux-only assembly.
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite,
            File.GetUnixFileMode(fixture.SocketPath)
        );
#pragma warning restore CA1416
    }

    [Fact]
    public async Task UnixPeerMiddlewareRejectsMismatchedUid()
    {
        using var fixture = new ApiFixture(_ => false);
        fixture.Start();
        using var tcp = fixture.CreateTcpClient(withBearer: true);
        using var uds = fixture.CreateUnixClient(withBearer: true);

        using var tcpResponse = await tcp.GetAsync("/v1/status");
        Assert.Equal(HttpStatusCode.OK, tcpResponse.StatusCode);

        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await uds.GetAsync("/v1/status")
        );
    }

    [Fact]
    public async Task BearerIsRequiredOnBothTransports()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        using var tcp = fixture.CreateTcpClient(withBearer: false);
        using var uds = fixture.CreateUnixClient(withBearer: false);

        using var tcpResponse = await tcp.GetAsync("/v1/status");
        using var udsResponse = await uds.GetAsync("/v1/status");

        Assert.Equal(HttpStatusCode.Unauthorized, tcpResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, udsResponse.StatusCode);
        Assert.Equal("Bearer", tcpResponse.Headers.WwwAuthenticate.Single().Scheme);
        Assert.Equal("Bearer", udsResponse.Headers.WwwAuthenticate.Single().Scheme);
    }

    [Fact]
    public void EmbeddedHostDoesNotTakeOverProcessSignals()
    {
        using var fixture = new ApiFixture();
        fixture.Start();

        // ConsoleLifetime cancels SIGINT/SIGTERM and only stops this inner host,
        // which would leave the desktop app running after a logout or `kill`.
        Assert.IsNotType<ConsoleLifetime>(fixture.Service.HostLifetime);
    }

    [Fact]
    public async Task AmbientKestrelEndpointConfigurationIsIgnored()
    {
        var roguePort = ApiFixture.GetFreeTcpPort();
        Environment.SetEnvironmentVariable(
            "Kestrel__Endpoints__Rogue__Url",
            $"http://127.0.0.1:{roguePort}"
        );
        try
        {
            using var fixture = new ApiFixture();
            fixture.Start();

            using var tcp = fixture.CreateTcpClient(withBearer: true);
            using var tcpResponse = await tcp.GetAsync("/v1/status");
            Assert.Equal(HttpStatusCode.OK, tcpResponse.StatusCode);

            using var rogue = new Socket(
                AddressFamily.InterNetwork,
                SocketType.Stream,
                ProtocolType.Tcp
            );
            var refused = await Assert.ThrowsAsync<SocketException>(async () =>
                await rogue.ConnectAsync(IPAddress.Loopback, roguePort)
            );
            Assert.Equal(SocketError.ConnectionRefused, refused.SocketErrorCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("Kestrel__Endpoints__Rogue__Url", null);
        }
    }

    [Fact]
    public void UnpublishableDiscoveryFileIsReportedInStatus()
    {
        using var fixture = new ApiFixture();
        fixture.BlockDiscoveryDirectory();

        fixture.Service.ApplySettings();

        Assert.False(File.Exists(fixture.DiscoveryPath));
        Assert.Contains(
            "the CLI cannot connect",
            fixture.Service.StatusText,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void StatusText_FollowsALiveLanguageSwitch()
    {
        var originalLanguage = Loc.Instance.CurrentLanguage;
        try
        {
            Loc.Instance.CurrentLanguage = "en";
            using var fixture = new ApiFixture();
            fixture.Start();

            Loc.Instance.CurrentLanguage = "de";
            Assert.StartsWith("Die lokale API läuft unter http://localhost:", fixture.Service.StatusText, StringComparison.Ordinal);
            Assert.Contains(fixture.SocketPath, fixture.Service.StatusText, StringComparison.Ordinal);

            fixture.Disable();
            Assert.Equal("Die lokale API ist deaktiviert.", fixture.Service.StatusText);
        }
        finally
        {
            Loc.Instance.CurrentLanguage = originalLanguage;
        }
    }

    [Fact]
    public void StopDeletesDiscoveryAndUnixSocket()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        Assert.True(File.Exists(fixture.DiscoveryPath));
        Assert.True(File.Exists(fixture.SocketPath));

        fixture.Disable();

        Assert.False(File.Exists(fixture.DiscoveryPath));
        Assert.False(File.Exists(fixture.SocketPath));
        Assert.Equal("Local API is disabled.", fixture.Service.StatusText);
    }

    [Fact]
    public void StopFromBlockedUiThreadContextCompletes()
    {
        // The General toggle stops the API on the Avalonia UI thread, whose context cannot run
        // posted continuations while the toggle handler blocks.
        using var fixture = new ApiFixture();
        Exception? failure = null;
        // ReSharper disable AccessToDisposedClosure -- the test joins the thread before the fixture is disposed; on a timeout the assert fails first.
        var uiThread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new NonPumpingSynchronizationContext());
            try
            {
                fixture.Start();
                fixture.Disable();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
        };
        // ReSharper restore AccessToDisposedClosure

        uiThread.Start();

        Assert.True(uiThread.Join(TimeSpan.FromSeconds(20)), "Stopping the API deadlocked the UI thread.");
        Assert.Null(failure);
        Assert.False(File.Exists(fixture.SocketPath));
        Assert.Equal("Local API is disabled.", fixture.Service.StatusText);
    }


    [Fact]
    public async Task BackgroundDisable_WithInFlightRequest_DoesNotBlockCaller()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var fixture = new ApiFixture(history: ParkingHistory(entered, release));
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        var parked = client.GetAsync("/v1/history");

        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
            var elapsed = Stopwatch.StartNew();
            var teardown = fixture.DisableInBackground();
            elapsed.Stop();

            // Kestrel waits up to ~3 s for the parked request; the caller must not.
            Assert.True(
                elapsed.Elapsed < TimeSpan.FromMilliseconds(500),
                $"Disabling blocked the caller for {elapsed.ElapsedMilliseconds} ms."
            );
            await teardown.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("Local API is disabled.", fixture.Service.StatusText);
            Assert.False(File.Exists(fixture.SocketPath));
            Assert.False(File.Exists(fixture.DiscoveryPath));
        }
        finally
        {
            release.Set();
            await ObserveRequestCompletionAsync(parked);
        }
    }

    [Fact]
    public async Task BackgroundDisableThenEnable_WithInFlightRequest_EndsRunningOnFreshSocket()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var fixture = new ApiFixture(history: ParkingHistory(entered, release));
        fixture.Start();
        using var parkedClient = fixture.CreateTcpClient(withBearer: true);
        var parked = parkedClient.GetAsync("/v1/history");

        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
            var service = fixture.Service;
            var originalHost = service.HostLifetime;
            _ = fixture.DisableInBackground();
            // Enable only once the old host is detached and tearing down behind the parked request.
            Assert.True(SpinWait.SpinUntil(() => !service.IsRunning, TimeSpan.FromSeconds(5)));
            var restart = fixture.EnableInBackground();

            await restart.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.StartsWith("Local API is running", fixture.Service.StatusText, StringComparison.Ordinal);
            Assert.True(File.Exists(fixture.SocketPath));
            Assert.NotSame(originalHost, fixture.Service.HostLifetime);
            using var client = fixture.CreateUnixClient(withBearer: true);
            using var response = await client.GetAsync("/v1/status");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        finally
        {
            release.Set();
            await ObserveRequestCompletionAsync(parked);
        }
    }

    [Fact]
    public async Task Quiesce_WaitsForQueuedSettingsTeardown()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var fixture = new ApiFixture(history: ParkingHistory(entered, release));
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        var parked = client.GetAsync("/v1/history");

        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
            var teardown = fixture.DisableInBackground();
            var quiesce = fixture.Service.QuiesceAsync(TimeSpan.FromSeconds(10));
            release.Set();

            Assert.True(await quiesce);
            Assert.True(teardown.IsCompleted);
        }
        finally
        {
            release.Set();
            await ObserveRequestCompletionAsync(parked);
        }
    }

    [Fact]
    public async Task Quiesce_AfterTimedOutSettingsWait_RedrainStillWaitsForQueuedSettings()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var fixture = new ApiFixture();
        fixture.Start();
        // The queued disable parks in its status notification, with no request in flight.
        // ReSharper disable AccessToDisposedClosure -- the finally releases the gate and awaits the teardown before the gates leave scope.
        fixture.Service.StateChanged += () =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };
        // ReSharper restore AccessToDisposedClosure
        var teardown = fixture.DisableInBackground();

        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(await fixture.Service.QuiesceAsync(TimeSpan.Zero));
            Assert.False(await fixture.Service.QuiesceAsync(TimeSpan.FromMilliseconds(100)));

            release.Set();
            await teardown.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(await fixture.Service.QuiesceAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            release.Set();
            await teardown.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static Mock<IHistoryService> ParkingHistory(
        ManualResetEventSlim entered,
        ManualResetEventSlim release
    )
    {
        var history = new Mock<IHistoryService>();
        history
            .Setup(service => service.SearchWithStatus(""))
            .Returns(() =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                return ([], null);
            });
        return history;
    }

    /// <summary>Queues posts without ever running them, like a UI thread blocked in a handler.</summary>
    private sealed class NonPumpingSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }

        public override SynchronizationContext CreateCopy() => this;
    }

    [Fact]
    public async Task TwoRunningTranscriptions_RefuseMoreWorkButNotStopsOrReads()
    {
        var engine = new ParkedTranscriptionEngine();
        var dictionary = new Mock<IDictionaryService>();
        dictionary.Setup(service => service.GetEnabledTerms()).Returns([]);
        dictionary.Setup(service => service.GetCorrections()).Returns([]);
        using var fixture = new ApiFixture(
            transcriptionEngine: engine,
            dictionary: dictionary.Object,
            audioProbeResult: new ProcessRunOutcome(
                ProcessRunStatus.Exited, 0, [0, 1, 2, 3], [], ProcessOutputStatus.Complete, null));
        fixture.Start();
        using var tcp = fixture.CreateTcpClient(withBearer: true);
        using var unix = fixture.CreateUnixClient(withBearer: true);
        using var anonymous = fixture.CreateTcpClient(withBearer: false);
        // No timeout: a timed-out request would free its place mid-test.
        using var parkedTcp = fixture.CreateTcpClient(withBearer: true, Timeout.InfiniteTimeSpan);
        using var parkedUnix = fixture.CreateUnixClient(withBearer: true, Timeout.InfiniteTimeSpan);
        using var disconnect = new CancellationTokenSource();
        // ReSharper disable MethodSupportsCancellation -- the token stands for the two parked clients going away; nothing else may be cancelled by it.
        // One runs in the engine; the other waits for the transcription lease and holds its place too.
        var running = new[] { Transcribe(parkedTcp, disconnect.Token), Transcribe(parkedUnix, disconnect.Token) };
        await engine.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await WaitUntilAsync(async () => await StatusOfAsync(tcp, "PUT", "/v1/dictionary/terms") == 429);

        foreach (var client in new[] { tcp, unix })
        {
            Assert.Equal(200, await StatusOfAsync(client, "GET", "/v1/status"));
            Assert.Equal(200, await StatusOfAsync(client, "GET", "/v1/recorder/status"));
            Assert.Equal(200, await StatusOfAsync(client, "GET", "/v1/dictionary/terms"));
            Assert.Equal(200, await StatusOfAsync(client, "GET", "/docs"));
            // Reached the handler, which has no recorder session to stop.
            Assert.Equal(409, await StatusOfAsync(client, "POST", "/v1/recorder/stop"));
            foreach (var (method, path) in new[]
                     {
                         ("POST", "/v1/transcribe"), ("POST", "/v1/transcribe/local-file"),
                         ("POST", "/v1/models/load"), ("POST", "/v1/models/unload"), ("DELETE", "/v1/models"),
                         ("POST", "/v1/text/process"), ("PUT", "/v1/dictionary/terms"),
                         ("PUT", "/v1/browser/context"), ("GET", "/v1/nope"), ("PUT", "/v1/status"),
                     })
            {
                Assert.Equal(429, await StatusOfAsync(client, method, path));
            }
        }

        Assert.Equal(200, await StatusOfAsync(anonymous, "GET", "/docs"));
        Assert.Equal(401, await StatusOfAsync(anonymous, "GET", "/v1/status"));
        Assert.Equal(401, await StatusOfAsync(anonymous, "POST", "/v1/transcribe"));

        using (var refused = await Transcribe(tcp, CancellationToken.None))
        {
            Assert.Equal("1", refused.Headers.RetryAfter?.ToString());
            using var json = JsonDocument.Parse(await refused.Content.ReadAsStringAsync());
            Assert.Equal("Too many concurrent requests", json.RootElement.GetProperty("error").GetString());
        }

        // Both clients go away, which must free both places.
        await disconnect.CancelAsync();
        foreach (var request in running)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        }

        await WaitUntilAsync(async () => await StatusOfAsync(tcp, "GET", "/v1/nope") == 404);
        return;

        static async Task<HttpResponseMessage> Transcribe(HttpClient client, CancellationToken ct)
        {
            using var content = new ByteArrayContent([1, 2, 3]);
            return await client.PostAsync("/v1/transcribe", content, ct);
        }

        static async Task<int> StatusOfAsync(HttpClient client, string method, string path)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            using var response = await client.SendAsync(request);
            return (int)response.StatusCode;
        }

        static async Task WaitUntilAsync(Func<Task<bool>> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (!await condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
                await Task.Delay(20);
            }
        }
        // ReSharper restore MethodSupportsCancellation
    }

    private sealed class ParkedTranscriptionEngine : ITranscriptionEngineRole
    {
        public string PluginId => "test-parked";
        public string ProviderId => "test-parked";
        public string ProviderDisplayName => "Test parked";
        public bool IsConfigured => true;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels => [new("test", "Test")];
        public string SelectedModelId => "test";
        public bool SupportsTranslation => false;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void SelectModel(string modelId) { }
        public async Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("Only cancellation ends this transcription.");
        }
    }

    [Fact]
    public async Task Quiesce_WaitsForParkedRequest_RejectsNewConnections_ThenCompletes()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var history = new Mock<IHistoryService>();
        history
            .Setup(service => service.SearchWithStatus(""))
            // ReSharper disable AccessToDisposedClosure -- the finally block releases and observes the parked request before the gates leave scope.
            .Returns(() =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
                return ([], null);
            });
        // ReSharper restore AccessToDisposedClosure

        using var fixture = new ApiFixture(history: history);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        var parked = client.GetAsync("/v1/history");

        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
            var quiesce = fixture.Service.QuiesceAsync(TimeSpan.FromSeconds(5));
            Assert.False(quiesce.IsCompleted);

            using var newClient = fixture.CreateTcpClient(withBearer: true);
            HttpResponseMessage? rejected = null;
            try
            {
                rejected = await newClient.GetAsync("/v1/status");
                Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
                Assert.Null(rejected.Headers.RetryAfter);
            }
            catch (Exception ex) when (ex is HttpRequestException or SocketException)
            {
                // Kestrel may close the listener before the post-close request connects. If it drops
                // the connection just after that, HttpClient lets the SocketException through.
            }
            finally
            {
                rejected?.Dispose();
            }

            Assert.False(quiesce.IsCompleted);
            release.Set();
            Assert.True(await quiesce);
            await ObserveRequestCompletionAsync(parked);
            Assert.False(File.Exists(fixture.SocketPath));
            Assert.False(File.Exists(fixture.DiscoveryPath));
        }
        finally
        {
            release.Set();
            await ObserveRequestCompletionAsync(parked);
        }
    }

    [Fact]
    public async Task ApplySettings_AfterQuiesce_DoesNotRestartListener()
    {
        using var fixture = new ApiFixture();
        fixture.Start();

        Assert.True(await fixture.Service.QuiesceAsync(TimeSpan.FromSeconds(5)));
        fixture.Service.ApplySettings();

        Assert.Null(fixture.Service.HostLifetime);
        Assert.False(File.Exists(fixture.SocketPath));
        Assert.False(File.Exists(fixture.DiscoveryPath));
        using var client = fixture.CreateTcpClient(withBearer: true);
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await client.GetAsync("/v1/status")
        );
    }

    [Fact]
    public async Task Quiesce_AfterTimedOutDrain_RedrainsCompletedHandler()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var history = new Mock<IHistoryService>();
        history
            .Setup(service => service.SearchWithStatus(""))
            // ReSharper disable AccessToDisposedClosure -- the finally releases and observes the request before the gates leave scope.
            .Returns(() =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
                return ([], null);
            });
        // ReSharper restore AccessToDisposedClosure

        using var fixture = new ApiFixture(history: history);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        var parked = client.GetAsync("/v1/history");

        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
            Assert.False(await fixture.Service.QuiesceAsync(TimeSpan.Zero));

            release.Set();
            await ObserveRequestCompletionAsync(parked);

            Assert.True(await fixture.Service.QuiesceAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            release.Set();
            await ObserveRequestCompletionAsync(parked);
        }
    }

    [Fact]
    public async Task LocalFileTranslateOnModelThatCannotTranslate_IsRefusedBeforeLoading()
    {
        var engine = new TranslationCapabilityEngine("english-only");
        using var fixture = new ApiFixture(
            transcriptionEngine: engine,
            audioProbeResult: new ProcessRunOutcome(ProcessRunStatus.Exited, 0, [0, 1, 2, 3], [], ProcessOutputStatus.Complete, null));
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        var path = fixture.CreateSupportedAudioFile();
        using var content = new StringContent(
            $$"""{"path":{{JsonSerializer.Serialize(path)}},"task":"translate"}""",
            Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("translation_unsupported", json.RootElement.GetProperty("reason").GetString());
        Assert.Equal((0, 0, 0), (engine.LoadCount, engine.SelectCount, engine.TranscribeCount));
    }

    [Fact]
    public async Task LocalFileTranslateOnUndeclaredModelOfEngineThatCannotTranslate_IsRefusedBeforeTranscribing()
    {
        var engine = new TranslationCapabilityEngine("legacy");
        using var fixture = new ApiFixture(
            transcriptionEngine: engine,
            audioProbeResult: new ProcessRunOutcome(ProcessRunStatus.Exited, 0, [0, 1, 2, 3], [], ProcessOutputStatus.Complete, null));
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        var path = fixture.CreateSupportedAudioFile();
        using var content = new StringContent(
            $$"""{"path":{{JsonSerializer.Serialize(path)}},"task":"translate"}""",
            Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("translation_unsupported", json.RootElement.GetProperty("reason").GetString());
        Assert.Equal(0, engine.TranscribeCount);
    }

    [Theory]
    [InlineData("multilingual", false)]
    [InlineData("legacy", true)]
    public async Task LocalFileTranslateOnModelThatCanTranslate_PassesTheTaskToTheEngine(
        string modelId,
        bool legacyEngineSupportsTranslation
    )
    {
        var engine = new TranslationCapabilityEngine(modelId, legacyEngineSupportsTranslation);
        var pipeline = new Mock<IPostProcessingPipeline>();
        pipeline
            .Setup(p => p.ProcessAsync(It.IsAny<string>(), It.IsAny<PipelineOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PostProcessingResult { Text = "transcribed" });
        var dictionary = new Mock<IDictionaryService>();
        dictionary.Setup(service => service.GetEnabledTerms()).Returns([]);
        using var fixture = new ApiFixture(
            transcriptionEngine: engine,
            dictionary: dictionary.Object,
            pipeline: pipeline.Object,
            audioProbeResult: new ProcessRunOutcome(ProcessRunStatus.Exited, 0, [0, 1, 2, 3], [], ProcessOutputStatus.Complete, null));
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        var path = fixture.CreateSupportedAudioFile();
        using var content = new StringContent(
            $$"""{"path":{{JsonSerializer.Serialize(path)}},"task":"translate"}""",
            Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, engine.TranscribeCount);
        Assert.True(engine.LastTranslate);
    }

    [Fact]
    public async Task ModelsEndpointReportsDeclaredTranslationPerModel()
    {
        using var fixture = new ApiFixture(transcriptionEngine: new TranslationCapabilityEngine("multilingual"));
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);

        using var response = await client.GetAsync("/v1/models");

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var declared = json.RootElement.GetProperty("models").EnumerateArray().ToDictionary(
            model => model.GetProperty("id").GetString()!,
            model => model.TryGetProperty("supports_translation", out var value) && value.ValueKind != JsonValueKind.Null
                ? value.GetBoolean()
                : (bool?)null);
        Assert.Equal(true, declared["multilingual"]);
        Assert.Equal(false, declared["english-only"]);
        Assert.Null(declared["legacy"]);
    }

    [Fact]
    public async Task LocalFileEndpointRejectsUnknownTaskAndFormat()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        var audioPath = fixture.CreateSupportedAudioFile();
        using var client = fixture.CreateTcpClient(withBearer: true);

        var taskError = await PostLocalFileForErrorAsync(
            client,
            $$"""{"path":{{JsonSerializer.Serialize(audioPath)}},"task":"transalte"}"""
        );
        var formatError = await PostLocalFileForErrorAsync(
            client,
            $$"""{"path":{{JsonSerializer.Serialize(audioPath)}},"response_format":"xml"}"""
        );

        Assert.Contains("Invalid task", taskError, StringComparison.Ordinal);
        Assert.Contains("Invalid response_format", formatError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocalFileEndpointRejectsInvalidLanguageWithStableReason()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        var audioPath = fixture.CreateSupportedAudioFile();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = new StringContent(
            $$"""{"path":{{JsonSerializer.Serialize(audioPath)}},"language":"notalang"}""",
            Encoding.UTF8,
            "application/json"
        );

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            "invalid_language_selection",
            json.RootElement.GetProperty("reason").GetString()
        );
        Assert.Contains(
            "valid BCP-47 tag",
            json.RootElement.GetProperty("error").GetString(),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task LocalFileEndpointRejectedFallbackProbeReturnsUnreadableFile()
    {
        using var fixture = new ApiFixture(
            audioProbeResult: new ProcessRunOutcome(
                ProcessRunStatus.Exited,
                1,
                [],
                [],
                ProcessOutputStatus.Complete,
                null
            )
        );
        fixture.Start();
        var audioPath = fixture.CreateAudioFile("extensionless-audio");
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = new StringContent(
            $$"""{"path":{{JsonSerializer.Serialize(audioPath)}}}""",
            Encoding.UTF8,
            "application/json"
        );

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        await AssertUnreadableLocalFileAsync(response);
        var invocation = Assert.Single(fixture.ProcessRunner.SupervisorInvocations);
        Assert.Equal("ffmpeg", invocation.Command.FileName);
        Assert.Equal(audioPath, invocation.Command.Arguments[4]);
    }

    [Fact]
    public async Task LocalFileEndpointKnownExtensionWithoutFfmpegReturnsServiceUnavailable()
    {
        using var fixture = new ApiFixture(ffmpegAvailable: false);
        fixture.Start();
        var audioPath = fixture.CreateSupportedAudioFile();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = new StringContent(
            $$"""{"path":{{JsonSerializer.Serialize(audioPath)}}}""",
            Encoding.UTF8,
            "application/json"
        );

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        // A recognized extension passes the format gate without ffmpeg; the
        // conversion requires it, so the endpoint answers 503 with a stable
        // reason instead of the loader's failure surfacing as a generic 500.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            "audio_importer_unavailable",
            json.RootElement.GetProperty("reason").GetString()
        );
    }

    [Fact]
    public async Task LocalFileEndpointProbeTimeoutReturnsServiceUnavailable()
    {
        using var fixture = new ApiFixture(
            audioProbeResult: new ProcessRunOutcome(
                ProcessRunStatus.TimedOut,
                null,
                [],
                [],
                ProcessOutputStatus.Complete,
                null
            )
        );
        fixture.Start();
        var audioPath = fixture.CreateAudioFile("extensionless-audio");
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = new StringContent(
            $$"""{"path":{{JsonSerializer.Serialize(audioPath)}}}""",
            Encoding.UTF8,
            "application/json"
        );

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            "Audio probe timed out",
            json.RootElement.GetProperty("error").GetString()
        );
        Assert.Equal(
            "audio_probe_timeout",
            json.RootElement.GetProperty("reason").GetString()
        );
    }

    [Fact]
    public async Task LocalFileEndpointRejectsFifoWithoutInvokingFfmpeg()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        // A FIFO passes File.Exists, and ffmpeg opening it would block until a
        // writer appears — pinning a dispatcher slot for the client's lifetime.
        var fifoPath = fixture.CreateFifo("pipe.wav");
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = new StringContent(
            $$"""{"path":{{JsonSerializer.Serialize(fifoPath)}}}""",
            Encoding.UTF8,
            "application/json"
        );

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        await AssertUnreadableLocalFileAsync(response);
        Assert.Empty(fixture.ProcessRunner.SupervisorInvocations);
    }

    [Theory]
    [InlineData("missing.wav")]
    [InlineData("directory.wav")]
    [InlineData("unreadable.wav")]
    public async Task LocalFileEndpointGivesOneAnswerForEveryUnusableFile(string name)
    {
        using var fixture = new ApiFixture(
            audioProbeResult: new ProcessRunOutcome(
                ProcessRunStatus.Exited,
                1,
                [],
                "Permission denied"u8.ToArray(),
                ProcessOutputStatus.Complete,
                null
            )
        );
        fixture.Start();
        var directory = Path.GetDirectoryName(fixture.CreateSupportedAudioFile())!;
        var path = Path.Join(directory, name);
        switch (name)
        {
            case "directory.wav":
                Directory.CreateDirectory(path);
                break;
            case "unreadable.wav":
                File.WriteAllBytes(path, [1, 2, 3]);
#pragma warning disable CA1416 // TypeWhisper.Linux.Tests targets the Linux host.
                File.SetUnixFileMode(path, UnixFileMode.None);
#pragma warning restore CA1416
                break;
        }

        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = new StringContent(
            JsonSerializer.Serialize(new { path }),
            Encoding.UTF8,
            "application/json"
        );

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        await AssertUnreadableLocalFileAsync(response);
    }

    [Fact]
    public async Task LocalFileEndpointChecksTheModelBeforeTheFile()
    {
        var engine = new UnconfiguredCloudTranscriptionEngine();
        using var fixture = new ApiFixture(transcriptionEngine: engine);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = new StringContent(
            JsonSerializer.Serialize(new { path = "/nonexistent/clip.wav", engine = engine.ProviderId }),
            Encoding.UTF8,
            "application/json");

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        await AssertProviderNotConfiguredAsync(response);
    }

    private static async Task AssertUnreadableLocalFileAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        Assert.Equal("audio_file_unreadable", json.RootElement.GetProperty("reason").GetString());
        Assert.Equal(
            "The audio file could not be read or decoded. Use an existing, readable audio or video file.",
            json.RootElement.GetProperty("error").GetString());
        Assert.DoesNotContain("Permission denied", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocalFileEndpointConversionTimeoutReturnsServiceUnavailable()
    {
        using var fixture = new ApiFixture(
            audioProbeResult: new ProcessRunOutcome(
                ProcessRunStatus.TimedOut,
                null,
                [],
                [],
                ProcessOutputStatus.Complete,
                null
            )
        );
        fixture.Start();
        // The recognized .wav extension skips the probe, so the staged TimedOut
        // outcome is consumed by the conversion run.
        var audioPath = fixture.CreateSupportedAudioFile();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using var content = new StringContent(
            $$"""{"path":{{JsonSerializer.Serialize(audioPath)}}}""",
            Encoding.UTF8,
            "application/json"
        );

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            "Audio conversion timed out",
            json.RootElement.GetProperty("error").GetString()
        );
        Assert.Equal(
            "audio_conversion_timeout",
            json.RootElement.GetProperty("reason").GetString()
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UndecodableAudioIsRefusedAndServerKeepsAnswering(bool upload)
    {
        using var fixture = new ApiFixture(
            audioProbeResult: new ProcessRunOutcome(
                ProcessRunStatus.Exited,
                1,
                [],
                "Error opening input files: Invalid data found when processing input"u8.ToArray(),
                ProcessOutputStatus.Complete,
                null
            )
        );
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);
        using HttpContent content = upload
            ? new ByteArrayContent("fixture deliberately invalid"u8.ToArray())
            : new StringContent(
                $$"""{"path":{{JsonSerializer.Serialize(fixture.CreateSupportedAudioFile())}}}""",
                Encoding.UTF8,
                "application/json"
            );
        if (upload)
        {
            content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        }

        using var response = await client.PostAsync(upload ? "/v1/transcribe" : "/v1/transcribe/local-file", content);

        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Invalid data", body);
        if (upload)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using var json = JsonDocument.Parse(body);
            Assert.Equal("Audio could not be decoded", json.RootElement.GetProperty("error").GetString());
            Assert.Equal("audio_decode_failed", json.RootElement.GetProperty("reason").GetString());
        }
        else
        {
            await AssertUnreadableLocalFileAsync(response);
        }

        using var status = await client.GetAsync("/v1/status");
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
    }

    [Fact]
    public async Task LocalFileEndpointSuccessfulFallbackProbePassesFormatGate()
    {
        using var fixture = new ApiFixture(
            audioProbeResult: new ProcessRunOutcome(
                ProcessRunStatus.Exited,
                0,
                [],
                [],
                ProcessOutputStatus.Complete,
                null
            )
        );
        fixture.Start();
        var audioPath = fixture.CreateAudioFile("extensionless-audio");
        using var client = fixture.CreateTcpClient(withBearer: true);

        using var content = new StringContent(
            $$"""{"path":{{JsonSerializer.Serialize(audioPath)}}}""",
            Encoding.UTF8,
            "application/json"
        );

        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.NotEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var invocations = fixture.ProcessRunner.SupervisorInvocations;
        Assert.True(invocations.Count >= 2, "the probe should pass and the conversion run");
        Assert.Equal("ffmpeg", invocations[0].Command.FileName);
        Assert.Contains("-frames:a", invocations[0].Command.Arguments);
    }

    [Fact]
    public async Task LocalFileEndpointRejectsOptionsBeforeProbingTheFile()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        var audioPath = fixture.CreateAudioFile("extensionless-audio");
        using var client = fixture.CreateTcpClient(withBearer: true);

        var error = await PostLocalFileForErrorAsync(
            client,
            $$"""{"path":{{JsonSerializer.Serialize(audioPath)}},"task":"invalid"}"""
        );

        Assert.Contains("Invalid task", error, StringComparison.Ordinal);
        Assert.Empty(fixture.ProcessRunner.SupervisorInvocations);
    }

    [Fact]
    public async Task LocalFileEndpointRecognizedExtensionDoesNotProbe()
    {
        using var fixture = new ApiFixture();
        fixture.Start();
        var audioPath = fixture.CreateSupportedAudioFile();
        using var client = fixture.CreateTcpClient(withBearer: true);

        var error = await PostLocalFileForErrorAsync(
            client,
            $$"""{"path":{{JsonSerializer.Serialize(audioPath)}},"task":"invalid"}"""
        );

        Assert.Contains("Invalid task", error, StringComparison.Ordinal);
        Assert.Empty(fixture.ProcessRunner.SupervisorInvocations);
    }

    [Fact]
    public async Task ProfileToggleApi_EnableWithCollidingHotkey_Returns409AndLeavesDisabled()
    {
        using var fixture = new ApiFixture();
        fixture.Profiles.AddProfile(
            new Profile
            {
                Id = "disabled-profile",
                Name = "Disabled profile",
                IsEnabled = false,
                HotkeyData = "Alt+F8",
            }
        );
        fixture.PromptActions.AddAction(
            new PromptAction
            {
                Id = "enabled-action",
                Name = "Enabled action",
                SystemPrompt = "x",
                HotkeyKey = "Alt+F8",
            }
        );
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);

        using var response = await client.PutAsync(
            "/v1/profiles/toggle?id=disabled-profile",
            null
        );

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("hotkey-collision", json.RootElement.GetProperty("reason").GetString());
        Assert.Equal(
            "Profile hotkey cannot be enabled because it conflicts with an enabled shortcut.",
            json.RootElement.GetProperty("error").GetString()
        );
        Assert.False(Assert.Single(fixture.Profiles.Profiles).IsEnabled);
    }

    [Fact]
    public async Task ProfileToggleApi_DisableDoesNotRequireHotkeyValidation()
    {
        using var fixture = new ApiFixture();
        fixture.Profiles.AddProfile(
            new Profile
            {
                Id = "enabled-profile",
                Name = "Enabled profile",
                HotkeyData = "Ctrl+NoSuchKey",
                HotkeyBehavior = ProfileHotkeyBehavior.ProcessSelectedText,
                PromptActionId = "missing-action",
            }
        );
        fixture.Start();
        using var client = fixture.CreateUnixClient(withBearer: true);

        using var response = await client.PutAsync(
            "/v1/profiles/toggle?id=enabled-profile",
            null
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(json.RootElement.GetProperty("is_enabled").GetBoolean());
        Assert.False(Assert.Single(fixture.Profiles.Profiles).IsEnabled);
    }

    private static async Task<string> PostLocalFileForErrorAsync(HttpClient client, string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/v1/transcribe/local-file", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("error").GetString()!;
    }

    private static async Task ObserveRequestCompletionAsync(
        Task<HttpResponseMessage> request
    )
    {
        try
        {
            using var response = await request;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Quiesce cancels the admitted request's linked RequestAborted token.
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HistoryListing_DamagedHistory_AddsAWarningToTheNormalAnswer(bool damaged)
    {
        var history = new Mock<IHistoryService>();
        var problem = damaged ? new HistoryFileProblem(IsUnreadable: false, "/data/history.json.broken-1", DateTime.UtcNow) : null;
        history.Setup(service => service.SearchWithStatus("")).Returns(([], problem));
        using var fixture = new ApiFixture(history: history);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);

        using var response = await client.GetAsync("/v1/history");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(0, json.RootElement.GetProperty("total").GetInt32());
        Assert.Equal(damaged, json.RootElement.TryGetProperty("warning", out _));
    }

    [Fact]
    public async Task HistoryListing_PutsTheNewestFirst_AlsoWhenAnOlderOneWasSavedLater()
    {
        var now = DateTime.UtcNow;
        var history = new Mock<IHistoryService>();
        history.Setup(service => service.SearchWithStatus("")).Returns((
        [
            new TranscriptionRecord { Id = "older", Timestamp = now.AddSeconds(-5), RawText = "older", FinalText = "older" },
            new TranscriptionRecord { Id = "newer", Timestamp = now, RawText = "newer", FinalText = "newer" },
        ], null));
        using var fixture = new ApiFixture(history: history);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);

        using var json = JsonDocument.Parse(await client.GetStringAsync("/v1/history"));

        Assert.Equal(["newer", "older"],
            json.RootElement.GetProperty("records").EnumerateArray().Select(record => record.GetProperty("id").GetString()));
    }

    [Theory]
    [InlineData("/v1/history", 1)]
    [InlineData("/v1/history?q=final", 1)]
    [InlineData("/v1/history?q=missing", 0)]
    public async Task HistoryListing_ReadThatFailsOnce_IsNotAnsweredAsEmpty(string url, int expected)
    {
        var directory = TestPaths.CreateTempDirectory("TypeWhisper.HistoryReadFailsOnce");
        try
        {
            var path = Path.Join(directory, "history.json");
            new HistoryService(path).AddRecord(new TranscriptionRecord
            {
                Id = "existing", Timestamp = DateTime.UtcNow, RawText = "raw", FinalText = "final",
            });
            await using var unreadable = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var errorLog = new Mock<IErrorLogService>();
            errorLog.SetupGet(log => log.Entries).Returns([]);
            // The first failed read is logged, so every read after it succeeds.
            errorLog.Setup(log => log.AddEntry(It.IsAny<string>(), It.IsAny<string>())).Callback(unreadable.Dispose);
            var real = new HistoryService(path, errorLog: errorLog.Object);
            var history = new Mock<IHistoryService>();
            history.Setup(service => service.SearchWithStatus(It.IsAny<string>())).Returns<string>(real.SearchWithStatus);
            using var fixture = new ApiFixture(history: history);
            fixture.Start();
            using var client = fixture.CreateTcpClient(withBearer: true);

            using var failed = await client.GetAsync(url);
            using var next = await client.GetAsync(url);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
            Assert.Equal(HttpStatusCode.OK, next.StatusCode);
            using var json = JsonDocument.Parse(await next.Content.ReadAsStringAsync());
            Assert.Equal(expected, json.RootElement.GetProperty("total").GetInt32());
        }
        finally
        {
            TestPaths.DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task HistoryListing_UnreadableHistory_IsNotAnsweredAsEmpty()
    {
        var history = new Mock<IHistoryService>();
        history.Setup(service => service.SearchWithStatus(""))
            .Returns(([], new HistoryFileProblem(IsUnreadable: true, "/data/history.json")));
        using var fixture = new ApiFixture(history: history);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);

        using var response = await client.GetAsync("/v1/history");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task HistoryListing_SkipsRecordsThatDidNotSucceed()
    {
        var history = new Mock<IHistoryService>();
        history
            .Setup(service => service.SearchWithStatus(""))
            .Returns(([
                new TranscriptionRecord
                {
                    Id = "ok", Timestamp = DateTime.UtcNow, RawText = "raw", FinalText = "kept final",
                },
                new TranscriptionRecord
                {
                    Id = "failed", Timestamp = DateTime.UtcNow, RawText = "", FinalText = "",
                    Status = TranscriptionRecordStatus.TranscriptionFailed, FailureMessage = "dropped failure",
                },
            ], null));

        using var fixture = new ApiFixture(history: history);
        fixture.Start();
        using var client = fixture.CreateTcpClient(withBearer: true);

        using var response = await client.GetAsync("/v1/history");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(1, json.RootElement.GetProperty("total").GetInt32());
        var record = Assert.Single(json.RootElement.GetProperty("records").EnumerateArray().ToList());
        Assert.Equal("ok", record.GetProperty("id").GetString());
    }

    [Fact]
    public async Task HistorySearch_ListsRankedMatchesFirstThenPlainMatches()
    {
        TranscriptionRecord[] records =
        [
            Record("mention", "The report mentions the budget once among many other words about rain and wind."),
            Record("app", "nothing here", "Budget Planner"),
            Record("focus", "Budget, budget, budget."),
        ];
        var history = new Mock<IHistoryService>();
        history.SetupGet(service => service.Records).Returns(records);
        history.Setup(service => service.SearchWithStatus("")).Returns((records, null));
        var directory = TestPaths.CreateTempDirectory("TypeWhisper.HistorySearchApi");
        using var index = new HistorySearchIndex(Path.Join(directory, HistorySearchIndex.DirectoryName));
        index.Upsert([.. records.Select(HistorySearchRecord.From).OfType<HistorySearchRecord>()]);
        // On, without a pass during the test: the index above is what it searches.
        var indexer = new HistorySearchIndexer(history.Object, index, (_, _) => { }, startupDelay: TimeSpan.FromHours(1));
        indexer.Start();
        try
        {
            using var fixture = new ApiFixture(
                history: history,
                historySearch: new HistorySearchService(index, indexer, (_, _) => { })
            );
            fixture.Start();
            using var client = fixture.CreateTcpClient(withBearer: true);

            using var response = await client.GetAsync("/v1/history?q=budget");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(3, json.RootElement.GetProperty("total").GetInt32());
            Assert.Equal(
                ["focus", "mention", "app"],
                json.RootElement.GetProperty("records").EnumerateArray().Select(record => record.GetProperty("id").GetString())
            );
        }
        finally
        {
            await indexer.StopAsync();
            TestPaths.DeleteDirectory(directory);
        }

        return;

        static TranscriptionRecord Record(string id, string text, string? app = null) => new()
        {
            Id = id, Timestamp = DateTime.UtcNow, RawText = text, FinalText = text, AppName = app,
        };
    }

    private sealed class ApiFixture : IDisposable
    {
        private readonly string? _originalConfigHome =
            Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        private readonly string _tempDirectory =
            TestPaths.CreateTempDirectory("TypeWhisper.HttpApiUnixSocketTests");
        private readonly HotkeyService _hotkeys = TestShortcutBackend.CreateHotkeyService();
        
        private readonly DictationSessionResultStore _sessionResults = new();
        private AppSettings _current;

        internal ApiFixture(
            Func<Socket, bool>? validateUnixPeer = null,
            Mock<IHistoryService>? history = null,
            ProcessRunOutcome? audioProbeResult = null,
            bool ffmpegAvailable = true,
            ITranscriptionEngineRole? transcriptionEngine = null,
            IDictionaryService? dictionary = null,
            IPostProcessingPipeline? pipeline = null,
            ITranslationService? translation = null,
            IReadOnlyList<ITranscriptionEngineRole>? transcriptionEngines = null,
            bool vocabularyBoostingEnabled = false,
            IActiveWindowService? activeWindow = null,
            BrowserExtensionContextStore? browserContext = null,
            HistorySearchService? historySearch = null
        )
        {
            Port = GetFreeTcpPort();
            SocketPath = Path.Join(_tempDirectory, "api.sock");
            DiscoveryPath = Path.Join(
                _tempDirectory,
                "config",
                "typewhisper",
                "api-discovery.json"
            );
            Environment.SetEnvironmentVariable(
                "XDG_CONFIG_HOME",
                Path.Join(_tempDirectory, "config")
            );

            _current = new AppSettings
            {
                SelectedModelId = transcriptionEngine is null
                    ? null
                    : ModelManagerService.GetPluginModelId(
                        transcriptionEngine.PluginId,
                        transcriptionEngine.SelectedModelId ?? "test"
                    ),
                VocabularyBoostingEnabled = vocabularyBoostingEnabled,
                ApiServerEnabled = true,
                ApiServerPort = Port,
                ApiServerBearerToken = Token,
            };
            Settings = new Mock<ISettingsService>();
            Settings.SetupGet(service => service.Current).Returns(() => _current);
            Settings
                .Setup(service => service.Update(It.IsAny<Func<AppSettings, AppSettings>>()))
                .Returns((Func<AppSettings, AppSettings> mutate) =>
                {
                    _current = mutate(_current);
                    return _current;
                });

            Models = new ModelManagerService(
                TestPluginManagerFactory.Create(transcriptionEngines: transcriptionEngines ?? (transcriptionEngine is null ? null : [transcriptionEngine])),
                Settings.Object
            );
            var historyService = history ?? new Mock<IHistoryService>();
            Profiles = new ProfileService(Path.Join(_tempDirectory, "profiles.json"));
            PromptActions = new PromptActionService(
                Path.Join(_tempDirectory, "prompt-actions.json")
            );
            ProcessRunner = new FakeProcessRunner
            {
                SupervisorDefault = audioProbeResult,
            };
            var commands = new SystemCommandAvailabilityService(ProcessRunner);
            // The content probe short-circuits to "unsupported" when ffmpeg is
            // absent, so probe-path tests need it declared available; the
            // importer-unavailable tests opt out.
            commands.RaiseSnapshotChangedForTests(
                commands.GetSnapshot() with { HasFfmpeg = ffmpegAvailable }
            );
            ProcessRunner.Invocations.Clear();
            ProcessRunner.SupervisorInvocations.Clear();
            var audioFiles = new AudioFileService(commands, ProcessRunner);
            Audio = new AudioRecordingService(_ => { }, () => 0, () => { });
            Recorder = new RecorderService(Audio, Settings.Object, _tempDirectory);
            Service = new HttpApiService(
                Models,
                Settings.Object,
                audioFiles,
                historyService.Object,
                Profiles,
                PromptActions,
                _hotkeys,
                dictionary!,
                new Mock<IVocabularyBoostingService>().Object,
                new VocabularyRescoringService(
                    Models.PluginManager,
                    Settings.Object,
                    dictionary!,
                    Models
                ),
                pipeline!,
                translation!,
                null!,
                _sessionResults,
                Recorder,
                new ApiDiscoveryFile(),
                Path.Join(_tempDirectory, "secret-protection.key"),
                SocketPath,
                validateUnixPeer,
                activeWindow,
                browserContext,
                historySearch
            );
        }

        internal AudioRecordingService Audio { get; }
        internal RecorderService Recorder { get; }
        // ReSharper disable once ConvertToAutoPropertyWhenPossible -- the field is the fixture's whole folder; this names one use of it.
        internal string RecordingDirectory => _tempDirectory;

        internal ModelManagerService Models { get; }

        internal int Port { get; private set; }

        internal string SocketPath { get; }

        internal string DiscoveryPath { get; }

        internal ProfileService Profiles { get; }

        internal PromptActionService PromptActions { get; }

        internal FakeProcessRunner ProcessRunner { get; }

        internal Mock<ISettingsService> Settings { get; }

        internal HttpApiService Service { get; }

        internal void Start()
        {
            Service.ApplySettings();
            // GetFreeTcpPort releases the port before Kestrel binds it, so another process can take it first.
            for (var retry = 0; retry < 3 && Service.StatusText.Contains("address already in use", StringComparison.OrdinalIgnoreCase); retry++)
            {
                Port = GetFreeTcpPort();
                _current = _current with { ApiServerPort = Port };
                Service.ApplySettings();
            }

            Assert.StartsWith(
                "Local API is running",
                Service.StatusText,
                StringComparison.Ordinal
            );
        }

        /// <summary>Creates an empty file with a supported audio extension so the handler reaches option validation.</summary>
        internal string CreateSupportedAudioFile()
        {
            return CreateAudioFile("clip.wav");
        }

        internal string CreateAudioFile(string fileName)
        {
            var path = Path.Join(_tempDirectory, fileName);
            File.WriteAllBytes(path, []);
            return path;
        }

        internal string CreateFifo(string fileName)
        {
            var path = Path.Join(_tempDirectory, fileName);
            using var mkfifo = Process.Start("mkfifo", [path]);
            mkfifo.WaitForExit();
            Assert.Equal(0, mkfifo.ExitCode);
            return path;
        }

        /// <summary>Occupies the discovery directory's path with a file so the write fails.</summary>
        internal void BlockDiscoveryDirectory()
        {
            var directory = Path.GetDirectoryName(DiscoveryPath)!;
            Directory.CreateDirectory(Path.GetDirectoryName(directory)!);
            File.WriteAllText(directory, "not a directory");
        }

        internal void Disable()
        {
            _current = _current with { ApiServerEnabled = false };
            Service.ApplySettings();
        }

        internal Task DisableInBackground()
        {
            _current = _current with { ApiServerEnabled = false };
            return Service.ApplySettingsInBackground();
        }

        internal Task EnableInBackground()
        {
            _current = _current with { ApiServerEnabled = true };
            return Service.ApplySettingsInBackground();
        }

        internal HttpClient CreateTcpClient(bool withBearer, TimeSpan? timeout = null)
        {
            var client = new HttpClient
            {
                BaseAddress = new Uri($"http://localhost:{Port}"),
                Timeout = timeout ?? TimeSpan.FromSeconds(3),
            };
            AddBearer(client, withBearer);
            return client;
        }

        internal HttpClient CreateUnixClient(bool withBearer, TimeSpan? timeout = null)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectCallback = async (_, ct) =>
                {
                    var socket = new Socket(
                        AddressFamily.Unix,
                        SocketType.Stream,
                        ProtocolType.Unspecified
                    );
                    try
                    {
                        await socket.ConnectAsync(
                            new UnixDomainSocketEndPoint(SocketPath),
                            ct
                        );
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                },
            };
            var client = new HttpClient(handler)
            {
                BaseAddress = new Uri("http://localhost"),
                Timeout = timeout ?? TimeSpan.FromSeconds(3),
            };
            AddBearer(client, withBearer);
            return client;
        }

        public void Dispose()
        {
            Service.Dispose();
            Recorder.Dispose();
            Audio.Dispose();
            _sessionResults.Dispose();
            Models.Dispose();
            _hotkeys.Dispose();
            Environment.SetEnvironmentVariable(
                "XDG_CONFIG_HOME",
                _originalConfigHome
            );
            TestPaths.DeleteDirectory(_tempDirectory);
        }

        private static void AddBearer(HttpClient client, bool withBearer)
        {
            if (withBearer)
            {
                client.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", Token);
            }
        }

        internal static int GetFreeTcpPort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
    }
}
