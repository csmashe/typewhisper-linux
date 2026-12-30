using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using Xunit;

namespace TypeWhisper.Integration.Tests;

// Both xdotool and ydotool can silently drop non-ASCII characters.
public sealed class DictationOrchestratorDirectTypingUnicodeTests
{
    private const string UnicodeText = "QA café naïve — mañana, früh. 日本語テスト!";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public Task Dictation_CopiesNonAsciiInsteadOfReportingTyped(bool x11)
    {
        return BoundedTest.RunAsync(async () =>
        {
            var previousLanguage = Loc.Instance.CurrentLanguage;
            try
            {
                Loc.Instance.Initialize(LocalizationDir());
                Loc.Instance.CurrentLanguage = "en";

                await using var fixture = CreateFixture(x11);
                fixture.Plugin.EnqueueText(UnicodeText);
                var overlayStates = new ConcurrentQueue<DictationOverlayState>();
                fixture.Orchestrator.OverlayStateChanged += (_, state) => overlayStates.Enqueue(state);

                var result = await RunAsync(fixture);

                var expectedMessage = Loc.Instance["TextInsertion.NonAsciiTypingClipboardFallback"];
                Assert.Equal("ready", result.Status);
                Assert.Contains(
                    overlayStates,
                    state => state is { ShowFeedback: true, FeedbackIsError: false } && state.FeedbackText == expectedMessage
                );
                Assert.Empty(fixture.InsertionPlatform.Typed);
                Assert.Equal(0, fixture.InsertionPlatform.EnterCount);
                Assert.Equal(0, fixture.InsertionPlatform.PasteAttemptCount);
                var history = Assert.Single(fixture.History.Records);
                Assert.Equal(UnicodeText, history.FinalText);
                // Insertion appends the usual trailing separator.
                Assert.Equal(UnicodeText + " ", fixture.InsertionPlatform.Clipboard);
                Assert.Equal(TextInsertionStatus.CopiedToClipboard, history.InsertionStatus);
                Assert.Contains("Copied to clipboard", expectedMessage);
                Assert.DoesNotContain("ydotool", expectedMessage);
            }
            finally
            {
                Loc.Instance.CurrentLanguage = previousLanguage;
            }
        });
    }

    [Fact]
    [Trait("Category", "Integration")]
    public Task SpokenCommand_CopiesNonAsciiInsteadOfTypingIt()
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture();
            fixture.Settings.Save(fixture.Settings.Current with { CommandModeEnabled = true });
            const string firstDelta = "Café au lait — “quoted”, ";
            const string secondDelta = "salt light drifts through pines.";
            fixture.Plugin.EnqueueText("TypeWhisper write a line about coffee");
            fixture.Llm.EnqueueStream(firstDelta, secondDelta);

            var result = await RunAsync(fixture);

            Assert.Equal("ready", result.Status);
            Assert.Equal(firstDelta + secondDelta, result.Text);
            Assert.Empty(fixture.InsertionPlatform.Typed);
            Assert.Equal(0, fixture.InsertionPlatform.PasteAttemptCount);
            Assert.Equal(firstDelta + secondDelta, fixture.InsertionPlatform.Clipboard);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public Task SpokenCommand_WithNonAsciiAfterAsciiChunk_DoesNotLeaveTruncatedText(bool x11)
    {
        return BoundedTest.RunAsync(async () =>
        {
            // Streaming would type the ASCII chunk, then fail on the later one and skip the copy.
            await using var fixture = CreateFixture(x11);
            fixture.Settings.Save(fixture.Settings.Current with { CommandModeEnabled = true });
            const string firstDelta = "Steam curls above the morning cup, ";
            const string secondDelta = "café au lait — früh.";
            fixture.Plugin.EnqueueText("TypeWhisper write a line about coffee");
            fixture.Llm.EnqueueStream(firstDelta, secondDelta);

            var result = await RunAsync(fixture);

            Assert.Equal("ready", result.Status);
            Assert.Equal(firstDelta + secondDelta, result.Text);
            Assert.Empty(fixture.InsertionPlatform.Typed);
            Assert.Equal(0, fixture.InsertionPlatform.PasteAttemptCount);
            Assert.Equal(firstDelta + secondDelta, fixture.InsertionPlatform.Clipboard);
            Assert.Equal(0, fixture.Llm.StreamCalls);
            Assert.Equal(TextInsertionStatus.CopiedToClipboard, Assert.Single(fixture.History.Records).InsertionStatus);
        });
    }

    [Fact]
    [Trait("Category", "Integration")]
    public Task X11ClipboardFallback_DoesNotSendTheRequestedEnter()
    {
        return BoundedTest.RunAsync(async () =>
        {
            await using var fixture = CreateFixture(x11: true);
            fixture.Plugin.EnqueueText("Müller läuft über die Straße press enter");

            var result = await RunAsync(fixture);

            Assert.Equal("Müller läuft über die Straße", result.Text);
            Assert.Empty(fixture.InsertionPlatform.Typed);
            Assert.Equal(0, fixture.InsertionPlatform.EnterCount);
            Assert.Equal(0, fixture.InsertionPlatform.PasteAttemptCount);
            Assert.Equal([result.Text + " "], fixture.InsertionPlatform.ClipboardWrites);
        });
    }

    private static OrchestratorCompositionFixture CreateFixture(bool x11 = false)
    {
        var fixture = new OrchestratorCompositionFixture(focusedApp: ("python3", "twqa — integration"));
        if (x11)
        {
            var snapshot = new LinuxCapabilitySnapshot(
                "X11", true, "xclip", true, false, false, false, null, false, false, false, false, false);
            fixture.InsertionPlatform.TypingBackend = new LinuxTextInsertionPlatform(snapshot,
                async (_, args) => await fixture.InsertionPlatform.TypeTextAsync(args[^1]) ? 0 : 1);
        }
        else
        {
            fixture.InsertionPlatform.CanTypeNonAscii = false;
        }
        fixture.Settings.Save(
            fixture.Settings.Current with
            {
                AppInsertionStrategies = new Dictionary<string, TextInsertionStrategy>
                {
                    ["python3"] = TextInsertionStrategy.DirectTyping,
                },
            }
        );
        return fixture;
    }

    private static async Task<DictationSessionResult> RunAsync(OrchestratorCompositionFixture fixture)
    {
        var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
        fixture.FeedNonSilentAudio();
        var resultTask = fixture.WaitForResultAsync(sessionId);
        await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
        return await BoundedTest.WaitAsync(resultTask);
    }

    private static string LocalizationDir([CallerFilePath] string thisFile = "")
    {
        var testDir = Path.GetDirectoryName(thisFile)!;
        return Path.GetFullPath(
            Path.Join(testDir, "..", "..", "src", "TypeWhisper.Linux", "Resources", "Localization")
        );
    }
}
