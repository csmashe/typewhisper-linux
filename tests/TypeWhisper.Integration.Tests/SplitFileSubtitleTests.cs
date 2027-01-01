using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Services;
using TypeWhisper.Integration.Tests.TestDoubles;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Plugin.OpenRouter;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Processes;
using TypeWhisper.Tests;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>A file too large for one upload gives subtitles with all of its text, or none.</summary>
public sealed class SplitFileSubtitleTests
{
    private const string TimedModel = "cohere/transcribe-2";
    private const string Whisper = "openai/whisper-large-v3-turbo";
    private const string First = "The first part speaks.";
    private const string Second = "The second part speaks.";

    [Theory]
    [InlineData(TimedModel, "timed", "timed", true)]
    [InlineData(TimedModel, "timed", "refused", false)]
    [InlineData(TimedModel, "refused", "timed", false)]
    [InlineData(TimedModel, "timed", "incomplete", false)]
    [InlineData(TimedModel, "timed", "silent", true)]
    [InlineData(Whisper, "timed", "timed", true)]
    [InlineData(Whisper, "timed", "untimed", false)]
    [Trait("Category", "Integration")]
    public Task SplitFile_HasCompleteSubtitlesOrNone(string model, string first, string second, bool subtitles) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture();
            var directory = TestPaths.NewTempPath("SplitFileSubtitleTests");
            Directory.CreateDirectory(directory);
            try
            {
                var file = Path.Join(directory, "talk.wav");
                await File.WriteAllBytesAsync(file, Tone(4));
                var text = second == "silent" ? First : $"{First} {Second}";
                var files = fixture.Provider.GetRequiredService<IFileTranscriptionProcessor>();

                using (var plugin = await UseAsync(fixture, model, first, second))
                {
                    var result = await files.ProcessAsync(file, _ => { }, null, CancellationToken.None);
                    Assert.Equal(text, result.RawResult.Text);
                    var srt = SubtitleExporter.ToSrt(result.RawResult.Segments);
                    AssertSubtitles(srt);
                    if (subtitles && second == "timed")
                        Assert.Contains("00:00:02", srt);
                }

                using (var plugin = await UseAsync(fixture, model, first, second))
                {
                    var item = await WatchAsync(files, file, directory);
                    Assert.Equal(subtitles, item.Success);
                    if (subtitles)
                        AssertSubtitles(await File.ReadAllTextAsync(item.OutputPath!));
                }

                using var api = StartApi(fixture);
                foreach (var format in (string[])["srt", "verbose_json"])
                {
                    using var plugin = await UseAsync(fixture, model, first, second);
                    using var content = new MultipartFormDataContent();
                    content.Add(new ByteArrayContent(await File.ReadAllBytesAsync(file)), "file", "talk.wav");
                    content.Add(new StringContent(format), "response_format");
                    using var response = await api.PostAsync("/v1/transcribe", content);
                    var body = await response.Content.ReadAsStringAsync();

                    if (format == "srt")
                    {
                        Assert.Equal(subtitles ? HttpStatusCode.OK : HttpStatusCode.UnprocessableEntity, response.StatusCode);
                        if (subtitles)
                            AssertSubtitles(body);
                        continue;
                    }

                    using var json = JsonDocument.Parse(body);
                    Assert.Equal(text, json.RootElement.GetProperty("text").GetString());
                    Assert.Equal(subtitles, json.RootElement.GetProperty("segments").GetArrayLength() > 0);
                }

                void AssertSubtitles(string srt)
                {
                    Assert.Equal(subtitles, srt.Contains(First));
                    Assert.Equal(subtitles && second != "silent", srt.Contains(Second));
                }
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        });

    // A new plugin for each request, since it remembers refused times.
    private static async Task<OpenRouterPlugin> UseAsync(
        OrchestratorCompositionFixture fixture, string model, string first, string second)
    {
        var plugin = new OpenRouterPlugin(new HttpClient(new SplittingServer(first, second)));
        await plugin.SetApiKeyAsync("test-key");
        plugin.SetFetchedTranscriptionModels(
            [new OpenRouterFetchedModel(model, model, "0", "0", VerboseJson: true, SegmentTimes: true)]);
        SetField(fixture.PluginManager, "_transcriptionEngines", new List<ITranscriptionEngineRole> { plugin });
        var commands = fixture.Provider.GetRequiredService<SystemCommandAvailabilityService>();
        commands.RaiseSnapshotChangedForTests(commands.GetSnapshot() with { HasFfmpeg = true });
        SetField(fixture.Provider.GetRequiredService<AudioFileService>(), "_processRunner", new WavRunner());
        fixture.Settings.Update(current => current with
        {
            SelectedModelId = ModelManagerService.GetPluginModelId(plugin.PluginId, model),
        });
        return plugin;
    }

    private static async Task<WatchFolderHistoryItem> WatchAsync(IFileTranscriptionProcessor files, string file, string directory)
    {
        var input = Directory.CreateDirectory(Path.Join(directory, "in")).FullName;
        var output = Directory.CreateDirectory(Path.Join(directory, "out")).FullName;
        await using var watch = new WatchFolderService(Path.Join(directory, "data"));
        var done = new TaskCompletionSource<WatchFolderHistoryItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        watch.FileProcessed += (_, item) => done.TrySetResult(item);
        File.Copy(file, Path.Join(input, "talk.wav"));
        watch.Start(new WatchFolderOptions(input, output, WatchFolderOutputFormat.Srt, false), async (request, ct) =>
        {
            var result = await files.ProcessAsync(request.FilePath, _ => { }, null, ct);
            return new WatchFolderTranscriptionResult(
                result.ProcessedText, null, result.RawResult.Duration, 0, result.RawResult.Segments, null, null);
        });
        var processed = await BoundedTest.WaitAsync(done.Task);
        await watch.StopAsync();
        return processed;
    }

    private static HttpClient StartApi(OrchestratorCompositionFixture fixture)
    {
        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        fixture.Settings.Update(current => current with
        {
            ApiServerEnabled = true, ApiServerBearerToken = "test-token", ApiServerPort = port,
        });
        fixture.Provider.GetRequiredService<HttpApiService>().ApplySettings();
        var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-token");
        return client;
    }

    private static byte[] Tone(int seconds)
    {
        var data = new byte[16_000 * 2 * seconds];
        for (var i = 0; i < data.Length / 2; i++)
            BitConverter.TryWriteBytes(data.AsSpan(i * 2), (short)(8000 * Math.Sin(i * 0.05)));
        return new TranscriptionUploadSplitter.Pcm16Wav(data, 1, 16_000).Encode(0, data.Length / 2);
    }

    private static void SetField(object target, string name, object value) =>
        (target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(target.GetType().Name, name)).SetValue(target, value);

    /// <summary>Refuses the whole file as too large, then answers each half as told.</summary>
    private sealed class SplittingServer(string first, string second) : HttpMessageHandler
    {
        private int _answered;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var timed = body.RootElement.TryGetProperty("response_format", out _);
            if (body.RootElement.GetProperty("input_audio").GetProperty("data").GetString()!.Length > 100_000)
                return Answer(HttpStatusCode.RequestEntityTooLarge, "{}");

            var isFirst = _answered == 0;
            var kind = isFirst ? first : second;
            if (kind == "refused" && timed)
                return Answer(HttpStatusCode.BadRequest, "{}");

            _answered++;
            var text = kind == "silent" ? "" : isFirst ? First : Second;
            object[] segments = !timed || kind is "untimed" or "silent"
                ? []
                : [new { text = kind == "incomplete" ? text[..10] : text, start = 0.1, end = 1.5 }];
            return Answer(HttpStatusCode.OK, JsonSerializer.Serialize(new { text, duration = 2, segments }));
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    /// <summary>Returns the file as the converted audio; it is a 16 kHz mono WAV already.</summary>
    private sealed class WavRunner : HeadlessProcessRunner, IProcessRunner
    {
        public new async Task<ProcessRunOutcome> RunOneShotAsync(
            ProcessCommand command, ProcessOneShotOptions options, CancellationToken ct = default) =>
            command.FileName == "ffmpeg"
                ? new ProcessRunOutcome(
                    ProcessRunStatus.Exited,
                    0,
                    await File.ReadAllBytesAsync(command.Arguments[command.Arguments.ToList().IndexOf("-i") + 1], ct),
                    [],
                    ProcessOutputStatus.Complete,
                    null)
                : await base.RunOneShotAsync(command, options, ct);
    }
}
