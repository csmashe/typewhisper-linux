using System.Reflection;
using System.Runtime.CompilerServices;
using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.PluginSDK;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class DictationOrchestratorTargetWindowTests
{
    private static readonly ActiveWindowSnapshot s_editor = new("editor.py", "Editor", "{aaa}", "editor.py", "kwin");

    [Fact]
    public void HasTargetWindowChanged_SameWindow_IsFalse()
    {
        Assert.False(DictationOrchestrator.HasTargetWindowChanged(s_editor, s_editor with { Title = "Editor *" }));
    }

    [Fact]
    public void HasTargetWindowChanged_OtherWindowOfSameProcess_IsTrue()
    {
        Assert.True(DictationOrchestrator.HasTargetWindowChanged(s_editor, s_editor with { WindowId = "{bbb}" }));
    }

    [Fact]
    public void HasTargetWindowChanged_SnapshotLostAtInsertTime_IsTrue()
    {
        Assert.True(DictationOrchestrator.HasTargetWindowChanged(s_editor, null));
    }

    [Fact]
    public void HasTargetWindowChanged_DifferentProvider_IsTrue()
    {
        Assert.True(DictationOrchestrator.HasTargetWindowChanged(s_editor, s_editor with { Source = "xdotool" }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HasTargetWindowChanged_NoCapturedIdentity_KeepsDelivering(bool capturedSnapshot)
    {
        var captured = capturedSnapshot ? s_editor with { WindowId = null } : null;
        Assert.False(DictationOrchestrator.HasTargetWindowChanged(captured, s_editor with { WindowId = "{bbb}" }));
    }

    [Fact]
    public async Task IsTargetWindowStillFocused_FocusMovedWithoutXdotoolId_IsFalse()
    {
        var (sut, provider) = Create(s_editor with { WindowId = "{bbb}" });

        Assert.False(await IsStillFocusedAsync(sut, Context(null, s_editor)));
        provider.Verify(p => p.TryGetActiveWindowAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task IsTargetWindowStillFocused_SameWindowWithoutXdotoolId_IsTrue()
    {
        var (sut, _) = Create(s_editor);

        Assert.True(await IsStillFocusedAsync(sut, Context(null, s_editor)));
    }

    [Fact]
    public async Task IsTargetWindowStillFocused_XdotoolId_LeavesActivationToInsertion()
    {
        var (sut, provider) = Create(s_editor with { WindowId = "{bbb}" });

        Assert.True(await IsStillFocusedAsync(sut, Context("12345", s_editor)));
        provider.Verify(p => p.TryGetActiveWindowAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task IsTargetWindowStillFocused_XWaylandIdOnWayland_StillChecksCompositorFocus()
    {
        var (sut, _) = Create(s_editor with { WindowId = "{bbb}" });

        Assert.False(await IsStillFocusedAsync(sut, Context("12345", s_editor) with { IsWaylandSession = true }));
    }

    [Theory]
    [InlineData("kwin", true, true)]
    [InlineData("xdotool", true, false)]
    [InlineData("xdotool", false, true)]
    public void CanVerifyTargetWindow_OnWaylandNeedsCompositorSnapshot(string source, bool wayland, bool expected)
    {
        var context = Context(null, s_editor with { Source = source }) with { IsWaylandSession = wayland };

        Assert.Equal(expected, DictationOrchestrator.CanVerifyTargetWindow(context));
    }

    [Fact]
    public async Task IsTargetWindowStillFocused_LockedField_LeavesRestorationToInsertion()
    {
        var (sut, provider) = Create(s_editor with { WindowId = "{bbb}" });
        var context = Context(null, s_editor) with
        {
            LockedFocusField = new LockedFocusTarget(new AtSpiElementRef("app", "/field")),
        };

        Assert.True(await IsStillFocusedAsync(sut, context));
        provider.Verify(p => p.TryGetActiveWindowAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("{aaa}", true)]
    [InlineData("{bbb}", false)]
    public async Task IsTargetWindowStillFocused_WindowOnlyLock_ChecksTheWindow(string currentId, bool expected)
    {
        var (sut, _) = Create(s_editor with { WindowId = currentId });
        var context = Context(null, s_editor) with { LockedFocusField = LockedFocusTarget.Window };

        Assert.Equal(expected, await IsStillFocusedAsync(sut, context));
    }

    [Fact]
    public void ResolveLockedFocusForDelivery_UnverifiableWindow_RefusesTheWindowOnlyLock()
    {
        var (sut, _) = Create(s_editor);
        var context = Context(null, s_editor with { Source = "xdotool" }) with
        {
            IsWaylandSession = true,
            LockedFocusField = LockedFocusTarget.Window with { ConnectionId = 3 },
        };

        Assert.Equal(LockedFocusTarget.Refused with { ConnectionId = 3 }, sut.ResolveLockedFocusForDelivery(context));
    }

    [Theory]
    [InlineData(true, "{aaa}", true)]
    [InlineData(true, "{bbb}", false)]
    [InlineData(true, null, false)]
    [InlineData(false, null, true)]
    public async Task IsTargetWindowStillFocused_FieldLockedAfterTheStart_ChecksTheWindow(
        bool capturedAfterStart, string? currentId, bool expected)
    {
        var (sut, _) = Create(currentId is null ? null : s_editor with { WindowId = currentId });
        var context = Context(null, s_editor) with
        {
            LockedFocusField = new LockedFocusTarget(s_field) { CapturedAfterStart = capturedAfterStart },
        };

        Assert.Equal(expected, await IsStillFocusedAsync(sut, context));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    public void ResolveLockedFocusForDelivery_FieldLockedAfterTheStart_NeedsAKnownWindow(
        bool capturedAfterStart, bool windowKnown, bool kept)
    {
        var (sut, _) = Create(s_editor);
        var locked = new LockedFocusTarget(s_field) { ConnectionId = 3, CapturedAfterStart = capturedAfterStart };
        var context = Context(null, windowKnown ? s_editor : null) with
        {
            IsWaylandSession = true,
            LockedFocusField = locked,
        };

        Assert.Equal(
            kept ? locked : LockedFocusTarget.Refused with { ConnectionId = 3 },
            sut.ResolveLockedFocusForDelivery(context)
        );
    }

    [Theory]
    [InlineData("{aaa}", true)]
    [InlineData("{bbb}", false)]
    public async Task ResolveLockedFocusForDelivery_WindowOnlyLock_CarriesTheCompositorCheck(string currentId, bool expected)
    {
        var (sut, _) = Create(s_editor with { WindowId = currentId });
        var context = Context(null, s_editor) with
        {
            IsWaylandSession = true,
            LockedFocusField = LockedFocusTarget.Window,
        };

        var resolved = sut.ResolveLockedFocusForDelivery(context);

        Assert.NotNull(resolved);
        Assert.True(resolved.WindowOnly);
        var isWindowStillFocused = Assert.IsType<Func<Task<bool>>>(resolved.IsWindowStillFocused);
        Assert.Equal(expected, await isWindowStillFocused());
    }

    [Fact]
    public async Task ResolveLockedFocusForDelivery_X11WindowOnlyLock_FailsClosedWhenTheActiveIdIsUnreadable()
    {
        var (sut, _) = Create(s_editor);
        var context = Context("12345", s_editor) with { LockedFocusField = LockedFocusTarget.Window };

        var resolved = sut.ResolveLockedFocusForDelivery(context);

        Assert.NotNull(resolved);
        var isWindowStillFocused = Assert.IsType<Func<Task<bool>>>(resolved.IsWindowStillFocused);
        Assert.False(await isWindowStillFocused());
    }

    [Theory]
    [InlineData("{aaa}", true)]
    [InlineData("{bbb}", false)]
    public async Task IsVerifiedTargetFocused_GatesTheInitialSelectionProbe(string currentId, bool expected)
    {
        var (sut, _) = Create(s_editor with { WindowId = currentId });
        typeof(DictationOrchestrator).GetField("_textInsertion", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sut, new TextInsertionService(new NoWindowIdPlatform()));
        var context = Context(null, s_editor) with { IsWaylandSession = true };

        var focused = await (Task<bool>)typeof(DictationOrchestrator)
            .GetMethod("IsVerifiedTargetFocusedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(sut, [context])!;

        Assert.Equal(expected, focused);
    }

    [Fact]
    public async Task IsDeliveryTargetStillFocused_OtherFieldOfSameWindow_IsFalse()
    {
        var (sut, _) = Create(s_editor);
        SetFocusedField(sut, new AtSpiElementRef("app", "/field2"));

        Assert.False(await IsStillFocusedAsync(sut, Context(null, s_editor) with { TargetField = s_field }));
    }

    [Fact]
    public async Task IsDeliveryTargetStillFocused_SameField_IsTrue()
    {
        var (sut, _) = Create(s_editor);
        SetFocusedField(sut, s_field);

        Assert.True(await IsStillFocusedAsync(sut, Context(null, s_editor) with { TargetField = s_field }));
    }

    [Theory]
    [InlineData("/field1", true)]
    [InlineData("/field2", false)]
    public async Task IsDeliveryTargetStillFocused_AfterAReconnect_ComparesTheField(string focusedPath, bool expected)
    {
        var (sut, _) = Create(s_editor);
        SetFocusedField(sut, new AtSpiElementRef("app", focusedPath) { ConnectionId = 2 });

        Assert.Equal(expected, await IsStillFocusedAsync(
            sut, Context(null, s_editor) with { TargetField = s_field with { ConnectionId = 1 } }));
    }

    // Learning consent is off by default, so most users have no field to check: the window decides.
    [Fact]
    public async Task IsDeliveryTargetStillFocused_NoFieldIdentity_FallsBackToWindow()
    {
        var (sut, _) = Create(s_editor);
        SetFocusedField(sut, new AtSpiElementRef("app", "/field2"), learningConsent: false);

        Assert.True(await IsStillFocusedAsync(sut, Context(null, s_editor) with { TargetField = s_field }));
    }

    [Fact]
    public async Task IsDeliveryTargetStillFocused_WindowMoved_IsFalseEvenWithSameTrackedField()
    {
        var (sut, _) = Create(s_editor with { WindowId = "{bbb}" });
        SetFocusedField(sut, s_field);

        Assert.False(await IsStillFocusedAsync(sut, Context(null, s_editor) with { TargetField = s_field }));
    }

    // While text is being inserted only a certain switch stops it, so an unreadable window or another provider's
    // answer (a compositor query that fell through to xdotool) counts as still focused.
    [Theory]
    [InlineData("{aaa}", "kwin", true)]
    [InlineData("{bbb}", "kwin", false)]
    [InlineData("{bbb}", "xdotool", true)]
    [InlineData(null, "kwin", true)]
    [InlineData(null, null, true)]
    public async Task TargetStillFocusedCheck_StopsOnlyForACertainSwitch(string? currentId, string? source, bool expected)
    {
        var captured = s_editor with { WindowId = "{aaa}", Source = "kwin" };
        var (sut, _) = Create(source is null ? null : captured with { WindowId = currentId, Source = source });

        var check = StillFocusedCheck(sut, Context(null, captured));

        Assert.NotNull(check);
        Assert.Equal(expected, await check());
    }

    // Another window of the same app counts too: it can be another browser profile or another person's chat.
    [Theory]
    [InlineData("1", true)]
    [InlineData("", true)]
    [InlineData("2", false)]
    public async Task TargetStillFocusedCheck_OnX11_AnyOtherActiveWindowIsASwitch(string activeId, bool expected)
    {
        var (sut, _) = Create(null);
        var runner = new FakeProcessRunner();
        runner.RespondWith((_, args) => args[0] == "getactivewindow", activeId);
        typeof(DictationOrchestrator).GetField("_activeWindow", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sut, new ActiveWindowService([], new AtSpiUrlExtractor(runner), runner));

        var check = StillFocusedCheck(sut, Context("1", s_editor));

        Assert.NotNull(check);
        Assert.Equal(expected, await check());
    }

    [Fact]
    public void TargetStillFocusedCheck_WithoutACapturedWindow_IsNull()
    {
        var (sut, _) = Create(s_editor);

        Assert.Null(StillFocusedCheck(sut, Context(null, s_editor with { WindowId = null })));
    }

    private static Func<Task<bool>>? StillFocusedCheck(DictationOrchestrator sut, RecordingContext context)
    {
        return (Func<Task<bool>>?)typeof(DictationOrchestrator)
            .GetMethod("TargetStillFocusedCheck", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(sut, [context]);
    }

    private static readonly AtSpiElementRef s_field = new("app", "/field1");

    private static void SetFocusedField(DictationOrchestrator sut, AtSpiElementRef focused, bool learningConsent = true)
    {
        var client = new Mock<IAtSpiEventClient>(MockBehavior.Strict);
        client.SetupGet(c => c.ConnectionId).Returns(0);
        client.SetupGet(c => c.IsRunning).Returns(true);
        client.SetupGet(c => c.CurrentFocusedElement).Returns(focused);
        var settings = new Mock<ISettingsService>();
        settings.SetupGet(s => s.Current).Returns(new AppSettings { TargetAppCorrectionLearningEnabled = learningConsent });
        typeof(DictationOrchestrator).GetField("_atSpiClient", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sut, client.Object);
        typeof(DictationOrchestrator).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sut, settings.Object);
    }

    private static (DictationOrchestrator Sut, Mock<IActiveWindowProvider> Provider) Create(ActiveWindowSnapshot? current)
    {
        var sut = (DictationOrchestrator)RuntimeHelpers.GetUninitializedObject(typeof(DictationOrchestrator));
        var provider = new Mock<IActiveWindowProvider>();
        provider.Setup(p => p.IsApplicable()).Returns(true);
        provider.Setup(p => p.TryGetActiveWindowAsync(It.IsAny<CancellationToken>())).ReturnsAsync(current);
        var runner = new FakeProcessRunner();
        var activeWindow = new ActiveWindowService([provider.Object], new AtSpiUrlExtractor(runner), runner);
        typeof(DictationOrchestrator).GetField("_activeWindow", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sut, activeWindow);
        return (sut, provider);
    }

    private static RecordingContext Context(string? windowId, ActiveWindowSnapshot? targetWindow)
    {
        return new RecordingContext(1, DateTime.UtcNow, "editor.py", "Editor", null, windowId, null, "", null,
            false, null, null, LanguageSelection.Automatic, [], CancellationToken.None)
        {
            TargetWindow = targetWindow,
        };
    }

    private static Task<bool> IsStillFocusedAsync(DictationOrchestrator sut, RecordingContext context)
    {
        return (Task<bool>)typeof(DictationOrchestrator)
            .GetMethod("IsDeliveryTargetStillFocusedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(sut, [context])!;
    }

    // Wayland without xdotool: no window id to activate, so focus is decided by the snapshot alone.
    private sealed class NoWindowIdPlatform : ITextInsertionPlatform
    {
        public bool IsClipboardSetAvailable => false;
        public bool IsPasteAvailable => false;
        public bool IsKdePlasma => false;
        public bool PrefersDirectTypingForUnknownTarget => false;
        public InsertionFailureReason LastFailureReason => InsertionFailureReason.None;
        public bool LastTypingDeliveredPartialText => false;
        public Task<string?> TryGetClipboardTextAsync() => Task.FromResult<string?>(null);
        public Task<bool> SetClipboardTextAsync(string text) => Task.FromResult(false);
        public Task<bool> ClipboardHasNonTextFormatsAsync() => Task.FromResult(false);
        public Task DelayAsync(TimeSpan delay) => Task.CompletedTask;
        public string? GetActiveWindowId() => null;
        public Task<bool> ActivateWindowAsync(string windowId) => Task.FromResult(false);
        public Task<bool> SendPasteAsync(bool useTerminalShortcut = false) => Task.FromResult(false);
        public Task<bool> TypeTextAsync(string text) => Task.FromResult(false);
        public Task<bool> SendCopyAsync(bool useTerminalShortcut) => Task.FromResult(false);
        public Task<bool> SendEnterAsync() => Task.FromResult(false);
    }
}
