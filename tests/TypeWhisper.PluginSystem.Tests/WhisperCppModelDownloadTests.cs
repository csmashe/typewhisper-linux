using System.Security.Cryptography;
using Moq;
using TypeWhisper.Plugin.WhisperCpp;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class WhisperCppModelDownloadTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "tw-whisper-download-" + Guid.NewGuid().ToString("N"));

    public WhisperCppModelDownloadTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("tiny", "classic/ggml-tiny.bin")]
    [InlineData("tiny.en", "classic/ggml-tiny.en.bin")]
    [InlineData("base-q5_0", "q5_0/ggml-base.bin")]
    [InlineData("large-v3-turbo-q5_0", "q5_0/ggml-large-v3-turbo.bin")]
    [InlineData("large-v3", "classic/ggml-large-v3.bin")]
    [InlineData("large-v3-q5_0", "q5_0/ggml-large-v3.bin")]
    public void DownloadUri_UsesThePinnedRevisionOverHttps(string modelId, string remotePath)
    {
        Assert.Equal(
            $"https://huggingface.co/sandrohanea/whisper.net/resolve/{WhisperCppPlugin.ModelRevision}/{remotePath}",
            WhisperCppPlugin.GetModelDownloadUri(modelId).AbsoluteUri);
    }

    [Fact]
    public async Task EveryModel_HasAPinnedSizeAndSha256()
    {
        using var plugin = await ActivatedPluginAsync();

        foreach (var model in plugin.TranscriptionModels)
        {
            var (bytes, sha256) = plugin.ExpectedModelArtifact(model.Id);
            Assert.True(bytes > 0, model.Id);
            Assert.Matches("^[0-9a-f]{64}$", sha256);
            Assert.StartsWith("https://huggingface.co/sandrohanea/whisper.net/resolve/" + WhisperCppPlugin.ModelRevision + "/",
                WhisperCppPlugin.GetModelDownloadUri(model.Id).AbsoluteUri);
        }
    }

    [Fact]
    public async Task MatchingDownload_IsPublished()
    {
        var payload = RandomNumberGenerator.GetBytes(200_000);
        using var plugin = await ActivatedPluginAsync();
        Uri? requested = null;
        plugin.OpenModelDownloadAsync = (uri, _) =>
        {
            requested = uri;
            return Task.FromResult<Stream>(new MemoryStream(payload));
        };
        plugin.ExpectedModelArtifact = _ => (payload.Length, Convert.ToHexStringLower(SHA256.HashData(payload)));
        var reports = new List<double>();

        await plugin.DownloadModelAsync("tiny", new SynchronousProgress(reports.Add), CancellationToken.None);

        Assert.Equal(WhisperCppPlugin.GetModelDownloadUri("tiny"), requested);
        Assert.True(plugin.IsModelDownloaded("tiny"));
        Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Join(_root, "Models", "ggml-tiny.bin")));
        Assert.Equal(1.0, reports[^1]);
        Assert.Single(Directory.EnumerateFiles(Path.Join(_root, "Models")));
    }

    [Fact]
    public async Task TamperedDownload_IsRejectedAndLeavesNoFile()
    {
        var payload = RandomNumberGenerator.GetBytes(200_000);
        var expected = Convert.ToHexStringLower(SHA256.HashData(payload));
        payload[1234] ^= 0xFF;

        var ex = await DownloadAsync(payload, payload.Length, expected);

        Assert.Contains("integrity check", ex.Message);
    }

    [Fact]
    public async Task TruncatedDownload_IsRejectedAndLeavesNoFile()
    {
        var payload = RandomNumberGenerator.GetBytes(200_000);

        var ex = await DownloadAsync(payload[..150_000], payload.Length, Convert.ToHexStringLower(SHA256.HashData(payload)));

        Assert.Contains("incomplete", ex.Message);
    }

    [Fact]
    public async Task OversizedDownload_StopsAtTheExpectedSize()
    {
        var payload = RandomNumberGenerator.GetBytes(200_000);

        var ex = await DownloadAsync(payload, 100_000, Convert.ToHexStringLower(SHA256.HashData(payload[..100_000])));

        Assert.Contains("larger than expected", ex.Message);
    }

    private async Task<InvalidDataException> DownloadAsync(byte[] served, long expectedBytes, string expectedSha256)
    {
        using var plugin = await ActivatedPluginAsync();
        plugin.OpenModelDownloadAsync = (_, _) => Task.FromResult<Stream>(new MemoryStream(served));
        plugin.ExpectedModelArtifact = _ => (expectedBytes, expectedSha256);

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            plugin.DownloadModelAsync("tiny", null, CancellationToken.None));

        Assert.False(plugin.IsModelDownloaded("tiny"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Join(_root, "Models")));
        return ex;
    }

    private async Task<WhisperCppPlugin> ActivatedPluginAsync()
    {
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.PluginDataDirectory).Returns(_root);
        host.Setup(h => h.PluginAssetDirectory).Returns(_root);
        var plugin = new WhisperCppPlugin { SpaceProbe = _ => long.MaxValue };
        await plugin.ActivateAsync(host.Object);
        return plugin;
    }

    private sealed class SynchronousProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
