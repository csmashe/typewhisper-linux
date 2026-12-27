using System.Diagnostics;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadWithoutData_FailsLeavesNoFileAndCanBeRetried(bool beforeResponse)
    {
        var payload = RandomNumberGenerator.GetBytes(200_000);
        using var plugin = await ActivatedPluginAsync();
        plugin.DownloadStallLimit = TimeSpan.FromMilliseconds(200);
        plugin.ExpectedModelArtifact = _ => (payload.Length, Convert.ToHexStringLower(SHA256.HashData(payload)));
        plugin.OpenModelDownloadAsync = async (_, ct) =>
        {
            if (beforeResponse)
                await Task.Delay(Timeout.Infinite, ct);
            return new PacedStream(payload[..100_000], TimeSpan.Zero, silentAtEnd: true);
        };

        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            plugin.DownloadModelAsync("tiny", null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.StartsWith("The server sent no data for ", ex.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Join(_root, "Models")));

        plugin.OpenModelDownloadAsync = (_, _) => Task.FromResult<Stream>(new MemoryStream(payload));
        await plugin.DownloadModelAsync("tiny", null, CancellationToken.None);
        Assert.True(plugin.IsModelDownloaded("tiny"));
    }

    [Fact]
    public async Task CancelingASilentDownload_IsNotReportedAsAStall()
    {
        using var plugin = await ActivatedPluginAsync();
        using var cancel = new CancellationTokenSource();
        plugin.OpenModelDownloadAsync = (_, _) =>
            Task.FromResult<Stream>(new PacedStream(new byte[100_000], TimeSpan.Zero, silentAtEnd: true));
        // ReSharper disable once AccessToDisposedClosure -- the download reports only while the test awaits it.
        var progress = new SynchronousProgress(_ => cancel.CancelAfter(50));

        // ReSharper disable once MethodSupportsCancellation -- with the token, WaitAsync itself would throw.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            plugin.DownloadModelAsync("tiny", progress, cancel.Token).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Join(_root, "Models")));
    }

    [Fact]
    public async Task SlowDownloadThatKeepsReceivingData_OutlastsTheStallLimit()
    {
        var payload = RandomNumberGenerator.GetBytes(25_000);
        using var plugin = await ActivatedPluginAsync();
        plugin.DownloadStallLimit = TimeSpan.FromSeconds(2);
        plugin.ExpectedModelArtifact = _ => (payload.Length, Convert.ToHexStringLower(SHA256.HashData(payload)));
        plugin.OpenModelDownloadAsync = (_, _) =>
            Task.FromResult<Stream>(new PacedStream(payload, TimeSpan.FromMilliseconds(100), silentAtEnd: false));
        var elapsed = Stopwatch.StartNew();

        await plugin.DownloadModelAsync("tiny", null, CancellationToken.None);

        Assert.True(elapsed.Elapsed > plugin.DownloadStallLimit);
        Assert.True(plugin.IsModelDownloaded("tiny"));
    }

    [Fact]
    public async Task SlowLocalSetupAfterTheResponse_IsNotReportedAsAStall()
    {
        var payload = RandomNumberGenerator.GetBytes(200_000);
        using var plugin = await ActivatedPluginAsync();
        plugin.DownloadStallLimit = TimeSpan.FromSeconds(1);
        plugin.OpenModelDownloadAsync = (_, _) => Task.FromResult<Stream>(new MemoryStream(payload));
        plugin.ExpectedModelArtifact = _ =>
        {
            // Runs between the response and the first read, where the temp file is created.
            Thread.Sleep(TimeSpan.FromSeconds(1.5));
            return (payload.Length, Convert.ToHexStringLower(SHA256.HashData(payload)));
        };

        await plugin.DownloadModelAsync("tiny", null, CancellationToken.None);

        Assert.True(plugin.IsModelDownloaded("tiny"));
    }

    [Fact]
    public async Task DataArrivingAsTheStallLimitExpires_IsKeptAndTheDownloadContinues()
    {
        var payload = RandomNumberGenerator.GetBytes(200_000);
        using var plugin = await ActivatedPluginAsync();
        plugin.DownloadStallLimit = TimeSpan.FromMilliseconds(50);
        plugin.ExpectedModelArtifact = _ => (payload.Length, Convert.ToHexStringLower(SHA256.HashData(payload)));
        plugin.OpenModelDownloadAsync = (_, _) => Task.FromResult<Stream>(
            new LateHandoverStream(payload, TimeSpan.FromMilliseconds(200)));

        await plugin.DownloadModelAsync("tiny", null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Join(_root, "Models", "ggml-tiny.bin")));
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

    /// <summary>Serves 1,000 bytes per <paramref name="pause" />, then ends or stays silent until canceled.</summary>
    private sealed class PacedStream(byte[] payload, TimeSpan pause, bool silentAtEnd) : MemoryStream(payload)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (silentAtEnd && Position == Length)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            await Task.Delay(pause, cancellationToken);
            return Read(buffer.Span[..Math.Min(buffer.Length, 1000)]);
        }
    }

    /// <summary>
    /// Has data ready from each read, but only hands it over after <paramref name="handover" />.
    /// Like an HTTP connection, it is closed for good if a read's token is canceled before then.
    /// </summary>
    private sealed class LateHandoverStream(byte[] payload, TimeSpan handover) : MemoryStream(payload)
    {
        private bool _closed;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_closed)
                throw new IOException("The connection was closed.");
            Thread.Sleep(handover);
            _closed = cancellationToken.IsCancellationRequested;
            return ValueTask.FromResult(Read(buffer.Span));
        }
    }

    private sealed class SynchronousProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
