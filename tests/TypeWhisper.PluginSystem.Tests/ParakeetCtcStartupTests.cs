using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Plugin.ParakeetCtc;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Tests;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class ParakeetCtcStartupTests : IDisposable
{
    private const string CtcId = "com.typewhisper.parakeet-ctc";
    private const string OtherId = "com.test.after-ctc";
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    private readonly string _root = TestPaths.CreateTempDirectory("TypeWhisper.CtcStartup");
    private readonly byte[] _archive = ParakeetCtcModelAssetsTests.ValidArchive();
    private readonly TaskCompletionSource _requested = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource<bool> _serverAnswers = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly Mock<IErrorLogService> _errorLog = new();
    private readonly PluginManager _manager;
    private AppSettings _settings = new()
    {
        PluginEnabledState = new Dictionary<string, bool> { [CtcId] = true, [OtherId] = true },
    };

    public ParakeetCtcStartupTests()
    {
        var settings = new Mock<ISettingsService>();
        settings.Setup(s => s.Current).Returns(() => _settings);
        settings
            .Setup(s => s.Update(It.IsAny<Func<AppSettings, AppSettings>>()))
            .Returns<Func<AppSettings, AppSettings>>(mutate => _settings = mutate(_settings));
        var ctc = new ParakeetCtcPlugin(
            new HttpClient(new ParakeetCtcModelAssetsTests.Handler(AnswerAsync)),
            assetsFactory: http => ParakeetCtcModelAssetsTests.Create(http, _archive)
        );
        var other = new Mock<ITypeWhisperPlugin>();
        other.Setup(p => p.PluginId).Returns(OtherId);
        other.Setup(p => p.ActivateAsync(It.IsAny<IPluginHostServices>())).Returns(Task.CompletedTask);
        other.Setup(p => p.DeactivateAsync()).Returns(Task.CompletedTask);
        _manager = new PluginManager(
            new PluginLoader(_root),
            new PluginEventBus(),
            new Mock<IActiveWindowService>().Object,
            new Mock<IProfileService>().Object,
            settings.Object,
            [],
            errorLog: _errorLog.Object
        )
        {
            DiscoverPlugins = () => [Loaded(CtcId, ctc), Loaded(OtherId, other.Object)],
        };
    }

    private string Assets => Path.Join(_root, CtcId);

    // Silent until the test decides whether the server serves the model or refuses it.
    private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, CancellationToken ct)
    {
        _requested.TrySetResult();
        if (!await _serverAnswers.Task.WaitAsync(ct))
            return ParakeetCtcModelAssetsTests.Response([9]);
        return ParakeetCtcModelAssetsTests.Response(
            request.RequestUri!.AbsolutePath == "/model"
                ? _archive
                : """{"model":{"type":"BPE","vocab":{"a":0},"merges":[]}}"""u8.ToArray()
        );
    }

    [Fact]
    public async Task OtherPluginsStartWhileTheModelDownloadsAndBoostingFollowsByItself()
    {
        await _manager.InitializeAsync().WaitAsync(s_timeout);

        Assert.True(_manager.IsEnabled(OtherId));
        Assert.True(_manager.IsEnabled(CtcId));
        Assert.False(_manager.VocabularyRescorer!.IsReady);

        var announced = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _manager.PluginStateChanged += (_, _) =>
            announced.TrySetResult(_manager.VocabularyRescorer!.IsReady);
        _serverAnswers.SetResult(true);

        Assert.True(await announced.Task.WaitAsync(s_timeout));
        Assert.True(File.Exists(Path.Join(Assets, "model", "model.int8.onnx")));
        _errorLog.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task FailedStartupDownloadIsReportedAndLeavesThePluginOn()
    {
        var reported = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _errorLog
            .Setup(log => log.AddEntry(It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string>((message, _) => reported.TrySetResult(message));
        await _manager.InitializeAsync().WaitAsync(s_timeout);

        _serverAnswers.SetResult(false);

        Assert.Contains("checksum mismatch", await reported.Task.WaitAsync(s_timeout));
        Assert.True(_manager.IsEnabled(CtcId));
        Assert.True(_settings.PluginEnabledState[CtcId]);
        _errorLog.Verify(log => log.AddEntry(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisablingOrQuittingStopsTheStartupDownloadAndRemovesItsFiles(bool quit)
    {
        await _manager.InitializeAsync().WaitAsync(s_timeout);
        await _requested.Task.WaitAsync(s_timeout);
        Assert.NotEmpty(Directory.GetDirectories(Assets, ".ctc-staging-*"));

        var stop = quit ? Task.Run(_manager.Dispose) : _manager.DisablePluginAsync(CtcId);
        await stop.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(_manager.IsEnabled(CtcId));
        Assert.Empty(Directory.GetDirectories(Assets));
        // Quitting is not switching off: the next start tries again.
        Assert.Equal(quit, _settings.PluginEnabledState[CtcId]);
        _errorLog.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SwitchingOnByHandIsSavedOnlyOnceTheModelIsThere()
    {
        _settings = _settings with
        {
            PluginEnabledState = new Dictionary<string, bool> { [CtcId] = false, [OtherId] = true },
        };
        await _manager.InitializeAsync().WaitAsync(s_timeout);

        var enable = _manager.EnablePluginAsync(CtcId);
        await _requested.Task.WaitAsync(s_timeout);
        Assert.False(enable.IsCompleted);
        Assert.False(_settings.PluginEnabledState[CtcId]);

        _serverAnswers.SetResult(true);
        await enable.WaitAsync(s_timeout);
        Assert.True(_settings.PluginEnabledState[CtcId]);
        Assert.True(_manager.VocabularyRescorer!.IsReady);
    }

    private static LoadedPlugin Loaded(string id, ITypeWhisperPlugin plugin)
    {
        var assembly = typeof(ParakeetCtcStartupTests).Assembly.Location;
        var manifest = new PluginManifest
        {
            Id = id,
            Name = id,
            Version = "1.0.0",
            AssemblyName = "fake.dll",
            PluginClass = "Fake",
        };
        return new LoadedPlugin(
            manifest,
            plugin,
            new PluginAssemblyLoadContext(assembly),
            Path.GetDirectoryName(assembly)!,
            PluginLoader.ResolveMetadata(manifest)
        );
    }

    public void Dispose()
    {
        _manager.Dispose();
        TestPaths.DeleteDirectory(_root);
    }
}
