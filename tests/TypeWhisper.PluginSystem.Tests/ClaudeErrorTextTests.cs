using System.Net;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Plugin.Claude;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>The shipped error texts inside the sentence the plugin's validation shows.</summary>
public sealed class ClaudeErrorTextTests
{
    private const string Overloaded = """{"type":"error","error":{"type":"overloaded_error","message":"x"}}""";

    [Fact]
    public async Task ValidationReadsAsWholeSentences() =>
        Assert.Equal(
            "Could not load Claude models: Claude is overloaded right now. Try again in a few minutes. "
            + "The saved model list is unchanged.",
            await ValidateAsync("en"));

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ja")]
    [InlineData("ru")]
    [InlineData("zh")]
    public async Task EveryErrorTextEndsWithExactlyOneFullStop(string language)
    {
        var texts = Localization(language);
        foreach (var name in new[]
        {
            "NoCredit", "SpendLimit", "MonthlyCap", "Billing", "Permission", "TooLong", "RateLimit", "Server",
            "Overloaded", "Refused",
        })
        {
            var text = texts.GetString($"Errors.{name}");
            Assert.Matches("[^.。][.。]$", text);
        }

        Assert.DoesNotMatch(@"[.。]\s*[.。]", await ValidateAsync(language));
    }

    private static async Task<string> ValidateAsync(string language)
    {
        using var client = new HttpClient(new Handler());
        using var plugin = new ClaudePlugin(client);
        plugin.SetLocalization(Localization(language));
        await plugin.SetApiKeyAsync("sk-ant-test");
        return (await plugin.ValidateAsync())!.Message;
    }

    private static PluginLocalization Localization(string language) =>
        new(Path.Join(PluginCatalogTestData.PluginsDirectory, "TypeWhisper.Plugin.Claude"), language);

    private sealed class Handler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage((HttpStatusCode)529) { Content = new StringContent(Overloaded) });
    }
}
