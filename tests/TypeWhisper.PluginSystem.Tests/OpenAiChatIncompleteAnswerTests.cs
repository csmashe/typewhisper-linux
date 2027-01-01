using System.Net;
using System.Text;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>A successful HTTP response whose answer was cut off, refused or replaced by an error.</summary>
public sealed class OpenAiChatIncompleteAnswerTests
{
    private const string ApiKey = "sk-secret-key";

    private static readonly string[] s_errorShapes =
    [
        """{"error":ERROR}""",
        """{"error":ERROR,"choices":[]}""",
        """{"error":ERROR,"choices":[CHOICE]}""",
        """{"choices":[{"error":ERROR,CHOICE_BODY}]}""",
        """{"x_groq":{"error":ERROR},"choices":[CHOICE]}""",
    ];

    public static TheoryData<bool, string, string> ErrorAnswers()
    {
        var data = new TheoryData<bool, string, string>();
        foreach (var streaming in new[] { false, true })
            foreach (var shape in s_errorShapes)
                foreach (var text in shape.Contains("CHOICE") ? new[] { "", "partial" } : [""])
                    data.Add(streaming, shape, text);
        return data;
    }

    [Theory]
    [MemberData(nameof(ErrorAnswers))]
    public async Task ErrorObject_FailsWithTheProvidersMessageAndKind(bool streaming, string shape, string text)
    {
        var body = Choice(streaming, text, "\"error\"");
        var payload = shape
            .Replace("CHOICE_BODY", body[1..^1])
            .Replace("CHOICE", body)
            .Replace("ERROR", """{"code":502,"message":"Provider disconnected","metadata":"raw-detail"}""");

        var failure = await AssertFailsAsync(streaming, payload);

        Assert.Equal("Provider disconnected", failure.Message);
        Assert.Equal(PluginRequestFailureKind.ServerError, failure.FailureKind);
        Assert.Equal(502, failure.HttpStatusCode);
        Assert.True(failure.IsTransient);
    }

    [Theory]
    [InlineData("400", PluginRequestFailureKind.InvalidRequest, 400, false)]
    [InlineData("401", PluginRequestFailureKind.Authentication, 401, false)]
    [InlineData("402", PluginRequestFailureKind.InvalidRequest, 402, false)]
    [InlineData("403", PluginRequestFailureKind.Permission, 403, false)]
    [InlineData("408", PluginRequestFailureKind.Timeout, 408, true)]
    [InlineData("413", PluginRequestFailureKind.RequestTooLarge, 413, false)]
    [InlineData("429", PluginRequestFailureKind.RateLimit, 429, true)]
    [InlineData("503", PluginRequestFailureKind.ServerError, 503, true)]
    [InlineData("\"502\"", PluginRequestFailureKind.ServerError, 502, true)]
    [InlineData("\"server_error\"", PluginRequestFailureKind.Unknown, null, false)]
    [InlineData("200", PluginRequestFailureKind.Unknown, null, false)]
    [InlineData("5.5", PluginRequestFailureKind.Unknown, null, false)]
    [InlineData("null", PluginRequestFailureKind.Unknown, null, false)]
    public async Task ErrorCode_IsClassifiedLikeTheHttpStatus(
        string code, PluginRequestFailureKind kind, int? status, bool transient)
    {
        var payload = $$$"""{"error":{"code":{{{code}}},"message":"failed"}}""";
        foreach (var streaming in new[] { false, true })
        {
            var failure = await AssertFailsAsync(streaming, payload);

            Assert.Equal(kind, failure.FailureKind);
            Assert.Equal(status, failure.HttpStatusCode);
            Assert.Equal(transient, failure.IsTransient);
        }
    }

    [Theory]
    [InlineData("\"over capacity\"", "over capacity")]
    [InlineData("""{"type":"server_error"}""", "Acme reported an error.")]
    [InlineData("""{"message":" "}""", "Acme reported an error.")]
    public async Task ErrorWithoutCodeOrMessage_IsNotTransient(string error, string message)
    {
        foreach (var streaming in new[] { false, true })
        {
            var failure = await AssertFailsAsync(streaming, $$"""{"error":{{error}}}""");

            Assert.Equal(message, failure.Message);
            Assert.Equal(PluginRequestFailureKind.Unknown, failure.FailureKind);
            Assert.False(failure.IsTransient);
        }
    }

    [Fact]
    public async Task ErrorMessage_HidesTheApiKeyAndIsShortened()
    {
        var error = JsonSerializer.Serialize(new { message = $"Bad key {ApiKey}\n" + new string('x', 400), code = 401 });
        foreach (var streaming in new[] { false, true })
        {
            var failure = await AssertFailsAsync(streaming, $$"""{"error":{{error}},"id":"raw-detail"}""");

            Assert.StartsWith("Bad key [redacted] xxx", failure.Message);
            Assert.Equal(300, failure.Message.Length);
        }
    }

    public static TheoryData<string, string> CutOffReasons()
    {
        var data = new TheoryData<string, string>();
        foreach (var reason in new[]
                 {
                     "error", "content_filter", "content_filter: OTHER", "CONTENT_FILTER", "abort", "repetition",
                 })
            foreach (var text in new[] { "", "partial" })
                data.Add(reason, text);
        return data;
    }

    [Theory]
    [MemberData(nameof(CutOffReasons))]
    public async Task CutOffReason_IsIncompleteAndNotTransient(string reason, string text)
    {
        foreach (var streaming in new[] { false, true })
        {
            var failure = await AssertFailsAsync(
                streaming, $$"""{"choices":[{{Choice(streaming, text, $"\"{reason}\"")}}]}""");

            Assert.Equal(PluginRequestFailureKind.OutputIncomplete, failure.FailureKind);
            Assert.False(failure.IsTransient);
            Assert.StartsWith("Acme", failure.Message);
        }
    }

    [Fact]
    public async Task CutOffReason_AfterStreamedText_KeepsTheTextAndFails()
    {
        var chunks = new List<string>();
        var sse = Event("""{"choices":[{"delta":{"content":"partial"}}]}""")
                  + Event("""{"choices":[{"delta":{},"finish_reason":"content_filter"}]}""") + "data: [DONE]\n\n";

        var failure = await Assert.ThrowsAsync<PluginRequestException>(() => StreamAsync(sse, chunks));

        Assert.Equal(PluginRequestFailureKind.OutputIncomplete, failure.FailureKind);
        Assert.Equal(["partial"], chunks);
    }

    [Fact]
    public async Task CutOffReason_WithoutMessageOrDelta_IsStillReported()
    {
        foreach (var streaming in new[] { false, true })
        {
            var failure = await AssertFailsAsync(streaming, """{"choices":[{"finish_reason":"content_filter"}]}""");

            Assert.Equal(PluginRequestFailureKind.OutputIncomplete, failure.FailureKind);
        }
    }

    [Theory]
    [InlineData("""{"content":null,"refusal":"I can't help."}""")]
    [InlineData("""{"refusal":"I can't help."}""")]
    [InlineData("""{"content":"","refusal":"I can't help."}""")]
    [InlineData("""{"content":null,"reasoning":"private","refusal":"I can't help."}""")]
    public async Task RefusalWithoutText_IsIncomplete(string message)
    {
        var batch = await AssertFailsAsync(false, $$"""{"choices":[{"message":{{message}},"finish_reason":"stop"}]}""");
        Assert.Equal(PluginRequestFailureKind.OutputIncomplete, batch.FailureKind);

        var refusal = Event($$"""{"choices":[{"delta":{{message}}}]}""");
        foreach (var end in new[] { "data: [DONE]\n\n", Event("""{"choices":[{"delta":{},"finish_reason":"stop"}]}""") })
        {
            var streamed = await Assert.ThrowsAsync<PluginRequestException>(() => StreamAsync(refusal + end, []));
            Assert.Equal(PluginRequestFailureKind.OutputIncomplete, streamed.FailureKind);
        }
    }

    [Theory]
    [InlineData("\"stop\"")]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\"tool_calls\"")]
    [InlineData("\"function_call\"")]
    [InlineData("\"eos_token\"")]
    public async Task OtherReasons_AcceptTheAnswer(string reason)
    {
        foreach (var text in new[] { "", "answer" })
        {
            Assert.Equal(text, await SendAsync($$"""
                {"error":null,"choices":[{"error":null,"message":{"content":"{{text}}","refusal":null},"finish_reason":{{reason}}}]}
                """));

            var chunks = new List<string>();
            await StreamAsync(
                Event($$"""{"choices":[{{Choice(true, text, reason)}}]}""") + "data: [DONE]\n\n", chunks);
            Assert.Equal(text, string.Concat(chunks));
        }
    }

    [Fact]
    public async Task BlankReasonAtTheEndOfTheStream_AcceptsTheAnswer()
    {
        var chunks = new List<string>();

        await StreamAsync(Event($$"""{"choices":[{{Choice(true, "answer", "\" \"")}}]}"""), chunks);

        Assert.Equal(["answer"], chunks);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("[]")]
    [InlineData("\"\"")]
    public async Task UnusableErrorWithoutChoices_StaysAnInvalidResponse(string error)
    {
        var body = $$"""{"error":{{error}}}""";

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(body));

        Assert.StartsWith("Invalid chat completion response", failure.Message);
        Assert.DoesNotContain(body, failure.Message);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("[]")]
    [InlineData("\"\"")]
    public async Task UnusableErrorInTheStream_StillFails(string error)
    {
        var body = $$"""{"error":{{error}},"choices":[{{Choice(true, "answer", "\"stop\"")}}]}""";

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => StreamAsync(Event(body), []));

        Assert.StartsWith("Invalid chat completion response", failure.Message);
        Assert.DoesNotContain(body, failure.Message);
    }

    [Fact]
    public async Task LengthReason_IsStillTruncation()
    {
        foreach (var streaming in new[] { false, true })
        {
            var failure = await AssertFailsAsync(
                streaming, $$"""{"choices":[{{Choice(streaming, "partial", "\"length\"")}}]}""");

            Assert.Equal(PluginRequestFailureKind.OutputTruncated, failure.FailureKind);
            Assert.Equal("Acme stopped the response at its output token limit.", failure.Message);
        }
    }

    private static string Choice(bool streaming, string text, string reason) =>
        $$"""{"{{(streaming ? "delta" : "message")}}":{"content":"{{text}}"},"finish_reason":{{reason}}}""";

    private static string Event(string payload) => $"data: {payload}\n\n";

    private static Task<PluginRequestException> AssertFailsAsync(bool streaming, string payload) =>
        Assert.ThrowsAsync<PluginRequestException>(() => streaming
            ? StreamAsync(Event(payload) + "data: [DONE]\n\n", [])
            : SendAsync(payload));

    private static async Task<string> SendAsync(string json)
    {
        using var client = new HttpClient(new BodyHandler(json));
        return await OpenAiChatHelper.SendChatCompletionAsync(
            client, "https://example.test", ApiKey, "model", "system", "user",
            new OpenAiChatRequestOptions { ProviderName = "Acme" }, CancellationToken.None);
    }

    private static async Task StreamAsync(string sse, List<string> chunks)
    {
        using var client = new HttpClient(new BodyHandler(sse));
        await foreach (var chunk in OpenAiChatHelper.SendChatCompletionStreamingAsync(
            client, "https://example.test", ApiKey, "model", "system", "user",
            new OpenAiChatRequestOptions { ProviderName = "Acme" }, CancellationToken.None))
        {
            chunks.Add(chunk);
        }
    }

    private sealed class BodyHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) });
    }
}
