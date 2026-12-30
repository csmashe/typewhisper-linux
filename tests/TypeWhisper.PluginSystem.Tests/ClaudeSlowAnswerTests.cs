using System.IO.Pipelines;
using System.Net;
using System.Reflection;
using System.Text;
using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Plugin.Claude;
using TypeWhisper.PluginSDK;
using TypeWhisper.Tests;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>Claude behind the app's own cleanup, translation and prompts, which ask for the whole answer.</summary>
public sealed class ClaudeSlowAnswerTests
{
    private const string Answer =
        "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"The answer.\"}}\n\n"
        + "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"}}\n\n"
        + "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";
    private const string Overloaded =
        "event: error\ndata: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}\n\n";

    [Theory]
    [InlineData("cleanup")]
    [InlineData("translation")]
    [InlineData("prompt")]
    public async Task AnswerThatTakesLongerThanTheClientTimeout_Arrives(string caller)
    {
        var timeout = TimeSpan.FromSeconds(2);
        var service = new Service(_ =>
        {
            var body = new Pipe();
            Task.Run(() => FinishLaterAsync(body.Writer));
            return body.Reader.AsStream();
        });

        Assert.Equal("The answer.", await AskAsync(caller, service, timeout));
        Assert.Equal(1, service.Requests);
        return;

        async Task FinishLaterAsync(PipeWriter writer)
        {
            await Task.Delay(timeout * 1.5);
            await writer.WriteAsync(Encoding.UTF8.GetBytes(Answer));
            await writer.CompleteAsync();
        }
    }

    [Theory]
    [InlineData("cleanup")]
    [InlineData("translation")]
    [InlineData("prompt")]
    public async Task OverloadedErrorInsideTheStream_IsRepeated(string caller)
    {
        var service = new Service(request =>
            new MemoryStream(Encoding.UTF8.GetBytes(request == 1 ? Overloaded : Answer)));

        Assert.Equal("The answer.", await AskAsync(caller, service, TimeSpan.FromSeconds(30)));
        Assert.Equal(2, service.Requests);
    }

    private static async Task<string> AskAsync(string caller, Service service, TimeSpan timeout)
    {
        using var client = new HttpClient(service);
        client.Timeout = timeout;
        using var plugin = new ClaudePlugin(client);
        await plugin.SetApiKeyAsync("key");

        var directory = TestPaths.CreateTempDirectory("TypeWhisper.ClaudeSlowAnswer");
        try
        {
            var settings = new Mock<ISettingsService>();
            settings.SetupGet(s => s.Current).Returns(new AppSettings());
            var profiles = new Mock<IProfileService>();
            profiles.SetupGet(s => s.Profiles).Returns([]);
            using var manager = new PluginManager(
                new PluginLoader(Path.Join(directory, "PluginData")), new PluginEventBus(),
                Mock.Of<IActiveWindowService>(), profiles.Object, settings.Object, []);
            typeof(PluginManager).GetField("_llmProviders", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(manager, new List<ILlmProviderRole> { plugin });
            var prompts = new PromptProcessingService(manager, settings.Object, new MemoryService(manager));

            switch (caller)
            {
                case "cleanup":
                    return await new LlmCleanupService(new CleanupService(), prompts)
                        .CleanAsync("um hello there", CleanupLevel.Medium);
                case "translation":
                    using (var translation = new TranslationService(manager))
                        return await translation.TranslateAsync("Hello", "en", "de");
                default:
                    return await prompts.ProcessAsync(
                        new PromptAction { Id = "prompt", Name = "Prompt", SystemPrompt = "Rewrite the input." },
                        "hello");
            }
        }
        finally
        {
            TestPaths.DeleteDirectory(directory);
        }
    }

    // The headers arrive at once; the body is whatever the test returns for each request.
    private sealed class Service(Func<int, Stream> body) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body(++Requests)) });
    }
}
