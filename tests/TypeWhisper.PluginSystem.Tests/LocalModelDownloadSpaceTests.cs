extern alias SherpaOnnx;

using Moq;
using TypeWhisper.Plugin.GemmaLocal;
using TypeWhisper.Plugin.WhisperCpp;
using TypeWhisper.PluginSDK;
using SherpaOnnxPlugin = SherpaOnnx::TypeWhisper.Plugin.SherpaOnnx.SherpaOnnxPlugin;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>
///     Local model downloads refuse to start when the catalog size cannot fit, before
///     any network request (each probe below would otherwise hit the real host), and
///     never touch model files that are already on disk.
/// </summary>
public sealed class LocalModelDownloadSpaceTests : IDisposable
{
    private const long MiB = 1024 * 1024;
    private const long Reserve = 256 * MiB;
    private readonly string _root = Path.Join(
        Path.GetTempPath(),
        "tw-model-space-" + Guid.NewGuid().ToString("N")
    );

    public LocalModelDownloadSpaceTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task WhisperDownload_InsufficientSpace_FailsBeforeRequestAndLeavesNoStaging()
    {
        using var plugin = new WhisperCppPlugin();
        await plugin.ActivateAsync(Host().Object);
        var probed = new List<string>();
        plugin.SpaceProbe = path =>
        {
            probed.Add(path);
            return 75 * MiB + Reserve - 1;
        };

        var ex = await DownloadSpaceAssert.ThrowsInsufficientSpaceAsync(() =>
            plugin.DownloadModelAsync("tiny", null, CancellationToken.None)
        );

        Assert.StartsWith("Not enough disk space for the Tiny model: 331.0 MB must be free in ", ex.Message);
        Assert.Equal([Path.Join(_root, "Models")], probed);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Join(_root, "Models")));
        Assert.False(plugin.IsModelDownloaded("tiny"));
    }

    [Fact]
    public async Task WhisperDownload_InProgress_DoesNotBlockBackendChange()
    {
        using var plugin = new WhisperCppPlugin();
        await plugin.ActivateAsync(Host().Object);
        using var downloading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        // ReSharper disable AccessToDisposedClosure -- the probe runs inside the download, which the test awaits before the using scope ends.
        plugin.SpaceProbe = _ =>
        {
            downloading.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return 0;
        };

        var download = Task.Run(() => plugin.DownloadModelAsync("tiny", null, CancellationToken.None));
        // ReSharper restore AccessToDisposedClosure
        Assert.True(downloading.Wait(TimeSpan.FromSeconds(5)));

        // The host changes the backend under its model lock while another model downloads.
        await plugin.ConfigureComputeBackendAsync("cpu").WaitAsync(TimeSpan.FromSeconds(5));

        release.Set();
        await DownloadSpaceAssert.ThrowsInsufficientSpaceAsync(() => download);
    }

    [Fact]
    public async Task WhisperDeactivation_CancelsAndDrainsRunningDownload()
    {
        using var plugin = new WhisperCppPlugin();
        await plugin.ActivateAsync(Host().Object);
        using var downloading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        // ReSharper disable AccessToDisposedClosure -- the probe runs inside the download, which the test awaits before the using scope ends.
        plugin.SpaceProbe = _ =>
        {
            downloading.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return long.MaxValue;
        };

        var download = Task.Run(() => plugin.DownloadModelAsync("tiny", null, CancellationToken.None));
        // ReSharper restore AccessToDisposedClosure
        Assert.True(downloading.Wait(TimeSpan.FromSeconds(5)));
        var deactivate = plugin.DeactivateAsync();
        await Task.Delay(50);
        Assert.False(deactivate.IsCompleted);

        release.Set();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(5)));
        await deactivate.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(Directory.EnumerateFiles(Path.Join(_root, "Models")));
    }

    [Fact]
    public async Task WhisperDownload_AfterDeactivation_IsCanceledUntilReactivated()
    {
        using var plugin = new WhisperCppPlugin();
        await plugin.ActivateAsync(Host().Object);
        await plugin.DeactivateAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            plugin.DownloadModelAsync("tiny", null, CancellationToken.None));

        await plugin.ActivateAsync(Host().Object);
        plugin.SpaceProbe = _ => 0;
        await DownloadSpaceAssert.ThrowsInsufficientSpaceAsync(() =>
            plugin.DownloadModelAsync("tiny", null, CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhisperPartialFilesLeftByACrash_AreRemoved(bool onActivation)
    {
        using var plugin = new WhisperCppPlugin();
        if (!onActivation)
            await plugin.ActivateAsync(Host().Object);
        string[] abandoned =
        [
            WriteWhisperFile($"ggml-tiny.bin.{Guid.NewGuid():N}.tmp"),
            WriteWhisperFile($"ggml-tiny.bin.{Guid.NewGuid():N}.tmp"),
            WriteWhisperFile($"ggml-large-v3-q5_0.bin.{Guid.NewGuid():N}.tmp"),
        ];

        if (onActivation)
        {
            await plugin.ActivateAsync(Host().Object);
        }
        else
        {
            plugin.SpaceProbe = _ => 0;
            await DownloadSpaceAssert.ThrowsInsufficientSpaceAsync(() =>
                plugin.DownloadModelAsync("base", null, CancellationToken.None));
        }

        Assert.All(abandoned, path => Assert.False(File.Exists(path), path));
    }

    [Fact]
    public async Task WhisperPartialCleanup_KeepsEveryOtherFile()
    {
        var id = Guid.NewGuid().ToString("N");
        var linkTarget = Path.Join(_root, "elsewhere.bin");
        await File.WriteAllBytesAsync(linkTarget, [1]);
        List<string> kept =
        [
            linkTarget,
            WriteWhisperFile("ggml-tiny.bin"),
            WriteWhisperFile("ggml-tiny.bin.tmp"),
            WriteWhisperFile("ggml-tiny.bin.notes.tmp"),
            WriteWhisperFile($"ggml-tiny.bin.{id}"),
            WriteWhisperFile($"ggml-tiny.bin.{id}.tmp.bak"),
            WriteWhisperFile($"ggml-tiny.bin.{id}.partial"),
            WriteWhisperFile($"ggml-tiny.bin.{Guid.NewGuid():D}.tmp"),
            WriteWhisperFile("ggml-tiny.bin.0F8FAD5BD9CB469FA16570867728950E.tmp"),
            WriteWhisperFile($"ggml-tiny.bin.{new string('0', 32)}.tmp"),
            WriteWhisperFile($"ggml-tiny.bin.copy.{id}.tmp"),
            WriteWhisperFile($"my-ggml-tiny.bin.{id}.tmp"),
            WriteWhisperFile($"ggml-custom.bin.{id}.tmp"),
            WriteWhisperFile($"{id}.tmp"),
            WriteWhisperFile(Path.Join("backup", $"ggml-tiny.bin.{id}.tmp")),
            WriteWhisperFile(Path.Join("..", $"ggml-tiny.bin.{id}.tmp")),
        ];
        var link = Path.Join(_root, "Models", $"ggml-base.bin.{id}.tmp");
        File.CreateSymbolicLink(link, linkTarget);
        kept.Add(link);
        using var plugin = new WhisperCppPlugin();

        await plugin.ActivateAsync(Host().Object);

        Assert.All(kept, path => Assert.True(File.Exists(path), path));
    }

    [Fact]
    public async Task WhisperPartialCleanup_KeepsAFileAnotherCopyIsWriting()
    {
        var path = WriteWhisperFile($"ggml-tiny.bin.{Guid.NewGuid():N}.tmp");
        using var plugin = new WhisperCppPlugin();
        // The handle DownloadModelAsync holds, on a download that has received nothing for days.
        await using (new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            await plugin.ActivateAsync(Host().Object);
            Assert.True(File.Exists(path));
        }

        // Unlocked but recent: that copy may be about to rename it to the finished model.
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-23));
        await plugin.ActivateAsync(Host().Object);
        Assert.True(File.Exists(path));

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-25));
        await plugin.ActivateAsync(Host().Object);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task GemmaDownload_InsufficientSpace_FailsBeforeRequest()
    {
        using var plugin = new GemmaLocalPlugin();
        await plugin.ActivateAsync(Host().Object);
        plugin.SpaceProbe = _ => 0;

        var ex = await DownloadSpaceAssert.ThrowsInsufficientSpaceAsync(() =>
            plugin.DownloadModelAsync("gemma4-e2b-it-q4", null, CancellationToken.None)
        );

        Assert.Contains("the Gemma 4 E2B (Q4_K_M) model", ex.Message);
        // Only the inter-process lock sentinel, which is never deleted.
        Assert.Equal(
            ["gemma-4-E2B-it-Q4_K_M.gguf.lock"],
            Directory.EnumerateFileSystemEntries(Path.Join(_root, "Models", "gemma4-e2b-it-q4"))
                .Select(Path.GetFileName)
        );
    }

    [Fact]
    public async Task SherpaDownload_CountsOnlyMissingFilesAndKeepsDownloadedOnes()
    {
        using var plugin = new SherpaOnnxPlugin();
        plugin.SetHostForTests(Host().Object);
        var modelDir = Path.Join(_root, "Models", "parakeet-tdt-0.6b");
        Directory.CreateDirectory(modelDir);
        var encoder = Path.Join(modelDir, "encoder.int8.onnx");
        await File.WriteAllBytesAsync(encoder, [1, 2, 3]);
        // The pinned decoder, joiner and tokens; the 652 MB encoder is present.
        plugin.SpaceProbe = _ => 11_845_275 + 6_355_277 + 93_939 + Reserve - 1;

        var ex = await DownloadSpaceAssert.ThrowsInsufficientSpaceAsync(() =>
            plugin.DownloadModelAsync("parakeet-tdt-0.6b", null, CancellationToken.None)
        );

        Assert.StartsWith(
            $"Not enough disk space for the Parakeet TDT 0.6B model: 273.5 MB must be free in {modelDir} ",
            ex.Message
        );
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(encoder));
        Assert.Equal([encoder], Directory.GetFiles(modelDir));
    }

    // Backdated, because the cleanup leaves files alone that were written within the last day.
    private string WriteWhisperFile(string name)
    {
        var path = Path.GetFullPath(Path.Join(_root, "Models", name));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        return path;
    }

    private Mock<IPluginHostServices> Host()
    {
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.PluginDataDirectory).Returns(_root);
        host.Setup(h => h.PluginAssetDirectory).Returns(_root);
        return host;
    }
}
