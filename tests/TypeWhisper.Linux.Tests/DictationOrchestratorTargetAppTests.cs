using System.Reflection;
using System.Runtime.CompilerServices;
using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.PluginSDK;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>A profile that sends its dictation to another app: inserts only there, never into the window in front.</summary>
public sealed class DictationOrchestratorTargetAppTests
{
    [Fact]
    public async Task AppNotOpen_CopiesWithoutPastingAnywhereAndSaysWhy()
    {
        var windows = new Windows { Active = "game", AppWindow = null };
        var (sut, platform) = Create(windows);

        var (insertion, notice, enterSuppressed) = await DeliverAsync(sut, Profile(), "gg ", pressEnter: true);

        Assert.Equal(InsertionResult.CopiedToClipboard, insertion);
        Assert.Equal(Loc.Instance.GetString("Overlay.TargetAppNotOpen", "discord"), notice);
        Assert.False(enterSuppressed);
        Assert.Equal(0, platform.Pastes);
        Assert.Equal(0, platform.Enters);
        Assert.Equal("gg ", platform.Clipboard);
    }

    [Theory]
    [InlineData(false)]
    // A window tool killed at the deadline reports that it found nothing.
    [InlineData(true)]
    public async Task LookupThatRunsOutOfTime_CopiesWithoutPastingAnywhereAndSaysWhy(bool reportsAMiss)
    {
        var windows = new Windows { Active = "game", LookupHangs = true, HungLookupReportsAMiss = reportsAMiss };
        var (sut, platform) = Create(windows);

        var (insertion, notice, _) = await DeliverAsync(sut, Profile(), "gg ", pressEnter: true);

        Assert.Equal(InsertionResult.CopiedToClipboard, insertion);
        Assert.Equal(Loc.Instance.GetString("Overlay.TargetAppActivationFailed", "discord"), notice);
        Assert.Empty(windows.Activations);
        Assert.Equal(0, platform.Pastes);
        Assert.Equal(0, platform.Enters);
        Assert.Equal("gg ", platform.Clipboard);
    }

    [Fact]
    public async Task UnconfirmedField_PastesThereWithoutEnterAndReturns()
    {
        var windows = new Windows { Active = "game", AppWindow = "chat" };
        var (sut, platform) = Create(windows);

        var (insertion, notice, enterSuppressed) = await DeliverAsync(sut, Profile(), "gg ", pressEnter: true);

        Assert.Equal(InsertionResult.Pasted, insertion);
        Assert.Null(notice);
        Assert.True(enterSuppressed);
        Assert.Equal(["chat"], platform.PasteWindows);
        Assert.Equal(0, platform.Enters);
        Assert.Equal("game", windows.Active);
    }

    [Fact]
    public async Task ProfileThatAllowsEnterWithoutAField_PressesEnter()
    {
        var windows = new Windows { Active = "game", AppWindow = "chat" };
        var (sut, platform) = Create(windows);

        var (insertion, _, enterSuppressed) = await DeliverAsync(
            sut, Profile() with { TargetAppSubmitWithoutFieldCheck = true }, "gg ", pressEnter: true);

        Assert.Equal(InsertionResult.Pasted, insertion);
        Assert.False(enterSuppressed);
        Assert.Equal(1, platform.Enters);
        Assert.Equal("game", windows.Active);
    }

    [Fact]
    public async Task UserSwitchingAwayBeforeThePaste_GetsTheClipboardInstead()
    {
        // Reads: the starting window, the focus confirmation, then the check right before the paste.
        var windows = new Windows { Active = "game", AppWindow = "chat", SwitchToAfterReads = ("browser", 2) };
        var (sut, platform) = Create(windows);

        var (insertion, notice, _) = await DeliverAsync(sut, Profile(), "gg ", pressEnter: true);

        Assert.Equal(InsertionResult.CopiedToClipboard, insertion);
        Assert.Equal(Loc.Instance.GetString("Overlay.TargetAppActivationFailed", "discord"), notice);
        Assert.Equal(0, platform.Pastes);
        Assert.Equal(0, platform.Enters);
        Assert.Equal("browser", windows.Active);
    }

    [Fact]
    public async Task UserSwitchingAwayDuringClipboardPreparation_IsNotPulledBackToTheTarget()
    {
        var windows = new Windows { Active = "game", AppWindow = "chat" };
        var (sut, platform) = Create(windows);
        platform.OnClipboardRead = () => windows.Active = "browser";

        var (insertion, _, _) = await DeliverAsync(sut, Profile(), "gg ", pressEnter: false);

        Assert.Equal(InsertionResult.CopiedToClipboard, insertion);
        Assert.Empty(platform.WindowActivations);
        Assert.Equal(0, platform.Pastes);
        Assert.Equal("gg ", platform.Clipboard);
        Assert.Equal("browser", windows.Active);
    }

    [Fact]
    public async Task UserSwitchingAwayBeforeEnter_GetsNoEnter()
    {
        var windows = new Windows { Active = "game", AppWindow = "chat" };
        var (sut, platform) = Create(windows);
        // The user moves on right after the paste chord, while Enter waits for the paste to land.
        platform.AfterPaste = () => windows.Active = "browser";

        var (insertion, _, _) = await DeliverAsync(
            sut, Profile() with { TargetAppSubmitWithoutFieldCheck = true }, "gg ", pressEnter: true);

        Assert.Equal(InsertionResult.Pasted, insertion);
        Assert.Equal(["chat"], platform.PasteWindows);
        Assert.Equal(0, platform.Enters);
        Assert.Equal("browser", windows.Active);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PasswordFieldTakingTheFocusDuringDelivery_GetsNeitherTextNorEnter(bool beforePaste)
    {
        var windows = new Windows { Active = "game", AppWindow = "chat" };
        var probe = new Probe();
        var (sut, platform) = Create(windows, probe: probe);
        Action moveFocus = () => probe.Field = FocusedField.Password;
        if (beforePaste)
        {
            platform.OnClipboardRead = moveFocus;
        }
        else
        {
            platform.AfterPaste = moveFocus;
        }

        var (insertion, _, _) = await DeliverAsync(sut, Profile(), "gg ", pressEnter: true);

        Assert.Equal(beforePaste ? InsertionResult.CopiedToClipboard : InsertionResult.Pasted, insertion);
        Assert.Equal(beforePaste ? 0 : 1, platform.Pastes);
        Assert.Equal(0, platform.Enters);
        Assert.Equal("game", windows.Active);
    }

    [Fact]
    public async Task AutoPasteOff_OnlyCopiesAndLeavesTheWindowsAlone()
    {
        var windows = new Windows { Active = "game", AppWindow = "chat" };
        var (sut, platform) = Create(windows, autoPaste: false);

        var (insertion, notice, _) = await DeliverAsync(sut, Profile(), "gg ", pressEnter: false);

        Assert.Equal(InsertionResult.CopiedToClipboard, insertion);
        Assert.Null(notice);
        Assert.Empty(windows.Activations);
        Assert.Equal(0, platform.Pastes);
    }

    [Fact]
    public void Notice_NamesTheAppForEachRefusal()
    {
        foreach (var outcome in (TargetAppOutcome[])[TargetAppOutcome.NotOpen, TargetAppOutcome.Unsupported,
                     TargetAppOutcome.ActivationFailed, TargetAppOutcome.PasswordField, TargetAppOutcome.FieldUnchecked])
        {
            Assert.Contains("discord", DictationOrchestrator.TargetAppNotice(new TargetAppActivation(outcome, "discord")));
        }

        Assert.Null(DictationOrchestrator.TargetAppNotice(new TargetAppActivation(TargetAppOutcome.Activated, "discord")));
    }

    private static Profile Profile()
    {
        return new Profile { Id = "chat", Name = "Chat", TargetAppProcessName = "discord" };
    }

    private static (DictationOrchestrator Sut, RecordingPlatform Platform) Create(
        Windows windows,
        bool autoPaste = true,
        IFocusedFieldProbe? probe = null
    )
    {
        var sut = (DictationOrchestrator)RuntimeHelpers.GetUninitializedObject(typeof(DictationOrchestrator));
        var settings = new Mock<ISettingsService>();
        settings.SetupGet(s => s.Current).Returns(new AppSettings { AutoPaste = autoPaste });
        var platform = new RecordingPlatform(windows);
        Set(sut, "_settings", settings.Object);
        Set(sut, "_textInsertion", new TextInsertionService(platform));
        Set(sut, "_targetApps", new TargetAppSwitcher(
            () => new TargetAppBackend(windows, windows), () => null, () => false,
            app => new TargetAppMatcher(app, "/nonexistent-proc"), (_, _) => Task.CompletedTask, focusedField: probe));
        return (sut, platform);
    }

    private static void Set(DictationOrchestrator sut, string field, object value)
    {
        typeof(DictationOrchestrator).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sut, value);
    }

    private static async Task<(InsertionResult Insertion, string? Notice, bool EnterSuppressed)> DeliverAsync(
        DictationOrchestrator sut,
        Profile profile,
        string text,
        bool pressEnter
    )
    {
        var context = new RecordingContext(1, DateTime.UtcNow, "game", "Game", null, null, profile, "", null,
            false, null, null, LanguageSelection.Automatic, [], CancellationToken.None);
        var task = (Task<(InsertionResult, string?, bool)>)typeof(DictationOrchestrator)
            .GetMethod("DeliverToTargetAppAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(sut, [context, "discord", text, pressEnter, CancellationToken.None])!;
        return await task;
    }

    private sealed class Probe : IFocusedFieldProbe
    {
        public FocusedField Field { get; set; } = FocusedField.Editable;

        public Task<FocusedField> CheckAsync(int? processId, string? windowTitle, bool waitForFocus, CancellationToken ct)
        {
            return Task.FromResult(Field);
        }
    }

    private sealed class Windows : IActiveWindowProvider, IAppWindowLocator
    {
        public string? Active { get; set; }
        public string? AppWindow { get; init; }
        public bool LookupHangs { get; init; }
        public bool HungLookupReportsAMiss { get; init; }
        public List<string> Activations { get; } = [];
        public (string Window, int Reads)? SwitchToAfterReads { get; init; }
        private int _reads;
        public string Name => "compositor";

        public bool IsApplicable()
        {
            return true;
        }

        public Task<ActiveWindowSnapshot?> TryGetActiveWindowAsync(CancellationToken ct)
        {
            if (SwitchToAfterReads is { } switchTo && ++_reads > switchTo.Reads)
            {
                Active = switchTo.Window;
            }

            return Task.FromResult<ActiveWindowSnapshot?>(new ActiveWindowSnapshot(Active, Active, Active, null, Name));
        }

        public async Task<string?> TryFindAppWindowAsync(TargetAppMatcher app, CancellationToken ct)
        {
            var lookup = LookupHangs ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;
            await (HungLookupReportsAMiss ? Task.WhenAny(lookup) : lookup);
            return AppWindow;
        }

        public Task<bool> TryActivateAppWindowAsync(string windowId, CancellationToken ct)
        {
            Activations.Add(windowId);
            Active = windowId;
            return Task.FromResult(true);
        }
    }

    // Wayland-style platform: pastes go to whatever window the compositor has in front.
    private sealed class RecordingPlatform(Windows windows) : ITextInsertionPlatform
    {
        public string? Clipboard { get; private set; }
        public int Pastes => PasteWindows.Count;
        public List<string?> PasteWindows { get; } = [];
        public int Enters { get; private set; }
        public bool IsClipboardSetAvailable => true;
        public bool IsPasteAvailable => true;
        public bool IsKdePlasma => false;
        public bool PrefersDirectTypingForUnknownTarget => false;
        public InsertionFailureReason LastFailureReason => InsertionFailureReason.None;
        public bool LastTypingDeliveredPartialText => false;

        public Action? OnClipboardRead { get; set; }

        public Task<string?> TryGetClipboardTextAsync(int maxChars, CancellationToken ct = default)
        {
            OnClipboardRead?.Invoke();
            return Task.FromResult(Clipboard);
        }

        public Task<bool> SetClipboardTextAsync(string text)
        {
            Clipboard = text;
            return Task.FromResult(true);
        }

        public Task<bool> ClipboardHasNonTextFormatsAsync() => Task.FromResult(false);
        public Task DelayAsync(TimeSpan delay) => Task.CompletedTask;
        public List<string> WindowActivations { get; } = [];
        public string? GetActiveWindowId() => windows.Active;

        public Task<bool> ActivateWindowAsync(string windowId)
        {
            WindowActivations.Add(windowId);
            windows.Active = windowId;
            return Task.FromResult(true);
        }

        public Action? AfterPaste { get; set; }

        public Task<bool> SendPasteAsync(bool useTerminalShortcut = false)
        {
            PasteWindows.Add(windows.Active);
            AfterPaste?.Invoke();
            return Task.FromResult(true);
        }

        public Task<bool> TypeTextAsync(string text) => Task.FromResult(false);
        public Task<bool> SendCopyAsync(bool useTerminalShortcut) => Task.FromResult(false);

        public Task<bool> SendEnterAsync()
        {
            Enters++;
            return Task.FromResult(true);
        }
    }
}
