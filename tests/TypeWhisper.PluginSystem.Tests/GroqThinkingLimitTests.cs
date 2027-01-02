using System.Net;
using System.Text;
using System.Text.Json;
using TypeWhisper.Plugin.Groq;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>
///     GPT-OSS thinks inside the output limit, and free Groq accounts have 8,000 tokens per minute for the
///     prompt and the whole limit together.
/// </summary>
public sealed class GroqThinkingLimitTests
{
    // Letters in the prompt, or Chinese characters, and the limit sent for them.
    [Theory]
    [InlineData(0, 0, 4096)]
    [InlineData(4096, 0, 4096)]
    [InlineData(4100, 0, 5376)]
    [InlineData(8000, 0, 4833)]
    [InlineData(8192, 0, 4769)]
    [InlineData(10200, 0, 4100)]
    [InlineData(10212, 0, 4096)]
    [InlineData(10215, 0, 4096)]
    [InlineData(40000, 0, 4096)]
    [InlineData(0, 1000, 4096)]
    [InlineData(0, 3404, 4096)]
    [InlineData(0, 4000, 3500)]
    [InlineData(0, 6000, 3584)]
    [InlineData(400, 3900, 3466)]
    public async Task GptOss_GetsRoomToThinkWithinTheFreeAccountsMinute(int letters, int chinese, int expected)
    {
        foreach (var model in (string[])["openai/gpt-oss-120b", "openai/gpt-oss-20b", ""])
        foreach (var streamed in (bool[])[false, true])
        {
            var body = await SentBodyAsync(model, new string('字', chinese), new string('a', letters), streamed);

            Assert.Equal(expected, body.GetProperty("max_completion_tokens").GetInt32());
            Assert.Equal("low", body.GetProperty("reasoning_effort").GetString());
            Assert.False(body.TryGetProperty("max_tokens", out _));
        }
    }

    [Fact]
    public async Task GptOss_ReserveNeverExceedsTheRequestBudget()
    {
        for (var tokens = 0; tokens <= 8000; tokens += 250)
        {
            foreach (var (text, plain) in new[]
            {
                (new string('a', tokens * 3), PlainLimit(tokens * 3)),
                (new string('я', tokens * 2), PlainLimit(tokens * 2)), (new string('か', tokens), PlainLimit(tokens)),
                (new string('한', tokens), PlainLimit(tokens)),
            })
            {
                var limit = (await SentBodyAsync("openai/gpt-oss-120b", "", text, streamed: false))
                    .GetProperty("max_completion_tokens").GetInt32();

                Assert.True(limit >= plain, $"{tokens}: {limit}");
                Assert.True(limit == plain || tokens + limit <= 7500, $"{tokens}: {limit}");
            }
        }
    }

    [Theory]
    [InlineData("qwen/qwen3.8-27b", true)]
    [InlineData("llama-3.1-8b-instant", false)]
    [InlineData("openai/gpt-oss-safeguard-20b", false)]
    [InlineData("openai/gpt-oss-120b-preview", false)]
    public async Task OtherModels_AreSentAsBefore(string model, bool hidesReasoning)
    {
        foreach (var letters in (int[])[0, 4100, 40000])
        foreach (var streamed in (bool[])[false, true])
        {
            var body = await SentBodyAsync(model, "", new string('a', letters), streamed);

            Assert.Equal(PlainLimit(letters), body.GetProperty("max_tokens").GetInt32());
            Assert.False(body.TryGetProperty("max_completion_tokens", out _));
            Assert.False(body.TryGetProperty("reasoning_effort", out _));
            Assert.Equal(hidesReasoning, body.TryGetProperty("reasoning_format", out _));
            Assert.Equal(0.1, body.GetProperty("temperature").GetDouble());
        }
    }

    // The limit before this change, written out so a change to the shared budget shows here.
    private static int PlainLimit(int characters)
    {
        var tokens = (characters + 3) / 4;
        return tokens <= 1024 ? 2048 : Math.Min((tokens + 2048 + 255) / 256 * 256, 4096);
    }

    private static async Task<JsonElement> SentBodyAsync(string model, string systemPrompt, string userText, bool streamed)
    {
        var handler = new Handler();
        using var plugin = new GroqPlugin(new HttpClient(handler));
        var host = new RefreshTestHost();
        host.Secrets["api-key"] = "made-up-key";
        await plugin.ActivateAsync(host);

        if (streamed)
        {
            await foreach (var _ in plugin.ProcessStreamingAsync(systemPrompt, userText, model, CancellationToken.None))
            {
                // Drain the stream so the request is sent.
            }
        }
        else
        {
            await plugin.ProcessAsync(systemPrompt, userText, model, CancellationToken.None);
        }

        return JsonDocument.Parse(handler.Body!).RootElement;
    }

    private sealed class Handler : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = Body.Contains("\"stream\":true", StringComparison.Ordinal)
                    ? new StringContent(
                        "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n",
                        Encoding.UTF8, "text/event-stream")
                    : new StringContent("""{"choices":[{"message":{"content":"ok"},"finish_reason":"stop"}]}"""),
            };
        }
    }
}
