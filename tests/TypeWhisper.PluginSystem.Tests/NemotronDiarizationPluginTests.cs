extern alias Nemotron;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Moq;
using Nemotron::TypeWhisper.Plugin.NemotronDiarization;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit.Abstractions;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class NemotronDiarizationPluginTests(ITestOutputHelper output) : IDisposable
{
    private const string FixtureUrl = "https://fixture.invalid/onnx";

    private static readonly JsonSerializerOptions s_jsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly string _root = Path.Join(Path.GetTempPath(), "nemotron-tests-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string> _settings = new(StringComparer.Ordinal);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void ManifestDeclaresALocalDiarizationPlugin()
    {
        var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(SourceManifestPath()), s_jsonOptions)!;
        using var plugin = new NemotronDiarizationPlugin();

        Assert.Equal(manifest.Id, plugin.PluginId);
        Assert.Equal(manifest.Version, plugin.PluginVersion);
        Assert.Equal(PluginNetworkAccess.Local, manifest.NetworkAccess);
        Assert.Equal([PluginCategory.Diarization], manifest.Categories);
        Assert.Equal(plugin.PluginId, plugin.DiarizationProviderId);
    }

    [Fact]
    public void ModelFilesArePinnedToOneRevision()
    {
        Assert.Matches("^[0-9a-f]{40}$", NemotronModelAssets.Revision);
        Assert.Equal(
            "https://huggingface.co/onnx-community/Nemotron-3-Diarization-ONNX/resolve/"
                + NemotronModelAssets.Revision
                + "/onnx",
            NemotronModelAssets.DefaultBaseUrl
        );
        Assert.Equal(["model.onnx", "model.onnx_data"], NemotronModelAssets.DefaultFiles.Select(file => file.Name));
        Assert.All(NemotronModelAssets.DefaultFiles, file => Assert.Matches("^[0-9a-f]{64}$", file.Sha256));
    }

    [Fact]
    public async Task DownloadActionInstallsVerifiedFilesAndDeleteRemovesThem()
    {
        var server = new FileServer(ModelBytes());
        using var plugin = Plugin(server, _ => new ScriptedStep(Silent()));
        var host = Host();
        await plugin.ActivateAsync(host.Object);
        var progress = new List<double?>();
        // ReSharper disable once AccessToDisposedClosure -- the handler only runs inside this test.
        plugin.SettingsActivityChanged += _ => progress.Add(plugin.SettingsProgress);

        Assert.False(plugin.AreDiarizationModelsInstalled);
        Assert.Equal([true, false], plugin.GetSettingsActions().Select(action => action.IsEnabled));
        Assert.False((await plugin.ValidateAsync())!.IsSuccess);

        var downloaded = await plugin.ExecuteSettingsActionAsync(
            NemotronDiarizationPlugin.DownloadActionId,
            CancellationToken.None
        );

        Assert.True(downloaded.IsSuccess);
        Assert.True(plugin.AreDiarizationModelsInstalled);
        Assert.Equal(2, server.Requests.Count);
        Assert.Contains(1.0, progress);
        // The activity is cleared once the download ends.
        Assert.Null(progress[^1]);
        Assert.Equal([false, true], plugin.GetSettingsActions().Select(action => action.IsEnabled));
        Assert.NotNull(plugin.GetSettingsActions()[1].ConfirmationMessage);
        host.Verify(h => h.NotifyCapabilitiesChanged(), Times.Once);

        var deleted = await plugin.ExecuteSettingsActionAsync(
            NemotronDiarizationPlugin.DeleteActionId,
            CancellationToken.None
        );

        Assert.True(deleted.IsSuccess);
        Assert.False(plugin.AreDiarizationModelsInstalled);
        // The lock file stays: unlinking it would let a second lock holder in.
        Assert.Equal([".download.lock"], Directory.EnumerateFileSystemEntries(ModelDirectory()).Select(Path.GetFileName));
        Assert.Equal([true, false], plugin.GetSettingsActions().Select(action => action.IsEnabled));
        host.Verify(h => h.NotifyCapabilitiesChanged(), Times.Exactly(2));
    }

    [Fact]
    public async Task DeleteLeavesTheFilesWhileAnotherInstanceDownloads()
    {
        using var plugin = Plugin(new FileServer(ModelBytes()), _ => new ScriptedStep(Silent()));
        var host = Host();
        await plugin.ActivateAsync(host.Object);
        await plugin.ExecuteSettingsActionAsync(NemotronDiarizationPlugin.DownloadActionId, CancellationToken.None);
        var partial = Path.Join(ModelDirectory(), "model.onnx_data.partial");
        await File.WriteAllBytesAsync(partial, [1]);

        PluginSettingsValidationResult busy;
        await using (
            new FileStream(
                Path.Join(ModelDirectory(), ".download.lock"),
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None
            )
        )
        {
            // A Delete that waited for the lease would hang while the test holds it.
            busy = await plugin
                .ExecuteSettingsActionAsync(NemotronDiarizationPlugin.DeleteActionId, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.False(busy.IsSuccess);
        Assert.True(plugin.AreDiarizationModelsInstalled);
        Assert.True(File.Exists(partial));
        host.Verify(h => h.NotifyCapabilitiesChanged(), Times.Once);

        var deleted = await plugin.ExecuteSettingsActionAsync(
            NemotronDiarizationPlugin.DeleteActionId,
            CancellationToken.None
        );
        Assert.True(deleted.IsSuccess);
        Assert.False(File.Exists(partial));
    }

    [Fact]
    public async Task ChecksumMismatchLeavesTheModelUninstalled()
    {
        var files = ModelBytes();
        var server = new FileServer(files);
        var http = new HttpClient(server);
        var definitions = Definitions(files)
            .Select(file => file.Name == "model.onnx_data" ? file with { Sha256 = new string('0', 64) } : file)
            .ToArray();
        using var plugin = new NemotronDiarizationPlugin(
            http,
            _ => new ScriptedStep(Silent()),
            new NemotronModelAssets(http, FixtureUrl, definitions, _ => null)
        );
        await plugin.ActivateAsync(Host().Object);

        var result = await plugin.ExecuteSettingsActionAsync(
            NemotronDiarizationPlugin.DownloadActionId,
            CancellationToken.None
        );

        Assert.False(result.IsSuccess);
        Assert.False(plugin.AreDiarizationModelsInstalled);
        Assert.False(File.Exists(Path.Join(ModelDirectory(), "model.onnx_data")));
    }

    [Fact]
    public async Task RequestsTheModelCannotServeAreClassified()
    {
        using var plugin = Plugin(new FileServer(ModelBytes()), _ => new ScriptedStep(Silent()));

        var inactive = await Assert.ThrowsAsync<PluginDiarizationException>(() =>
            plugin.DiarizeAsync(Seconds(1), null, CancellationToken.None)
        );
        Assert.Equal(PluginDiarizationFailureKind.Configuration, inactive.FailureKind);

        await plugin.ActivateAsync(Host().Object);
        var missing = await Assert.ThrowsAsync<PluginDiarizationException>(() =>
            plugin.DiarizeAsync(Seconds(1), null, CancellationToken.None)
        );
        Assert.Equal(PluginDiarizationFailureKind.ModelsNotInstalled, missing.FailureKind);
        var rate = await Assert.ThrowsAsync<PluginDiarizationException>(() =>
            plugin.DiarizeAsync(Seconds(1, 8000), null, CancellationToken.None)
        );
        Assert.Equal(PluginDiarizationFailureKind.UnsupportedAudio, rate.FailureKind);
    }

    [Fact]
    public async Task DiarizationUsesTheSavedContextWithOneSession()
    {
        var opened = new List<string>();
        // Speaker 3 is active everywhere, the others nowhere.
        var logits = Enumerable.Range(0, 8).Select(speaker => speaker == 3 ? 6f : -6f).ToArray();
        using var plugin = Plugin(
            new FileServer(ModelBytes()),
            path =>
            {
                opened.Add(path);
                return new ScriptedStep(logits);
            }
        );
        await plugin.ActivateAsync(Host().Object);
        await plugin.ExecuteSettingsActionAsync(NemotronDiarizationPlugin.DownloadActionId, CancellationToken.None);

        var result = await plugin.DiarizeAsync(Seconds(3), null, CancellationToken.None);
        var turn = Assert.Single(result.Turns);
        Assert.Equal(("S1", 0.0), (turn.SpeakerLabel, turn.Start));
        Assert.InRange(turn.End, 2.99, 3.01);
        Assert.Equal("nemotron3-onnx", result.Engine);
        Assert.EndsWith("/fast32", result.ModelVersion);

        await plugin.DiarizeAsync(Seconds(1), null, CancellationToken.None);
        Assert.Equal("fast32", await plugin.GetSettingValueAsync(NemotronDiarizationPlugin.ProfileSetting));
        await plugin.SetSettingValueAsync(NemotronDiarizationPlugin.ProfileSetting, "offline");
        var offline = await plugin.DiarizeAsync(Seconds(1), null, CancellationToken.None);

        Assert.EndsWith("/offline", offline.ModelVersion);
        Assert.Equal([Path.Join(ModelDirectory(), "model.onnx")], opened);
    }

    [Fact]
    public async Task ContextSettingOffersBothProfilesAndRejectsOthers()
    {
        using var plugin = Plugin(new FileServer(ModelBytes()), _ => new ScriptedStep(Silent()));
        await plugin.ActivateAsync(Host().Object);

        var setting = Assert.Single(plugin.GetSettingDefinitions());
        Assert.Equal(NemotronDiarizationPlugin.ProfileSetting, setting.Key);
        Assert.Equal(PluginSettingKind.Dropdown, setting.Kind);
        Assert.Equal(["fast32", "offline"], setting.Options!.Select(option => option.Value));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            plugin.SetSettingValueAsync(NemotronDiarizationPlugin.ProfileSetting, "turbo")
        );
        Assert.Equal("fast32", await plugin.GetSettingValueAsync(NemotronDiarizationPlugin.ProfileSetting));

        await plugin.SetSettingValueAsync(NemotronDiarizationPlugin.ProfileSetting, "offline");
        await plugin.SetSettingValueAsync(NemotronDiarizationPlugin.ProfileSetting, null);
        Assert.Equal("fast32", await plugin.GetSettingValueAsync(NemotronDiarizationPlugin.ProfileSetting));
    }

    [Fact]
    public async Task AFailedRunReleasesTheModelAndACancelledRunKeepsIt()
    {
        using var cancellation = new CancellationTokenSource();
        var steps = new Queue<INemotronStep>([new FailingStep(), new FailingStep(cancellation)]);
        var opened = 0;
        using var plugin = Plugin(
            new FileServer(ModelBytes()),
            _ =>
            {
                opened++;
                return steps.Dequeue();
            }
        );
        await plugin.ActivateAsync(Host().Object);
        await plugin.ExecuteSettingsActionAsync(NemotronDiarizationPlugin.DownloadActionId, CancellationToken.None);

        // The next call opens the model again instead of reusing the session that failed.
        var failed = await Assert.ThrowsAsync<PluginDiarizationException>(() =>
            plugin.DiarizeAsync(Seconds(1), null, CancellationToken.None)
        );
        Assert.Equal(PluginDiarizationFailureKind.ProcessingFailed, failed.FailureKind);
        Assert.False(plugin.IsLoaded);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            plugin.DiarizeAsync(Seconds(1), null, cancellation.Token)
        );
        Assert.True(plugin.IsLoaded);
        Assert.Equal(2, opened);
    }

    [Fact]
    public async Task DeactivationReleasesTheModel()
    {
        using var plugin = Plugin(new FileServer(ModelBytes()), _ => new ScriptedStep(Silent()));
        await plugin.ActivateAsync(Host().Object);
        await plugin.ExecuteSettingsActionAsync(NemotronDiarizationPlugin.DownloadActionId, CancellationToken.None);
        await plugin.DiarizeAsync(Seconds(1), null, CancellationToken.None);
        Assert.True(plugin.IsLoaded);

        await plugin.DeactivateAsync();

        Assert.False(plugin.IsLoaded);
        Assert.False(plugin.AreDiarizationModelsInstalled);
    }

    [Fact]
    public void ReadWavDecodesOnlyTheDataChunk()
    {
        // An odd-sized LIST chunk holding the bytes "data" and its pad byte, the samples, then trailing metadata.
        var list = Chunk("LIST", "INFOdata!"u8.ToArray());
        var data = Chunk("data", [0x00, 0x40, 0x00, 0xC0]);
        var trailer = Chunk("LIST", "INFOtrailing"u8.ToArray());
        byte[] riff =
        [
            .. "RIFF"u8.ToArray(),
            .. BitConverter.GetBytes(4 + list.Length + data.Length + trailer.Length),
            .. "WAVE"u8.ToArray(),
            .. list,
            .. data,
            .. trailer,
        ];
        var path = Path.Join(_root, "tagged.wav");
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(path, riff);

        Assert.Equal([0.5f, -0.5f], ReadWav(path));
    }

    /// <summary>
    ///     Runs the real model on the CPU when <c>NEMOTRON_MODEL_DIR</c> names a directory with the
    ///     pinned <c>model.onnx</c> and <c>model.onnx_data</c>. <c>NEMOTRON_AUDIO</c> may name a
    ///     16 kHz mono 16-bit WAV; <c>NEMOTRON_SPEAKERS</c> the number of voices it holds.
    /// </summary>
    [NemotronLiveFact]
    public void PinnedModelDiarizesARecordingOnTheCpu()
    {
        var directory = Environment.GetEnvironmentVariable("NEMOTRON_MODEL_DIR")!;
        var audio = Environment.GetEnvironmentVariable("NEMOTRON_AUDIO") is { Length: > 0 } path
            ? ReadWav(path)
            : TwoVoices(20);

        using var session = NemotronOnnxSession.Open(Path.Join(directory, "model.onnx"));
        var started = Stopwatch.GetTimestamp();
        var probabilities = new NemotronStreamingDiarizer(session, NemotronProfile.Fast32).Run(
            audio,
            null,
            CancellationToken.None
        );
        var turns = SpeakerTurns.FromProbabilities(probabilities);
        var speakers = turns.Select(turn => turn.SpeakerLabel).Distinct().Count();
        output.WriteLine(
            $"{audio.Length / 16000.0:0.0} s audio in {Stopwatch.GetElapsedTime(started).TotalSeconds:0.0} s: "
                + $"{turns.Count} turns, {speakers} speakers"
        );
        foreach (var turn in turns)
        {
            output.WriteLine($"{turn.SpeakerLabel} {turn.Start,7:0.00} - {turn.End,7:0.00} ({turn.Confidence:0.00})");
        }

        Assert.NotEmpty(turns);
        Assert.Equal("S1", turns[0].SpeakerLabel);
        Assert.All(turns, turn => Assert.True(turn.End > turn.Start));
        if (int.TryParse(Environment.GetEnvironmentVariable("NEMOTRON_SPEAKERS"), out var expected))
        {
            Assert.Equal(expected, speakers);
        }
    }

    // Every plugin copies its manifest.json into this test project's output, so read the source.
    private static string SourceManifestPath([CallerFilePath] string thisFile = "") =>
        Path.Join(
            Path.GetDirectoryName(thisFile),
            "..",
            "..",
            "plugins",
            "TypeWhisper.Plugin.NemotronDiarization",
            "manifest.json"
        );

    private static NemotronDiarizationPlugin Plugin(FileServer server, Func<string, INemotronStep> openStep)
    {
        var http = new HttpClient(server);
        return new NemotronDiarizationPlugin(
            http,
            openStep,
            new NemotronModelAssets(http, FixtureUrl, Definitions(server.Files), _ => null)
        );
    }

    private Mock<IPluginHostServices> Host()
    {
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.PluginDataDirectory).Returns(Path.Join(_root, "data"));
        host.Setup(h => h.PluginAssetDirectory).Returns(Path.Join(_root, "data"));
        host.Setup(h => h.GetSetting<string>(It.IsAny<string>()))
            .Returns((string key) => _settings.GetValueOrDefault(key));
        host.Setup(h => h.SetSetting(It.IsAny<string>(), It.IsAny<string>()))
            .Callback((string key, string value) => _settings[key] = value);
        return host;
    }

    private string ModelDirectory() =>
        Path.Join(_root, "data", "Models", "nemotron-3-diarization-" + NemotronModelAssets.Revision[..12]);

    private static PluginDiarizationRequest Seconds(double seconds, int rate = 16000) =>
        new(new float[(int)(seconds * rate)], rate);

    private static float[] Silent() => Enumerable.Repeat(-6f, 8).ToArray();

    private static Dictionary<string, byte[]> ModelBytes() =>
        new() { ["model.onnx"] = "graph"u8.ToArray(), ["model.onnx_data"] = "weights"u8.ToArray() };

    private static NemotronModelFile[] Definitions(IReadOnlyDictionary<string, byte[]> files) =>
        files
            .Select(file => new NemotronModelFile(
                file.Key,
                file.Value.Length,
                Convert.ToHexStringLower(SHA256.HashData(file.Value))
            ))
            .ToArray();

    // Walks the RIFF chunks (each padded to an even length) and decodes only the data chunk.
    private static float[] ReadWav(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Assert.True(
            bytes.Length >= 12 && "RIFF"u8.SequenceEqual(bytes.AsSpan(0, 4)) && "WAVE"u8.SequenceEqual(bytes.AsSpan(8, 4)),
            "Not a RIFF WAVE file."
        );
        long offset = 12;
        while (offset + 8 <= bytes.Length)
        {
            var body = (int)offset + 8;
            long size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan((int)offset + 4));
            if ("data"u8.SequenceEqual(bytes.AsSpan((int)offset, 4)))
            {
                Assert.True(size <= bytes.Length - body, "The data chunk is cut short.");
                var samples = new float[size / 2];
                for (var i = 0; i < samples.Length; i++)
                {
                    samples[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(body + 2 * i)) / 32768f;
                }

                return samples;
            }

            offset = body + size + (size & 1);
        }

        Assert.Fail("No data chunk.");
        return [];
    }

    private static byte[] Chunk(string id, byte[] body) =>
        [
            .. System.Text.Encoding.ASCII.GetBytes(id),
            .. BitConverter.GetBytes(body.Length),
            .. body,
            .. body.Length % 2 == 1 ? new byte[1] : [],
        ];

    // Two synthetic voices taking turns; enough for the model to report speech, not a quality measure.
    private static float[] TwoVoices(int seconds) =>
        Enumerable
            .Range(0, seconds * 16000)
            .Select(i =>
            {
                var f0 = i / 32000 % 2 == 0 ? 110.0 : 220.0;
                var t = i / 16000.0;
                var voice = Enumerable.Range(1, 12).Sum(h => Math.Sin(2 * Math.PI * f0 * h * t) / h);
                return (float)(0.1 * voice * (0.6 + 0.4 * Math.Sin(2 * Math.PI * 4 * t)));
            })
            .ToArray();

    private sealed class ScriptedStep(float[] logitsPerFrame) : INemotronStep, IDisposable
    {
        public NemotronStepOutput Run(
            float[] features,
            int melFrames,
            float[] cached,
            int cachedFrames,
            long[] mask,
            CancellationToken cancellationToken
        )
        {
            var step = (melFrames + 7) / 8;
            var logits = new float[(cachedFrames + step) * 8 * 8];
            for (var row = 0; row < logits.Length / 8; row++)
            {
                logitsPerFrame.CopyTo(logits, row * 8);
            }

            return new NemotronStepOutput(logits, new float[step * 512], new float[512]);
        }

        public void Dispose() { }
    }

    // Fails its run, or cancels the call first when given its cancellation source.
    private sealed class FailingStep(CancellationTokenSource? cancel = null) : INemotronStep
    {
        public NemotronStepOutput Run(
            float[] features,
            int melFrames,
            float[] cached,
            int cachedFrames,
            long[] mask,
            CancellationToken cancellationToken
        )
        {
            cancel?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The session failed.");
        }
    }

    private sealed class FileServer(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files => files;
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var name = request.RequestUri!.Segments[^1];
            lock (Requests)
            {
                Requests.Add(name);
            }

            return Task.FromResult(
                files.TryGetValue(name, out var bytes)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                    : new HttpResponseMessage(HttpStatusCode.NotFound)
            );
        }
    }

    private sealed class NemotronLiveFactAttribute : FactAttribute
    {
        public NemotronLiveFactAttribute()
        {
            if (
                Environment.GetEnvironmentVariable("NEMOTRON_MODEL_DIR") is not { Length: > 0 } directory
                || !File.Exists(Path.Join(directory, "model.onnx"))
                || !File.Exists(Path.Join(directory, "model.onnx_data"))
            )
            {
                Skip = "Set NEMOTRON_MODEL_DIR to the pinned model files to run the real Nemotron model.";
            }
        }
    }
}
