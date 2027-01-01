using System.Net;
using System.Net.Sockets;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Plugin.AssemblyAi;
using TypeWhisper.Plugin.Cohere;
using TypeWhisper.Plugin.Deepgram;
using TypeWhisper.Plugin.Gemini;
using TypeWhisper.Plugin.Groq;
using TypeWhisper.Plugin.OpenAi;
using TypeWhisper.Plugin.OpenRouter;
using TypeWhisper.Plugin.SmallestAi;
using TypeWhisper.Plugin.Xai;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class ApiKeyValidationTests
{
    public static TheoryData<string> Providers => new(
        "AssemblyAi", "Cohere", "Deepgram", "Gemini", "Groq", "OpenAi", "OpenRouter", "SmallestAi", "Xai");

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task TransportFailureIsNotARejection(string provider)
    {
        foreach (var failure in new Exception[]
        {
            new HttpRequestException("synthetic connection failure"), new TaskCanceledException("timeout"),
            new OperationCanceledException("private deadline"), new IOException("connection dropped"),
            new TimeoutException(), new SocketException((int)SocketError.ConnectionRefused),
        })
        {
            var result = await Probe(provider, _ => throw failure);
            Assert.False(result.IsSuccess);
            Assert.Equal("Settings.ApiKeyUnavailable", result.Message);
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task NonAuthenticationResponsesNeverBlameTheKey(string provider)
    {
        foreach (var status in new[] { 429, 500, 503, 408, 404, 402 })
        {
            var result = await Probe(provider, _ => Response(status));
            Assert.False(result.IsSuccess);
            Assert.Equal("Settings.ApiKeyUnavailable", result.Message);
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task RejectedCredentialsRemainDistinct(string provider)
    {
        foreach (var status in new[] { 401, 403 })
        {
            var result = await Probe(provider, _ => Response(status));
            Assert.False(result.IsSuccess);
            Assert.Equal((status, provider) switch
            {
                (403, "Xai") => "Settings.ApiKeyForbidden",
                // Gemini gives a reason when it rejects the key itself.
                (403, "Gemini") => "Settings.ApiKeyUnavailable",
                // Any Smallest AI key may ask for its user, so only 401 is about the key.
                (403, "SmallestAi") => "Settings.ApiKeyUnavailable",
                _ => "Settings.ApiKeyInvalid",
            }, result.Message);
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task UnfinishedRejectionIsJudgedByItsStatus(string provider)
    {
        // The client waits 100 seconds, so only an unread body lets this finish in time.
        var result = await Probe(provider, _ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StreamContent(new System.IO.Pipelines.Pipe().Reader.AsStream()),
        }).WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal("Settings.ApiKeyInvalid", result.Message);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task ConflictRejectsTheKeyOnlyForAssemblyAi(string provider)
    {
        var result = await Probe(provider, _ => Response(409));
        Assert.False(result.IsSuccess);
        Assert.Equal(provider == "AssemblyAi" ? "Settings.ApiKeyInvalid" : "Settings.ApiKeyUnavailable", result.Message);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task CancellationRequestedByCallerPropagates(string provider)
    {
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Probe(provider, CancelRequest, cancellation.Token));
        return;

        HttpResponseMessage CancelRequest(CancellationToken token)
        {
            cancellation.Cancel();
            throw new OperationCanceledException(token);
        }
    }

    [Theory]
    [InlineData(400)]
    [InlineData(415)]
    [InlineData(422)]
    public async Task SmallestAiDoesNotTakeABadRequestForAValidKey(int status)
    {
        var result = await Probe("SmallestAi", _ => Response(status));
        Assert.Equal("Settings.ApiKeyUnavailable", result.Message);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task EmptyKeysSkipTheProbeAndSuccessfulChecksStillSucceed(string provider)
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        using var client = new HttpClient(handler);
        using var plugin = Create(provider, client);
        var settings = Assert.IsType<IPluginSettingsProvider>(plugin, exactMatch: false);
        Assert.Equal("Settings.EnterApiKey", (await settings.ValidateAsync())?.Message);
        Assert.Equal(0, handler.Calls);
        await settings.SetSettingValueAsync(KeyField(provider), "synthetic-check");
        Assert.True((await settings.ValidateAsync())?.IsSuccess);
        Assert.True(handler.Calls > 0);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task CouldNotVerifyIsLocalizedAndDoesNotEchoPrivateData(string provider)
    {
        var directory = Path.Join(PluginCatalogTestData.PluginsDirectory, "TypeWhisper.Plugin." + provider);
        var languages = new HashSet<string>(StringComparer.Ordinal);
        using var client = new HttpClient(new Handler(_ => Response(503)));
        using var plugin = Create(provider, client);
        var settings = Assert.IsType<IPluginSettingsProvider>(plugin, exactMatch: false);
        await settings.SetSettingValueAsync(KeyField(provider), "synthetic-check");
        foreach (var locale in new[] { "en", "de", "es", "ja", "ru", "zh" })
        {
            var catalog = new PluginLocalization(directory, locale);
            Assert.IsType<IPluginLocalizationAware>(plugin, exactMatch: false).SetLocalization(catalog);
            var result = await settings.ValidateAsync();
            Assert.NotNull(result);
            Assert.False(result.IsSuccess);
            Assert.Equal(catalog.GetString("Settings.ApiKeyUnavailable"), result.Message);
            Assert.DoesNotContain("synthetic-check", result.Message);
            Assert.DoesNotContain("do not echo", result.Message);
            Assert.True(languages.Add(result.Message), $"Missing translation for {provider} in {locale}");
        }
    }

    private static string KeyField(string provider) => provider == "Cohere" ? "apiKey" : "api-key";

    private static async Task<PluginSettingsValidationResult> Probe(
        string provider, Func<CancellationToken, HttpResponseMessage> respond, CancellationToken ct = default)
    {
        var handler = new Handler(respond);
        using var client = new HttpClient(handler);
        using var plugin = Create(provider, client);
        var settings = Assert.IsType<IPluginSettingsProvider>(plugin, exactMatch: false);
        var field = KeyField(provider);
        await settings.SetSettingValueAsync(field, "synthetic-check", ct);

        var result = await settings.ValidateAsync(ct);
        Assert.NotNull(result);
        Assert.Equal(1, handler.Calls);
        Assert.Equal("synthetic-check", await settings.GetSettingValueAsync(field, ct));
        return result;
    }

    private static ITypeWhisperPlugin Create(string provider, HttpClient client) => provider switch
    {
        "AssemblyAi" => new AssemblyAiPlugin(client),
        "Cohere" => new CoherePlugin(client),
        "Deepgram" => new DeepgramPlugin(client),
        "Gemini" => new GeminiPlugin(client),
        "Groq" => new GroqPlugin(client),
        "OpenAi" => new OpenAiPlugin(client),
        "OpenRouter" => new OpenRouterPlugin(client),
        "SmallestAi" => new SmallestAiPlugin(client),
        "Xai" => new XaiPlugin(client),
        _ => throw new ArgumentOutOfRangeException(nameof(provider)),
    };

    private static HttpResponseMessage Response(int status) =>
        new((HttpStatusCode)status) { Content = new StringContent("do not echo provider output") };

    private sealed class Handler(Func<CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond(cancellationToken));
        }
    }
}
