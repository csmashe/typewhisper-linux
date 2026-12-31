using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Plugin.OpenRouter;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.Tests;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class OpenRouterOutputLimitTests
{
    private const string ModelsJson = """
        {"data":[
          {"id":"made-up/default-thinker","reasoning":{"mandatory":false,"default_enabled":true},"top_provider":{"max_completion_tokens":100000}},
          {"id":"made-up/always-thinker","reasoning":{"mandatory":true},"top_provider":{"max_completion_tokens":null}},
          {"id":"made-up/can-think","reasoning":{"mandatory":false,"default_effort":"high"},"top_provider":{"max_completion_tokens":100000}},
          {"id":"made-up/off-by-default","reasoning":{"mandatory":false,"default_enabled":false},"top_provider":{"max_completion_tokens":100000}},
          {"id":"made-up/no-field","top_provider":{"max_completion_tokens":100000}},
          {"id":"made-up/capped-thinker","reasoning":{"mandatory":true},"top_provider":{"max_completion_tokens":8192}},
          {"id":"made-up/tiny-thinker","reasoning":{"mandatory":true},"top_provider":{"max_completion_tokens":1500}},
          {"id":"made-up/tiny-plain","top_provider":{"max_completion_tokens":1500}},
          {"id":"made-up/small-window","context_length":40000,"reasoning":{"mandatory":true},"top_provider":{"context_length":null}},
          {"id":"made-up/small-provider-window","context_length":200000,"reasoning":{"mandatory":true},"top_provider":{"context_length":40000}},
          {"id":"made-up/tiny-window","context_length":16000,"reasoning":{"mandatory":true}},
          {"id":"openrouter/free","context_length":200000,"top_provider":{"max_completion_tokens":null}}
        ]}
        """;

    private const int PlainLimit = LlmOutputTokenBudget.MinimumTokens;
    private const int ReservedLimit = PlainLimit + LlmOutputTokenBudget.ReasoningReserveTokens;
    private const string Thinker = "made-up/default-thinker";

    [Theory]
    [InlineData(Thinker, ReservedLimit)]
    [InlineData("made-up/always-thinker", ReservedLimit)]
    [InlineData("openrouter/free", ReservedLimit)]
    [InlineData("made-up/can-think", PlainLimit)]
    [InlineData("made-up/off-by-default", PlainLimit)]
    [InlineData("made-up/no-field", PlainLimit)]
    [InlineData("made-up/not-listed", PlainLimit)]
    [InlineData("made-up/capped-thinker", 8192)]
    [InlineData("made-up/tiny-thinker", 1500)]
    [InlineData("made-up/tiny-plain", 1500)]
    public async Task OutputLimit_FollowsTheModelList(string model, int expected)
    {
        foreach (var streaming in (bool[])[false, true])
        {
            var server = new StandInServer();
            using var sut = await ActivateAsync(server);

            Assert.Equal("done", await AskAsync(sut, model, streaming));

            var request = Assert.Single(server.ChatRequests);
            Assert.Equal(expected, request.GetProperty("max_tokens").GetInt32());
            Assert.False(request.TryGetProperty("reasoning", out _));
            Assert.False(request.TryGetProperty("reasoning_effort", out _));
        }
    }

    [Fact]
    public async Task OutputLimit_ForLongText_AddsTheReserveToTheScaledBudget()
    {
        var server = new StandInServer();
        using var sut = await ActivateAsync(server);
        var text = new string('a', 6000);

        await sut.ProcessAsync("system", text, Thinker, CancellationToken.None);
        await sut.ProcessAsync("system", text, "made-up/no-field", CancellationToken.None);

        Assert.Equal(
            [
                LlmOutputTokenBudget.CalculateWithReasoningReserve("system", text),
                LlmOutputTokenBudget.Calculate("system", text),
            ],
            server.Limits);
    }

    [Theory]
    [InlineData("made-up/small-window", 40_000, 'a', 24_000)]
    [InlineData("made-up/small-provider-window", 40_000, 'a', 24_000)]
    [InlineData("made-up/small-window", 40_000, '\u8a9e', 8_000)]
    [InlineData("made-up/tiny-window", 16_000, 'a', 4)]
    [InlineData("openrouter/free", 200_000, 'a', 180_000)]
    public async Task Reserve_ShrinksToLeaveRoomForThePrompt(string model, int window, char letter, int length)
    {
        var server = new StandInServer();
        using var sut = await ActivateAsync(server);
        var text = new string(letter, length);

        await sut.ProcessAsync("system", text, model, CancellationToken.None);

        // No tokenizer makes more tokens than there are UTF-8 bytes.
        var room = window - Encoding.UTF8.GetByteCount("system" + text);
        Assert.InRange(Assert.Single(server.Limits), LlmOutputTokenBudget.Calculate("system", text) + 1, room - 1);
    }

    [Fact]
    public async Task Reserve_IsDroppedWhenThePromptFillsTheWindow()
    {
        var server = new StandInServer();
        using var sut = await ActivateAsync(server);

        await sut.ProcessAsync("system", new string('a', 60_000), "made-up/small-window", CancellationToken.None);

        Assert.Equal([LlmOutputTokenBudget.MaximumTokens], server.Limits);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "openrouter_credits")]
    [InlineData(true, "openrouter_in_flight_budget")]
    [InlineData(false, "openrouter_key_limit")]
    [InlineData(true, "openrouter_key_limit")]
    public async Task CreditRefusal_IsSentOnceMoreWithThePlainLimit(bool streaming, string? limitSource)
    {
        var server = new StandInServer
        {
            Answer = request => LimitOf(request) > PlainLimit
                ? Refusal("too expensive", limitSource)
                : StandInServer.Reply(request, "done"),
        };
        using var sut = await ActivateAsync(server);

        Assert.Equal("done", await AskAsync(sut, Thinker, streaming));

        Assert.Equal([ReservedLimit, PlainLimit], server.Limits);
        Assert.Equal(["key-a", "key-a"], server.ChatKeys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retry_KeepsTheKeyAndTemperatureOfTheFirstRequest(bool streaming)
    {
        OpenRouterPlugin? plugin = null;
        var server = new StandInServer
        {
            Answer = request =>
            {
                if (LimitOf(request) == PlainLimit)
                    return StandInServer.Reply(request, "done");
                // ReSharper disable AccessToModifiedClosure -- set before the first chat request.
                plugin!.SetApiKeyAsync("key-b").GetAwaiter().GetResult();
                plugin.SetTemperatureMode("custom");
                // ReSharper restore AccessToModifiedClosure
                return Refusal("too expensive", "openrouter_credits");
            },
        };
        using var sut = await ActivateAsync(server);
        plugin = sut;

        Assert.Equal("done", await AskAsync(sut, Thinker, streaming));

        Assert.Equal(["key-a", "key-a"], server.ChatKeys);
        Assert.All(server.ChatRequests, request => Assert.False(request.TryGetProperty("temperature", out _)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecondCreditRefusal_IsReported(bool streaming)
    {
        var server = new StandInServer { Answer = request => Refusal($"refused {LimitOf(request)}", "openrouter_credits") };
        using var sut = await ActivateAsync(server);

        var ex = await Assert.ThrowsAsync<PluginRequestException>(() => AskAsync(sut, Thinker, streaming));

        Assert.Equal(402, ex.HttpStatusCode);
        Assert.Contains($"refused {PlainLimit}", ex.Message);
        Assert.Equal([ReservedLimit, PlainLimit], server.Limits);
    }

    [Theory]
    [InlineData(false, "made-up/no-field", 402, "openrouter_credits")]
    [InlineData(true, "made-up/tiny-thinker", 402, "openrouter_credits")]
    [InlineData(false, Thinker, 403, "openrouter_key_limit")]
    [InlineData(true, Thinker, 403, "openrouter_key_limit")]
    [InlineData(true, Thinker, 500, null)]
    public async Task Refusal_ThatASmallerLimitCannotHelp_IsNotRetried(
        bool streaming, string model, int status, string? limitSource)
    {
        var server = new StandInServer { Answer = _ => Refusal("refused", limitSource, (HttpStatusCode)status) };
        using var sut = await ActivateAsync(server);

        var ex = await Assert.ThrowsAsync<PluginRequestException>(() => AskAsync(sut, model, streaming));

        Assert.Equal(status, ex.HttpStatusCode);
        Assert.Contains("refused", ex.Message);
        Assert.Single(server.ChatRequests);
    }

    [Fact]
    public async Task CreditError_AfterTextArrived_IsNotRetried()
    {
        var server = new StandInServer
        {
            Answer = _ => StandInServer.Sse(
                """{"choices":[{"delta":{"content":"Hel"}}]}""",
                """{"error":{"code":402,"message":"out of credit"},"choices":[{"delta":{"content":""},"finish_reason":"error"}]}"""),
        };
        using var sut = await ActivateAsync(server);
        var received = new List<string>();

        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(async () =>
        {
            await foreach (var delta in sut.ProcessStreamingAsync("system", "user", Thinker, CancellationToken.None))
                received.Add(delta);
        });

        Assert.Contains("out of credit", ex.Message);
        Assert.Equal(["Hel"], received);
        Assert.Single(server.ChatRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_DuringARefusal_SendsNothingMore(bool streaming)
    {
        using var cts = new CancellationTokenSource();
        var server = new StandInServer
        {
            Answer = _ =>
            {
                // ReSharper disable once AccessToDisposedClosure -- the request ends before the source is disposed.
                cts.Cancel();
                return Refusal("too expensive", "openrouter_credits");
            },
        };
        using var sut = await ActivateAsync(server);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AskAsync(sut, Thinker, streaming, cts.Token));

        Assert.Single(server.ChatRequests);
    }

    [Fact]
    public async Task ListSavedByAnOlderVersion_LoadsAndGetsTheReserveAfterTheNextRefresh()
    {
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        host.SetSetting("fetchedModels", JsonDocument.Parse($$"""
            [{"Id":"{{Thinker}}","Name":"Thinker","PromptPrice":"0.1","CompletionPrice":"0.2"}]
            """).RootElement);
        var server = new StandInServer();
        using var sut = new OpenRouterPlugin(new HttpClient(server));
        await sut.ActivateAsync(host);

        Assert.Equal(["openrouter/free", Thinker], sut.SupportedModels.Select(model => model.Id));
        Assert.Equal("0.2", sut.FetchedModels[1].CompletionPrice);
        await AskAsync(sut, Thinker, streaming: false);
        await sut.RefreshModelCatalogAsync();
        await AskAsync(sut, Thinker, streaming: false);

        Assert.Equal([PlainLimit, ReservedLimit], server.Limits);
    }

    [Fact]
    public async Task ModelLimits_SurviveSavingAndLoadingTheList()
    {
        var host = new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } };
        using (var first = new OpenRouterPlugin(new HttpClient(new StandInServer())))
        {
            await first.ActivateAsync(host);
            await first.RefreshModelCatalogAsync();
        }

        var server = new StandInServer();
        using var second = new OpenRouterPlugin(new HttpClient(server));
        await second.ActivateAsync(host);
        await AskAsync(second, Thinker, streaming: false);
        await AskAsync(second, "made-up/capped-thinker", streaming: false);
        await AskAsync(second, "made-up/tiny-window", streaming: false);

        var limits = server.Limits.ToList();
        Assert.Equal([ReservedLimit, 8192], limits[..2]);
        Assert.InRange(limits[2], PlainLimit + 1, 16_000);
    }

    [Fact]
    public async Task Cleanup_SucceedsWhenThinkingUsesMostOfTheLimit()
    {
        const string cleaned = "The cleaned text.";
        // 80 % of the limit goes to thinking and the answer needs 1,000 tokens.
        var server = new StandInServer
        {
            Answer = request => LimitOf(request) / 5 >= 1000
                ? StandInServer.Reply(request, cleaned)
                : StandInServer.Reply(request, "The clea", "length"),
        };
        using var sut = await ActivateAsync(server);
        var settings = new Mock<ISettingsService>();
        settings.SetupGet(service => service.Current).Returns(new AppSettings
        {
            DefaultLlmProvider = $"plugin:{sut.PluginId}:{Thinker}",
        });
        var profiles = new Mock<IProfileService>();
        profiles.SetupGet(service => service.Profiles).Returns([]);
        using var manager = new PluginManager(
            new PluginLoader(TestPaths.NewTempPath("TypeWhisper.OpenRouterOutputLimitTests")),
            new PluginEventBus(), Mock.Of<IActiveWindowService>(), profiles.Object, settings.Object, []);
        typeof(PluginManager).GetField("_llmProviders", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, new List<ILlmProviderRole> { sut });
        var cleanup = new LlmCleanupService(
            new CleanupService(), new PromptProcessingService(manager, settings.Object, new MemoryService(manager)));
        var fellBack = false;

        var result = await cleanup.CleanAsync(
            "uh the text", CleanupLevel.Medium, fellBackToLight: () => fellBack = true);

        Assert.Equal(cleaned, result);
        Assert.False(fellBack);
    }

    private static async Task<OpenRouterPlugin> ActivateAsync(StandInServer server)
    {
        var sut = new OpenRouterPlugin(new HttpClient(server));
        await sut.ActivateAsync(new RefreshTestHost { Secrets = { ["api-key"] = "key-a" } });
        await sut.RefreshModelCatalogAsync();
        return sut;
    }

    private static async Task<string> AskAsync(
        OpenRouterPlugin sut, string model, bool streaming, CancellationToken ct = default)
    {
        if (!streaming)
            return await sut.ProcessAsync("system", "user", model, ct);

        var text = new StringBuilder();
        await foreach (var delta in sut.ProcessStreamingAsync("system", "user", model, ct))
            text.Append(delta);
        return text.ToString();
    }

    private static int LimitOf(JsonElement request) => request.GetProperty("max_tokens").GetInt32();

    private static HttpResponseMessage Refusal(
        string message, string? limitSource, HttpStatusCode status = HttpStatusCode.PaymentRequired) =>
        ProviderListHandler.Json(
            JsonSerializer.Serialize(new
            {
                error = new
                {
                    code = (int)status,
                    message,
                    metadata = limitSource is null ? null : new { limit_source = limitSource },
                },
            }),
            status);

    /// <summary>Serves the made-up model list and answers chat requests.</summary>
    private sealed class StandInServer : HttpMessageHandler
    {
        public Func<JsonElement, HttpResponseMessage> Answer { get; init; } = request => Reply(request, "done");
        public List<JsonElement> ChatRequests { get; } = [];
        public List<string?> ChatKeys { get; } = [];
        public IEnumerable<int> Limits => ChatRequests.Select(LimitOf);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
                return ProviderListHandler.Json(ModelsJson);

            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var chatRequest = body.RootElement.Clone();
            ChatRequests.Add(chatRequest);
            ChatKeys.Add(ProviderListHandler.KeyOf(request));
            return Answer(chatRequest);
        }

        public static HttpResponseMessage Reply(JsonElement request, string text, string finishReason = "stop") =>
            request.TryGetProperty("stream", out _)
                ? Sse(
                    JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } }),
                    JsonSerializer.Serialize(new { choices = new[] { new { delta = new { }, finish_reason = finishReason } } }),
                    "[DONE]")
                : ProviderListHandler.Json(JsonSerializer.Serialize(
                    new { choices = new[] { new { message = new { content = text }, finish_reason = finishReason } } }));

        public static HttpResponseMessage Sse(params string[] events) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    string.Concat(events.Select(data => $"data: {data}\n\n")), Encoding.UTF8, "text/event-stream"),
            };
    }
}
