using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Tests;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>Covers <see cref="LocalModelStorageService" /> and path resolution: custom-path normalization, asset migration, and reset.</summary>
public sealed class LocalModelStorageServiceTests : IDisposable
{
    private readonly string _tempRoot = TestPaths.CreateTempDirectory(
        "TypeWhisper.LocalModelStorageServiceTests"
    );

    public void Dispose()
    {
        try
        {
            TestPaths.DeleteDirectory(_tempRoot);
        }
        catch (IOException)
        {
            // best-effort temp cleanup
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NormalizeLocalModelStoragePath_BlankBecomesNull(string? value)
    {
        Assert.Null(AppSettings.NormalizeLocalModelStoragePath(value));
    }

    [Fact]
    public void NormalizeLocalModelStoragePath_TrimsWhitespace()
    {
        Assert.Equal("/data/models", AppSettings.NormalizeLocalModelStoragePath("  /data/models  "));
    }

    [Fact]
    public void ResolvePluginAssetDirectory_NoCustomPath_UsesProvidedPluginDataPath()
    {
        var settings = new AppSettings { LocalModelStoragePath = null };
        var pluginDataPath = Path.Join(_tempRoot, "PluginData");

        var resolved = LocalModelStoragePaths.ResolvePluginAssetDirectory(
            settings,
            "com.typewhisper.whisper-cpp",
            pluginDataPath
        );

        Assert.Equal(
            Path.Join(pluginDataPath, "com.typewhisper.whisper-cpp"),
            resolved);
    }

    [Fact]
    public void ResolvePluginAssetDirectory_CustomPath_NestsUnderPluginDataFolder()
    {
        var custom = Path.Join(_tempRoot, "models");
        var settings = new AppSettings { LocalModelStoragePath = custom };

        var resolved = LocalModelStoragePaths.ResolvePluginAssetDirectory(settings, "com.typewhisper.whisper-cpp");

        Assert.Equal(
            Path.Join(Path.GetFullPath(custom), LocalModelStoragePaths.PluginDataFolderName, "com.typewhisper.whisper-cpp"),
            resolved);
    }

    [Fact]
    public async Task MoveDownloadsAndUsePathAsync_MigratesAssetsAndSavesPath()
    {
        var source = Path.Join(_tempRoot, "source");
        var target = Path.Join(_tempRoot, "target");
        var modelDir = Path.Join(source, LocalModelStoragePaths.PluginDataFolderName, "com.typewhisper.whisper-cpp", "Models");
        Directory.CreateDirectory(modelDir);
        await File.WriteAllTextAsync(Path.Join(modelDir, "ggml-base.bin"), "weights");
        await File.WriteAllTextAsync(Path.Join(source, "root-asset.txt"), "top-level");

        // Start with the source already as the active custom path so the test never
        // touches the real default models directory.
        var settings = new FakeSettingsService(new AppSettings { LocalModelStoragePath = source });
        var unloaded = false;
        var service = new LocalModelStorageService(settings, () => unloaded = true);

        await service.MoveDownloadsAndUsePathAsync(target);

        var movedModel = Path.Join(target, LocalModelStoragePaths.PluginDataFolderName, "com.typewhisper.whisper-cpp", "Models", "ggml-base.bin");
        Assert.True(unloaded);
        Assert.True(File.Exists(movedModel));
        Assert.Equal("weights", await File.ReadAllTextAsync(movedModel));
        Assert.True(File.Exists(Path.Join(target, "root-asset.txt")));
        Assert.False(File.Exists(Path.Join(source, "root-asset.txt")));
        Assert.False(File.Exists(Path.Join(modelDir, "ggml-base.bin")));
        Assert.Equal(Path.GetFullPath(target), settings.Current.LocalModelStoragePath);
    }

    [Fact]
    public async Task MoveDownloadsAndUsePathAsync_SaveFails_LeavesSourceIntact()
    {
        var source = Path.Join(_tempRoot, "source-save-failure");
        var target = Path.Join(_tempRoot, "target-save-failure");
        var modelDir = Path.Join(source, LocalModelStoragePaths.PluginDataFolderName, "com.typewhisper.whisper-cpp", "Models");
        Directory.CreateDirectory(modelDir);
        var sourceModel = Path.Join(modelDir, "ggml-base.bin");
        await File.WriteAllTextAsync(sourceModel, "weights");

        // Source is already the active custom path so the general (non-default) branch runs.
        var settings = new FakeSettingsService(new AppSettings { LocalModelStoragePath = source })
        {
            ThrowOnSave = new IOException("save failed"),
        };
        var service = new LocalModelStorageService(settings);

        await Assert.ThrowsAsync<IOException>(() => service.MoveDownloadsAndUsePathAsync(target));

        // Save failed before the best-effort cleanup, so source and persisted path are untouched.
        Assert.True(File.Exists(sourceModel));
        Assert.Equal(source, settings.Current.LocalModelStoragePath);
    }

    [Fact]
    public async Task MoveDownloadsAndUsePathAsync_DifferentFileAtTarget_FailsWithoutDeletingSource()
    {
        var source = Path.Join(_tempRoot, "source-conflict");
        var target = Path.Join(_tempRoot, "target-conflict");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        var sourceModel = Path.Join(source, "ggml-base.bin");
        var conflictingTarget = Path.Join(target, "ggml-base.bin");
        await File.WriteAllTextAsync(sourceModel, "complete weights");
        await File.WriteAllTextAsync(conflictingTarget, "truncated");

        var settings = new FakeSettingsService(new AppSettings { LocalModelStoragePath = source });
        var service = new LocalModelStorageService(settings);

        await Assert.ThrowsAsync<IOException>(() => service.MoveDownloadsAndUsePathAsync(target));

        Assert.Equal("complete weights", await File.ReadAllTextAsync(sourceModel));
        Assert.Equal("truncated", await File.ReadAllTextAsync(conflictingTarget));
        Assert.Equal(source, settings.Current.LocalModelStoragePath);
    }

    [Fact]
    public async Task MoveDownloadsAndUsePathAsync_PreexistingSameSizeTarget_KeepsSourceRatherThanTrustingIt()
    {
        var source = Path.Join(_tempRoot, "source-resume");
        var target = Path.Join(_tempRoot, "target-resume");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        var sourceModel = Path.Join(source, "ggml-base.bin");
        await File.WriteAllTextAsync(sourceModel, "weights");
        await File.WriteAllTextAsync(Path.Join(target, "ggml-base.bin"), "weights");

        var settings = new FakeSettingsService(new AppSettings { LocalModelStoragePath = source });
        var service = new LocalModelStorageService(settings);

        await service.MoveDownloadsAndUsePathAsync(target);

        // Equal size is not proof of equal bytes, and this run did not write the target, so the
        // source is retained. Wasting disk beats deleting the only good copy.
        Assert.True(File.Exists(sourceModel));
        Assert.Equal(Path.GetFullPath(target), settings.Current.LocalModelStoragePath);
    }

    [Fact]
    public async Task MoveDownloadsAndUsePathAsync_SameSizeDifferentContentAtTarget_NeverDeletesSource()
    {
        var source = Path.Join(_tempRoot, "source-collision");
        var target = Path.Join(_tempRoot, "target-collision");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        var sourceModel = Path.Join(source, "ggml-base.bin");
        var targetModel = Path.Join(target, "ggml-base.bin");

        // Byte-for-byte different, identical length — the case a length-only identity check
        // would wave through before deleting the source.
        await File.WriteAllTextAsync(sourceModel, "AAAAAAA");
        await File.WriteAllTextAsync(targetModel, "BBBBBBB");

        var settings = new FakeSettingsService(new AppSettings { LocalModelStoragePath = source });
        var service = new LocalModelStorageService(settings);

        await service.MoveDownloadsAndUsePathAsync(target);

        Assert.Equal("AAAAAAA", await File.ReadAllTextAsync(sourceModel));
        Assert.Equal("BBBBBBB", await File.ReadAllTextAsync(targetModel));
    }

    [Fact]
    public async Task MoveDownloadsAndUsePathAsync_FailurePartwayThroughCopy_LeavesSourceIntact()
    {
        var source = Path.Join(_tempRoot, "source-copy-failure");
        var target = Path.Join(_tempRoot, "target-copy-failure");
        var sourceModel = Path.Join(source, "first-model.bin");
        var sourcePluginAsset = Path.Join(
            source,
            LocalModelStoragePaths.PluginDataFolderName,
            "com.typewhisper.whisper-cpp",
            "Models",
            "second-model.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePluginAsset)!);
        await File.WriteAllTextAsync(sourceModel, "first");
        await File.WriteAllTextAsync(sourcePluginAsset, "second");

        // Pre-create a directory exactly where the second model's file must land: the same-directory
        // staging copy succeeds, but the final File.Move onto an existing directory throws, leaving a
        // partial staging file behind unless the copy helper cleans it up.
        var blockingTarget = Path.Join(
            target,
            LocalModelStoragePaths.PluginDataFolderName,
            "com.typewhisper.whisper-cpp",
            "Models",
            "second-model.bin");
        Directory.CreateDirectory(blockingTarget);

        var settings = new FakeSettingsService(new AppSettings { LocalModelStoragePath = source });
        var service = new LocalModelStorageService(settings);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            service.MoveDownloadsAndUsePathAsync(target));

        Assert.True(File.Exists(Path.Join(target, "first-model.bin")));
        Assert.True(File.Exists(sourceModel));
        Assert.True(File.Exists(sourcePluginAsset));
        Assert.Equal(source, settings.Current.LocalModelStoragePath);
        Assert.Empty(Directory.EnumerateFiles(target, "*.tw-migrate-*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task MoveDownloadsAndUsePathAsync_DefaultLayout_MigratesSiblingPluginAssetsAndSavesPath()
    {
        var defaultRoot = Path.Join(_tempRoot, "default");
        var defaultModelRoot = Path.Join(defaultRoot, "Models");
        var defaultPluginDataRoot = Path.Join(defaultRoot, "PluginData");
        var target = Path.Join(_tempRoot, "target-from-default");
        var builtInModel = Path.Join(defaultModelRoot, "built-in-model.bin");
        var whisperModel = Path.Join(
            defaultPluginDataRoot,
            "com.typewhisper.whisper-cpp",
            "Models",
            "ggml-base.bin");
        var whisperRuntime = Path.Join(
            defaultPluginDataRoot,
            "com.typewhisper.whisper-cpp",
            "Runtimes",
            "whisper-cuda",
            "1.8.1",
            "libwhisper.so");
        var sherpaModel = Path.Join(
            defaultPluginDataRoot,
            "com.typewhisper.sherpa-onnx",
            "Models",
            "encoder.onnx");
        var sherpaRuntime = Path.Join(
            defaultPluginDataRoot,
            "com.typewhisper.sherpa-onnx",
            "Runtimes",
            "sherpa-onnx.dll");
        Directory.CreateDirectory(defaultModelRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(whisperModel)!);
        Directory.CreateDirectory(Path.GetDirectoryName(whisperRuntime)!);
        Directory.CreateDirectory(Path.GetDirectoryName(sherpaModel)!);
        Directory.CreateDirectory(Path.GetDirectoryName(sherpaRuntime)!);
        await File.WriteAllTextAsync(builtInModel, "built-in");
        await File.WriteAllTextAsync(whisperModel, "whisper");
        await File.WriteAllTextAsync(whisperRuntime, "whisper-runtime");
        await File.WriteAllTextAsync(sherpaModel, "sherpa-model");
        await File.WriteAllTextAsync(sherpaRuntime, "sherpa-runtime");

        var settings = new FakeSettingsService(new AppSettings { LocalModelStoragePath = null });
        var unloaded = false;
        var service = new LocalModelStorageService(
            settings,
            () => unloaded = true,
            defaultModelStoragePath: defaultModelRoot,
            defaultPluginDataPath: defaultPluginDataRoot);

        Assert.Equal(defaultModelRoot, service.ResolvedModelStoragePath);

        await service.MoveDownloadsAndUsePathAsync(target);

        Assert.True(unloaded);
        Assert.Equal(
            "built-in",
            await File.ReadAllTextAsync(Path.Join(target, "built-in-model.bin")));
        Assert.Equal(
            "whisper",
            await File.ReadAllTextAsync(Path.Join(
                target,
                LocalModelStoragePaths.PluginDataFolderName,
                "com.typewhisper.whisper-cpp",
                "Models",
                "ggml-base.bin")));
        Assert.Equal(
            "whisper-runtime",
            await File.ReadAllTextAsync(Path.Join(
                target,
                LocalModelStoragePaths.PluginDataFolderName,
                "com.typewhisper.whisper-cpp",
                "Runtimes",
                "whisper-cuda",
                "1.8.1",
                "libwhisper.so")));
        Assert.Equal(
            "sherpa-model",
            await File.ReadAllTextAsync(Path.Join(
                target,
                LocalModelStoragePaths.PluginDataFolderName,
                "com.typewhisper.sherpa-onnx",
                "Models",
                "encoder.onnx")));
        Assert.Equal(
            "sherpa-runtime",
            await File.ReadAllTextAsync(Path.Join(
                target,
                LocalModelStoragePaths.PluginDataFolderName,
                "com.typewhisper.sherpa-onnx",
                "Runtimes",
                "sherpa-onnx.dll")));
        Assert.False(File.Exists(builtInModel));
        Assert.False(File.Exists(whisperModel));
        Assert.False(File.Exists(whisperRuntime));
        Assert.False(File.Exists(sherpaModel));
        Assert.False(File.Exists(sherpaRuntime));
        Assert.Equal(Path.GetFullPath(target), settings.Current.LocalModelStoragePath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MoveDownloadsAndUsePathAsync_DefaultLayout_TakesVocabularyModelAndSharedCudaLibraries(bool sameDrive)
    {
        var (service, settings) = CreateDefaultLayoutService("default-shared", sameDrive);
        var target = Path.Join(_tempRoot, "target-shared");
        WriteFile("default-shared/PluginData/com.typewhisper.parakeet-ctc/model/model.int8.onnx");
        WriteFile("default-shared/PluginData/com.typewhisper.parakeet-ctc/settings.json");
        WriteFile("default-shared/Runtimes/cuda/bundle/libcudart.so.12");

        await service.MoveDownloadsAndUsePathAsync(target);

        Assert.Equal(["PluginData/com.typewhisper.parakeet-ctc/settings.json"], FilesIn("default-shared"));
        Assert.Equal(
            ["PluginData/com.typewhisper.parakeet-ctc/model/model.int8.onnx", "Runtimes/cuda/bundle/libcudart.so.12"],
            FilesIn("target-shared"));
        Assert.Equal(target, settings.Current.LocalModelStoragePath);
    }

    [Fact]
    public async Task MoveDownloadsAndUsePathAsync_BackToDefaultFolder_ThenReset_KeepsEveryModelFindable()
    {
        var (service, settings) = CreateDefaultLayoutService("default-round-trip");
        string[] downloads =
        [
            "Models/translation-de-en/config.json",
            "PluginData/com.example.engine/Models/model.bin",
            "PluginData/com.typewhisper.parakeet-ctc/model/model.int8.onnx",
            "PluginData/com.typewhisper.whisper-cpp/Models/ggml-base.bin",
            "Runtimes/cuda/bundle/libcudart.so.12",
        ];
        foreach (var file in downloads)
        {
            WriteFile("custom-round-trip/" + (file.StartsWith("Models/", StringComparison.Ordinal) ? file["Models/".Length..] : file));
        }

        WriteFile("custom-round-trip/PluginData/com.typewhisper.parakeet-ctc/.ctc-assets.lock", "");
        settings.Save(new AppSettings { LocalModelStoragePath = Path.Join(_tempRoot, "custom-round-trip") });
        var stayed = await service.MoveDownloadsAndUsePathAsync(Path.Join(_tempRoot, "default-round-trip", "Models"));
        service.ResetToDefault();

        Assert.True(
            File.Exists(Path.Join(
                LocalModelStoragePaths.ResolvePluginAssetDirectory(
                    settings.Current,
                    "com.typewhisper.whisper-cpp",
                    Path.Join(_tempRoot, "default-round-trip", "PluginData")),
                "Models",
                "ggml-base.bin")),
            "Reset hid the model; the files are: " + string.Join(", ", FilesIn("default-round-trip")));
        Assert.Equal(downloads, FilesIn("default-round-trip"));
        Assert.Equal(["PluginData/com.typewhisper.parakeet-ctc/.ctc-assets.lock"], FilesIn("custom-round-trip"));
        Assert.Empty(stayed);
    }

    [Fact]
    public async Task MoveDownloadsAndUsePathAsync_DefaultFolderWhileInUse_ChangesNothing()
    {
        var (service, settings) = CreateDefaultLayoutService("default-again");
        WriteFile("default-again/PluginData/com.typewhisper.whisper-cpp/Models/ggml-base.bin");

        await service.MoveDownloadsAndUsePathAsync(Path.Join(_tempRoot, "default-again", "Models"));

        Assert.Equal(["PluginData/com.typewhisper.whisper-cpp/Models/ggml-base.bin"], FilesIn("default-again"));
        Assert.Null(settings.Current.LocalModelStoragePath);
    }

    // Earlier versions saved the picked default folder as a custom one; Reset then cleared only the path.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoreDefaultLayoutAsync_BringsBackDownloadsInsideTheModelsFolder(bool afterReset)
    {
        var (service, settings) = CreateDefaultLayoutService("nested");
        WriteFile("nested/Models/translation-de-en/config.json");
        WriteFile("nested/Models/PluginData/com.typewhisper.whisper-cpp/Models/ggml-base.bin", "old");
        WriteFile("nested/Models/PluginData/com.typewhisper.whisper-cpp/Models/ggml-tiny.bin");
        WriteFile("nested/Models/Runtimes/cuda/bundle/libcudart.so.12");
        WriteFile("nested/PluginData/com.typewhisper.whisper-cpp/Models/ggml-base.bin", "downloaded again");
        settings.Save(new AppSettings
        {
            LocalModelStoragePath = afterReset ? null : Path.Join(_tempRoot, "nested", "Models"),
        });

        var stayed = await service.RestoreDefaultLayoutAsync();

        Assert.Equal(
            [
                "Models/PluginData/com.typewhisper.whisper-cpp/Models/ggml-base.bin",
                "Models/translation-de-en/config.json",
                "PluginData/com.typewhisper.whisper-cpp/Models/ggml-base.bin",
                "PluginData/com.typewhisper.whisper-cpp/Models/ggml-tiny.bin",
                "Runtimes/cuda/bundle/libcudart.so.12",
            ],
            FilesIn("nested"));
        Assert.Equal(
            "downloaded again",
            await File.ReadAllTextAsync(Path.Join(
                _tempRoot, "nested", "PluginData", "com.typewhisper.whisper-cpp", "Models", "ggml-base.bin")));
        Assert.Equal([Path.Join(_tempRoot, "nested", "Models", "PluginData", "com.typewhisper.whisper-cpp")], stayed);
        Assert.Null(settings.Current.LocalModelStoragePath);
    }

    [Fact]
    public async Task MoveDownloadsAndUsePathAsync_FileAlreadyInTarget_ReportsWhatStayed()
    {
        var (service, _) = CreateDefaultLayoutService("default-stays");
        WriteFile("default-stays/PluginData/com.typewhisper.whisper-cpp/Models/ggml-base.bin");
        WriteFile("default-stays/PluginData/com.typewhisper.parakeet-ctc/model/verified-assets.json", "with stamps");
        WriteFile("default-stays/Runtimes/cuda/bundle/libcudart.so.12");
        WriteFile("target-stays/Runtimes/cuda/bundle/libcudart.so.12");
        WriteFile("target-stays/PluginData/com.typewhisper.parakeet-ctc/model/verified-assets.json", "without");

        var stayed = await service.MoveDownloadsAndUsePathAsync(Path.Join(_tempRoot, "target-stays"));

        Assert.Equal(
            [
                Path.Join(_tempRoot, "default-stays", "PluginData", "com.typewhisper.parakeet-ctc", "model"),
                Path.Join(_tempRoot, "default-stays", "Runtimes", "cuda"),
            ],
            stayed);
        Assert.Equal(
            "without",
            await File.ReadAllTextAsync(Path.Join(
                _tempRoot, "target-stays", "PluginData", "com.typewhisper.parakeet-ctc", "model", "verified-assets.json")));
    }

    [Fact]
    public async Task MoveDownloadsAndUsePathAsync_TargetIsTheSharedCudaFolder_Throws()
    {
        var (service, _) = CreateDefaultLayoutService("default-cuda-target");
        WriteFile("default-cuda-target/Runtimes/cuda/bundle/libcudart.so.12");

        await Assert.ThrowsAsync<LocalModelStorageUnavailableException>(() =>
            service.MoveDownloadsAndUsePathAsync(Path.Join(_tempRoot, "default-cuda-target", "Runtimes", "cuda")));

        Assert.Equal(["Runtimes/cuda/bundle/libcudart.so.12"], FilesIn("default-cuda-target"));
    }

    [Fact]
    public async Task MoveDownloadsAndUsePathAsync_SourceReplacedDuringTheMove_KeepsTheNewFile()
    {
        var (service, settings) = CreateDefaultLayoutService("default-replaced");
        WriteFile("default-replaced/Runtimes/cuda/bundle/libcudart.so.12", "copied");
        // Saving the setting comes after the copy and before the cleanup.
        settings.SettingsChanged += _ =>
        {
            WriteFile("default-replaced/replacement", "newer version");
            File.Move(
                Path.Join(_tempRoot, "default-replaced", "replacement"),
                Path.Join(_tempRoot, "default-replaced", "Runtimes", "cuda", "bundle", "libcudart.so.12"),
                overwrite: true);
        };

        var stayed = await service.MoveDownloadsAndUsePathAsync(Path.Join(_tempRoot, "target-replaced"));

        Assert.Equal(["Runtimes/cuda/bundle/libcudart.so.12"], FilesIn("default-replaced"));
        Assert.Equal([Path.Join(_tempRoot, "default-replaced", "Runtimes", "cuda")], stayed);
    }

    // PluginDownloadFoldersTests fails when a plugin with downloads is missing from the service.
    [Fact]
    public async Task MoveDownloadsAndUsePathAsync_TakesTheDownloadsOfTheBundledPlugins()
    {
        var (service, _) = CreateDefaultLayoutService("default-bundled");
        string[] downloads =
        [
            "PluginData/com.typewhisper.gemma-local/Models/file.bin",
            "PluginData/com.typewhisper.gigaam/Models/file.bin",
            "PluginData/com.typewhisper.parakeet-ctc/model/file.bin",
            "PluginData/com.typewhisper.sherpa-onnx/Models/file.bin",
            "PluginData/com.typewhisper.sherpa-onnx/Runtimes/file.bin",
            "PluginData/com.typewhisper.supertonic-tts/Models/file.bin",
            "PluginData/com.typewhisper.whisper-cpp/Models/file.bin",
            "PluginData/com.typewhisper.whisper-cpp/Runtimes/file.bin",
        ];
        foreach (var file in downloads)
        {
            WriteFile("default-bundled/" + file);
        }

        await service.MoveDownloadsAndUsePathAsync(Path.Join(_tempRoot, "target-bundled"));

        Assert.Empty(FilesIn("default-bundled"));
        Assert.Equal(downloads, FilesIn("target-bundled"));
    }

    [Fact]
    public async Task MoveDownloadsAndUsePathAsync_DefaultLayout_LeavesUnknownPluginFolderAlone()
    {
        var defaultRoot = Path.Join(_tempRoot, "default-with-unknown-plugin");
        var defaultModelRoot = Path.Join(defaultRoot, "Models");
        var defaultPluginDataRoot = Path.Join(defaultRoot, "PluginData");
        var target = Path.Join(_tempRoot, "target-with-unknown-plugin");
        var unknownPluginSettings = Path.Join(
            defaultPluginDataRoot,
            "com.example.unknown",
            "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(unknownPluginSettings)!);
        await File.WriteAllTextAsync(unknownPluginSettings, "{}");

        var settings = new FakeSettingsService(new AppSettings { LocalModelStoragePath = null });
        var service = new LocalModelStorageService(
            settings,
            defaultModelStoragePath: defaultModelRoot,
            defaultPluginDataPath: defaultPluginDataRoot);

        await service.MoveDownloadsAndUsePathAsync(target);

        Assert.True(File.Exists(unknownPluginSettings));
        Assert.False(File.Exists(Path.Join(
            target,
            LocalModelStoragePaths.PluginDataFolderName,
            "com.example.unknown",
            "settings.json")));
    }

    [Fact]
    public async Task MoveDownloadsAndUsePathAsync_TargetNestedUnderPluginAssetSource_Throws()
    {
        var defaultRoot = Path.Join(_tempRoot, "default-for-nested-target");
        var defaultModelRoot = Path.Join(defaultRoot, "Models");
        var defaultPluginDataRoot = Path.Join(defaultRoot, "PluginData");
        var target = Path.Join(defaultPluginDataRoot, "nested-target");
        var settings = new FakeSettingsService(new AppSettings { LocalModelStoragePath = null });
        var service = new LocalModelStorageService(
            settings,
            defaultModelStoragePath: defaultModelRoot,
            defaultPluginDataPath: defaultPluginDataRoot);

        var ex = await Assert.ThrowsAsync<LocalModelStorageUnavailableException>(() =>
            service.MoveDownloadsAndUsePathAsync(target));

        Assert.Equal(LocalModelStorageUnavailableReason.NestedUnderCurrentFolder, ex.Reason);
        Assert.Equal(Path.GetFullPath(target), ex.Path);
        Assert.Equal(defaultPluginDataRoot, ex.CurrentPath);
        Assert.Null(settings.Current.LocalModelStoragePath);
    }

    [Fact]
    public void ResetToDefault_ClearsCustomPath()
    {
        var settings = new FakeSettingsService(new AppSettings { LocalModelStoragePath = "/data/models" });
        var service = new LocalModelStorageService(settings);

        service.ResetToDefault();

        Assert.Null(settings.Current.LocalModelStoragePath);
    }

    private (LocalModelStorageService Service, FakeSettingsService Settings) CreateDefaultLayoutService(
        string root,
        bool sameDrive = true)
    {
        var settings = new FakeSettingsService(new AppSettings { LocalModelStoragePath = null });
        return (
            new LocalModelStorageService(
                settings,
                defaultModelStoragePath: Path.Join(_tempRoot, root, "Models"),
                defaultPluginDataPath: Path.Join(_tempRoot, root, "PluginData"))
            {
                TryHardLink = (source, target) => sameDrive && AtomicFileWrite.TryHardLink(source, target),
            },
            settings);
    }

    private void WriteFile(string relativePath, string content = "content")
    {
        var path = Path.Join(_tempRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private string[] FilesIn(string folder)
    {
        var root = Path.Join(_tempRoot, folder);
        return Directory
            .EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root, file))
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        // ISettingsService.Update must read and persist under the same gate as Save.
        private readonly Lock _gate = new();

        public FakeSettingsService(AppSettings initial) => Current = initial;

        public AppSettings Current { get; private set; }

        public Exception? ThrowOnSave;

        public AppSettings Load() => Current;

        public void Save(AppSettings settings)
        {
            lock (_gate)
            {
                if (ThrowOnSave is not null)
                    throw ThrowOnSave;

                Current = settings;
                SettingsChanged?.Invoke(settings);
            }
        }

        public AppSettings Update(Func<AppSettings, AppSettings> mutate)
        {
            lock (_gate)
            {
                var updated = mutate(Current);
                Save(updated);
                return updated;
            }
        }

        public event Action<AppSettings>? SettingsChanged;
    }
}
