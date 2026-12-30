using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

public sealed class DictationOrchestratorWindowSwitchTests
{
    private const string FirstWindow = "window-1";
    private const string SecondWindow = "window-2";

    // Two pieces: one being typed when the user switches, one already cleared by the check before it.
    private const int MostCharactersOnTheirWay = 40;

    private static readonly string s_dictation = string.Join(
        ' ', Enumerable.Range(100, 40).Select(i => $"Private {i}."));

    [Fact]
    [Trait("Category", "Integration")]
    public Task SwitchWhileTyping_PutsTheRestOnTheClipboard()
    {
        return RunAsync("konsole", async (fixture, windows, overlayStates) =>
        {
            windows.SwitchAfterCharacters = 100;

            var inserted = await DictateAsync(fixture);

            Assert.Equal(100, windows.TextIn(FirstWindow).Length);
            Assert.InRange(windows.TextIn(SecondWindow).Length, 0, MostCharactersOnTheirWay);
            Assert.Equal(
                inserted,
                windows.TextIn(FirstWindow) + windows.TextIn(SecondWindow) + fixture.InsertionPlatform.Clipboard);
            AssertReportedAsCopied(fixture, overlayStates);
        });
    }

    [Fact]
    [Trait("Category", "Integration")]
    public Task SwitchJustBeforeThePasteKey_KeepsTheTextOnTheClipboard()
    {
        return RunAsync("gedit", async (fixture, windows, overlayStates) =>
        {
            fixture.InsertionPlatform.OnClipboardWrite = _ => windows.Active = SecondWindow;

            var inserted = await DictateAsync(fixture);

            Assert.Empty(windows.TextIn(SecondWindow));
            Assert.Empty(windows.TextIn(FirstWindow));
            Assert.Equal(inserted, fixture.InsertionPlatform.Clipboard);
            AssertReportedAsCopied(fixture, overlayStates);
        });
    }

    // Neither a new title nor a compositor that stops answering means the user left.
    [Theory]
    [InlineData("konsole", "another title", FirstWindow)]
    [InlineData("konsole", "Target", null)]
    [InlineData("gedit", "another title", FirstWindow)]
    [InlineData("gedit", "Target", null)]
    [Trait("Category", "Integration")]
    public Task WithoutACertainSwitch_TheWholeTextIsInserted(string process, string title, string? windowId)
    {
        return RunAsync(process, async (fixture, windows, _) =>
        {
            fixture.InsertionPlatform.OnClipboardWrite = _ => fixture.ActiveWindow!.Focus(process, title, windowId);
            windows.AfterFirstPiece = () => fixture.ActiveWindow!.Focus(process, title, windowId);

            var inserted = await DictateAsync(fixture);

            Assert.Equal(inserted, windows.TextIn(FirstWindow));
            Assert.Equal(
                process == "konsole" ? TextInsertionStatus.Typed : TextInsertionStatus.Pasted,
                Assert.Single(fixture.History.Records).InsertionStatus);
        });
    }

    private static async Task<string> DictateAsync(OrchestratorCompositionFixture fixture)
    {
        fixture.Plugin.EnqueueText(s_dictation);
        var inserted = new TaskCompletionSource<TextInsertedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = fixture.EventBus.Subscribe<TextInsertedEvent>(evt =>
        {
            inserted.TrySetResult(evt);
            return Task.CompletedTask;
        });
        var sessionId = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
        fixture.FeedNonSilentAudio();
        var result = fixture.WaitForResultAsync(sessionId);
        await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
        await BoundedTest.WaitAsync(result);
        return (await BoundedTest.WaitAsync(inserted.Task)).Text;
    }

    private static void AssertReportedAsCopied(
        OrchestratorCompositionFixture fixture,
        ConcurrentQueue<DictationOverlayState> overlayStates
    )
    {
        var history = Assert.Single(fixture.History.Records);
        Assert.Equal(TextInsertionStatus.CopiedToClipboard, history.InsertionStatus);
        Assert.Equal(s_dictation, history.FinalText);
        Assert.Contains(
            overlayStates,
            state => state is { ShowFeedback: true, FeedbackIsError: false }
                     && state.FeedbackText == Loc.Instance["TextInsertion.FocusFailedClipboardFallback"]);
    }

    private static Task RunAsync(
        string process,
        Func<OrchestratorCompositionFixture, FakeWindows, ConcurrentQueue<DictationOverlayState>, Task> test
    )
    {
        return BoundedTest.RunAsync(async () =>
        {
            var previousLanguage = Loc.Instance.CurrentLanguage;
            try
            {
                Loc.Instance.Initialize(LocalizationDir());
                Loc.Instance.CurrentLanguage = "en";
                await using var fixture = new OrchestratorCompositionFixture(
                    focusedApp: (process, "Target"),
                    focusedWindowId: FirstWindow
                );
                var overlayStates = new ConcurrentQueue<DictationOverlayState>();
                fixture.Orchestrator.OverlayStateChanged += (_, state) => overlayStates.Enqueue(state);
                await test(fixture, new FakeWindows(fixture), overlayStates);
            }
            finally
            {
                Loc.Instance.CurrentLanguage = previousLanguage;
            }
        });
    }

    private static string LocalizationDir([CallerFilePath] string thisFile = "")
    {
        return Path.GetFullPath(
            Path.Join(Path.GetDirectoryName(thisFile)!, "..", "..", "src", "TypeWhisper.Linux", "Resources", "Localization")
        );
    }

    // Gives every synthesized character to the window that has focus when it arrives.
    private sealed class FakeWindows
    {
        private readonly OrchestratorCompositionFixture _fixture;
        private readonly Dictionary<string, StringBuilder> _received = [];
        private string _active = FirstWindow;
        private int _typed;

        internal FakeWindows(OrchestratorCompositionFixture fixture)
        {
            _fixture = fixture;
            fixture.InsertionPlatform.OnTyping = OnTyping;
            fixture.InsertionPlatform.OnPasting = () => Receive(fixture.InsertionPlatform.Clipboard ?? "");
        }

        internal int? SwitchAfterCharacters { get; set; }
        internal Action? AfterFirstPiece { get; set; }

        internal string Active
        {
            set
            {
                _active = value;
                _fixture.ActiveWindow!.Focus("editor", "Other", value);
            }
        }

        internal string TextIn(string window)
        {
            return _received.TryGetValue(window, out var text) ? text.ToString() : "";
        }

        private void OnTyping(string text)
        {
            foreach (var character in text)
            {
                Receive(character.ToString());
                if (++_typed == SwitchAfterCharacters)
                {
                    Active = SecondWindow;
                }
            }

            AfterFirstPiece?.Invoke();
        }

        private void Receive(string text)
        {
            if (!_received.TryGetValue(_active, out var received))
            {
                _received[_active] = received = new StringBuilder();
            }

            received.Append(text);
        }
    }
}
