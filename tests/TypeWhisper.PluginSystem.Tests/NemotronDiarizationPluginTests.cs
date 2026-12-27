extern alias Nemotron;
using System.Net;
using System.Security.Cryptography;
using Moq;
using Nemotron::TypeWhisper.Plugin.NemotronDiarization;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class NemotronDiarizationPluginTests : IDisposable
{
    private const string FixtureUrl = "https://fixture.invalid/onnx";
    private readonly string _root = Path.Join(Path.GetTempPath(), "tw-nemotron-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadInstallsTheVerifiedFilesAndRemoveDeletesThem()
    {
        var server = new FileServer(ModelBytes());
        using var plugin = Plugin(server, out _);
        var host = Host();
        await plugin.ActivateAsync(host.Object);
        Assert.False(plugin.AreDiarizationModelsInstalled);
        Assert.Equal(
            [true, false],
            plugin.GetSettingsActions().Select(action => action.IsEnabled)
        );

        var downloaded = await plugin.ExecuteSettingsActionAsync(NemotronDiarizationPlugin.DownloadActionId, CancellationToken.None);

        Assert.True(downloaded.IsSuccess, downloaded.Message);
        Assert.True(plugin.AreDiarizationModelsInstalled);
        Assert.Equal(["model.onnx", "model.onnx_data"], server.Requests.Order());
        Assert.Equal([false, true], plugin.GetSettingsActions().Select(action => action.IsEnabled));
        Assert.Null(plugin.SettingsProgress);
        host.Verify(services => services.NotifyCapabilitiesChanged(), Times.Once);

        var removed = await plugin.ExecuteSettingsActionAsync(NemotronDiarizationPlugin.RemoveActionId, CancellationToken.None);

        Assert.True(removed.IsSuccess, removed.Message);
        Assert.False(plugin.AreDiarizationModelsInstalled);
        Assert.False(Directory.Exists(plugin.ModelDirectory));
    }

    [Fact]
    public async Task RemoveWaitsForADownloadInAnotherInstance()
    {
        using var plugin = Plugin(new FileServer(ModelBytes()), out _);
        await plugin.ActivateAsync(Host().Object);
        await plugin.ExecuteSettingsActionAsync(NemotronDiarizationPlugin.DownloadActionId, CancellationToken.None);
        var lockPath = Path.Join(
            Path.GetDirectoryName(plugin.ModelDirectory),
            "." + Path.GetFileName(plugin.ModelDirectory) + ".download.lock"
        );

        Task<PluginSettingsValidationResult> removal;
        // Another instance's download holds the lock.
        await using (new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            removal = plugin.ExecuteSettingsActionAsync(NemotronDiarizationPlugin.RemoveActionId, CancellationToken.None);
            await Task.Delay(TimeSpan.FromMilliseconds(600));
            Assert.False(removal.IsCompleted);
            Assert.True(plugin.AreDiarizationModelsInstalled);
        }

        var removed = await removal;

        Assert.True(removed.IsSuccess, removed.Message);
        Assert.False(Directory.Exists(plugin.ModelDirectory));
        Assert.True(File.Exists(lockPath));
    }

    [Fact]
    public async Task DeactivatingWhileRemovalWaitsCancelsTheRemoval()
    {
        using var plugin = Plugin(new FileServer(ModelBytes()), out _);
        await plugin.ActivateAsync(Host().Object);
        await plugin.ExecuteSettingsActionAsync(NemotronDiarizationPlugin.DownloadActionId, CancellationToken.None);
        var modelDirectory = plugin.ModelDirectory;
        var lockPath = Path.Join(Path.GetDirectoryName(modelDirectory), "." + Path.GetFileName(modelDirectory) + ".download.lock");

        await using (new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var removal = plugin.ExecuteSettingsActionAsync(NemotronDiarizationPlugin.RemoveActionId, CancellationToken.None);
            await plugin.DeactivateAsync();
            var result = await removal;

            Assert.False(result.IsSuccess);
            Assert.Equal("Settings.RemoveCancelled", result.Message);
        }

        Assert.True(Directory.Exists(modelDirectory));
    }

    [Fact]
    public async Task ADownloadWithTheWrongBytesIsNotInstalled()
    {
        var bytes = ModelBytes();
        var server = new FileServer(new Dictionary<string, byte[]>(bytes) { ["model.onnx_data"] = "tampered weights"u8.ToArray() });
        using var plugin = Plugin(server, out _, Definitions(bytes));
        await plugin.ActivateAsync(Host().Object);

        var result = await plugin.ExecuteSettingsActionAsync(NemotronDiarizationPlugin.DownloadActionId, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.False(plugin.AreDiarizationModelsInstalled);
        Assert.False(File.Exists(Path.Join(plugin.ModelDirectory, "model.onnx_data")));
    }

    [Fact]
    public async Task DiarizesWithTheSavedProfileAndKeepsTheModelLoaded()
    {
        using var plugin = Plugin(new FileServer(ModelBytes()), out var opened);
        var host = Host();
        host.Setup(services => services.GetSetting<string>(NemotronDiarizationPlugin.ProfileSetting)).Returns("offline");
        await plugin.ActivateAsync(host.Object);
        await plugin.ExecuteSettingsActionAsync(NemotronDiarizationPlugin.DownloadActionId, CancellationToken.None);

        var first = await plugin.DiarizeAsync(new PluginDiarizationRequest(new float[16000]), null, CancellationToken.None);
        var second = await plugin.DiarizeAsync(new PluginDiarizationRequest(new float[16000]), null, CancellationToken.None);

        Assert.Equal(NemotronDiarizationPlugin.Engine, first.Engine);
        Assert.EndsWith("/offline", first.ModelVersion);
        Assert.Empty(second.Turns);
        Assert.Equal([Path.Join(plugin.ModelDirectory, "model.onnx")], opened);
    }

    [Fact]
    public async Task RefusesWithoutTheModelOrAtAnotherSampleRate()
    {
        using var plugin = Plugin(new FileServer(ModelBytes()), out _);
        await plugin.ActivateAsync(Host().Object);

        var missing = await Assert.ThrowsAsync<PluginDiarizationException>(() =>
            plugin.DiarizeAsync(new PluginDiarizationRequest(new float[16000]), null, CancellationToken.None)
        );
        var rate = await Assert.ThrowsAsync<PluginDiarizationException>(() =>
            plugin.DiarizeAsync(new PluginDiarizationRequest(new float[8000], 8000), null, CancellationToken.None)
        );

        Assert.Equal(PluginDiarizationFailureKind.ModelsNotInstalled, missing.FailureKind);
        Assert.Equal(PluginDiarizationFailureKind.UnsupportedAudio, rate.FailureKind);
    }

    [Fact]
    public async Task AFailedRunReleasesTheModelSoTheNextRunOpensItAgain()
    {
        var fail = true;
        // ReSharper disable once AccessToModifiedClosure -- the test flips it to make only the first run fail.
        using var plugin = Plugin(new FileServer(ModelBytes()), out var opened, fail: () => fail);
        await plugin.ActivateAsync(Host().Object);
        await plugin.ExecuteSettingsActionAsync(NemotronDiarizationPlugin.DownloadActionId, CancellationToken.None);

        var failure = await Assert.ThrowsAsync<PluginDiarizationException>(() =>
            plugin.DiarizeAsync(new PluginDiarizationRequest(new float[16000]), null, CancellationToken.None)
        );
        fail = false;
        await plugin.DiarizeAsync(new PluginDiarizationRequest(new float[16000]), null, CancellationToken.None);

        Assert.Equal(PluginDiarizationFailureKind.ProcessingFailed, failure.FailureKind);
        Assert.Equal(2, opened.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AThrowingModelIsReleasedOnceAndTheHttpClientIsDisposed(bool deactivateFirst)
    {
        var server = new FileServer(ModelBytes());
        var closeAttempts = 0;
        using (var plugin = Plugin(server, out _, onDispose: () =>
        {
            closeAttempts++;
            throw new InvalidOperationException("The session failed to close.");
        }))
        {
            await plugin.ActivateAsync(Host().Object);
            await plugin.ExecuteSettingsActionAsync(NemotronDiarizationPlugin.DownloadActionId, CancellationToken.None);
            await plugin.DiarizeAsync(new PluginDiarizationRequest(new float[16000]), null, CancellationToken.None);

            if (deactivateFirst)
                await Assert.ThrowsAsync<InvalidOperationException>(plugin.DeactivateAsync);
            else
                Assert.Throws<InvalidOperationException>(plugin.Dispose);
        }

        Assert.Equal(1, closeAttempts);
        Assert.True(server.Disposed);
    }

    [Fact]
    public async Task TheContextSettingOnlyAcceptsKnownProfiles()
    {
        using var plugin = Plugin(new FileServer(ModelBytes()), out _);
        var host = Host();
        await plugin.ActivateAsync(host.Object);

        await plugin.SetSettingValueAsync(NemotronDiarizationPlugin.ProfileSetting, "offline");
        await plugin.SetSettingValueAsync(NemotronDiarizationPlugin.ProfileSetting, "unknown");

        host.Verify(services => services.SetSetting(NemotronDiarizationPlugin.ProfileSetting, "offline"), Times.Once);
        host.Verify(services => services.SetSetting(NemotronDiarizationPlugin.ProfileSetting, "unknown"), Times.Never);
        Assert.Equal("fast32", await plugin.GetSettingValueAsync(NemotronDiarizationPlugin.ProfileSetting));
        Assert.Equal(
            ["fast32", "offline"],
            plugin.GetSettingDefinitions().Single().Options!.Select(option => option.Value)
        );
    }

    [Fact]
    public async Task ClearingTheContextSettingClearsTheSavedProfile()
    {
        using var plugin = Plugin(new FileServer(ModelBytes()), out _);
        var host = Host();
        await plugin.ActivateAsync(host.Object);

        await plugin.SetSettingValueAsync(NemotronDiarizationPlugin.ProfileSetting, null);

        host.Verify(services => services.SetSetting<string?>(NemotronDiarizationPlugin.ProfileSetting, null), Times.Once);
    }

    private static NemotronDiarizationPlugin Plugin(
        FileServer server,
        out List<string> opened,
        NemotronModelFile[]? files = null,
        Func<bool>? fail = null,
        Action? onDispose = null
    )
    {
        var paths = new List<string>();
        opened = paths;
        // The plugin owns the client used by the model downloader.
        var http = new HttpClient(server);
        try
        {
            var assets = new NemotronModelAssets(http, FixtureUrl, files ?? Definitions(server.Files), _ => null);
            return new NemotronDiarizationPlugin(
                http,
                model =>
                {
                    paths.Add(model);
                    return new SilentStep(fail ?? (() => false), onDispose);
                },
                assets
            );
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    private Mock<IPluginHostServices> Host()
    {
        var host = new Mock<IPluginHostServices>();
        host.Setup(services => services.PluginDataDirectory).Returns(Path.Join(_root, "data"));
        host.Setup(services => services.PluginAssetDirectory).Returns(Path.Join(_root, "data"));
        return host;
    }

    private static Dictionary<string, byte[]> ModelBytes() =>
        new()
        {
            ["model.onnx"] = "graph"u8.ToArray(),
            ["model.onnx_data"] = "weights"u8.ToArray(),
        };

    private static NemotronModelFile[] Definitions(IReadOnlyDictionary<string, byte[]> files) =>
        files
            .Select(file => new NemotronModelFile(
                file.Key,
                file.Value.Length,
                Convert.ToHexStringLower(SHA256.HashData(file.Value))
            ))
            .ToArray();

    // Returns silence: every logit strongly negative, so no speaker is ever active.
    private sealed class SilentStep(Func<bool> fail, Action? onDispose) : INemotronStep, IDisposable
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
            if (fail())
            {
                throw new InvalidOperationException("The session failed.");
            }

            var step = (melFrames + 7) / 8;
            var logits = Enumerable.Repeat(-10f, (cachedFrames + step) * 8 * NemotronStreamingDiarizer.Speakers).ToArray();
            return new NemotronStepOutput(
                logits,
                new float[step * NemotronStreamingDiarizer.Hidden],
                new float[NemotronStreamingDiarizer.Hidden]
            );
        }

        public void Dispose() => onDispose?.Invoke();
    }

    private sealed class FileServer(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files => files;
        public List<string> Requests { get; } = [];
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed |= disposing;
            base.Dispose(disposing);
        }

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

            return Task.FromResult(CreateResponse(name));
        }

        // Ownership passes to the HTTP caller, which disposes the response after reading it.
        private HttpResponseMessage CreateResponse(string name) =>
            files.TryGetValue(name, out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
    }
}
