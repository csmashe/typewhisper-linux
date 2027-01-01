extern alias CohereTranscribe;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CohereTranscribe::TypeWhisper.Plugin.CohereTranscribe;
using Moq;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.Processes;
using CudaRuntimeProvisioner = CohereTranscribe::TypeWhisper.Plugins.Shared.Cuda.CudaRuntimeProvisioner;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class CohereTranscribePluginTests : IDisposable
{
    private static readonly JsonSerializerOptions s_jsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(10);

    private readonly string _root = Path.Join(Path.GetTempPath(), "cohere-transcribe-tests-" + Guid.NewGuid().ToString("N"));
    private readonly HttpClient _failingHttp = new(new FailingHandler());

    public void Dispose()
    {
        _failingHttp.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void VersionMatchesTheManifest()
    {
        var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(SourcePath("manifest.json")), s_jsonOptions)!;
        using var plugin = new CohereTranscribePlugin();

        Assert.Equal(manifest.Id, plugin.PluginId);
        Assert.Equal(manifest.Version, plugin.PluginVersion);
    }

    [Fact]
    public void OffersTranscribe2AsTheRecommendedModelIn14Languages()
    {
        using var plugin = new CohereTranscribePlugin();

        Assert.Equal("cohere-transcribe", plugin.ProviderId);
        Assert.False(plugin.SupportsTranslation);
        Assert.True(plugin.SupportsModelDownload);
        Assert.True(plugin.ProvisionsCudaRuntimeOnDemand);
        Assert.Equal(
            [TranscriptionAccelerationBackend.Cpu, TranscriptionAccelerationBackend.NvidiaCuda, TranscriptionAccelerationBackend.Vulkan],
            plugin.SupportedAccelerationBackends);
        Assert.Equal(["en", "de", "fr", "it", "es", "pt", "el", "nl", "pl", "vi", "zh", "ar", "ja", "ko"], plugin.SupportedLanguages);
        Assert.Equal(7, plugin.TranscriptionModels.Count);
        var recommended = Assert.Single(plugin.TranscriptionModels, model => model.IsRecommended);
        Assert.Equal(CohereModelCatalog.Transcribe2Q5KModelId, recommended.Id);
        Assert.Equal("~1.5 GB", recommended.SizeDescription);
        Assert.Equal("~504 MB", plugin.TranscriptionModels.Single(model => model.Id == CohereModelCatalog.Transcribe2NanoQ8ModelId).SizeDescription);
        Assert.All(plugin.TranscriptionModels, model => Assert.Equal(14, model.LanguageCount));
    }

    [Fact]
    public void EveryDownloadIsPinnedToARevisionAndAHash()
    {
        var artifacts = CohereModelCatalog.All.Select(model => model.Weights)
            .Append(CohereModelCatalog.VadModel)
            .Append(CohereModelCatalog.LanguageIdModel)
            .Concat(CrispAsrRuntimeCatalog.All.Select(package => package.Archive));

        Assert.All(artifacts, artifact =>
        {
            Assert.Matches("^[0-9a-f]{64}$", artifact.Sha256);
            Assert.True(artifact.Size > 0);
            Assert.EndsWith("/" + artifact.FileName, artifact.Url, StringComparison.Ordinal);
            Assert.Matches(@"^https://(huggingface\.co/[^/]+/[^/]+/resolve/[0-9a-f]{40}/|github\.com/CrispStrobe/CrispASR/releases/download/v0\.8\.57/)",
                artifact.Url);
        });
        Assert.All(CohereModelCatalog.All, model => Assert.Equal(model.Family == CohereModelFamily.Transcribe03_2026, model.UsesAuxiliaryModels));
    }

    [Fact]
    public void ProcessorsWithoutAvx2GetTheLegacyCpuBuild()
    {
        Assert.Same(CrispAsrRuntimeCatalog.Cpu, CrispAsrRuntimeCatalog.For(CrispAsrBackend.Cpu, hasAvx2: true));
        Assert.Same(CrispAsrRuntimeCatalog.CpuLegacy, CrispAsrRuntimeCatalog.For(CrispAsrBackend.Cpu, hasAvx2: false));
        Assert.Same(CrispAsrRuntimeCatalog.Cuda, CrispAsrRuntimeCatalog.For(CrispAsrBackend.Cuda, hasAvx2: false));
        Assert.Same(CrispAsrRuntimeCatalog.Vulkan, CrispAsrRuntimeCatalog.For(CrispAsrBackend.Vulkan, hasAvx2: false));
    }

    [Fact]
    public void Transcribe2StartsTheCohereV2BackendInCleanModeWithoutVad()
    {
        var arguments = CrispAsrServer.BuildArguments(Launch(CohereModelCatalog.Transcribe2Q5KModelId, CrispAsrBackend.Cpu), 43126, null);

        Assert.Equal(
            ["--server", "--backend", "cohere_v2", "--model", "/models/weights.gguf", "--host", "127.0.0.1", "--port", "43126",
                "--language", "auto", "--transcript-mode", "clean", "--threads", "4", "--gpu-backend", "cpu", "--no-gpu"],
            arguments);
    }

    [Fact]
    public void Transcribe03_2026KeepsItsVadAndLanguageIdPipeline()
    {
        var arguments = CrispAsrServer.BuildArguments(Launch(CohereModelCatalog.Q5ModelId, CrispAsrBackend.Cuda), 43126, null);

        Assert.Equal(
            ["--server", "--backend", "cohere", "--model", "/models/weights.gguf", "--host", "127.0.0.1", "--port", "43126",
                "--language", "auto", "--lid-backend", "ecapa", "--lid-model", "/models/lid.gguf", "--vad", "--vad-model",
                "/models/vad.bin", "--strict-pipeline", "--require-vad", "--threads", "4", "--gpu-backend", "cuda"],
            arguments);
    }

    [Fact]
    public void OnlyVulkanGetsTheSelectedDevice()
    {
        Assert.Equal(["--gpu-backend", "vulkan", "--device", "1"],
            CrispAsrServer.BuildArguments(Launch(CohereModelCatalog.Transcribe2Q5KModelId, CrispAsrBackend.Vulkan), 1, 1).TakeLast(4));
        Assert.Equal(["--gpu-backend", "vulkan"],
            CrispAsrServer.BuildArguments(Launch(CohereModelCatalog.Transcribe2Q5KModelId, CrispAsrBackend.Vulkan), 1, null).TakeLast(2));
        Assert.DoesNotContain("--device", CrispAsrServer.BuildArguments(Launch(CohereModelCatalog.Transcribe2Q5KModelId, CrispAsrBackend.Cuda), 1, 1));
        Assert.DoesNotContain("--device", CrispAsrServer.BuildArguments(Launch(CohereModelCatalog.Transcribe2Q5KModelId, CrispAsrBackend.Cpu), 1, 1));
    }

    [Fact]
    public void TheRuntimeFolderLeadsTheLibraryPathAndTheKeyStaysOffTheCommandLine()
    {
        var launch = Launch(CohereModelCatalog.Transcribe2Q5KModelId, CrispAsrBackend.Cuda) with { CudaLibraryPath = "/cuda/libs:/usr/local/cuda/lib64" };

        var environment = CrispAsrServer.BuildEnvironment(launch, "secret", "/appimage/usr/lib");

        Assert.Equal("/runtime:/cuda/libs:/usr/local/cuda/lib64:/appimage/usr/lib", environment["LD_LIBRARY_PATH"]);
        Assert.Equal("secret", environment["CRISPASR_API_KEYS"]);
        Assert.Equal("/cache", environment["CRISPASR_CACHE_DIR"]);
        Assert.Equal("/runtime", CrispAsrServer.BuildEnvironment(launch with { CudaLibraryPath = null }, "k", null)["LD_LIBRARY_PATH"]);
        Assert.DoesNotContain("secret", CrispAsrServer.BuildArguments(launch, 1, null));
    }

    [Theory]
    [InlineData(null, "auto")]
    [InlineData("de", "de")]
    public async Task Transcribe2AlwaysNamesTheLanguageAndAsksForWordTimes(string? language, string expected)
    {
        using var request = CrispAsrServer.CreateRequest("http://127.0.0.1:5", "key", "m", CohereModelFamily.Transcribe2, [1, 2], language);
        var fields = await FormFieldsAsync(request);

        Assert.Equal("http://127.0.0.1:5/v1/audio/transcriptions", request.RequestUri!.ToString());
        Assert.Equal(new AuthenticationHeaderValue("Bearer", "key"), request.Headers.Authorization);
        Assert.Equal(expected, fields["language"]);
        Assert.Equal("word", fields["timestamp_granularities[]"]);
        Assert.Equal("verbose_json", fields["response_format"]);
    }

    [Fact]
    public async Task Transcribe03_2026LeavesAnAutomaticLanguageToItsLanguageIdModel()
    {
        using var automatic = CrispAsrServer.CreateRequest("http://h", "k", "m", CohereModelFamily.Transcribe03_2026, [1], null);
        using var german = CrispAsrServer.CreateRequest("http://h", "k", "m", CohereModelFamily.Transcribe03_2026, [1], "de");

        var automaticFields = await FormFieldsAsync(automatic);
        Assert.False(automaticFields.ContainsKey("language"));
        Assert.False(automaticFields.ContainsKey("timestamp_granularities[]"));
        Assert.Equal("de", (await FormFieldsAsync(german))["language"]);
    }

    [Fact]
    public void ParsesTextSegmentsAndWordTimesFromVerboseJson()
    {
        // Trimmed from a real CrispASR 0.8.57 answer, plus malformed entries that must be skipped.
        const string json = """
            {"task":"transcribe","language":"auto","duration":3.505,"text":"Concord returned to its place.",
             "segments":[{"id":0,"start":0.55,"end":3.35,"text":" Concord returned to its place.","no_speech_prob":0.0,
               "words":[{"word":"Concord","start":0.55,"end":1.18},{"word":"returned","start":"1.19","end":"1.64"},
                        {"word":" ","start":1.6,"end":1.7},{"word":"to","start":2,"end":1},{"start":2,"end":3},"x"]},
               "broken"]}
            """;

        var result = CrispAsrServer.ParseResponse(json);

        Assert.Equal("Concord returned to its place.", result.Text);
        Assert.Null(result.DetectedLanguage);
        Assert.Equal(3.505, result.DurationSeconds);
        var segment = Assert.Single(result.Segments);
        Assert.Equal(("Concord returned to its place.", 0.55, 3.35), (segment.Text, segment.Start, segment.End));
        Assert.Equal([new VocabularyTokenTiming("Concord", 0.55, 1.18), new VocabularyTokenTiming("returned", 1.19, 1.64)],
            result.TokenTimings);
    }

    [Fact]
    public void ReportsALanguageThatCrispAsrDetected()
    {
        Assert.Equal("en", CrispAsrServer.ParseResponse("""{"text":"Hi","language":"en"}""").DetectedLanguage);
        // ECAPA labeled German speech "lb" on the dev machine; Cohere has no Luxembourgish.
        Assert.Null(CrispAsrServer.ParseResponse("""{"text":"Hallo","language":"lb"}""").DetectedLanguage);
        Assert.Throws<InvalidOperationException>(() => CrispAsrServer.ParseResponse("""{"error":"x"}"""));
    }

    [Theory]
    // Lines from CrispASR 0.8.57 logs on the dev machine.
    [InlineData("cohere_v2: encoder 48 x d=1280, decoder 8 x d=1024 (8/4 heads), vocab 16384, 14 languages, backend CUDA0", "Cuda")]
    [InlineData("cohere_v2: encoder 24 x d=768, decoder 4 x d=1024 (8/4 heads), vocab 16384, 14 languages, backend CPU", "Cpu")]
    [InlineData("cohere_v2: encoder 48 x d=1280, decoder 8 x d=1024 (8/4 heads), vocab 16384, 14 languages, backend Vulkan0", "Vulkan")]
    [InlineData("cohere: backend: CPU (CPU-only)", "Cpu")]
    [InlineData("cohere: backend: CUDA0", "Cuda")]
    public void ReadsTheDeviceCrispAsrLoadedTheModelOn(string line, string expected) =>
        Assert.Equal(Enum.Parse<CrispAsrBackend>(expected), CrispAsrServer.ParseReportedBackend(line));

    [Theory]
    [InlineData("crispasr-server: backend 'cohere_v2' loaded, model '/m.gguf'")]
    [InlineData("crispasr_init_gpu_backend: using preferred GPU backend: CUDA0")]
    [InlineData("load_backend: loaded CPU backend from /r/libggml-cpu-alderlake.so")]
    public void IgnoresOtherBackendLines(string line) => Assert.Null(CrispAsrServer.ParseReportedBackend(line));

    [Fact]
    public void FindsTheLoopbackListenerInTheTcpTable()
    {
        const string table = """
              sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode
               0: 0100007F:A876 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 778899 1 0000000000000000 100 0 0 10 0
               1: 0100007F:A876 0100007F:C350 01 00000000:00000000 00:00000000 00000000  1000        0 112233 1 0000000000000000 20 4 30 10 -1
               2: 00000000:A877 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 445566 1 0000000000000000 100 0 0 10 0
            """;

        Assert.Equal(778899, LoopbackListenerOwner.FindListenerInode(0xA876, table));
        Assert.Null(LoopbackListenerOwner.FindListenerInode(0xA877, table));
        Assert.Null(LoopbackListenerOwner.FindListenerInode(80, table));
    }

    [Fact]
    public void ReadsTheParentEvenWhenTheCommandNameHasSpacesAndParentheses()
    {
        Directory.CreateDirectory(_root);
        var stat = Path.Join(_root, "stat");
        File.WriteAllText(stat, "4242 (crisp asr) (x)) S 4100 4242 4100 0 -1 4194560 0 0");

        Assert.Equal(4100, LoopbackListenerOwner.ReadParent(stat));
        Assert.Null(LoopbackListenerOwner.ReadParent(Path.Join(_root, "missing")));
    }

    [Fact]
    public void FindsTheListenerOwnerAmongTheLauncherDescendants()
    {
        var proc = Path.Join(_root, "proc");
        FakeProcess(proc, 100, parent: 1);
        FakeProcess(proc, 200, parent: 100, "socket:[7]");
        FakeProcess(proc, 300, parent: 1, "socket:[9]");

        Assert.Equal(200, LoopbackListenerOwner.FindOwnerInTree(100, 7, proc));
        Assert.Null(LoopbackListenerOwner.FindOwnerInTree(100, 9, proc));
    }

    [Fact]
    public void FindsTheListenerOfThisProcessThroughTheRealProcFileSystem()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var inode = LoopbackListenerOwner.FindListenerInode(port);

        Assert.NotNull(inode);
        Assert.Equal(Environment.ProcessId, LoopbackListenerOwner.FindOwnerInTree(Environment.ProcessId, inode.Value));
        Assert.True(LoopbackListenerOwner.HoldsSocket(Environment.ProcessId, inode.Value));
    }

    [Fact]
    public async Task ChecksTheListenerBeforeEveryRequest()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var connections = 0;
        using var stopping = new CancellationTokenSource();
        var serving = ServeHealthAsync(listener, () => Interlocked.Increment(ref connections), stopping.Token);
        var checks = 0;
        // ReSharper disable once ShortLivedHttpClient -- the test needs a client on the handler under test.
        using var http = new HttpClient(CrispAsrServer.CreateHandler(() => Interlocked.Increment(ref checks) > 0));

        for (var request = 0; request < 2; request++)
        {
            using var response = await http.GetAsync($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/health");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        // The server answers with keep-alive, so a pooled connection would skip the second check.
        Assert.Equal(2, checks);
        Assert.Equal(2, connections);
        await stopping.CancelAsync();
        listener.Stop();
        await serving;
    }

    [Fact]
    public async Task SendsNoAudioToAProgramThatTookTheServersPort()
    {
        var (server, sessions) = CrispAsrServerWithFakeSessions();
        using (server)
        {
            await server.StartAsync(FakeSessionLaunch(), CancellationToken.None);
            var port = sessions[0].ReleasePort();
            sessions[0].Output.Writer.Complete();
            // Another process: the fake session runs in this one, so a listener here would count as the server's.
            var start = new ProcessStartInfo("python3") { RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var argument in (string[])["-c", IntruderScript, port.ToString()])
                start.ArgumentList.Add(argument);
            using var intruder = Process.Start(start)!;
            try
            {
                Assert.Equal("listening", await intruder.StandardOutput.ReadLineAsync());

                await Assert.ThrowsAsync<PluginRequestException>(
                    () => server.TranscribeAsync([1, 2, 3], null, CancellationToken.None));

                Assert.Equal("received 0",
                    await intruder.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)));
            }
            finally
            {
                intruder.Kill();
            }
        }
    }

    private const string IntruderScript = """
        import socket, sys
        listener = socket.socket()
        listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        listener.bind(("127.0.0.1", int(sys.argv[1])))
        listener.listen(1)
        print("listening", flush=True)
        connection, _ = listener.accept()
        connection.settimeout(10)
        print("received", len(connection.recv(65536)), flush=True)
        """;

    [Fact]
    public async Task OutputFromAStoppedSessionDoesNotReachTheNextOne()
    {
        var (server, sessions) = CrispAsrServerWithFakeSessions();
        using (server)
        {
            await server.StartAsync(FakeSessionLaunch(), CancellationToken.None);
            await server.StartAsync(FakeSessionLaunch(), CancellationToken.None);

            // A line the first session wrote before it stopped, read only now.
            sessions[0].Output.Writer.TryWrite(new ProcessOutputLine(ProcessStream.StandardError, "cohere: backend: CUDA0"));
            sessions[0].Output.Writer.Complete();
            await sessions[0].ReadEnded.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(CrispAsrBackend.Cpu, server.ActiveBackend);
        }
    }

    [Fact]
    public async Task UnpacksPlainFilesOwnerOnlyAndKeepsTheExecutableBit()
    {
        var archive = Archive(("rt/", null, TarEntryType.Directory, UnixFileMode.None),
            ("rt/crispasr", "binary"u8.ToArray(), TarEntryType.RegularFile, (UnixFileMode)0b111_101_101),
            ("rt/LICENSE", "MIT"u8.ToArray(), TarEntryType.RegularFile, (UnixFileMode)0b110_110_110));
        var target = Path.Join(_root, "out");

        await CohereLocalAssets.ExtractTarGzAsync(archive, target, CancellationToken.None);

        Assert.Equal("binary", await File.ReadAllTextAsync(Path.Join(target, "rt", "crispasr")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(Path.Join(target, "rt", "crispasr")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Join(target, "rt", "LICENSE")));
    }

    [Theory]
    [InlineData("../escape", TarEntryType.RegularFile)]
    [InlineData("rt/link", TarEntryType.SymbolicLink)]
    [InlineData("rt/hard", TarEntryType.HardLink)]
    public async Task RejectsLinksAndPathsThatLeaveTheRuntimeFolder(string name, TarEntryType type)
    {
        var archive = Archive((name, type == TarEntryType.RegularFile ? "x"u8.ToArray() : null, type, UnixFileMode.UserRead));

        await Assert.ThrowsAsync<InvalidDataException>(
            () => CohereLocalAssets.ExtractTarGzAsync(archive, Path.Join(_root, "out"), CancellationToken.None));
        Assert.False(File.Exists(Path.Join(_root, "escape")));
    }

    [Fact]
    public void RejectsADownloadWhoseHashDiffers()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Join(_root, "file");
        File.WriteAllText(path, "abc");
        var good = new RemoteArtifact("file", "https://x/file", 3, "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");

        CohereLocalAssets.Verify(good, path);
        Assert.Throws<InvalidDataException>(() => CohereLocalAssets.Verify(good with { Sha256 = new string('0', 64) }, path));
        Assert.Throws<InvalidDataException>(() => CohereLocalAssets.Verify(good with { Size = 4 }, path));
    }

    [Fact]
    public void TheLauncherPassesTheExitCodeThrough()
    {
        using var launcher = StartLauncher("/bin/sh", "-c", "exit 7");

        Assert.True(launcher.WaitForExit(10_000));
        Assert.Equal(7, launcher.ExitCode);
    }

    [Fact]
    public async Task TheLauncherStopsTheRuntimeWhenItsParentGoesAway()
    {
        using var launcher = StartLauncher("/bin/sleep", "300");
        var sleeper = await WaitForChildAsync(launcher.Id, "sleep");

        // Closing standard input is what the parent's exit does, crash included.
        launcher.StandardInput.Close();

        Assert.True(launcher.WaitForExit(10_000));
        Assert.False(IsProcessRunning(sleeper, "sleep"));
    }

    [Fact]
    public async Task LoadsOnTheCpuAndReportsIt()
    {
        var server = new FakeServer();
        using var plugin = await ActivatedPluginAsync(server);
        await InstallRuntimeAsync(CrispAsrRuntimeCatalog.For(CrispAsrBackend.Cpu));
        InstallModel(CohereModelCatalog.Transcribe2NanoQ8ModelId);
        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);

        Assert.True(plugin.IsModelDownloaded(CohereModelCatalog.Transcribe2NanoQ8ModelId));
        await plugin.LoadModelAsync(CohereModelCatalog.Transcribe2NanoQ8ModelId, CancellationToken.None);

        var launch = Assert.Single(server.Launches);
        Assert.Equal(CrispAsrBackend.Cpu, launch.Backend);
        Assert.Equal("crispasr", Path.GetFileName(launch.ExecutablePath));
        Assert.EndsWith("/Models/cohere-transcribe-2-nano-q8_0/cohere-transcribe-2-nano-q8_0.gguf", launch.ModelPaths.Weights);
        Assert.Null(launch.CudaLibraryPath);
        Assert.Equal((TranscriptionAccelerationBackend.Cpu, "Using CPU"),
            (plugin.AccelerationStatus.ActiveBackend, plugin.AccelerationStatus.DisplayText));

        // The same model on the same device is already loaded.
        await plugin.LoadModelAsync(CohereModelCatalog.Transcribe2NanoQ8ModelId, CancellationToken.None);
        Assert.Single(server.Launches);
    }

    [Fact]
    public async Task AModelIsNotReadyWithoutTheCpuRuntime()
    {
        using var plugin = await ActivatedPluginAsync(new FakeServer());
        InstallModel(CohereModelCatalog.Transcribe2NanoQ8ModelId);

        Assert.False(plugin.IsModelDownloaded(CohereModelCatalog.Transcribe2NanoQ8ModelId));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => plugin.LoadModelAsync(CohereModelCatalog.Transcribe2Q5KModelId, CancellationToken.None));
    }

    // ReSharper disable MethodSupportsCancellation -- the token cancels only the download.
    [Fact]
    public async Task ALoadedModelKeepsWorkingWhileAnotherDownloads()
    {
        var server = new FakeServer();
        var download = new StalledHandler();
        using var plugin = await ActivatedPluginAsync(_ => server, Host(Path.Join(_root, "data")).Object, download);
        await InstallRuntimeAsync(CrispAsrRuntimeCatalog.For(CrispAsrBackend.Cpu));
        InstallModel(CohereModelCatalog.Transcribe2Q5KModelId);
        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        plugin.SelectModel(CohereModelCatalog.Transcribe2Q5KModelId);
        using var cancel = new CancellationTokenSource();
        var downloading = plugin.DownloadModelAsync(CohereModelCatalog.Transcribe2NanoQ8ModelId, null, cancel.Token);
        await download.Started.WaitAsync(s_patience);

        var result = await plugin.TranscribeAsync([1, 2], "en", false, null, CancellationToken.None).WaitAsync(s_patience);
        await plugin.UnloadModelAsync().WaitAsync(s_patience);
        await plugin.LoadModelAsync(CohereModelCatalog.Transcribe2Q5KModelId, CancellationToken.None).WaitAsync(s_patience);

        Assert.Equal("hello", result.Text);
        Assert.True(server.IsRunning);
        Assert.False(downloading.IsCompleted);
        // The model being downloaded can't be loaded early.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => plugin.LoadModelAsync(CohereModelCatalog.Transcribe2NanoQ8ModelId, CancellationToken.None));

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloading.WaitAsync(s_patience));
    }

    [Fact]
    public async Task DeletingAModelDoesNotWaitForTheDownloadOfAnother()
    {
        var download = new StalledHandler();
        using var plugin = await ActivatedPluginAsync(_ => new FakeServer(), Host(Path.Join(_root, "data")).Object, download);
        InstallModel(CohereModelCatalog.Q4KModelId);
        using var cancel = new CancellationTokenSource();
        var downloading = plugin.DownloadModelAsync(CohereModelCatalog.Q5ModelId, null, cancel.Token);
        await download.Started.WaitAsync(s_patience);

        await plugin.DeleteModelAsync(CohereModelCatalog.Q4KModelId, CancellationToken.None).WaitAsync(s_patience);

        var paths = Assets().GetModelPaths(CohereModelCatalog.Q4KModelId);
        Assert.False(File.Exists(paths.Weights));
        // The model being downloaded needs the shared files too.
        Assert.True(File.Exists(paths.VadModel));
        Assert.False(downloading.IsCompleted);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloading.WaitAsync(s_patience));
    }
    // ReSharper restore MethodSupportsCancellation

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeactivatingAndDisposingStopADownloadAndWaitForIt(bool dispose)
    {
        var server = new FakeServer();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var download = new StalledHandler(stopped.Task);
        using var plugin = await ActivatedPluginAsync(_ => server, Host(Path.Join(_root, "data")).Object, download);
        var downloading = plugin.DownloadModelAsync(CohereModelCatalog.Transcribe2NanoQ8ModelId, null, CancellationToken.None);
        await download.Started.WaitAsync(s_patience);

        Task ending;
        try
        {
            // ReSharper disable once DisposeOnUsingVariable -- this Dispose is the one under test; the later one does nothing.
            ending = dispose ? Task.Run(plugin.Dispose) : plugin.DeactivateAsync();
            await download.Cancelled.WaitAsync(s_patience);
            await Task.Delay(200);
            Assert.False(ending.IsCompleted);
            Assert.False(server.Disposed);
        }
        finally
        {
            // A failed assertion would otherwise leave the plugin's own Dispose waiting for the download.
            stopped.SetResult();
        }

        await ending.WaitAsync(s_patience);
        Assert.True(server.Disposed);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloading.WaitAsync(s_patience));
    }

    [Fact]
    public async Task AVulkanRuntimeThatCannotBeDownloadedFallsBackToTheCpu()
    {
        var server = new FakeServer();
        using var plugin = await ActivatedPluginAsync(server);
        await InstallRuntimeAsync(CrispAsrRuntimeCatalog.For(CrispAsrBackend.Cpu));
        InstallModel(CohereModelCatalog.Transcribe2NanoQ8ModelId);
        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.Vulkan);

        await plugin.LoadModelAsync(CohereModelCatalog.Transcribe2NanoQ8ModelId, CancellationToken.None);

        Assert.Equal(CrispAsrBackend.Cpu, Assert.Single(server.Launches).Backend);
        Assert.Equal(TranscriptionAccelerationBackend.Cpu, plugin.AccelerationStatus.ActiveBackend);
        Assert.StartsWith("Vulkan is unavailable, so the CPU is used", plugin.AccelerationStatus.Detail);
    }

    [Fact]
    public async Task AVulkanServerThatFailsToStartFallsBackToTheCpu()
    {
        var server = new FakeServer { FailBackend = CrispAsrBackend.Vulkan };
        using var plugin = await ActivatedPluginAsync(server);
        await InstallRuntimeAsync(CrispAsrRuntimeCatalog.For(CrispAsrBackend.Cpu));
        await InstallRuntimeAsync(CrispAsrRuntimeCatalog.Vulkan);
        InstallModel(CohereModelCatalog.Transcribe2NanoQ8ModelId);
        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.Vulkan);

        await plugin.LoadModelAsync(CohereModelCatalog.Transcribe2NanoQ8ModelId, CancellationToken.None);

        Assert.Equal([CrispAsrBackend.Vulkan, CrispAsrBackend.Cpu], server.Launches.Select(launch => launch.Backend));
        Assert.Contains("no Vulkan device", plugin.AccelerationStatus.Detail);
    }

    [Fact]
    public async Task ACudaRuntimeThatCannotBePreparedFallsBackToTheCpu()
    {
        var server = new FakeServer();
        using var plugin = await ActivatedPluginAsync(server);
        await InstallRuntimeAsync(CrispAsrRuntimeCatalog.For(CrispAsrBackend.Cpu));
        InstallModel(CohereModelCatalog.Transcribe2NanoQ8ModelId);
        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.NvidiaCuda);

        await plugin.LoadModelAsync(CohereModelCatalog.Transcribe2NanoQ8ModelId, CancellationToken.None);

        Assert.Equal(CrispAsrBackend.Cpu, Assert.Single(server.Launches).Backend);
        Assert.StartsWith("NVIDIA CUDA is unavailable, so the CPU is used", plugin.AccelerationStatus.Detail);
    }

    [Fact]
    public async Task CudaDownloadProgress_LeavesOutLibrariesThatAreAlreadyThere()
    {
        // Serves only the first of the runtime's hundreds of megabytes.
        using var http = new HttpClient(new MegabyteHandler());
        // ReSharper disable once AccessToDisposedClosure -- the plugin is disposed before http.
        using var plugin = new CohereTranscribePlugin(http, _ => new FakeServer(), _ => new CudaRuntimeProvisioner(
            Path.Join(_root, "cuda"), http, null, Path.Join(_root, "legacy-cuda"), Directory.Move)
        {
            SystemLibraryProbeForTests = _ => true,
        });
        await plugin.ActivateAsync(Host(Path.Join(_root, "data")).Object);
        InstallModel(CohereModelCatalog.Transcribe2NanoQ8ModelId);
        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.NvidiaCuda);
        using var cts = new CancellationTokenSource();
        var firstBytes = new FirstPositiveReport(cts);

        var load = plugin.LoadModelAsync(CohereModelCatalog.Transcribe2NanoQ8ModelId, firstBytes, cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load);

        Assert.InRange(firstBytes.Value, 0.0001, 0.1);
    }

    /// <summary>Keeps the first value above zero and stops the work there.</summary>
    private sealed class FirstPositiveReport(CancellationTokenSource stop) : IProgress<double>
    {
        public double Value { get; private set; }

        public void Report(double value)
        {
            if (value <= 0 || Value > 0)
                return;
            Value = value;
            stop.Cancel();
        }
    }

    private sealed class MegabyteHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1 << 20]) });
    }

    [Fact]
    public async Task SaysSoWhenCrispAsrFoundNoDeviceForTheRequestedGpu()
    {
        var server = new FakeServer { Reported = CrispAsrBackend.Cpu };
        using var plugin = await ActivatedPluginAsync(server);
        await InstallRuntimeAsync(CrispAsrRuntimeCatalog.For(CrispAsrBackend.Cpu));
        await InstallRuntimeAsync(CrispAsrRuntimeCatalog.Vulkan);
        InstallModel(CohereModelCatalog.Transcribe2NanoQ8ModelId);
        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.Vulkan);

        await plugin.LoadModelAsync(CohereModelCatalog.Transcribe2NanoQ8ModelId, CancellationToken.None);

        Assert.Equal(CrispAsrBackend.Vulkan, Assert.Single(server.Launches).Backend);
        Assert.Equal(TranscriptionAccelerationBackend.Cpu, plugin.AccelerationStatus.ActiveBackend);
        Assert.Equal("Vulkan was requested, but CrispASR found no usable device for it.", plugin.AccelerationStatus.Detail);
    }

    [Fact]
    public async Task RestartsAStoppedServerAndRetriesTheTranscriptionOnce()
    {
        var server = new FakeServer();
        using var plugin = await ActivatedPluginAsync(server);
        await InstallRuntimeAsync(CrispAsrRuntimeCatalog.For(CrispAsrBackend.Cpu));
        InstallModel(CohereModelCatalog.Transcribe2NanoQ8ModelId);
        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        plugin.SelectModel(CohereModelCatalog.Transcribe2NanoQ8ModelId);
        server.CrashOnNextTranscription = true;

        var result = await plugin.TranscribeAsync([1, 2], "en-US", false, null, CancellationToken.None);

        Assert.Equal("hello", result.Text);
        Assert.Equal(2, server.Launches.Count);
        Assert.Equal(["en", "en"], server.Languages);
    }

    // CrispASR 0.8.57's answers and log lines, recorded with GPU allocations made to fail.
    private const string NoSegments = """{"text": "", "duration": 6.540, "segments": []}""";
    private const string OneSilentSegment =
        """{"text": "", "duration": 6.540, "segments": [{"start": 0.0, "end": 6.54, "text": ""}]}""";
    private const string Hello =
        """{"text": "hello world", "duration": 6.540, "segments": [{"start": 0.0, "end": 6.54, "text": "hello world"}]}""";
    private const string World =
        """{"text": "world", "duration": 6.540, "segments": [{"start": 3.0, "end": 6.54, "text": "world"}]}""";
    private const string AllocationFailed =
        "ggml_gallocr_reserve_n_impl: failed to allocate Vulkan0 buffer of size 49651632";

    [Theory]
    // Transcribe 2 returns nothing at all, 03-2026 only the parts that fitted.
    [InlineData(CohereModelCatalog.Transcribe2NanoQ8ModelId, NoSegments)]
    [InlineData(CohereModelCatalog.Q4KModelId, NoSegments)]
    [InlineData(CohereModelCatalog.Q4KModelId, World)]
    public async Task TranscribesOnTheCpuWhenTheGpuRunsOutOfMemory(string modelId, string gpuAnswer)
    {
        // The log is read after the answer, as it often is with the real process.
        var crisp = new ScriptedCrispAsr(launch => launch.OnVulkan
            ? new ScriptedAnswer(gpuAnswer, [AllocationFailed])
            : new ScriptedAnswer(Hello));
        using var plugin = await VulkanPluginAsync(crisp, modelId);

        var first = await plugin.TranscribeAsync([1, 2], "en", false, null, CancellationToken.None);
        var second = await plugin.TranscribeAsync([1, 2], "en", false, null, CancellationToken.None);

        Assert.Equal(("hello world", "hello world"), (first.Text, second.Text));
        // The second one goes straight to the CPU.
        Assert.Equal(["vulkan", "cpu"], crisp.Backends);
        Assert.Equal(
            new TranscriptionAccelerationStatus(TranscriptionAccelerationBackend.Cpu, "Using CPU",
                "Vulkan failed during a transcription, so the CPU is used until the model loads again: CrispASR ran out of memory."),
            plugin.AccelerationStatus);
    }

    [Fact]
    public async Task LoadingTheModelAgainAfterAGpuFailureTriesTheGpu()
    {
        var memoryIsFree = false;
        // ReSharper disable once AccessToModifiedClosure -- the server must see the later value.
        var crisp = new ScriptedCrispAsr(launch => launch.OnVulkan && !memoryIsFree
            ? new ScriptedAnswer(NoSegments, [AllocationFailed])
            : new ScriptedAnswer(Hello));
        using var plugin = await VulkanPluginAsync(crisp, CohereModelCatalog.Transcribe2NanoQ8ModelId);
        await plugin.TranscribeAsync([1, 2], "en", false, null, CancellationToken.None);

        memoryIsFree = true;
        await plugin.LoadModelAsync(CohereModelCatalog.Transcribe2NanoQ8ModelId, CancellationToken.None);
        var result = await plugin.TranscribeAsync([1, 2], "en", false, null, CancellationToken.None);

        Assert.Equal("hello world", result.Text);
        Assert.Equal(["vulkan", "cpu", "vulkan"], crisp.Backends);
        Assert.Equal("Using Vulkan", plugin.AccelerationStatus.DisplayText);
    }

    [Theory]
    [InlineData(CohereModelCatalog.Transcribe2NanoQ8ModelId, OneSilentSegment)]
    [InlineData(CohereModelCatalog.Transcribe2NanoQ8ModelId, """{"text": "", "duration": 0.009, "segments": []}""")]
    [InlineData(CohereModelCatalog.Q4KModelId, NoSegments)]
    public async Task SilenceStaysEmptyWithoutARetry(string modelId, string answer)
    {
        var crisp = new ScriptedCrispAsr(_ => new ScriptedAnswer(answer));
        using var plugin = await VulkanPluginAsync(crisp, modelId);

        var result = await plugin.TranscribeAsync([1, 2], "en", false, null, CancellationToken.None);

        Assert.Equal("", result.Text);
        Assert.Equal(["vulkan"], crisp.Backends);
        Assert.Equal("Using Vulkan", plugin.AccelerationStatus.DisplayText);
    }

    [Fact]
    public async Task ALateLogLineIsNotBlamedOnTheNextRequest()
    {
        var crisp = new ScriptedCrispAsr(_ => new ScriptedAnswer(Hello, [], LinesBefore: [AllocationFailed]));
        using var plugin = await VulkanPluginAsync(crisp, CohereModelCatalog.Q4KModelId);

        await plugin.TranscribeAsync([1, 2], "en", false, null, CancellationToken.None);
        await plugin.TranscribeAsync([1, 2], "en", false, null, CancellationToken.None);

        Assert.Equal(["vulkan"], crisp.Backends);
    }

    [Fact]
    public async Task ACrispAsrThatDiesWithoutMemoryIsReplacedOnTheCpu()
    {
        // 03-2026 aborts when its cross-attention cache cannot be allocated.
        var crisp = new ScriptedCrispAsr(launch => launch.OnVulkan
            ? new ScriptedAnswer(null, ["ggml_vulkan: Device memory allocation of size 1212416 failed."])
            : new ScriptedAnswer(Hello));
        using var plugin = await VulkanPluginAsync(crisp, CohereModelCatalog.Q4KModelId);

        var result = await plugin.TranscribeAsync([1, 2], "en", false, null, CancellationToken.None);

        Assert.Equal("hello world", result.Text);
        Assert.Equal(["vulkan", "cpu"], crisp.Backends);
    }

    [Fact]
    public async Task AnAnswerWithoutACompleteLogIsTranscribedAgainOnTheCpu()
    {
        // The line that names a failed part may be missing, and 03-2026 gives no other sign of one.
        var crisp = new ScriptedCrispAsr(launch => new ScriptedAnswer(launch.OnVulkan ? World : Hello, LogsEnd: false));
        var log = new List<string>();
        using var plugin = await VulkanPluginAsync(crisp, CohereModelCatalog.Q4KModelId, log);

        var result = await plugin.TranscribeAsync([1, 2], "en", false, null, CancellationToken.None);

        // Nothing could replace the CPU's text, so it is kept and the doubt is logged.
        Assert.Equal("hello world", result.Text);
        Assert.Equal(["vulkan", "cpu"], crisp.Backends);
        Assert.Contains("CrispASR on Cpu did not log the end of a transcription, so text may be missing.", log);
    }

    [Theory]
    [InlineData(true, "CrispASR ran out of memory.")]
    [InlineData(false, "CrispASR did not start: no such file")]
    public async Task SaysSoWhenTheCpuCannotTakeOver(bool cpuStarts, string reason)
    {
        var crisp = new ScriptedCrispAsr(_ => new ScriptedAnswer(NoSegments, [AllocationFailed])) { CpuStarts = cpuStarts };
        using var plugin = await VulkanPluginAsync(crisp, CohereModelCatalog.Transcribe2NanoQ8ModelId);

        var error = await Assert.ThrowsAsync<PluginRequestException>(
            () => plugin.TranscribeAsync([1, 2], "en", false, null, CancellationToken.None));

        Assert.Equal(
            $"Vulkan failed during the transcription: CrispASR ran out of memory. The CPU could not take over: {reason}",
            error.Message);
        Assert.Equal(["vulkan", "cpu"], crisp.Backends);
    }

    [Fact]
    public async Task CancellingTheCpuRetryStopsCrispAsrAndTheNextRequestWorks()
    {
        using var cancel = new CancellationTokenSource();
        var requests = 0;
        var crisp = new ScriptedCrispAsr(launch =>
        {
            if (++requests == 1)
                return new ScriptedAnswer(NoSegments, [AllocationFailed]);
            // ReSharper disable once AccessToDisposedClosure -- the server answers only while this test waits for it.
            if (!launch.OnVulkan)
                cancel.Cancel();
            return new ScriptedAnswer(Hello);
        });
        using var plugin = await VulkanPluginAsync(crisp, CohereModelCatalog.Transcribe2NanoQ8ModelId);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => plugin.TranscribeAsync([1, 2], "en", false, null, cancel.Token));
        Assert.Equal("Not loaded", plugin.AccelerationStatus.DisplayText);
        var result = await plugin.TranscribeAsync([1, 2], "en", false, null, CancellationToken.None);

        Assert.Equal("hello world", result.Text);
        Assert.Equal(["vulkan", "cpu", "vulkan"], crisp.Backends);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(500)]
    public async Task CancellingTheWaitForTheCpuRetrysLogStopsCrispAsr(int status)
    {
        using var cancel = new CancellationTokenSource();
        var requests = 0;
        var crisp = new ScriptedCrispAsr(launch =>
        {
            if (++requests == 1)
                return new ScriptedAnswer(NoSegments, [AllocationFailed]);
            return launch.OnVulkan
                ? new ScriptedAnswer(Hello)
                // ReSharper disable once AccessToDisposedClosure -- the server answers only while this test waits for it.
                : new ScriptedAnswer(Hello, LogsEnd: false, Status: status, Answered: cancel.Cancel);
        });
        using var plugin = await VulkanPluginAsync(crisp, CohereModelCatalog.Q4KModelId);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => plugin.TranscribeAsync([1, 2], "en", false, null, cancel.Token));
        Assert.Equal("Not loaded", plugin.AccelerationStatus.DisplayText);
        var result = await plugin.TranscribeAsync([1, 2], "en", false, null, CancellationToken.None);

        Assert.Equal("hello world", result.Text);
        Assert.Equal(["vulkan", "cpu", "vulkan"], crisp.Backends);
    }

    [Theory]
    [InlineData("ggml_backend_cuda_buffer_type_alloc_buffer: allocating 2.56 MiB on device 0: cudaMalloc failed: out of memory", true)]
    [InlineData("ggml_backend_buft_alloc_buffer_n_default: failed to allocate CUDA0 buffer of size 2686976", true)]
    [InlineData("ggml_backend_cpu_buffer_type_alloc_buffer: failed to allocate buffer of size 1212416", true)]
    [InlineData("CUDA error: out of memory", true)]
    [InlineData("ggml_vulkan: vk::Device::allocateMemory: ErrorOutOfDeviceMemory", true)]
    [InlineData("ggml_cuda_host_malloc: failed to allocate 4.00 MiB of pinned memory: out of memory", false)]
    [InlineData("CUDA pool[0]: alloc of 4.00 MiB failed, flushing 8.00 MiB of cached buffers and retrying", false)]
    public void RecognizesFailedAllocationsThatLoseText(string line, bool expected) =>
        Assert.Equal(expected, CrispAsrServer.IsAllocationFailure(line));

    [Fact]
    public async Task DoesNotRetryATranscriptionTheServerTimedOutOn()
    {
        var server = new FakeServer();
        using var plugin = await ActivatedPluginAsync(server);
        await InstallRuntimeAsync(CrispAsrRuntimeCatalog.For(CrispAsrBackend.Cpu));
        InstallModel(CohereModelCatalog.Transcribe2NanoQ8ModelId);
        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        plugin.SelectModel(CohereModelCatalog.Transcribe2NanoQ8ModelId);
        server.HangOnNextTranscription = true;

        await Assert.ThrowsAsync<TimeoutException>(() => plugin.TranscribeAsync([1, 2], "en", false, null, CancellationToken.None));
        Assert.Single(server.Launches);

        var result = await plugin.TranscribeAsync([1, 2], "en", false, null, CancellationToken.None);
        Assert.Equal("hello", result.Text);
        Assert.Equal(2, server.Launches.Count);
    }

    [Fact]
    public void GivesATranscriptionTwoMinutesPlusTenTimesItsAudio() =>
        Assert.Equal(TimeSpan.FromSeconds(220), CrispAsrServer.TranscriptionTimeout(16000 * 2 * 10));

    [Theory]
    [InlineData(null, null)]
    [InlineData("auto", null)]
    [InlineData("pt_BR", "pt")]
    [InlineData("ZH-hans", "zh")]
    public void NormalizesLanguages(string? language, string? expected) =>
        Assert.Equal(expected, CohereTranscribePlugin.NormalizeLanguage(language));

    [Fact]
    public void RefusesALanguageCohereDoesNotKnow() =>
        Assert.Throws<NotSupportedException>(() => CohereTranscribePlugin.NormalizeLanguage("ru"));

    [Fact]
    public async Task RefusesTranslation()
    {
        using var plugin = await ActivatedPluginAsync(new FakeServer());

        await Assert.ThrowsAsync<NotSupportedException>(() => plugin.TranscribeAsync([1], null, true, null, CancellationToken.None));
    }

    [Fact]
    public async Task DeletingTheLoadedModelStopsTheServer()
    {
        var server = new FakeServer();
        using var plugin = await ActivatedPluginAsync(server);
        await InstallRuntimeAsync(CrispAsrRuntimeCatalog.For(CrispAsrBackend.Cpu));
        InstallModel(CohereModelCatalog.Transcribe2NanoQ8ModelId);
        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        plugin.SelectModel(CohereModelCatalog.Transcribe2NanoQ8ModelId);
        await plugin.LoadModelAsync(CohereModelCatalog.Transcribe2NanoQ8ModelId, CancellationToken.None);

        await plugin.DeleteModelAsync(CohereModelCatalog.Transcribe2NanoQ8ModelId, CancellationToken.None);

        Assert.False(server.IsRunning);
        Assert.Null(plugin.SelectedModelId);
        Assert.False(plugin.IsModelDownloaded(CohereModelCatalog.Transcribe2NanoQ8ModelId));
    }

    [Fact]
    public async Task DeletingAModelWaitsForAnotherInstancesDownload()
    {
        InstallModel(CohereModelCatalog.Transcribe2NanoQ8ModelId);
        var assets = Assets();
        var weights = assets.GetModelPaths(CohereModelCatalog.Transcribe2NanoQ8ModelId).Weights;
        Task delete;
        await using (new FileStream(Path.Join(_root, "data", "Models", $".{CohereModelCatalog.Transcribe2NanoQ8ModelId}.download.lock"), FileMode.OpenOrCreate,
                         FileAccess.ReadWrite, FileShare.None))
        {
            delete = assets.DeleteModelAsync(CohereModelCatalog.Transcribe2NanoQ8ModelId, CancellationToken.None);
            await Task.Delay(500);
            Assert.False(delete.IsCompleted);
            Assert.True(File.Exists(weights));
        }

        await delete.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(File.Exists(weights));
    }

    [Fact]
    public async Task TheShared03_2026FilesGoWithTheLast03_2026Model()
    {
        using var plugin = await ActivatedPluginAsync(new FakeServer());
        InstallModel(CohereModelCatalog.Q4KModelId);
        InstallModel(CohereModelCatalog.Q8ModelId);
        var assets = Assets();
        var vad = assets.GetModelPaths(CohereModelCatalog.Q4KModelId).VadModel;

        await plugin.DeleteModelAsync(CohereModelCatalog.Q4KModelId, CancellationToken.None);
        Assert.True(File.Exists(vad));
        Assert.True(assets.IsModelInstalled(CohereModelCatalog.Q8ModelId));

        await plugin.DeleteModelAsync(CohereModelCatalog.Q8ModelId, CancellationToken.None);
        Assert.False(File.Exists(vad));
    }

    [Fact]
    public async Task EachActivationGetsItsOwnServer()
    {
        // The host retires an activation's process scope on deactivation, so a server must not outlive it.
        var servers = new List<(IPluginHostServices Host, FakeServer Server)>();
        var first = Host(Path.Join(_root, "data")).Object;
        using var plugin = await ActivatedPluginAsync(host =>
        {
            var server = new FakeServer();
            servers.Add((host, server));
            return server;
        }, first);

        await plugin.DeactivateAsync();
        var second = Host(Path.Join(_root, "data")).Object;
        await plugin.ActivateAsync(second);

        Assert.Equal([first, second], servers.Select(entry => entry.Host));
        Assert.True(servers[0].Server.Disposed);
        Assert.False(servers[1].Server.Disposed);
    }

    [Fact]
    public async Task FollowsTheModelStorageFolderWhenItMoves()
    {
        var host = Host(Path.Join(_root, "data"));
        using var plugin = await ActivatedPluginAsync(_ => new FakeServer(), host.Object);
        await InstallRuntimeAsync(CrispAsrRuntimeCatalog.For(CrispAsrBackend.Cpu));
        InstallModel(CohereModelCatalog.Transcribe2NanoQ8ModelId);
        Assert.True(plugin.IsModelDownloaded(CohereModelCatalog.Transcribe2NanoQ8ModelId));

        host.Setup(h => h.PluginAssetDirectory).Returns(Path.Join(_root, "moved"));

        Assert.False(plugin.IsModelDownloaded(CohereModelCatalog.Transcribe2NanoQ8ModelId));
    }

    [Fact]
    public void RecommendsHalfTheLogicalProcessorsUpToTwelve()
    {
        Assert.Equal(1, CohereTranscribePlugin.RecommendedThreadCount(1));
        Assert.Equal(12, CohereTranscribePlugin.RecommendedThreadCount(24));
        Assert.Equal(12, CohereTranscribePlugin.RecommendedThreadCount(64));
    }

    private static CrispAsrLaunch Launch(string modelId, CrispAsrBackend backend) =>
        new(modelId, "/runtime/crispasr", new CohereModelPaths("/models/weights.gguf", "/models/vad.bin", "/models/lid.gguf"),
            backend, 4, "/cache");

    private CrispAsrLaunch FakeSessionLaunch()
    {
        Directory.CreateDirectory(_root);
        var executable = Path.Join(_root, "crispasr");
        File.WriteAllText(executable, "");
        return Launch(CohereModelCatalog.Transcribe2Q5KModelId, CrispAsrBackend.Cpu) with
        {
            ExecutablePath = executable,
            CacheDirectory = Path.Join(_root, "cache"),
        };
    }

    private static (CrispAsrServer Server, List<FakeSession> Sessions) CrispAsrServerWithFakeSessions()
    {
        var sessions = new List<FakeSession>();
        var processes = new Mock<IPluginProcessSupervisor>();
        processes.Setup(p => p.StartSession(It.IsAny<ProcessCommand>(), It.IsAny<ProcessSessionOptions>()))
            .Returns((ProcessCommand command, ProcessSessionOptions _) =>
            {
                var session = new FakeSession(command);
                sessions.Add(session);
                return new ProcessSessionStartOutcome(session, null);
            });
        return (new CrispAsrServer(() => processes.Object, (_, _) => { }), sessions);
    }

    /// <summary>Answers every request with 200 and keeps the connection open, until the listener stops.</summary>
    private static async Task ServeHealthAsync(TcpListener listener, Action onConnection, CancellationToken stopping)
    {
        var clients = new List<TcpClient>();
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync();
                onConnection();
                clients.Add(client);
                _ = AnswerAsync(client.GetStream());
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException
                                   || (ex is InvalidOperationException && stopping.IsCancellationRequested))
        {
            // The listener stopped, either during an accept or, with InvalidOperationException, before the next one.
        }
        finally
        {
            foreach (var client in clients)
                client.Dispose();
        }

        return;

        static async Task AnswerAsync(NetworkStream stream)
        {
            var buffer = new byte[4096];
            var received = "";
            try
            {
                while (await stream.ReadAsync(buffer) is var read and > 0)
                {
                    received += Encoding.ASCII.GetString(buffer, 0, read);
                    for (var end = received.IndexOf("\r\n\r\n", StringComparison.Ordinal); end >= 0;
                         end = received.IndexOf("\r\n\r\n", StringComparison.Ordinal))
                    {
                        received = received[(end + 4)..];
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The connection closed.
            }
        }
    }

    private static async Task<Dictionary<string, string>> FormFieldsAsync(HttpRequestMessage request)
    {
        var fields = new Dictionary<string, string>();
        foreach (var part in (MultipartFormDataContent)request.Content!)
        {
            var name = part.Headers.ContentDisposition!.Name!.Trim('"');
            if (name != "file")
                fields[name] = await part.ReadAsStringAsync();
        }

        return fields;
    }

    private async Task<CohereTranscribePlugin> ActivatedPluginAsync(FakeServer server) =>
        await ActivatedPluginAsync(_ => server, Host(Path.Join(_root, "data")).Object);

    private async Task<CohereTranscribePlugin> ActivatedPluginAsync(
        Func<IPluginHostServices, ICrispAsrServer> createServer,
        IPluginHostServices host,
        HttpMessageHandler? downloads = null
    )
    {
        // Every download fails unless the test brings its own handler, so a test never reaches the network.
        var http = new HttpClient(downloads ?? new FailingHandler());
        var plugin = new CohereTranscribePlugin(http, createServer, _ => new CudaRuntimeProvisioner(
            Path.Join(_root, "cuda"), http, null, Path.Join(_root, "legacy-cuda"), Directory.Move));
        await plugin.ActivateAsync(host);
        return plugin;
    }

    /// <summary>The plugin with a real <see cref="CrispAsrServer"/> that talks to a scripted CrispASR.</summary>
    private async Task<CohereTranscribePlugin> VulkanPluginAsync(ScriptedCrispAsr crisp, string modelId, List<string>? log = null)
    {
        var plugin = await ActivatedPluginAsync(_ => new CrispAsrServer(() => crisp.Processes, (_, line) => log?.Add(line)),
            Host(Path.Join(_root, "data")).Object);
        await InstallRuntimeAsync(CrispAsrRuntimeCatalog.For(CrispAsrBackend.Cpu));
        await InstallRuntimeAsync(CrispAsrRuntimeCatalog.Vulkan);
        InstallModel(modelId);
        plugin.SetAccelerationPreference(TranscriptionAccelerationPreference.Vulkan);
        plugin.SelectModel(modelId);
        return plugin;
    }

    private static Mock<IPluginHostServices> Host(string assetDirectory)
    {
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.PluginDataDirectory).Returns(assetDirectory);
        host.Setup(h => h.PluginAssetDirectory).Returns(assetDirectory);
        return host;
    }

    private CohereLocalAssets Assets() => new(Path.Join(_root, "data"), _failingHttp);

    private async Task InstallRuntimeAsync(RuntimePackage package)
    {
        var archive = Archive(("crispasr-linux-x86_64/crispasr", "#!/bin/sh"u8.ToArray(), TarEntryType.RegularFile,
            (UnixFileMode)0b111_101_101));
        Directory.CreateDirectory(Path.Join(_root, "data", "Runtimes", "CrispASR", CrispAsrRuntimeCatalog.Version));
        await Assets().InstallRuntimeAsync(package, archive, CancellationToken.None);
    }

    /// <summary>Sparse files of the pinned sizes stand in for the weights.</summary>
    private void InstallModel(string modelId)
    {
        var model = CohereModelCatalog.Resolve(modelId);
        var paths = Assets().GetModelPaths(modelId);
        var files = new List<(string Path, long Size)> { (paths.Weights, model.Weights.Size) };
        if (model.UsesAuxiliaryModels)
        {
            files.Add((paths.VadModel, CohereModelCatalog.VadModel.Size));
            files.Add((paths.LanguageIdModel, CohereModelCatalog.LanguageIdModel.Size));
        }

        foreach (var (path, size) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = File.Create(path);
            stream.SetLength(size);
        }
    }

    private string Archive(params (string Name, byte[]? Data, TarEntryType Type, UnixFileMode Mode)[] entries)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Join(_root, Guid.NewGuid().ToString("N") + ".tar.gz");
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        using var writer = new TarWriter(gzip, TarEntryFormat.Pax);
        foreach (var (name, data, type, mode) in entries)
        {
            var entry = new PaxTarEntry(type, name) { Mode = mode };
            if (type is TarEntryType.SymbolicLink or TarEntryType.HardLink)
                entry.LinkName = "/etc/passwd";
            if (data is not null)
                entry.DataStream = new MemoryStream(data);
            writer.WriteEntry(entry);
        }

        return path;
    }

    private static void FakeProcess(string proc, int pid, int parent, params string[] sockets)
    {
        var directory = Path.Join(proc, pid.ToString());
        Directory.CreateDirectory(Path.Join(directory, "fd"));
        File.WriteAllText(Path.Join(directory, "stat"), $"{pid} (crispasr) S {parent} {pid} {pid} 0");
        for (var index = 0; index < sockets.Length; index++)
            File.CreateSymbolicLink(Path.Join(directory, "fd", (index + 3).ToString()), sockets[index]);
    }

    private static Process StartLauncher(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo("/bin/sh") { RedirectStandardInput = true, UseShellExecute = false };
        foreach (var argument in (string[])["-c", CrispAsrServer.LauncherScript, executable, .. arguments])
            start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }

    private static bool IsProcessRunning(int pid, string name)
    {
        try
        {
            return File.ReadAllText($"/proc/{pid}/stat").Contains($"({name})", StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static async Task<int> WaitForChildAsync(int parent, string name)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            foreach (var directory in Directory.GetDirectories("/proc"))
            {
                var stat = Path.Join(directory, "stat");
                if (int.TryParse(Path.GetFileName(directory), out var pid)
                    && LoopbackListenerOwner.ReadParent(stat) == parent
                    && (await File.ReadAllTextAsync(stat)).Contains($"({name})", StringComparison.Ordinal))
                    return pid;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"No {name} child appeared under {parent}.");
    }

    private static string SourcePath(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Join(directory.FullName, "TypeWhisper.slnx")))
            directory = directory.Parent;
        return Path.Join(directory!.FullName, "plugins", "TypeWhisper.Plugin.CohereTranscribe", name);
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("No network in tests.");
    }

    /// <summary>A server that never answers. A cancelled request ends once <paramref name="stopped" /> completes.</summary>
    private sealed class StalledHandler(Task? stopped = null) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;
        public Task Cancelled => _cancelled.Task;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await using var registration = ct.Register(() => _cancelled.TrySetResult());
            _started.TrySetResult();
            await _cancelled.Task;
            await (stopped ?? Task.CompletedTask);
            throw new OperationCanceledException(ct);
        }
    }

    /// <summary>A CrispASR session run by this test process, which answers the health check on its port.</summary>
    private sealed class FakeSession : IPluginProcessSession
    {
        private readonly TcpListener _listener;
        private readonly Task _serving;
        private readonly CancellationTokenSource _stopping = new();
        private readonly TaskCompletionSource<ProcessExitOutcome> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeSession(ProcessCommand command)
        {
            var port = int.Parse(command.Arguments[command.Arguments.ToList().IndexOf("--port") + 1]);
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            _serving = ServeHealthAsync(_listener, () => { }, _stopping.Token);
        }

        public Channel<ProcessOutputLine> Output { get; } = Channel.CreateUnbounded<ProcessOutputLine>();
        public TaskCompletionSource ReadEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ProcessId => Environment.ProcessId;
        public bool IsRunning => !_exit.Task.IsCompleted;
        public Task<ProcessExitOutcome> Completion => _exit.Task;

        /// <summary>Closes the listener but keeps the session running, as if CrispASR let go of its port.</summary>
        public int ReleasePort()
        {
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _stopping.Cancel();
            _listener.Stop();
            _serving.Wait(TimeSpan.FromSeconds(10));
            return port;
        }

        public async IAsyncEnumerable<ProcessOutputLine> ReadOutputAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            try
            {
                await foreach (var line in Output.Reader.ReadAllAsync(cancellationToken))
                    yield return line;
            }
            finally
            {
                ReadEnded.TrySetResult();
            }
        }

        public ValueTask WriteStandardInputAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask CompleteStandardInputAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public void Terminate()
        {
            _stopping.Cancel();
            _listener.Stop();
            _exit.TrySetResult(new ProcessExitOutcome(ProcessExitReason.Terminated, null));
        }

        public void Dispose() => Terminate();

        public ValueTask DisposeAsync()
        {
            Terminate();
            return ValueTask.CompletedTask;
        }
    }

    /// <param name="Json">The body of the 200 answer, or null to break the connection and exit.</param>
    /// <param name="Lines">What CrispASR logs during the request; it is read after the answer.</param>
    /// <param name="LinesBefore">What it logs just before the request.</param>
    /// <param name="LogsEnd">Whether it logs the end of the request.</param>
    /// <param name="Status">The HTTP status of the answer.</param>
    /// <param name="Answered">Runs shortly after the answer was sent.</param>
    private sealed record ScriptedAnswer(
        string? Json,
        string[]? Lines = null,
        string[]? LinesBefore = null,
        bool LogsEnd = true,
        int Status = 200,
        Action? Answered = null
    );

    /// <summary>Starts sessions that answer like <c>crispasr --server</c>, as the script says.</summary>
    private sealed class ScriptedCrispAsr
    {
        public ScriptedCrispAsr(Func<ScriptedSession, ScriptedAnswer> script)
        {
            var processes = new Mock<IPluginProcessSupervisor>();
            processes.Setup(p => p.StartSession(It.IsAny<ProcessCommand>(), It.IsAny<ProcessSessionOptions>()))
                .Returns((ProcessCommand command, ProcessSessionOptions _) =>
                {
                    var backend = command.Arguments[command.Arguments.ToList().IndexOf("--gpu-backend") + 1];
                    Backends.Add(backend);
                    return backend == "cpu" && !CpuStarts
                        ? new ProcessSessionStartOutcome(null, "no such file")
                        : new ProcessSessionStartOutcome(new ScriptedSession(command, backend, script), null);
                });
            Processes = processes.Object;
        }

        public IPluginProcessSupervisor Processes { get; }
        public List<string> Backends { get; } = [];
        public bool CpuStarts { get; init; } = true;
    }

    private sealed class ScriptedSession : IPluginProcessSession
    {
        private readonly HttpListener _listener = new();
        private volatile bool _aborting;
        private readonly Channel<ProcessOutputLine> _output = Channel.CreateUnbounded<ProcessOutputLine>();
        private readonly TaskCompletionSource<ProcessExitOutcome> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ScriptedSession(ProcessCommand command, string backend, Func<ScriptedSession, ScriptedAnswer> script)
        {
            OnVulkan = backend == "vulkan";
            _listener.Prefixes.Add($"http://127.0.0.1:{command.Arguments[command.Arguments.ToList().IndexOf("--port") + 1]}/");
            _listener.Start();
            _ = ServeAsync(script);
        }

        public bool OnVulkan { get; }
        public int ProcessId => Environment.ProcessId;
        public bool IsRunning => !_exit.Task.IsCompleted;
        public Task<ProcessExitOutcome> Completion => _exit.Task;

        private async Task ServeAsync(Func<ScriptedSession, ScriptedAnswer> script)
        {
            try
            {
                while (true)
                {
                    var context = await _listener.GetContextAsync();
                    if (context.Request.Url!.AbsolutePath == "/health")
                    {
                        context.Response.Close();
                        continue;
                    }

                    using var reader = new StreamReader(context.Request.InputStream);
                    var fileName = (await reader.ReadToEndAsync()).Split("filename=")[1].Split(';')[0].Trim('"');
                    var answer = script(this);
                    Log(answer.LinesBefore ?? []);
                    var received = $"crispasr-server: /v1/audio/transcriptions received '{fileName}' (2 bytes)";
                    if (answer.Json is null)
                    {
                        _aborting = true;
                        // Part of an answer, so the client sees the connection break.
                        context.Response.ContentLength64 = 2;
                        await context.Response.OutputStream.WriteAsync("{"u8.ToArray());
                        context.Response.Abort();
                        await Task.Delay(100);
                        Log([received, .. answer.Lines ?? []]);
                        _output.Writer.Complete();
                        Terminate();
                        return;
                    }

                    Log(received);
                    context.Response.StatusCode = answer.Status;
                    context.Response.Close(Encoding.UTF8.GetBytes(answer.Json), false);
                    await Task.Delay(100);
                    answer.Answered?.Invoke();
                    Log(answer.Lines ?? []);
                    if (answer.LogsEnd)
                        Log("crispasr-server: transcribed 6.5s audio in 0.04s (164.9x realtime), format=verbose_json");
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                // The session was terminated.
            }
        }

        private void Log(params string[] lines)
        {
            foreach (var line in lines)
                _output.Writer.TryWrite(new ProcessOutputLine(ProcessStream.StandardError, line));
        }

        public IAsyncEnumerable<ProcessOutputLine> ReadOutputAsync(CancellationToken cancellationToken = default) =>
            _output.Reader.ReadAllAsync(cancellationToken);

        public ValueTask WriteStandardInputAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask CompleteStandardInputAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public void Terminate()
        {
            _listener.Close();
            // Lines written before the abort are still in the pipe.
            if (!_aborting)
                _output.Writer.TryComplete();
            _exit.TrySetResult(new ProcessExitOutcome(ProcessExitReason.Terminated, null));
        }

        public void Dispose() => Terminate();

        public ValueTask DisposeAsync()
        {
            Terminate();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeServer : ICrispAsrServer
    {
        public List<CrispAsrLaunch> Launches { get; } = [];
        public List<string?> Languages { get; } = [];
        public CrispAsrBackend? FailBackend { get; init; }
        public CrispAsrBackend? Reported { get; init; }
        public bool CrashOnNextTranscription { get; set; }
        public bool HangOnNextTranscription { get; set; }
        public bool IsRunning { get; private set; }
        public CrispAsrBackend? ActiveBackend => IsRunning ? Reported ?? Launches[^1].Backend : null;
        public string? ModelId { get; private set; }

        public Task StartAsync(CrispAsrLaunch launch, CancellationToken ct)
        {
            Launches.Add(launch);
            if (launch.Backend == FailBackend)
                throw new InvalidOperationException($"no {launch.Backend} device");
            IsRunning = true;
            ModelId = launch.ModelId;
            return Task.CompletedTask;
        }

        public Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, string? language, CancellationToken ct)
        {
            Languages.Add(language);
            if (CrashOnNextTranscription)
            {
                CrashOnNextTranscription = false;
                IsRunning = false;
                throw new IOException("connection reset");
            }

            if (!HangOnNextTranscription)
                return Task.FromResult(new PluginTranscriptionResult("hello", language, 1, null));

            HangOnNextTranscription = false;
            IsRunning = false;
            throw new TimeoutException("no answer");
        }

        public Task StopAsync()
        {
            IsRunning = false;
            ModelId = null;
            return Task.CompletedTask;
        }

        public bool Disposed { get; private set; }

        public void Dispose()
        {
            IsRunning = false;
            Disposed = true;
        }
    }
}
