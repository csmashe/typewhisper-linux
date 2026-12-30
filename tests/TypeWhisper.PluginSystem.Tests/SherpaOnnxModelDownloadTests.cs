extern alias SherpaOnnx;

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Moq;
using SherpaOnnx::TypeWhisper.Plugin.SherpaOnnx;
using DownloadSpace = SherpaOnnx::TypeWhisper.Plugins.Shared.Net.DownloadSpace;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class SherpaOnnxModelDownloadTests : IDisposable
{
    private const string BaseUrl = "https://example.test/repo";
    private const string ModelId = "parakeet-ultra-0.6b";
    private const string Encoder = "encoder.int8.onnx";

    // Smallest artifacts the structural preflight accepts.
    private static readonly Dictionary<string, byte[]> s_content = new()
    {
        ["encoder.int8.onnx"] = [0x08, 0x09, 0x3a, 0x02, 0x12, 0x00],
        ["tokens.txt"] = "<blk> 0\na 1\nb 2\n"u8.ToArray(),
    };

    // A structurally valid encoder of another size, as an earlier pin would have published.
    private static readonly byte[] s_olderEncoder = [0x08, 0x09, 0x12, 0x00, 0x3a, 0x02, 0x12, 0x00];

    private readonly string _root = Path.Join(
        Path.GetTempPath(),
        "tw-sherpa-download-" + Guid.NewGuid().ToString("N")
    );

    private string ModelDir => Path.Join(_root, "Models", ModelId);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Catalog_RecommendsUltraAndKeepsTheExistingModels()
    {
        using var plugin = new SherpaOnnxPlugin();
        var models = plugin.TranscriptionModels;

        Assert.Equal(
            [
                "parakeet-ultra-0.6b",
                "fluid-speech-pro",
                "parakeet-tdt-0.6b",
                "canary-180m-flash",
                "qwen3-asr-0.6b",
                "qwen3-asr-1.7b",
                "rumble-2-flash",
            ],
            models.Select(m => m.Id)
        );
        Assert.Equal("parakeet-ultra-0.6b", Assert.Single(models, m => m.IsRecommended).Id);
        Assert.Equal(models[2].LanguageCount, models[0].LanguageCount);
        Assert.Equal(models[2].LanguageCount, models[1].LanguageCount);
    }

    [Fact]
    public void Catalog_FluidSpeechProIsATdtModelFromItsOwnMirrorWithNoGpuBuild()
    {
        var catalog = SherpaOnnxPlugin.DefaultModelsForTests;
        var fluid = catalog.Single(m => m.Id == "fluid-speech-pro");
        var tdt = catalog.Single(m => m.Id == "parakeet-tdt-0.6b");

        Assert.Null(fluid.GpuFile);
        Assert.True(fluid.RequiresBlankToken);
        Assert.False(fluid.SupportsTranslation);
        Assert.Equal(tdt.Files.Select(f => f.FileName), fluid.Files.Select(f => f.FileName));
        Assert.All(
            fluid.Files,
            file => Assert.StartsWith(
                "https://github.com/csmashe/typewhisper-linux/releases/download/model-fluid-speech-pro-int8-v1/",
                file.DownloadUrl
            )
        );
        // FluidVoice's vocabulary is Parakeet v3's, byte for byte.
        Assert.Equal(
            tdt.Files.Single(f => f.FileName == "tokens.txt").Sha256,
            fluid.Files.Single(f => f.FileName == "tokens.txt").Sha256
        );
    }

    [Fact]
    public void Catalog_PinsEveryFileToAnImmutableUrlSizeAndHash()
    {
        var catalog = SherpaOnnxPlugin.DefaultModelsForTests;

        Assert.All(
            catalog.SelectMany(m => m.Files),
            // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local -- asserting on each file is the test's purpose.
            file =>
            {
                Assert.Matches("^[0-9a-f]{64}$", file.Sha256);
                Assert.True(file.SizeBytes > 0);
                Assert.StartsWith("https://", file.DownloadUrl);
                Assert.DoesNotContain("/resolve/main/", file.DownloadUrl);
                Assert.EndsWith("/" + file.FileName, file.DownloadUrl);
            }
        );
        var ultra = catalog.Single(m => m.Id == "parakeet-ultra-0.6b");
        var tdt = catalog.Single(m => m.Id == "parakeet-tdt-0.6b");
        // Same transducer layout and tokenizer, so the same recognizer and timings apply.
        Assert.Equal(tdt.Files.Select(f => f.FileName), ultra.Files.Select(f => f.FileName));
        Assert.Equal(
            tdt.Files.Single(f => f.FileName == "tokens.txt").Sha256,
            ultra.Files.Single(f => f.FileName == "tokens.txt").Sha256
        );
        Assert.True(ultra.RequiresBlankToken);
        Assert.False(ultra.SupportsTranslation);
    }

    [Fact]
    public void Catalog_UltraDownloadsTheEncoderWithOnlyItsMatMulsQuantizedAndReplacesV1s()
    {
        var ultra = SherpaOnnxPlugin.DefaultModelsForTests.Single(m => m.Id == "parakeet-ultra-0.6b");

        Assert.All(ultra.Files, file => Assert.StartsWith(
            "https://github.com/csmashe/typewhisper-linux/releases/download/model-parakeet-ultra-int8-v2/",
            file.DownloadUrl,
            StringComparison.Ordinal));
        Assert.Equal(
            [
                ("encoder.int8.onnx", 879_747_336L, "04f2c974fddac63b39620d4c834d3a99c4270aec7d16725e9a4081a70b105bc9", true),
                // Byte-identical to model-parakeet-ultra-int8-v1, so an install keeps them.
                ("decoder.int8.onnx", 11_845_274L, "1fab98fe6c12aded87d2da66272cc9e148d0a0044ce3850a12fe56302ec4a922", false),
                ("joiner.int8.onnx", 6_355_277L, "8a71aaccfdba3d451775507a889afd2257d2e754463fd81095a8c8f290f924c2", false),
                ("tokens.txt", 93_939L, "d58544679ea4bc6ac563d1f545eb7d474bd6cfa467f0a6e2c1dc1c7d37e3c35d", false),
            ],
            ultra.Files.Select(f => (f.FileName, f.SizeBytes, f.Sha256, f.ReplacesOlderDownload)));
        // v1's encoder, which a size check alone must tell apart.
        Assert.NotEqual(652_282_332L, ultra.Files[0].SizeBytes);
        Assert.Equal(("~900 MB", 900), (ultra.SizeDescription, ultra.EstimatedSizeMB));
    }

    [Fact]
    public async Task Download_PublishesFilesThatMatchTheirPins()
    {
        var server = new FakeRepository();
        using var plugin = Create(server);

        await plugin.DownloadModelAsync(ModelId, null, CancellationToken.None);

        Assert.True(plugin.IsModelDownloaded(ModelId));
        foreach (var (name, bytes) in s_content)
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Join(ModelDir, name)));
        Assert.Empty(Directory.GetFiles(ModelDir, "*.partial"));
    }

    [Fact]
    public async Task Download_RejectsAFileThatDoesNotMatchItsHash()
    {
        var server = new FakeRepository { Tamper = "tokens.txt" };
        using var plugin = Create(server);

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            plugin.DownloadModelAsync(ModelId, null, CancellationToken.None)
        );

        Assert.Contains("tokens.txt", ex.Message);
        Assert.False(plugin.IsModelDownloaded(ModelId));
        Assert.False(File.Exists(Path.Join(ModelDir, "tokens.txt")));
        Assert.False(File.Exists(Path.Join(ModelDir, "tokens.txt.partial")));
        // The verified encoder stays; a retry fetches only what failed.
        Assert.True(File.Exists(Path.Join(ModelDir, "encoder.int8.onnx")));
    }

    [Fact]
    public async Task Download_RejectsAFileOfTheWrongSize()
    {
        using var plugin = Create(new FakeRepository(), sizeOffset: 1);

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            plugin.DownloadModelAsync(ModelId, null, CancellationToken.None)
        );

        Assert.Contains("encoder.int8.onnx", ex.Message);
        Assert.False(plugin.IsModelDownloaded(ModelId));
    }

    [Fact]
    public async Task UltraDownload_ResumesAnUnmarkedEncoderOnlyWithTheOriginalPin()
    {
        Directory.CreateDirectory(ModelDir);
        await File.WriteAllBytesAsync(Path.Join(ModelDir, Encoder + ".partial"), [0x08, 0x09]);
        using var plugin = Create(new FakeRepository());
        using var cts = new CancellationTokenSource();
        var server = new FakeRepository { CancelHalfway = (Encoder, cts) };
        var ultra = SherpaOnnxPlugin.DefaultModelsForTests.Single(model => model.Id == ModelId);
        var original = new SherpaOnnxPlugin.ModelFileDefinition(Encoder, $"{BaseUrl}/{Encoder}",
            652_282_332, "b42621d3c0f40fe0236a629fd6c3fad13575e5f9d22ed1a5addba14091931211");
        plugin.SetDownloadSourceForTests(server, [ultra with { Files = [original] }]);

        // Stop at the first response. The synthetic repository never serves a real encoder.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            plugin.DownloadModelAsync(ModelId, null, cts.Token));

        Assert.Equal("bytes=2-", Assert.Single(server.RangeHeaders));
        Assert.Empty(Directory.GetFiles(ModelDir, "*.partial"));
    }

    [Fact]
    public async Task UltraDownload_DoesNotFollowStagingLinksOrDeleteUnrelatedFiles()
    {
        Directory.CreateDirectory(ModelDir);
        var other = Path.Join(_root, "other");
        await File.WriteAllBytesAsync(other, [42]);
        var pin = Convert.ToHexStringLower(SHA256.HashData(s_content[Encoder]));
        var stage = Path.Join(ModelDir, $"{Encoder}.sha256-{pin}.partial");
        File.CreateSymbolicLink(stage, other);
        var unrelated = Path.Join(ModelDir, $"{Encoder}.sha256-{new string('z', 64)}.partial");
        await File.WriteAllBytesAsync(unrelated, [24]);
        var server = new FakeRepository();
        using var plugin = Create(server);

        await plugin.DownloadModelAsync(ModelId, null, CancellationToken.None);

        Assert.Null(server.RangeHeaders[0]);
        Assert.Equal(new byte[] { 42 }, await File.ReadAllBytesAsync(other));
        Assert.Equal(new byte[] { 24 }, await File.ReadAllBytesAsync(unrelated));
    }

    [Fact]
    public async Task UltraDownload_DropsUnmarkedEncoderBeforeCheckingSpaceOrSendingRange()
    {
        Directory.CreateDirectory(ModelDir);
        var legacy = Path.Join(ModelDir, Encoder + ".partial");
        await File.WriteAllBytesAsync(legacy, [0x08, 0x01]);
        var server = new FakeRepository();
        using var plugin = Create(server);
        var required = DownloadSpace.ReserveBytes + s_content.Values.Sum(bytes => bytes.Length);
        plugin.SpaceProbe = _ => required - 1;

        await DownloadSpaceAssert.ThrowsInsufficientSpaceAsync(() =>
            plugin.DownloadModelAsync(ModelId, null, CancellationToken.None));

        Assert.Empty(server.RequestedPaths);
        Assert.False(File.Exists(legacy));
        plugin.SpaceProbe = _ => required;
        await plugin.DownloadModelAsync(ModelId, null, CancellationToken.None);
        Assert.Null(server.RangeHeaders[0]);
        Assert.Equal(s_content[Encoder], await File.ReadAllBytesAsync(Path.Join(ModelDir, Encoder)));
    }

    [Fact]
    public async Task UltraDownload_OnlyResumesTheMatchingEncoderPin()
    {
        var old = new FakeRepository { TruncateOnce = Encoder };
        old.Content[Encoder] = [0x08, 0x01, 0x3a, 0x02, 0x12, 0x00];
        using (var previous = Create(old))
            await InterruptEncoderDownloadAsync(previous);

        var unrelated = Path.Join(ModelDir, Encoder + ".backup.partial");
        await File.WriteAllBytesAsync(unrelated, [42]);
        var server = new FakeRepository { TruncateOnce = Encoder };
        using var plugin = Create(server);
        await InterruptEncoderDownloadAsync(plugin);
        Assert.Null(Assert.Single(server.RangeHeaders));

        var half = s_content[Encoder].Length / 2;
        plugin.SpaceProbe = _ => DownloadSpace.ReserveBytes + s_content.Values.Sum(bytes => bytes.Length) - half;
        await plugin.DownloadModelAsync(ModelId, null, CancellationToken.None);

        Assert.Equal($"bytes={half}-", server.RangeHeaders[1]);
        Assert.Equal(s_content[Encoder], await File.ReadAllBytesAsync(Path.Join(ModelDir, Encoder)));
        Assert.Equal([unrelated], Directory.GetFiles(ModelDir, "*.partial"));
    }

    private static async Task InterruptEncoderDownloadAsync(SherpaOnnxPlugin plugin)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            plugin.DownloadModelAsync(ModelId, null, CancellationToken.None));
        Assert.Equal("DownloadIncompleteException", error.GetType().Name);
    }

    [Fact]
    public async Task Download_ResumesAnInterruptedFileWithRange()
    {
        var server = new FakeRepository { TruncateOnce = "tokens.txt" };
        using var plugin = Create(server);

        // The shared downloader is file-linked into several plugins, so match its exception by name.
        var interrupted = await Assert.ThrowsAnyAsync<Exception>(() =>
            plugin.DownloadModelAsync(ModelId, null, CancellationToken.None)
        );
        Assert.Equal("DownloadIncompleteException", interrupted.GetType().Name);
        Assert.True(File.Exists(Path.Join(ModelDir, "tokens.txt.partial")));

        await plugin.DownloadModelAsync(ModelId, null, CancellationToken.None);

        var half = s_content["tokens.txt"].Length / 2;
        Assert.Equal($"bytes={half}-", server.RangeHeaders.Last(h => h is not null));
        Assert.Equal(
            s_content["tokens.txt"],
            await File.ReadAllBytesAsync(Path.Join(ModelDir, "tokens.txt"))
        );
    }

    [Theory]
    [InlineData("tokens.txt")]
    [InlineData(Encoder)]
    public async Task CancelledDownload_RemovesItsPartials(string name)
    {
        using var cts = new CancellationTokenSource();
        var server = new FakeRepository { CancelHalfway = (name, cts) };
        using var plugin = Create(server);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            plugin.DownloadModelAsync(ModelId, null, cts.Token)
        );

        // Nothing is left that the app could not offer to delete.
        Assert.Empty(Directory.GetFiles(ModelDir, "*.partial"));
        Assert.False(plugin.IsModelDownloaded(ModelId));
    }

    [Fact]
    public async Task Download_KeepsCachedFilesAndRemovesAbandonedUniquePartials()
    {
        Directory.CreateDirectory(ModelDir);
        var cached = Path.Join(ModelDir, "encoder.int8.onnx");
        await File.WriteAllBytesAsync(cached, s_content["encoder.int8.onnx"]);
        var abandoned = Path.Join(ModelDir, $"tokens.txt.{Guid.NewGuid():N}.partial");
        var unrelated = Path.Join(ModelDir, "tokens.txt.backup.partial");
        await File.WriteAllBytesAsync(abandoned, [1, 2, 3]);
        await File.WriteAllBytesAsync(unrelated, [4, 5, 6]);
        var server = new FakeRepository();
        using var plugin = Create(server);

        await plugin.DownloadModelAsync(ModelId, null, CancellationToken.None);

        Assert.Equal(["/repo/tokens.txt"], server.RequestedPaths);
        Assert.False(File.Exists(abandoned));
        Assert.True(File.Exists(unrelated));
        Assert.True(plugin.IsModelDownloaded(ModelId));
    }

    [Fact]
    public async Task Download_ReplacesAnOlderVersionOnlyOfAFileMarkedToReplaceIt()
    {
        Directory.CreateDirectory(ModelDir);
        await File.WriteAllBytesAsync(Path.Join(ModelDir, "encoder.int8.onnx"), s_olderEncoder);
        // Unmarked files keep whichever version downloaded them.
        var olderTokens = "<blk> 0\na 1\n"u8.ToArray();
        await File.WriteAllBytesAsync(Path.Join(ModelDir, "tokens.txt"), olderTokens);
        var server = new FakeRepository();
        using var plugin = Create(server, replacesOlderEncoder: true);

        // The older file still works, so the model is not offered for download again.
        Assert.True(plugin.IsModelDownloaded(ModelId));
        await plugin.DownloadModelAsync(ModelId, null, CancellationToken.None);

        Assert.Equal(["/repo/encoder.int8.onnx"], server.RequestedPaths);
        Assert.Equal(s_content["encoder.int8.onnx"], await File.ReadAllBytesAsync(Path.Join(ModelDir, "encoder.int8.onnx")));
        Assert.Equal(olderTokens, await File.ReadAllBytesAsync(Path.Join(ModelDir, "tokens.txt")));
    }

    private SherpaOnnxPlugin Create(FakeRepository server, long sizeOffset = 0, bool replacesOlderEncoder = false)
    {
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.PluginDataDirectory).Returns(_root);
        host.Setup(h => h.PluginAssetDirectory).Returns(_root);
        var plugin = new SherpaOnnxPlugin();
        plugin.SetHostForTests(host.Object);
        plugin.SpaceProbe = _ => long.MaxValue;
        plugin.SetDownloadSourceForTests(
            server,
            [
                new SherpaOnnxPlugin.ModelDefinition(
                    ModelId,
                    "Test Model",
                    "~1 MB",
                    1,
                    25,
                    false,
                    false,
                    true,
                    server.Content
                        .Select(entry => new SherpaOnnxPlugin.ModelFileDefinition(
                            entry.Key,
                            $"{BaseUrl}/{entry.Key}",
                            entry.Value.Length + sizeOffset,
                            Convert.ToHexStringLower(SHA256.HashData(entry.Value)),
                            replacesOlderEncoder && entry.Key == "encoder.int8.onnx"
                        ))
                        .ToList()
                ),
            ]
        );
        return plugin;
    }

    private sealed class FakeRepository : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Content { get; } = new(s_content);
        public string? Tamper { get; init; }
        public string? TruncateOnce { get; set; }
        public (string Name, CancellationTokenSource Source)? CancelHalfway { get; init; }
        public List<string> RequestedPaths { get; } = [];
        public List<string?> RangeHeaders { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken ct
        )
        {
            ct.ThrowIfCancellationRequested();
            var path = request.RequestUri!.AbsolutePath;
            RequestedPaths.Add(path);
            RangeHeaders.Add(request.Headers.Range?.ToString());

            var name = path["/repo/".Length..];
            var body = Content[name].ToArray();
            if (name == Tamper)
                body[^1] ^= 0xFF;

            var from = request.Headers.Range?.Ranges.Single().From ?? 0;
            var response = new HttpResponseMessage(
                from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK
            );
            var sent = body[(int)from..];
            if (name == TruncateOnce)
            {
                TruncateOnce = null;
                // Declares the whole file but the connection ends halfway.
                response.Content = new ByteArrayContent(sent[..(sent.Length / 2)]);
                response.Content.Headers.ContentLength = sent.Length;
                return Task.FromResult(response);
            }

            if (CancelHalfway is var (cancelName, source) && cancelName == name)
            {
                response.Content = new StreamContent(new CancellingStream(sent, sent.Length / 2, source));
                response.Content.Headers.ContentLength = sent.Length;
                return Task.FromResult(response);
            }

            response.Content = new ByteArrayContent(sent);
            if (from > 0)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                    from,
                    body.Length - 1,
                    body.Length
                );
            return Task.FromResult(response);
        }
    }

    // Serves the first half of the body, then cancels the download as a user would.
    private sealed class CancellingStream(byte[] body, int half, CancellationTokenSource source)
        : MemoryStream(body)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (Position < half)
                return await base.ReadAsync(buffer[..Math.Min(buffer.Length, half - (int)Position)], ct);

            await source.CancelAsync();
            throw new OperationCanceledException(source.Token);
        }
    }
}
