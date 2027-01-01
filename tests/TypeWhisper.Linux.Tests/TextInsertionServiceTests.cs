using System.Diagnostics;
using System.Reflection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.Linux.Services.Insertion;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class TextInsertionServiceTests
{
    [Theory]
    [InlineData(true, true, true, TextInsertionStrategy.ClipboardPaste)]
    [InlineData(true, true, true, TextInsertionStrategy.DirectTyping)]
    [InlineData(true, null, true, TextInsertionStrategy.ClipboardPaste)]
    [InlineData(true, null, true, TextInsertionStrategy.DirectTyping)]
    [InlineData(true, false, false, TextInsertionStrategy.ClipboardPaste)]
    [InlineData(true, false, false, TextInsertionStrategy.DirectTyping)]
    [InlineData(true, false, null, TextInsertionStrategy.ClipboardPaste)]
    [InlineData(true, false, null, TextInsertionStrategy.DirectTyping)]
    [InlineData(false, true, true, TextInsertionStrategy.ClipboardPaste)]
    [InlineData(false, true, true, TextInsertionStrategy.DirectTyping)]
    [InlineData(false, null, true, TextInsertionStrategy.ClipboardPaste)]
    [InlineData(false, null, true, TextInsertionStrategy.DirectTyping)]
    [InlineData(false, false, false, TextInsertionStrategy.ClipboardPaste)]
    [InlineData(false, false, false, TextInsertionStrategy.DirectTyping)]
    [InlineData(false, false, null, TextInsertionStrategy.ClipboardPaste)]
    [InlineData(false, false, null, TextInsertionStrategy.DirectTyping)]
    public async Task LockedField_RevalidatesEligibilityBeforeInsertion(
        bool initiallyFocused, bool? password, bool? editable, TextInsertionStrategy strategy)
    {
        var target = new AtSpiElementRef("app", "/field");
        var client = new FakeAtSpiEventClient
        {
            FocusedResult = initiallyFocused,
            PasswordResult = password,
            EditableResult = editable,
            CurrentFocusedElement = initiallyFocused ? target : new AtSpiElementRef("app", "/other"),
        };
        client.OnGrabFocus = () =>
        {
            client.FocusedResult = true;
            client.CurrentFocusedElement = target;
        };
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(platform, atSpiClient: client);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", Strategy: strategy,
            LockedFocusTarget: new LockedFocusTarget(target)
        ));

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.LockedFieldUnavailable, sut.LastFailureReason);
        Assert.Equal("dictated", platform.Clipboard);
        Assert.False(platform.PasteSent);
        Assert.Null(platform.TypedText);
        Assert.Equal(initiallyFocused ? 0 : 1, client.GrabFocusCount);
    }

    [Theory]
    [InlineData(TextInsertionStrategy.ClipboardPaste, false)]
    [InlineData(TextInsertionStrategy.DirectTyping, false)]
    [InlineData(TextInsertionStrategy.ClipboardPaste, true)]
    [InlineData(TextInsertionStrategy.DirectTyping, true)]
    public async Task LockedField_AnotherSessionRecording_NeverGrabsFocus(
        TextInsertionStrategy strategy, bool initiallyFocused)
    {
        var target = new AtSpiElementRef("app", "/field");
        var client = new FakeAtSpiEventClient
        {
            FocusedResult = initiallyFocused,
            CurrentFocusedElement = initiallyFocused ? target : new AtSpiElementRef("app", "/other"),
        };
        client.OnGrabFocus = () =>
        {
            client.FocusedResult = true;
            client.CurrentFocusedElement = target;
        };
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(
            platform, isAnotherSessionRecording: static () => true, atSpiClient: client);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", Strategy: strategy,
            LockedFocusTarget: new LockedFocusTarget(target)
        ));

        Assert.Equal(0, client.GrabFocusCount);
        if (initiallyFocused)
        {
            Assert.Equal(strategy == TextInsertionStrategy.DirectTyping
                ? InsertionResult.Typed : InsertionResult.Pasted, result);
            Assert.Equal(InsertionFailureReason.None, sut.LastFailureReason);
        }
        else
        {
            Assert.Equal(InsertionResult.CopiedToClipboard, result);
            Assert.Equal(InsertionFailureReason.LockedFieldUnavailable, sut.LastFailureReason);
            Assert.Equal("dictated", platform.Clipboard);
            Assert.Null(platform.TypedText);
            Assert.False(platform.PasteSent);
        }
    }

    [Theory]
    [InlineData(TextInsertionStrategy.ClipboardPaste)]
    [InlineData(TextInsertionStrategy.DirectTyping)]
    public async Task LockedField_WithoutLearningConsent_InsertsWithoutTouchingTheField(
        TextInsertionStrategy strategy)
    {
        var events = new List<string>();
        var client = new FakeAtSpiEventClient
        {
            FocusedResult = false,
            OnFocusRead = () => events.Add("focus-read"),
        };
        client.OnGrabFocus = () => client.FocusedResult = true;
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(
            platform, atSpiClient: client, learningConsent: static () => false);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", Strategy: strategy,
            LockedFocusTarget: new LockedFocusTarget(new AtSpiElementRef("app", "/field"))
        ));

        Assert.Equal(strategy == TextInsertionStrategy.DirectTyping
            ? InsertionResult.Typed : InsertionResult.Pasted, result);
        Assert.Equal(InsertionFailureReason.None, sut.LastFailureReason);
        Assert.Equal(0, client.GrabFocusCount);
        Assert.Empty(events);
    }

    [Fact]
    public async Task LockedField_ConsentWithdrawnDuringWindowFocus_InsertsWithoutTouchingTheField()
    {
        var consent = true;
        var events = new List<string>();
        var client = new FakeAtSpiEventClient
        {
            FocusedResult = false,
            OnFocusRead = () => events.Add("focus-read"),
        };
        client.OnGrabFocus = () => client.FocusedResult = true;
        var platform = new FakeTextInsertionPlatform
        {
            OnActivateWindow = () => consent = false,
        };
        var sut = new TextInsertionService(
            platform, atSpiClient: client, learningConsent: () => consent);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", TargetWindowId: "w1", Strategy: TextInsertionStrategy.DirectTyping,
            LockedFocusTarget: new LockedFocusTarget(new AtSpiElementRef("app", "/field"))
        ));

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal(0, client.GrabFocusCount);
        Assert.Empty(events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockedField_ConsentWithdrawnAfterFirstFocusRead_MakesNoFurtherAtSpiCalls(bool initiallyFocused)
    {
        var consent = true;
        var client = new FakeAtSpiEventClient
        {
            FocusedResult = initiallyFocused,
            OnFocusRead = () => consent = false,
        };
        client.OnGrabFocus = () => client.FocusedResult = true;
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(
            platform, atSpiClient: client, learningConsent: () => consent);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", Strategy: TextInsertionStrategy.DirectTyping,
            LockedFocusTarget: new LockedFocusTarget(new AtSpiElementRef("app", "/field"))
        ));

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal(InsertionFailureReason.None, sut.LastFailureReason);
        Assert.Equal(1, client.FocusReadCount);
        Assert.Equal(0, client.GrabFocusCount);
        Assert.Equal(0, client.EligibilityReadCount);
    }

    [Fact]
    public async Task LockedField_ConsentWithdrawnAfterGrab_MakesNoFurtherAtSpiCalls()
    {
        var consent = true;
        var client = new FakeAtSpiEventClient { FocusedResult = false };
        client.OnGrabFocus = () =>
        {
            client.FocusedResult = true;
            consent = false;
        };
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(
            platform, atSpiClient: client, learningConsent: () => consent);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", Strategy: TextInsertionStrategy.DirectTyping,
            LockedFocusTarget: new LockedFocusTarget(new AtSpiElementRef("app", "/field"))
        ));

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal(InsertionFailureReason.None, sut.LastFailureReason);
        Assert.Equal(1, client.GrabFocusCount);
        Assert.Equal(1, client.FocusReadCount);
        Assert.Equal(0, client.EligibilityReadCount);
    }

    [Fact]
    public async Task LockedField_ConsentWithdrawnDuringEligibilityRead_SkipsTheEditableRead()
    {
        var consent = true;
        var target = new AtSpiElementRef("app", "/field");
        var client = new FakeAtSpiEventClient
        {
            CurrentFocusedElement = target,
            FocusedResult = true,
            OnPasswordRead = () => consent = false,
        };
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(
            platform, atSpiClient: client, learningConsent: () => consent);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", Strategy: TextInsertionStrategy.DirectTyping,
            LockedFocusTarget: new LockedFocusTarget(target)
        ));

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal(InsertionFailureReason.None, sut.LastFailureReason);
        Assert.Equal(1, client.EligibilityReadCount);
        Assert.Equal(0, client.GrabFocusCount);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(null, true)]
    [InlineData(false, false)]
    [InlineData(false, null)]
    public async Task LockedField_UnsafeVerdictDuringConsentWithdrawalPreventsInput(bool? password, bool? editable)
    {
        var consent = true;
        var target = new AtSpiElementRef("app", "/field");
        var client = new FakeAtSpiEventClient
        {
            CurrentFocusedElement = target,
            PasswordResult = password,
            EditableResult = editable,
            OnPasswordRead = () => consent = password == false,
            OnEditableRead = () => consent = false,
        };
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(platform, atSpiClient: client, learningConsent: () => consent);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", Strategy: TextInsertionStrategy.DirectTyping, AutoEnter: true,
            LockedFocusTarget: new LockedFocusTarget(target)
        ));

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal("dictated", platform.Clipboard);
        Assert.Null(platform.TypedText);
        Assert.False(platform.PasteSent);
        Assert.False(platform.EnterSent);
        Assert.Equal(password == false ? 2 : 1, client.EligibilityReadCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockedField_WithoutLearningConsent_IgnoresAnUnavailableTarget(bool autoEnter)
    {
        var client = new FakeAtSpiEventClient();
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(
            platform, atSpiClient: client, learningConsent: static () => false);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            autoEnter ? "" : "dictated", AutoEnter: autoEnter, Strategy: TextInsertionStrategy.DirectTyping,
            LockedFocusTarget: new LockedFocusTarget(null)
        ));

        Assert.Equal(autoEnter ? InsertionResult.ActionHandled : InsertionResult.Typed, result);
        if (autoEnter)
        {
            Assert.True(platform.EnterSent);
        }

        Assert.Equal(InsertionFailureReason.None, sut.LastFailureReason);
        Assert.Equal(0, client.GrabFocusCount);
    }

    [Theory]
    [InlineData(false, TextInsertionStrategy.ClipboardPaste)]
    [InlineData(false, TextInsertionStrategy.DirectTyping)]
    [InlineData(true, TextInsertionStrategy.ClipboardPaste)]
    [InlineData(true, TextInsertionStrategy.DirectTyping)]
    public async Task WindowOnlyLock_TargetWindowFocused_Inserts(bool hasFocusedElement, TextInsertionStrategy strategy)
    {
        var client = new FakeAtSpiEventClient
        {
            CurrentFocusedElement = hasFocusedElement ? new AtSpiElementRef("app", "/frame") : null,
        };
        var platform = new FakeTextInsertionPlatform { ActiveWindowId = "target" };
        var sut = new TextInsertionService(platform, atSpiClient: client);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", TargetWindowId: "target", Strategy: strategy,
            LockedFocusTarget: LockedFocusTarget.Window
        ));

        Assert.Equal(strategy == TextInsertionStrategy.DirectTyping
            ? InsertionResult.Typed : InsertionResult.Pasted, result);
        Assert.Equal(InsertionFailureReason.None, sut.LastFailureReason);
        Assert.Equal(hasFocusedElement ? 1 : 0, client.EligibilityReadCount);
        Assert.Equal(0, client.FocusReadCount);
        Assert.Equal(0, client.GrabFocusCount);
    }

    [Theory]
    [InlineData(TextInsertionStrategy.ClipboardPaste)]
    [InlineData(TextInsertionStrategy.DirectTyping)]
    public async Task WindowOnlyLock_FocusLeftTheTargetWindow_LeavesTextOnClipboard(TextInsertionStrategy strategy)
    {
        var platform = new FakeTextInsertionPlatform { ActiveWindowId = "target" };
        platform.OnDelay = _ => platform.ActiveWindowId = "other";
        var sut = new TextInsertionService(platform, atSpiClient: new FakeAtSpiEventClient());

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", TargetWindowId: "target", Strategy: strategy,
            LockedFocusTarget: LockedFocusTarget.Window
        ));

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.LockedFieldUnavailable, sut.LastFailureReason);
        Assert.Equal("dictated", platform.Clipboard);
        Assert.False(platform.PasteSent);
        Assert.Null(platform.TypedText);
    }

    // Like a locked field, the window is restored before input, so another window focused at stop never receives the text.
    [Theory]
    [InlineData(TextInsertionStrategy.ClipboardPaste)]
    [InlineData(TextInsertionStrategy.DirectTyping)]
    public async Task WindowOnlyLock_AnotherWindowFocusedAtStop_RestoresTheStartWindowAndInserts(TextInsertionStrategy strategy)
    {
        var activated = false;
        bool? activatedBeforeInput = null;
        var platform = new FakeTextInsertionPlatform
        {
            ActiveWindowId = "other",
            OnActivateWindow = () => activated = true,
            OnPasteSent = () => activatedBeforeInput = activated,
            OnTypeText = () => activatedBeforeInput = activated,
        };
        var sut = new TextInsertionService(platform, atSpiClient: new FakeAtSpiEventClient());

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", TargetWindowId: "target", Strategy: strategy,
            LockedFocusTarget: LockedFocusTarget.Window
        ));

        Assert.Equal(strategy == TextInsertionStrategy.DirectTyping
            ? InsertionResult.Typed : InsertionResult.Pasted, result);
        Assert.Equal(1, platform.ActivationAttemptCount);
        Assert.Equal("target", platform.ActiveWindowId);
        Assert.True(activatedBeforeInput);
    }

    [Fact]
    public async Task WindowOnlyLock_StartWindowCannotBeRestored_LeavesTextOnClipboard()
    {
        var platform = new FakeTextInsertionPlatform { ActiveWindowId = "other", ActivateSucceeds = false };
        var sut = new TextInsertionService(platform, atSpiClient: new FakeAtSpiEventClient());

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", TargetWindowId: "target", Strategy: TextInsertionStrategy.ClipboardPaste,
            LockedFocusTarget: LockedFocusTarget.Window
        ));

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.FocusFailed, sut.LastFailureReason);
        Assert.Equal("dictated", platform.Clipboard);
        Assert.False(platform.PasteSent);
    }

    [Theory]
    [InlineData(true, TextInsertionStrategy.ClipboardPaste)]
    [InlineData(true, TextInsertionStrategy.DirectTyping)]
    [InlineData(null, TextInsertionStrategy.ClipboardPaste)]
    [InlineData(null, TextInsertionStrategy.DirectTyping)]
    public async Task WindowOnlyLock_PasswordFieldFocused_LeavesTextOnClipboard(
        bool? password, TextInsertionStrategy strategy)
    {
        var client = new FakeAtSpiEventClient
        {
            CurrentFocusedElement = new AtSpiElementRef("app", "/password"),
            PasswordResult = password,
        };
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(platform, atSpiClient: client);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", Strategy: strategy, LockedFocusTarget: LockedFocusTarget.Window
        ));

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.LockedFieldUnavailable, sut.LastFailureReason);
        Assert.Equal("dictated", platform.Clipboard);
        Assert.False(platform.PasteSent);
        Assert.Null(platform.TypedText);
    }

    [Fact]
    public async Task WindowOnlyLock_WaylandReportsNoActiveId_LeavesTheWindowCheckToTheCaller()
    {
        var platform = new FakeTextInsertionPlatform { ActiveWindowId = null };
        var sut = new TextInsertionService(platform, atSpiClient: new FakeAtSpiEventClient());

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", TargetWindowId: "xwayland-id", Strategy: TextInsertionStrategy.ClipboardPaste,
            LockedFocusTarget: LockedFocusTarget.Window
        ));

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal(InsertionFailureReason.None, sut.LastFailureReason);
    }

    public enum WindowOnlyCheckRace
    {
        ListenerAlreadyStopped,
        ListenerStopsDuringRoleRead,
        FieldFocusMovesDuringRoleRead,
        WindowFocusMovesDuringRoleRead,
        FieldGainsFocusDuringWindowProbe,
    }

    [Theory]
    [InlineData(WindowOnlyCheckRace.ListenerAlreadyStopped)]
    [InlineData(WindowOnlyCheckRace.ListenerStopsDuringRoleRead)]
    [InlineData(WindowOnlyCheckRace.FieldFocusMovesDuringRoleRead)]
    [InlineData(WindowOnlyCheckRace.WindowFocusMovesDuringRoleRead)]
    [InlineData(WindowOnlyCheckRace.FieldGainsFocusDuringWindowProbe)]
    public async Task WindowOnlyLock_StateChangesAroundTheCheck_LeaveTextOnClipboard(WindowOnlyCheckRace race)
    {
        var platform = new FakeTextInsertionPlatform { ActiveWindowId = "target" };
        var client = new FakeAtSpiEventClient
        {
            IsRunning = race is not WindowOnlyCheckRace.ListenerAlreadyStopped,
            CurrentFocusedElement = race is WindowOnlyCheckRace.FieldGainsFocusDuringWindowProbe
                ? null
                : new AtSpiElementRef("app", "/frame"),
        };
        var windowProbes = 0;
        // The first probe is the window focus step; the second is the lock's final window check.
        platform.OnGetActiveWindowId = () =>
        {
            if (++windowProbes == 2 && race is WindowOnlyCheckRace.FieldGainsFocusDuringWindowProbe)
            {
                client.CurrentFocusedElement = new AtSpiElementRef("app", "/password");
            }
        };
        client.OnPasswordRead = () =>
        {
            switch (race)
            {
                case WindowOnlyCheckRace.ListenerStopsDuringRoleRead:
                    client.IsRunning = false;
                    break;
                case WindowOnlyCheckRace.FieldFocusMovesDuringRoleRead:
                    client.CurrentFocusedElement = new AtSpiElementRef("app", "/password");
                    break;
                case WindowOnlyCheckRace.WindowFocusMovesDuringRoleRead:
                    platform.ActiveWindowId = "other";
                    break;
                case WindowOnlyCheckRace.ListenerAlreadyStopped:
                case WindowOnlyCheckRace.FieldGainsFocusDuringWindowProbe:
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(race), race, null);
            }
        };
        var sut = new TextInsertionService(platform, atSpiClient: client);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", TargetWindowId: "target", Strategy: TextInsertionStrategy.ClipboardPaste,
            LockedFocusTarget: LockedFocusTarget.Window
        ));

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.LockedFieldUnavailable, sut.LastFailureReason);
        Assert.False(platform.PasteSent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WindowOnlyLock_RechecksCompositorFocusBeforeInput(bool stillFocused)
    {
        var checks = 0;
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(platform, atSpiClient: new FakeAtSpiEventClient());

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", Strategy: TextInsertionStrategy.ClipboardPaste,
            LockedFocusTarget: LockedFocusTarget.Window with
            {
                IsWindowStillFocused = () =>
                {
                    checks++;
                    return Task.FromResult(stillFocused);
                },
            }
        ));

        Assert.Equal(1, checks);
        Assert.Equal(stillFocused ? InsertionResult.Pasted : InsertionResult.CopiedToClipboard, result);
        Assert.Equal(stillFocused, platform.PasteSent);
        Assert.Equal(stillFocused ? InsertionFailureReason.None : InsertionFailureReason.LockedFieldUnavailable,
            sut.LastFailureReason);
    }

    [Fact]
    public async Task WindowOnlyLock_ConsentWithdrawnDuringPasswordCheck_InsertsAsIfUnlocked()
    {
        var consent = true;
        var client = new FakeAtSpiEventClient
        {
            CurrentFocusedElement = new AtSpiElementRef("app", "/password"),
            PasswordResult = true,
            OnPasswordRead = () => consent = false,
        };
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(platform, atSpiClient: client, learningConsent: () => consent);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", Strategy: TextInsertionStrategy.ClipboardPaste, LockedFocusTarget: LockedFocusTarget.Window
        ));

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal(InsertionFailureReason.None, sut.LastFailureReason);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(null, false)]
    public async Task WindowOnlyLock_EnterOnly_SendsEnterOnlyOutsidePasswordFields(bool? password, bool expectEnter)
    {
        var client = new FakeAtSpiEventClient
        {
            CurrentFocusedElement = new AtSpiElementRef("app", "/field"),
            PasswordResult = password,
        };
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(platform, atSpiClient: client);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "", AutoEnter: true, LockedFocusTarget: LockedFocusTarget.Window
        ));

        Assert.Equal(expectEnter ? InsertionResult.ActionHandled : InsertionResult.NoText, result);
        Assert.Equal(expectEnter, platform.EnterSent);
        Assert.Equal(expectEnter ? InsertionFailureReason.None : InsertionFailureReason.LockedFieldUnavailable,
            sut.LastFailureReason);
    }

    [Fact]
    public async Task EnterOnly_SkipsEnterWhenTheWindowLosesFocusDuringFieldRestoration()
    {
        var focused = true;
        var client = new FakeAtSpiEventClient { FocusedResult = false };
        client.OnGrabFocus = () =>
        {
            client.FocusedResult = true;
            client.CurrentFocusedElement = new AtSpiElementRef("app", "/field");
            focused = false;
        };
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(platform, atSpiClient: client);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "", AutoEnter: true, LockedFocusTarget: new LockedFocusTarget(new AtSpiElementRef("app", "/field")),
            TargetStillFocused: () => Task.FromResult(focused)
        ));

        Assert.Equal(1, client.GrabFocusCount);
        Assert.Equal(InsertionResult.ActionFailed, result);
        Assert.False(platform.EnterSent);
    }

    [Fact]
    public async Task EnterOnly_ConsentWithdrawnDuringRestore_StillSendsEnter()
    {
        var consent = true;
        var client = new FakeAtSpiEventClient
        {
            FocusedResult = false,
            OnFocusRead = () => consent = false,
        };
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(
            platform, atSpiClient: client, learningConsent: () => consent);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "", AutoEnter: true,
            LockedFocusTarget: new LockedFocusTarget(new AtSpiElementRef("app", "/field"))
        ));

        Assert.Equal(InsertionResult.ActionHandled, result);
        Assert.True(platform.EnterSent);
        Assert.Equal(InsertionFailureReason.None, sut.LastFailureReason);
        Assert.Equal(0, client.GrabFocusCount);
    }

    // Another window has focus until the locked field is grabbed back.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnterOnly_ChecksTheWindowAfterRestoringTheLockedField(bool grabBringsWindowBack)
    {
        var focused = false;
        var client = new FakeAtSpiEventClient { FocusedResult = false };
        client.OnGrabFocus = () =>
        {
            client.FocusedResult = true;
            client.CurrentFocusedElement = new AtSpiElementRef("app", "/field");
            focused = grabBringsWindowBack;
        };
        var platform = new FakeTextInsertionPlatform();

        await new TextInsertionService(platform, atSpiClient: client).InsertTextAsync(new TextInsertionRequest(
            "", AutoEnter: true, LockedFocusTarget: new LockedFocusTarget(new AtSpiElementRef("app", "/field")),
            TargetStillFocused: () => Task.FromResult(focused)
        ));

        Assert.Equal(grabBringsWindowBack, platform.EnterSent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnterOnly_UnrestorableLockedField_DoesNotSendEnter(bool hasElement)
    {
        var client = new FakeAtSpiEventClient { FocusedResult = false, GrabFocusResult = false };
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(platform, atSpiClient: client);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "", AutoEnter: true,
            LockedFocusTarget: new LockedFocusTarget(hasElement ? new AtSpiElementRef("app", "/field") : null)
        ));

        Assert.Equal(InsertionResult.NoText, result);
        Assert.Equal(InsertionFailureReason.LockedFieldUnavailable, sut.LastFailureReason);
        Assert.False(platform.EnterSent);
        Assert.False(platform.PasteSent);
        Assert.Equal(hasElement ? 1 : 0, client.GrabFocusCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockedField_RestoresFocusBeforePaste(bool initiallyFocused)
    {
        var order = new List<string>();
        var target = new AtSpiElementRef("app", "/field");
        var client = new FakeAtSpiEventClient
        {
            FocusedResult = initiallyFocused,
            CurrentFocusedElement = initiallyFocused ? target : new AtSpiElementRef("app", "/other"),
        };
        client.OnGrabFocus = () =>
        {
            order.Add("grab");
            client.FocusedResult = true;
            client.CurrentFocusedElement = target;
        };
        var platform = new FakeTextInsertionPlatform
        {
            OnPasteSent = () => order.Add("paste"),
            OnDelay = delay =>
            {
                if (delay == TimeSpan.FromMilliseconds(100))
                {
                    order.Add("settle");
                }
            },
        };
        var sut = new TextInsertionService(platform, atSpiClient: client);
        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", LockedFocusTarget: new LockedFocusTarget(target)
        ));
        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal(initiallyFocused ? 0 : 1, client.GrabFocusCount);
        Assert.Equal(initiallyFocused ? 1 : 2, client.FocusReadCount);
        Assert.Equal<string>(
            initiallyFocused ? ["settle", "paste"] : ["settle", "grab", "settle", "paste"],
            order
        );
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(null, true, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task LockedField_Unavailable_LeavesClipboardWithoutPasting(
        bool? focused, bool grabSucceeds, bool injectClient
    )
    {
        var platform = new FakeTextInsertionPlatform();
        var client = new FakeAtSpiEventClient
        {
            FocusedResult = focused,
            GrabFocusResult = grabSucceeds,
        };
        var log = new RecordingErrorLogService();
        var sut = new TextInsertionService(platform, log, atSpiClient: injectClient ? client : null);
        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", LockedFocusTarget: new LockedFocusTarget(new AtSpiElementRef("app", "/field"))
        ));
        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.LockedFieldUnavailable, sut.LastFailureReason);
        Assert.Equal("dictated", platform.Clipboard);
        Assert.False(platform.PasteSent);
        Assert.Contains(log.AddedEntries, entry => entry.Message.Contains("field focused at recording start"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirectTyping_LockedField_RestoresBeforeTypingWithoutClipboard(bool initiallyFocused)
    {
        // Ordered log of the field gate and the keystrokes: the text may only be typed once
        // the locked field has been verified as focused.
        var events = new List<string>();
        var target = new AtSpiElementRef("app", "/field");
        var client = new FakeAtSpiEventClient
        {
            FocusedResult = initiallyFocused,
            OnFocusRead = () => events.Add("focus-read"),
            CurrentFocusedElement = initiallyFocused ? target : new AtSpiElementRef("app", "/other"),
        };
        client.OnGrabFocus = () =>
        {
            events.Add("grab-focus");
            client.FocusedResult = true;
            client.CurrentFocusedElement = target;
        };
        var platform = new FakeTextInsertionPlatform
        {
            ClipboardSetAvailable = false,
            OnDelay = _ => events.Add("delay"),
            OnTypeText = () => events.Add("type"),
        };
        var sut = new TextInsertionService(platform, atSpiClient: client);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", Strategy: TextInsertionStrategy.DirectTyping,
            LockedFocusTarget: new LockedFocusTarget(target)
        ));

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal("dictated", platform.TypedText);
        // The typing path has its own settle delay, so only the gate's events are ordered here;
        // the grab must be followed by a settle delay and a re-check before anything is typed.
        Assert.Equal(
            initiallyFocused
                ? ["focus-read", "type"]
                : ["focus-read", "grab-focus", "focus-read", "type"],
            events.Where(e => e != "delay"));
        if (!initiallyFocused)
        {
            Assert.Equal("delay", events[events.IndexOf("grab-focus") + 1]);
        }
        Assert.Equal(0, platform.SetClipboardCount);
        Assert.False(platform.PasteSent);
    }

    [Theory]
    [InlineData(TextInsertionStrategy.DirectTyping, true)]
    [InlineData(TextInsertionStrategy.DirectTyping, false)]
    [InlineData(TextInsertionStrategy.ClipboardPaste, false)]
    public async Task LockedField_UnrestorableOrNull_FallsBackToClipboard(
        TextInsertionStrategy strategy, bool hasElement)
    {
        var client = new FakeAtSpiEventClient { FocusedResult = false, GrabFocusResult = false };
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(platform, atSpiClient: client);

        var result = await sut.InsertTextAsync(new TextInsertionRequest(
            "dictated", Strategy: strategy,
            LockedFocusTarget: new LockedFocusTarget(hasElement ? new AtSpiElementRef("app", "/field") : null)
        ));

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.LockedFieldUnavailable, sut.LastFailureReason);
        Assert.Equal("dictated", platform.Clipboard);
        Assert.Null(platform.TypedText);
        Assert.False(platform.PasteSent);
        Assert.Equal(hasElement ? 1 : 0, client.FocusReadCount);
    }

    [Theory]
    [InlineData(TextInsertionStrategy.Auto, "chrome", true)]
    [InlineData(TextInsertionStrategy.Auto, "editor", true)]
    [InlineData(TextInsertionStrategy.DirectTyping, "chrome", true)]
    [InlineData(TextInsertionStrategy.ClipboardPaste, "chrome", true)]
    [InlineData(TextInsertionStrategy.DirectTyping, "chrome", false)]
    [InlineData(TextInsertionStrategy.ClipboardPaste, "chrome", false)]
    public async Task TabLock_StaleOrMissingEventFocusOverridesTheHiddenFieldsFocusedBit(
        TextInsertionStrategy strategy, string process, bool hasNewFocus)
    {
        var target = new AtSpiElementRef("browser", "/first-tab");
        var client = new FakeAtSpiEventClient
        {
            CurrentFocusedElement = hasNewFocus ? new AtSpiElementRef("browser", "/address") : null,
            FocusedResult = true,
        };
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(platform, atSpiClient: client);

        var result = await sut.InsertTextAsync(new TextInsertionRequest("private", TargetProcessName: process,
            AutoEnter: true, Strategy: strategy, LockedFocusTarget: new LockedFocusTarget(target)));

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.LockedFieldUnavailable, sut.LastFailureReason);
        Assert.Equal("private", platform.Clipboard);
        Assert.False(platform.PasteSent);
        Assert.Null(platform.TypedText);
        Assert.False(platform.EnterSent);
        Assert.Equal(0, client.GrabFocusCount);
    }

    [Theory]
    [InlineData("stopped")]
    [InlineData("role")]
    [InlineData("editable")]
    [InlineData("grab")]
    [InlineData("listener")]
    public async Task TabLock_DeliveryRequiresLiveEventFocusAfterEveryRestoreWait(string timing)
    {
        var target = new AtSpiElementRef("browser", "/first-tab");
        var other = new AtSpiElementRef("browser", "/other");
        var client = new FakeAtSpiEventClient
        {
            CurrentFocusedElement = timing == "grab" ? other : target,
            FocusedResult = timing != "grab",
            IsRunning = timing != "stopped",
        };
        client.OnGrabFocus = () => client.FocusedResult = true; // No confirming event.
        client.OnPasswordRead = () =>
        {
            if (timing == "role")
                client.CurrentFocusedElement = other;
        };
        client.OnEditableRead = () =>
        {
            switch (timing)
            {
                case "editable": client.CurrentFocusedElement = other; break;
                case "listener": client.IsRunning = false; break;
            }
        };
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(platform, atSpiClient: client);

        var result = await sut.InsertTextAsync(new TextInsertionRequest("private", AutoEnter: true,
            Strategy: TextInsertionStrategy.ClipboardPaste, LockedFocusTarget: new LockedFocusTarget(target)));

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.LockedFieldUnavailable, sut.LastFailureReason);
        Assert.Equal("private", platform.Clipboard);
        Assert.False(platform.PasteSent);
        Assert.False(platform.EnterSent);
    }

    [Fact]
    public async Task TabLock_EnterOnlyDoesNotSubmitAnotherTab()
    {
        var client = new FakeAtSpiEventClient { CurrentFocusedElement = new AtSpiElementRef("browser", "/address") };
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(platform, atSpiClient: client);

        var result = await sut.InsertTextAsync(new TextInsertionRequest("", AutoEnter: true,
            LockedFocusTarget: new LockedFocusTarget(new AtSpiElementRef("browser", "/first-tab"))));

        Assert.Equal(InsertionResult.NoText, result);
        Assert.Equal(InsertionFailureReason.LockedFieldUnavailable, sut.LastFailureReason);
        Assert.False(platform.EnterSent);
        Assert.Equal(0, platform.SetClipboardCount);
    }

    [Theory]
    [InlineData(TextInsertionStrategy.DirectTyping)]
    [InlineData(TextInsertionStrategy.ClipboardPaste)]
    public async Task TabLock_FocusLostAfterDeliverySuppressesEnterWithoutReplaying(TextInsertionStrategy strategy)
    {
        var target = new AtSpiElementRef("browser", "/first-tab");
        var client = new FakeAtSpiEventClient { CurrentFocusedElement = target };
        Action moveFocus = () => client.CurrentFocusedElement = new AtSpiElementRef("browser", "/other");
        var platform = new FakeTextInsertionPlatform { OnTypeText = moveFocus };
        var confirmation = new FakePasteConfirmationSource { Result = true, OnWait = moveFocus };
        var sut = new TextInsertionService(platform, pasteConfirmation: confirmation, atSpiClient: client);

        var result = await sut.InsertTextAsync(new TextInsertionRequest("dictated", AutoEnter: true,
            Strategy: strategy, LockedFocusTarget: new LockedFocusTarget(target)));

        Assert.Equal(strategy == TextInsertionStrategy.DirectTyping ? InsertionResult.Typed : InsertionResult.Pasted, result);
        Assert.False(platform.EnterSent);
        Assert.Equal(0, client.GrabFocusCount);
        Assert.Equal(strategy == TextInsertionStrategy.DirectTyping ? 0 : 1, platform.PasteAttemptCount);
    }

    [Fact]
    public async Task TabLock_FocusChangesWhileArmingPasteConfirmation()
    {
        var target = new AtSpiElementRef("browser", "/first-tab");
        var client = new FakeAtSpiEventClient { CurrentFocusedElement = target };
        var platform = new FakeTextInsertionPlatform();
        var confirmation = new FakePasteConfirmationSource
        {
            OnBeginWatch = () => client.CurrentFocusedElement = new AtSpiElementRef("browser", "/address"),
        };
        var sut = new TextInsertionService(platform, pasteConfirmation: confirmation, atSpiClient: client);

        var result = await sut.InsertTextAsync(new TextInsertionRequest("private", AutoEnter: true,
            Strategy: TextInsertionStrategy.ClipboardPaste, LockedFocusTarget: new LockedFocusTarget(target)));

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.LockedFieldUnavailable, sut.LastFailureReason);
        Assert.True(confirmation.LastWatch?.Disposed);
        Assert.False(platform.PasteSent);
        Assert.False(platform.EnterSent);
        Assert.Equal("private", platform.Clipboard);
    }

    [Fact]
    public async Task TabLock_AutoDoesNotAttemptAPasteIfClipboardFallbackFailed()
    {
        var client = new FakeAtSpiEventClient { CurrentFocusedElement = new AtSpiElementRef("browser", "/address") };
        var platform = new FakeTextInsertionPlatform { ClipboardSetResults = new Queue<bool>([false, true]) };
        var sut = new TextInsertionService(platform, atSpiClient: client);

        var result = await sut.InsertTextAsync(new TextInsertionRequest("private", TargetProcessName: "chrome",
            AutoEnter: true, LockedFocusTarget: new LockedFocusTarget(new AtSpiElementRef("browser", "/first-tab"))));

        Assert.Equal(InsertionResult.Failed, result);
        Assert.Equal(1, platform.SetClipboardCount);
        Assert.False(platform.PasteSent);
        Assert.Null(platform.TypedText);
        Assert.False(platform.EnterSent);
    }

    [Fact]
    public async Task TabLock_LostFocusStopsPasteRetries()
    {
        var target = new AtSpiElementRef("browser", "/first-tab");
        var client = new FakeAtSpiEventClient { CurrentFocusedElement = target };
        var platform = new FakeTextInsertionPlatform { PasteResults = new Queue<bool>([false, true]) };
        platform.OnPasteSent = () => platform.OnDelay = _ => client.CurrentFocusedElement = null;
        var sut = new TextInsertionService(platform, atSpiClient: client);

        var result = await sut.InsertTextAsync(new TextInsertionRequest("private", AutoEnter: true,
            Strategy: TextInsertionStrategy.ClipboardPaste, LockedFocusTarget: new LockedFocusTarget(target)));

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.LockedFieldUnavailable, sut.LastFailureReason);
        Assert.Equal(1, platform.PasteAttemptCount);
        Assert.False(platform.EnterSent);
        Assert.Equal("private", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_successful_auto_paste_restores_previous_clipboard()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal("previous", platform.Clipboard);
        Assert.True(platform.PasteSent);
        Assert.Equal(1, platform.PasteAttemptCount);
    }

    [Fact]
    public async Task InsertTextAsync_preserve_clipboard_off_leaves_pasted_text_on_clipboard()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
        };
        var confirmation = new FakePasteConfirmationSource { Result = true };
        var sut = new TextInsertionService(
            platform,
            pasteConfirmation: confirmation,
            preserveClipboard: static () => false
        );

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal("new text", platform.Clipboard);
        Assert.Equal(1, platform.SetClipboardCount);
        Assert.NotNull(confirmation.LastWatch);
        Assert.True(confirmation.LastWatch.Disposed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InsertTextAsync_preserve_clipboard_is_read_after_the_delivery_gate(bool preserve)
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
        };
        var preserveClipboard = !preserve;
        var confirmation = new FakePasteConfirmationSource
        {
            Result = true,
            OnWait = () => preserveClipboard = preserve,
        };
        var sut = new TextInsertionService(
            platform,
            pasteConfirmation: confirmation,
            preserveClipboard: () => preserveClipboard
        );

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal(preserve ? "previous" : "new text", platform.Clipboard);
    }

    [Theory]
    [InlineData("previous")]
    [InlineData(null)]
    public async Task InsertTextAsync_preserve_clipboard_off_skips_rich_restore_without_logging(string? previous)
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = previous,
            ClipboardHasNonTextFormats = true,
            RichFormats = [new ClipboardFormatData("text/html", "<p>previous</p>"u8.ToArray())],
            PasteSucceeds = true,
        };
        var confirmation = new FakePasteConfirmationSource { Result = true };
        var errorLog = new RecordingErrorLogService();
        var sut = new TextInsertionService(
            platform,
            errorLog,
            confirmation,
            preserveClipboard: static () => false
        );

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal("new text", platform.Clipboard);
        Assert.Null(platform.RestoredRichFormats);
        Assert.Empty(errorLog.AddedEntries);
    }

    [Fact]
    public async Task InsertTextAsync_preserve_clipboard_off_does_not_log_unrestorable_nontext_clipboard()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = null,
            ClipboardHasNonTextFormats = true,
            PasteSucceeds = true,
        };
        var errorLog = new RecordingErrorLogService();
        var sut = new TextInsertionService(platform, errorLog, preserveClipboard: static () => false);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal("new text", platform.Clipboard);
        Assert.Empty(errorLog.AddedEntries);
    }

    [Fact]
    public async Task InsertTextAsync_preserve_clipboard_off_still_restores_after_unsent_terminal_paste()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ActiveWindowId = "other",
            ActivateSucceeds = false,
        };
        var sut = new TextInsertionService(platform, preserveClipboard: static () => false);

        var result = await sut.InsertTextAsync("line1\nline2", true, "term-window", "konsole");

        Assert.Equal(InsertionResult.Failed, result);
        Assert.False(platform.PasteSent);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_retries_failed_paste_before_fallback()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = false,
        };
        var confirmation = new FakePasteConfirmationSource { Result = true };
        var sut = new TextInsertionService(platform, pasteConfirmation: confirmation);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal("new text", platform.Clipboard);
        Assert.True(platform.PasteSent);
        Assert.Equal(3, platform.PasteAttemptCount);
        // The pre-armed watch is dropped unconsulted when the paste never went out.
        Assert.NotNull(confirmation.LastWatch);
        Assert.False(confirmation.LastWatch.WaitCalled);
        Assert.True(confirmation.LastWatch.Disposed);
    }

    [Fact]
    public async Task InsertTextAsync_successful_retry_restores_previous_clipboard()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteResults = new Queue<bool>([false, false, true]),
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal("previous", platform.Clipboard);
        Assert.Equal(3, platform.PasteAttemptCount);
    }

    [Fact]
    public async Task InsertTextAsync_focus_leaving_the_target_before_a_paste_retry_stops_and_keeps_the_text()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteResults = new Queue<bool>([false, true]),
        };
        var sut = new TextInsertionService(platform);

        // Focus leaves after the first paste attempt, regardless of how often focus is checked.
        var result = await sut.InsertTextAsync(
            new TextInsertionRequest("new text", TargetStillFocused: () => Task.FromResult(!platform.PasteSent))
        );

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.FocusFailed, sut.LastFailureReason);
        Assert.Equal(1, platform.PasteAttemptCount);
        Assert.Equal("new text", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_terminal_multiline_target_focus_refusal_keeps_the_dictation_on_the_clipboard()
    {
        var platform = new FakeTextInsertionPlatform { Clipboard = "previous" };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            new TextInsertionRequest("line1\nline2", TargetProcessName: "konsole", TargetStillFocused: () => Task.FromResult(false))
        );

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.FocusFailed, sut.LastFailureReason);
        Assert.False(platform.PasteSent);
        Assert.Equal("line1\nline2", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_terminal_multiline_focus_leaving_before_a_retry_keeps_the_dictation_on_the_clipboard()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteResults = new Queue<bool>([false, true]),
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            new TextInsertionRequest("line1\nline2", TargetProcessName: "konsole",
                TargetStillFocused: () => Task.FromResult(!platform.PasteSent))
        );

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(1, platform.PasteAttemptCount);
        Assert.Equal("line1\nline2", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_verifies_clipboard_serves_before_paste_and_retries_read()
    {
        // wl-copy's serving child isn't up yet: the first verify read still returns the
        // OLD clipboard. The bounded verify loop must retry the read (not the write) and
        // proceed once the clipboard serves the new text.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            ClipboardReadResults = new Queue<string?>(
                [
                    "previous", // snapshot of the user's clipboard
                    "previous", // verify attempt 1 — wl-copy not serving yet
                    "new text", // verify attempt 2 — serving
                ]
            ),
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal(1, platform.PasteAttemptCount);
        // One inter-attempt verify delay ran; no second clipboard write was needed
        // before the paste (initial set + post-paste restore only).
        Assert.Contains(TimeSpan.FromMilliseconds(40), platform.Delays);
        Assert.Equal(2, platform.SetClipboardCount);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_verify_failure_resets_clipboard_once_then_proceeds()
    {
        // The whole first verify pass fails (wl-copy died before serving); the one
        // re-set + re-verify recovers and the paste still goes out.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            ClipboardReadResults = new Queue<string?>(
                [
                    "previous", // snapshot
                    "previous", "previous", "previous", "previous", // verify pass 1 — all stale
                    "new text", // verify pass 2 after the re-set — serving
                ]
            ),
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal(1, platform.PasteAttemptCount);
        // initial set + one verify re-set + post-paste restore
        Assert.Equal(3, platform.SetClipboardCount);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_verify_never_serves_skips_paste_and_falls_back_to_clipboard()
    {
        // A silently broken wl-copy means Ctrl+V would paste the user's stale previous
        // clipboard. The verify gate must swallow the paste entirely and report the
        // clipboard fallback instead.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            ClipboardReadResults = new Queue<string?>(
                [
                    "previous", // snapshot
                    "previous", "previous", "previous", "previous", // verify pass 1
                    "previous", "previous", "previous", "previous", // verify pass 2 after re-set
                ]
            ),
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.False(platform.PasteSent);
        // initial set + the single re-set retry — no restore write after the fallback
        Assert.Equal(2, platform.SetClipboardCount);
    }

    [Fact]
    public async Task InsertTextAsync_confirmed_paste_restores_immediately_without_floor_delay()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
        };
        var confirmation = new FakePasteConfirmationSource { Result = true };
        var sut = new TextInsertionService(platform, pasteConfirmation: confirmation);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.NotNull(confirmation.LastWatch);
        Assert.True(confirmation.LastWatch.WaitCalled);
        Assert.True(confirmation.LastWatch.Disposed);
        Assert.Equal("previous", platform.Clipboard);
        // Positive confirmation must skip the fixed restore floor entirely.
        Assert.DoesNotContain(TimeSpan.FromMilliseconds(500), platform.Delays);
        Assert.DoesNotContain(TimeSpan.FromMilliseconds(600), platform.Delays);
    }

    [Fact]
    public async Task InsertTextAsync_arms_paste_watch_before_sending_ctrl_v()
    {
        // Regression guard for the timing bug: the confirmer used to subscribe inside
        // the restore step — AFTER Ctrl+V — so the paste's text-changed had already
        // fired unobserved and every restore burned the full confirmation timeout.
        var order = new List<string>();
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            OnPasteSent = () => order.Add("ctrl-v"),
        };
        var confirmation = new FakePasteConfirmationSource
        {
            Result = true,
            OnBeginWatch = () => order.Add("begin-watch"),
        };
        var sut = new TextInsertionService(platform, pasteConfirmation: confirmation);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal(["begin-watch", "ctrl-v"], order);
        Assert.Equal("new text", confirmation.LastExpectedText);
    }

    [Fact]
    public async Task InsertTextAsync_text_changed_during_paste_is_latched_and_confirms_immediately()
    {
        // End-to-end through the real AtSpiPasteConfirmation: the target's text-changed
        // arrives while Ctrl+V is being processed — before the restore step ever awaits
        // the watch. The pre-armed watch must have latched it, so the restore confirms
        // instantly instead of waiting out the timeout and then floor-delaying anyway.
        var targetElement = new AtSpiElementRef(":1.7", "/org/a11y/atspi/accessible/42");
        var client = new FakeAtSpiEventClient
        {
            CurrentFocusedElement = targetElement,
            TextByElement = { [targetElement] = "Prefix new text suffix" },
        };
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            OnPasteSent = () => client.RaiseTextChanged(targetElement),
        };
        var sut = new TextInsertionService(
            platform,
            pasteConfirmation: new AtSpiPasteConfirmation(client)
        );

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal("previous", platform.Clipboard);
        Assert.DoesNotContain(TimeSpan.FromMilliseconds(500), platform.Delays);
        Assert.DoesNotContain(TimeSpan.FromMilliseconds(600), platform.Delays);
        // The disposed watch left no dangling subscription on the client.
        Assert.False(client.HasTextChangedSubscribers);
        // ...and released the text-changed registration lease it held for the paste window.
        Assert.Equal(1, client.AcquireCount);
        Assert.Equal(0, client.ActiveAcquisitions);
    }

    [Fact]
    public async Task InsertTextAsync_unrelated_same_bus_text_change_does_not_confirm_paste()
    {
        var focusedElement = new AtSpiElementRef(
            ":1.7",
            "/org/a11y/atspi/accessible/42"
        );
        var unrelatedElement = new AtSpiElementRef(
            ":1.7",
            "/org/a11y/atspi/accessible/99"
        );
        var client = new FakeAtSpiEventClient
        {
            CurrentFocusedElement = focusedElement,
            TextByElement = { [unrelatedElement] = "Background log count: 17" },
        };
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            OnPasteSent = () => client.RaiseTextChanged(unrelatedElement),
        };
        var sut = new TextInsertionService(
            platform,
            pasteConfirmation: new AtSpiPasteConfirmation(client)
        );

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Contains(TimeSpan.FromMilliseconds(500), platform.Delays);
        Assert.Equal("previous", platform.Clipboard);
        Assert.Equal(unrelatedElement, Assert.Single(client.TextReadRequests).Element);
    }

    [Fact]
    public async Task InsertTextAsync_unknown_bus_unverified_text_change_does_not_confirm_paste()
    {
        // Focus was unknown when the watch armed (_targetBusName null), so the bus filter is
        // skipped and every text-changed proceeds to the content read. An event whose text does
        // NOT contain the pasted string must still stay unconfirmed — the floor delay applies.
        var changedElement = new AtSpiElementRef(
            ":1.7",
            "/org/a11y/atspi/accessible/99"
        );
        var client = new FakeAtSpiEventClient
        {
            CurrentFocusedElement = null,
            TextByElement = { [changedElement] = "Background log count: 17" },
        };
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            OnPasteSent = () => client.RaiseTextChanged(changedElement),
        };
        var sut = new TextInsertionService(
            platform,
            pasteConfirmation: new AtSpiPasteConfirmation(client)
        );

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Contains(TimeSpan.FromMilliseconds(500), platform.Delays);
        Assert.Equal("previous", platform.Clipboard);
        Assert.Equal(changedElement, Assert.Single(client.TextReadRequests).Element);
    }

    [Fact]
    public async Task InsertTextAsync_unreadable_same_bus_text_change_remains_indeterminate()
    {
        var targetElement = new AtSpiElementRef(":1.7", "/org/a11y/atspi/accessible/42");
        var client = new FakeAtSpiEventClient { CurrentFocusedElement = targetElement };
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            OnPasteSent = () => client.RaiseTextChanged(targetElement),
        };
        var sut = new TextInsertionService(
            platform,
            pasteConfirmation: new AtSpiPasteConfirmation(client)
        );

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Contains(TimeSpan.FromMilliseconds(500), platform.Delays);
        Assert.Equal("previous", platform.Clipboard);
        Assert.Equal(targetElement, Assert.Single(client.TextReadRequests).Element);
    }

    [Fact]
    public async Task InsertTextAsync_password_element_text_change_is_never_read()
    {
        // Privacy boundary: even when the paste target's text-changed fires, a password (or
        // role-unreadable) element must never be read to verify delivery. The watch stays
        // indeterminate and the floor delay applies — no TryReadTextAsync ever runs.
        var targetElement = new AtSpiElementRef(":1.7", "/org/a11y/atspi/accessible/42");
        var client = new FakeAtSpiEventClient
        {
            CurrentFocusedElement = targetElement,
            TextByElement = { [targetElement] = "Prefix new text suffix" },
            PasswordRoleByElement = { [targetElement] = true },
        };
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            OnPasteSent = () => client.RaiseTextChanged(targetElement),
        };
        var sut = new TextInsertionService(
            platform,
            pasteConfirmation: new AtSpiPasteConfirmation(client)
        );

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Contains(TimeSpan.FromMilliseconds(500), platform.Delays);
        Assert.Equal("previous", platform.Clipboard);
        Assert.Empty(client.TextReadRequests);
    }

    [Fact]
    public async Task InsertTextAsync_watch_keeps_listening_after_unverified_text_change()
    {
        var targetElement = new AtSpiElementRef(":1.7", "/org/a11y/atspi/accessible/42");
        var unrelatedElement = new AtSpiElementRef(
            ":1.7",
            "/org/a11y/atspi/accessible/99"
        );
        var client = new FakeAtSpiEventClient
        {
            CurrentFocusedElement = targetElement,
            TextByElement =
            {
                [unrelatedElement] = "Background log count: 17",
                [targetElement] = "Prefix new text suffix",
            },
        };
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            OnPasteSent = () =>
            {
                client.RaiseTextChanged(unrelatedElement);
                client.RaiseTextChanged(targetElement);
            },
        };
        var sut = new TextInsertionService(
            platform,
            pasteConfirmation: new AtSpiPasteConfirmation(client)
        );

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.DoesNotContain(TimeSpan.FromMilliseconds(500), platform.Delays);
        Assert.Equal("previous", platform.Clipboard);
        Assert.Equal(
            [unrelatedElement, targetElement],
            client.TextReadRequests.Select(request => request.Element)
        );
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task InsertTextAsync_auto_enter_does_not_wait_long_for_an_app_that_never_reports(
        bool reports, bool focusKnown)
    {
        var field = new AtSpiElementRef(":1.7", "/org/a11y/atspi/accessible/42");
        var client = new FakeAtSpiEventClient
        {
            CurrentFocusedElement = reports || focusKnown ? field : null,
            TextByElement = { [field] = "new text" },
        };
        var watch = new Stopwatch();
        var untilEnter = TimeSpan.Zero;
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            OnPasteSent = () =>
            {
                watch.Start();
                if (reports)
                {
                    client.RaiseTextChanged(field);
                }
            },
            OnEnterSent = () => untilEnter = watch.Elapsed,
        };
        var sut = new TextInsertionService(platform, pasteConfirmation: new AtSpiPasteConfirmation(client));

        await sut.InsertTextAsync("new text", autoEnter: true);

        Assert.True(platform.EnterSent);
        Assert.True(untilEnter < TimeSpan.FromSeconds(1), $"Enter came {untilEnter.TotalSeconds:0.00} s after the paste.");
        Assert.Equal("previous", platform.Clipboard);
    }

    [Theory]
    [InlineData(false, 500)]
    [InlineData(true, 600)]
    public async Task InsertTextAsync_auto_enter_unconfirmed_app_gets_the_short_wait_but_the_restore_the_full_one(
        bool isKde, int shortWaitMs)
    {
        var order = new List<string>();
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            IsKdePlasma = isKde,
            PasteSucceeds = true,
            OnPasteSent = () => order.Add("paste"),
            OnEnterSent = () => order.Add("enter"),
        };
        platform.OnDelay = delay =>
        {
            if (delay >= TimeSpan.FromMilliseconds(500))
            {
                order.Add($"delay {delay.TotalMilliseconds} on {platform.Clipboard}");
            }
        };
        var confirmation = new FakePasteConfirmationSource
        {
            TargetHasConfirmed = false,
            OnWait = () => order.Add("wait"),
        };
        var sut = new TextInsertionService(platform, pasteConfirmation: confirmation);

        var result = await sut.InsertTextAsync("new text", autoEnter: true);

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal(["paste", "wait", "enter", "delay 2000 on new text"], order);
        Assert.Equal(TimeSpan.FromMilliseconds(shortWaitMs), confirmation.LastWatch!.LastTimeout);
        Assert.True(confirmation.LastWatch.Disposed);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_text_change_from_an_early_enter_does_not_shorten_the_restore_wait()
    {
        // The field already held the words, so the change Enter makes looks like a landed paste.
        var field = new AtSpiElementRef(":1.7", "/org/a11y/atspi/accessible/42");
        var client = new FakeAtSpiEventClient
        {
            CurrentFocusedElement = field,
            TextByElement = { [field] = "new text\n" },
        };
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            OnEnterSent = () => client.RaiseTextChanged(field),
        };
        var sut = new TextInsertionService(platform, pasteConfirmation: new AtSpiPasteConfirmation(client));

        await sut.InsertTextAsync("new text", autoEnter: true);

        Assert.True(platform.EnterSent);
        Assert.Contains(TimeSpan.FromSeconds(2), platform.Delays);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public void AtSpiPasteConfirmation_remembers_only_the_app_that_confirmed()
    {
        var field = new AtSpiElementRef(":1.7", "/org/a11y/atspi/accessible/42") { ConnectionId = 1 };
        var client = new FakeAtSpiEventClient { CurrentFocusedElement = field, TextByElement = { [field] = "new text" } };
        var sut = new AtSpiPasteConfirmation(client);

        Assert.False(HasConfirmed(field));
        using (sut.BeginWatch("new text", "firefox"))
        {
            client.RaiseTextChanged(field);
        }

        Assert.True(HasConfirmed(field));
        Assert.True(HasConfirmed(field with { ObjectPath = "/org/a11y/atspi/accessible/43" }));
        Assert.False(HasConfirmed(field with { BusName = ":1.8" }));
        Assert.False(HasConfirmed(field with { ConnectionId = 2 }));
        Assert.False(HasConfirmed(null));
        // Firefox doesn't report losing focus, so its field still counts as focused in the next app.
        Assert.False(HasConfirmed(field, "slack"));
        return;

        bool HasConfirmed(AtSpiElementRef? focused, string processName = "firefox")
        {
            client.CurrentFocusedElement = focused;
            using var watch = sut.BeginWatch("new text", processName);
            return watch!.TargetHasConfirmed;
        }
    }

    [Fact]
    public async Task InsertTextAsync_auto_enter_waits_for_confirmed_paste_without_floor_delay()
    {
        // A confirmed paste skips the floor delay, but Enter must still wait behind the gate.
        // The OnWait probe pins the moment the gate is entered — Enter must be unsent there.
        var order = new List<string>();
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            OnPasteSent = () => order.Add("paste"),
            OnEnterSent = () => order.Add("enter"),
        };
        var confirmation = new FakePasteConfirmationSource
        {
            Result = true,
            OnWait = () =>
            {
                order.Add("gate");
                Assert.False(platform.EnterSent);
            },
        };
        var sut = new TextInsertionService(platform, pasteConfirmation: confirmation);

        var result = await sut.InsertTextAsync("new text", autoEnter: true);

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.True(platform.EnterSent);
        Assert.Equal(["paste", "gate", "enter"], order);
        Assert.Equal(1, confirmation.LastWatch!.WaitCallCount);
        Assert.DoesNotContain(TimeSpan.FromMilliseconds(500), platform.Delays);
        Assert.DoesNotContain(TimeSpan.FromMilliseconds(600), platform.Delays);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_auto_enter_indeterminate_gate_delays_once_before_enter()
    {
        var order = new List<string>();
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            OnPasteSent = () => order.Add("paste"),
            OnDelay = delay =>
            {
                if (delay == TimeSpan.FromMilliseconds(500))
                {
                    order.Add("floor");
                }
            },
            OnEnterSent = () => order.Add("enter"),
        };
        var confirmation = new FakePasteConfirmationSource { Result = null };
        var sut = new TextInsertionService(platform, pasteConfirmation: confirmation);

        var result = await sut.InsertTextAsync("new text", autoEnter: true);

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.True(platform.EnterSent);
        Assert.Equal(["paste", "floor", "enter"], order);
        Assert.Equal(
            1,
            platform.Delays.Count(delay => delay == TimeSpan.FromMilliseconds(500))
        );
        Assert.NotNull(confirmation.LastWatch);
        Assert.Equal(1, confirmation.LastWatch.WaitCallCount);
        Assert.Equal(TimeSpan.FromSeconds(2), confirmation.LastWatch.LastTimeout);
        Assert.True(confirmation.LastWatch.Disposed);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_auto_enter_without_confirmer_delays_once_even_without_restore()
    {
        // Delivery ordering is independent of clipboard restoration. A null previous
        // clipboard still needs the floor before Enter, even though restore returns early.
        var order = new List<string>();
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = null,
            PasteSucceeds = true,
            OnPasteSent = () => order.Add("paste"),
            OnDelay = delay =>
            {
                if (delay == TimeSpan.FromMilliseconds(500))
                {
                    order.Add("floor");
                }
            },
            OnEnterSent = () => order.Add("enter"),
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("new text", autoEnter: true);

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.True(platform.EnterSent);
        Assert.Equal(["paste", "floor", "enter"], order);
        Assert.Equal(
            1,
            platform.Delays.Count(delay => delay == TimeSpan.FromMilliseconds(500))
        );
        Assert.Equal("new text", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_paste_watch_acquires_and_releases_text_changed_lease()
    {
        // The paste watch holds a text-changed registration lease for the paste window (so a
        // paste with no armed field still observes text-changed) and must release it on Dispose,
        // exactly once — a leaked lease would reinstate the standing a11y flood.
        var client = new FakeAtSpiEventClient();
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
        };
        var sut = new TextInsertionService(
            platform,
            pasteConfirmation: new AtSpiPasteConfirmation(client)
        );

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal(1, client.AcquireCount);
        Assert.Equal(0, client.ActiveAcquisitions);
    }

    [Fact]
    public async Task InsertTextAsync_without_confirmer_uses_floor_delay_then_restores()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Contains(TimeSpan.FromMilliseconds(500), platform.Delays);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_indeterminate_confirmation_uses_floor_delay_then_restores()
    {
        // The confirmer is wired but AT-SPI is idle (feature off) — BeginWatch returns
        // null, and the restore must behave exactly like the pre-existing fixed-delay path.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
        };
        var confirmation = new FakePasteConfirmationSource { SourceNotRunning = true };
        var sut = new TextInsertionService(platform, pasteConfirmation: confirmation);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.True(confirmation.BeginWatchCalled);
        Assert.Null(confirmation.LastWatch);
        Assert.Contains(TimeSpan.FromMilliseconds(500), platform.Delays);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_watch_timeout_uses_floor_delay_then_restores()
    {
        // AT-SPI is running but the target never emitted text-changed within the
        // confirmation window — indeterminate, so the floor delay still applies.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
        };
        var confirmation = new FakePasteConfirmationSource { Result = null };
        var sut = new TextInsertionService(platform, pasteConfirmation: confirmation);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.NotNull(confirmation.LastWatch);
        Assert.True(confirmation.LastWatch.WaitCalled);
        Assert.Equal(TimeSpan.FromSeconds(2), confirmation.LastWatch.LastTimeout);
        Assert.True(confirmation.LastWatch.Disposed);
        Assert.Contains(TimeSpan.FromMilliseconds(500), platform.Delays);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_skips_restore_when_clipboard_no_longer_holds_our_text()
    {
        // Between Ctrl+V and the restore the user copied something themselves —
        // restoring the old snapshot now would clobber their newer copy.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            ClipboardReadResults = new Queue<string?>(
                [
                    "previous", // snapshot
                    "new text", // verify — serving
                    "user copied meanwhile", // ownership check before restore
                ]
            ),
        };
        var confirmation = new FakePasteConfirmationSource { Result = true };
        var sut = new TextInsertionService(platform, pasteConfirmation: confirmation);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        // No restore write happened: only the initial set.
        Assert.Equal(1, platform.SetClipboardCount);
        Assert.Equal("new text", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_skips_restore_when_ownership_read_cannot_prove_our_text()
    {
        // The ownership read comes back null — an image landed on the clipboard, or the read
        // timed out. Either way ownership is unproven, which must not license a restore.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            ClipboardReadResults = new Queue<string?>(
                [
                    "previous", // snapshot
                    "new text", // verify — serving
                    null, // ownership check — clipboard no longer reads back as text
                ]
            ),
        };
        var confirmation = new FakePasteConfirmationSource { Result = true };
        var sut = new TextInsertionService(platform, pasteConfirmation: confirmation);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        // No restore write happened: only the initial set.
        Assert.Equal(1, platform.SetClipboardCount);
        Assert.Equal("new text", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_null_previous_clipboard_skips_wait_and_restore()
    {
        // Nothing to restore means no restore write can cut off the in-flight paste —
        // the service must return without awaiting the watch or delaying, but must
        // still dispose the pre-armed watch so its subscription doesn't leak.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = null,
            ClipboardHasNonTextFormats = false,
            PasteSucceeds = true,
        };
        var confirmation = new FakePasteConfirmationSource { Result = true };
        var errorLog = new RecordingErrorLogService();
        var sut = new TextInsertionService(platform, errorLog, confirmation);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.NotNull(confirmation.LastWatch);
        Assert.False(confirmation.LastWatch.WaitCalled);
        Assert.True(confirmation.LastWatch.Disposed);
        Assert.DoesNotContain(TimeSpan.FromMilliseconds(500), platform.Delays);
        Assert.Equal("new text", platform.Clipboard);
        Assert.Empty(errorLog.AddedEntries);
    }

    [Fact]
    public async Task InsertTextAsync_nontext_previous_clipboard_logs_unrestorable_disclosure()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = null,
            ClipboardHasNonTextFormats = true,
            PasteSucceeds = true,
        };
        var errorLog = new RecordingErrorLogService();
        var sut = new TextInsertionService(platform, errorLog);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal("new text", platform.Clipboard);
        var entry = Assert.Single(errorLog.AddedEntries);
        Assert.Equal(ErrorCategory.Insertion, entry.Category);
        Assert.Contains("could not be restored", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InsertTextAsync_richer_previous_clipboard_skips_lossy_restore_and_logs()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ClipboardHasNonTextFormats = true,
            PasteSucceeds = true,
        };
        var confirmation = new FakePasteConfirmationSource { Result = true };
        var errorLog = new RecordingErrorLogService();
        var sut = new TextInsertionService(platform, errorLog, confirmation);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal("new text", platform.Clipboard);
        Assert.Equal(1, platform.SetClipboardCount);
        var entry = Assert.Single(errorLog.AddedEntries);
        Assert.Equal(ErrorCategory.Insertion, entry.Category);
        Assert.Contains("was not restored", entry.Message, StringComparison.Ordinal);
        // The message must say what the clipboard holds now, not imply the original survived.
        Assert.Contains("now holds the dictated text", entry.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(TextInsertionStrategy.Auto, "image/png")]
    [InlineData(TextInsertionStrategy.ClipboardPaste, "text/html")]
    public async Task InsertTextAsync_restores_rich_only_clipboard_after_delivery_without_adding_text(
        TextInsertionStrategy strategy, string mimeType)
    {
        var bytes = mimeType == "image/png" ? [0x89, 0x50, 0x4e, 0x47, 0, 0xff] : "<p>previous</p>"u8.ToArray();
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = null,
            ClipboardHasNonTextFormats = true,
            RichFormats = [new ClipboardFormatData(mimeType, bytes)],
        };
        var confirmation = new FakePasteConfirmationSource
        {
            Result = true,
            OnWait = () => Assert.Equal("dictated", platform.Clipboard),
        };
        var errorLog = new RecordingErrorLogService();
        var sut = new TextInsertionService(platform, errorLog, confirmation);

        var result = await sut.InsertTextAsync(new TextInsertionRequest("dictated", Strategy: strategy));

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Null(platform.Clipboard);
        Assert.NotNull(platform.RestoredRichFormats);
        var restored = Assert.Single(platform.RestoredRichFormats);
        Assert.Equal(mimeType, restored.MimeType);
        Assert.Equal(bytes, restored.Data);
        Assert.True(confirmation.LastWatch?.WaitCalled);
        Assert.True(confirmation.LastWatch?.Disposed);
        Assert.Empty(errorLog.AddedEntries);
    }

    [Fact]
    public async Task InsertTextAsync_richer_previous_clipboard_restores_every_captured_format()
    {
        ClipboardFormatData[] html = [new("text/html", "<p><b>previous</b></p>"u8.ToArray())];
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ClipboardHasNonTextFormats = true,
            RichFormats = html,
            PasteSucceeds = true,
        };
        var confirmation = new FakePasteConfirmationSource { Result = true };
        var errorLog = new RecordingErrorLogService();
        var sut = new TextInsertionService(platform, errorLog, confirmation);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal("previous", platform.Clipboard);
        Assert.Same(html, platform.RestoredRichFormats);
        Assert.Empty(errorLog.AddedEntries);
    }

    [Fact]
    public async Task InsertTextAsync_rich_restore_leaves_a_copy_made_during_its_setup()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ClipboardHasNonTextFormats = true,
            RichFormats = [new ClipboardFormatData("text/html", "<p>previous</p>"u8.ToArray())],
            CopyDuringRichRestoreSetup = "newer copy",
            PasteSucceeds = true,
        };
        var errorLog = new RecordingErrorLogService();
        var sut = new TextInsertionService(platform, errorLog, new FakePasteConfirmationSource { Result = true });

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal("newer copy", platform.Clipboard);
        Assert.Null(platform.RestoredRichFormats);
        Assert.Empty(errorLog.AddedEntries);
    }

    [Fact]
    public async Task InsertTextAsync_rich_restore_leaves_a_rich_copy_of_the_dictated_text_made_during_its_setup()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ClipboardHasNonTextFormats = true,
            RichFormats = [new ClipboardFormatData("text/html", "<p>previous</p>"u8.ToArray())],
            CopyDuringRichRestoreSetup = "new text",
            CopyDuringRichRestoreSetupHasNonTextFormats = true,
            PasteSucceeds = true,
        };
        var errorLog = new RecordingErrorLogService();
        var sut = new TextInsertionService(platform, errorLog, new FakePasteConfirmationSource { Result = true });

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal("new text", platform.Clipboard);
        Assert.True(platform.ClipboardHasNonTextFormats);
        Assert.Null(platform.RestoredRichFormats);
        Assert.Empty(errorLog.AddedEntries);
    }

    [Theory]
    [InlineData("previous")]
    [InlineData(null)]
    public async Task InsertTextAsync_rich_restore_leaves_a_rich_copy_of_the_dictated_text_made_after_the_paste(string? previous)
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = previous,
            ClipboardHasNonTextFormats = true,
            RichFormats = [new ClipboardFormatData("text/html", "<p>previous</p>"u8.ToArray())],
            PasteSucceeds = true,
        };
        var copied = false;
        // The user copies the pasted text back out of a rich editor during the restore delay.
        platform.OnPasteSent = () => platform.OnDelay = _ =>
        {
            platform.ClipboardHasNonTextFormats = true;
            copied = true;
        };
        var errorLog = new RecordingErrorLogService();
        var sut = new TextInsertionService(platform, errorLog);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.True(copied);
        Assert.Equal("new text", platform.Clipboard);
        Assert.Null(platform.RestoredRichFormats);
        Assert.Empty(errorLog.AddedEntries);
    }

    [Fact]
    public async Task InsertTextAsync_rich_restore_does_not_log_when_a_newer_copy_replaces_it_after_the_claim()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ClipboardHasNonTextFormats = true,
            RichFormats = [new ClipboardFormatData("text/html", "<p>previous</p>"u8.ToArray())],
            CopyAfterRichRestoreClaim = "newer copy",
            PasteSucceeds = true,
        };
        var errorLog = new RecordingErrorLogService();
        var sut = new TextInsertionService(platform, errorLog, new FakePasteConfirmationSource { Result = true });

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal("newer copy", platform.Clipboard);
        Assert.Empty(errorLog.AddedEntries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InsertTextAsync_rich_restore_with_an_unknown_format_listing_logs_without_restoring(
        bool unknownDuringSetup
    )
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ClipboardHasNonTextFormats = true,
            RichFormats = [new ClipboardFormatData("text/html", "<p>previous</p>"u8.ToArray())],
            FormatsUnknownDuringRichRestoreSetup = unknownDuringSetup,
            PasteSucceeds = true,
        };
        if (!unknownDuringSetup)
        {
            platform.OnPasteSent = () => platform.ClipboardFormatsUnknown = true;
        }

        var errorLog = new RecordingErrorLogService();
        var sut = new TextInsertionService(platform, errorLog, new FakePasteConfirmationSource { Result = true });

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Null(platform.RestoredRichFormats);
        var entry = Assert.Single(errorLog.AddedEntries);
        Assert.Contains("could not be listed", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("now holds", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InsertTextAsync_failed_rich_restore_keeps_dictated_text_and_logs()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ClipboardHasNonTextFormats = true,
            RichFormats = [new ClipboardFormatData("text/html", "<p>previous</p>"u8.ToArray())],
            RichRestoreSucceeds = false,
            PasteSucceeds = true,
        };
        var confirmation = new FakePasteConfirmationSource { Result = true };
        var errorLog = new RecordingErrorLogService();
        var sut = new TextInsertionService(platform, errorLog, confirmation);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal("new text", platform.Clipboard);
        var entry = Assert.Single(errorLog.AddedEntries);
        Assert.Contains("was not restored", entry.Message, StringComparison.Ordinal);
        // Nothing read the clipboard back after the failed write.
        Assert.DoesNotContain("now holds", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InsertTextAsync_copy_only_sets_clipboard_without_restore()
    {
        var platform = new FakeTextInsertionPlatform { Clipboard = "previous" };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("new text", false);

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal("new text", platform.Clipboard);
        Assert.False(platform.PasteSent);
    }

    [Fact]
    public async Task InsertTextAsync_focus_failure_falls_back_to_clipboard()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ActiveWindowId = "other",
            ActivateSucceeds = false,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "new text",
            true,
            "target"
        );

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal("new text", platform.Clipboard);
        Assert.False(platform.PasteSent);
    }

    [Fact]
    public async Task InsertTextAsync_recording_active_suppresses_focus_and_falls_back_to_clipboard()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ActiveWindowId = "successor-window",
        };
        var sut = new TextInsertionService(
            platform,
            isAnotherSessionRecording: static () => true
        );

        var result = await sut.InsertTextAsync("new text", targetWindowId: "predecessor-window");

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal("new text", platform.Clipboard);
        Assert.Equal(0, platform.ActivationAttemptCount);
        Assert.False(platform.PasteSent);
        Assert.Null(platform.TypedText);
        Assert.Equal("successor-window", platform.ActiveWindowId);
    }

    [Fact]
    public async Task InsertTextAsync_recording_active_with_target_already_active_inserts_normally()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ActiveWindowId = "target",
        };
        var sut = new TextInsertionService(
            platform,
            isAnotherSessionRecording: static () => true
        );

        var result = await sut.InsertTextAsync("new text", targetWindowId: "target");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal(0, platform.ActivationAttemptCount);
        Assert.True(platform.PasteSent);
        Assert.Null(platform.TypedText);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_recording_inactive_activates_target_as_before()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ActiveWindowId = "other",
        };
        var sut = new TextInsertionService(
            platform,
            isAnotherSessionRecording: static () => false
        );

        var result = await sut.InsertTextAsync("new text", targetWindowId: "target");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal(1, platform.ActivationAttemptCount);
        Assert.Equal("target", platform.ActiveWindowId);
        Assert.True(platform.PasteSent);
    }

    [Fact]
    public async Task InsertTextAsync_recording_active_with_direct_typing_fails_closed()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ActiveWindowId = "successor-window",
        };
        var sut = new TextInsertionService(
            platform,
            isAnotherSessionRecording: static () => true
        );

        var result = await sut.InsertTextAsync(
            "new text",
            targetWindowId: "predecessor-window",
            strategy: TextInsertionStrategy.DirectTyping
        );

        Assert.Equal(InsertionResult.Failed, result);
        Assert.Equal(0, platform.ActivationAttemptCount);
        Assert.Null(platform.TypedText);
        Assert.False(platform.PasteSent);
        Assert.Equal("previous", platform.Clipboard);
        Assert.Equal("successor-window", platform.ActiveWindowId);
    }

    [Fact]
    public async Task InsertTextAsync_recording_active_with_terminal_multiline_fails_closed()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ActiveWindowId = "successor-window",
        };
        var sut = new TextInsertionService(
            platform,
            isAnotherSessionRecording: static () => true
        );

        var result = await sut.InsertTextAsync(
            "line1\nline2",
            targetWindowId: "predecessor-window",
            targetProcessName: "konsole"
        );

        Assert.Equal(InsertionResult.Failed, result);
        Assert.Equal(0, platform.ActivationAttemptCount);
        Assert.False(platform.PasteSent);
        Assert.Null(platform.TypedText);
        Assert.Equal("previous", platform.Clipboard);
        Assert.Equal("successor-window", platform.ActiveWindowId);
    }

    [Fact]
    public async Task FocusWindowAsync_recording_active_suppresses_activation()
    {
        var platform = new FakeTextInsertionPlatform { ActiveWindowId = "successor-window" };
        var sut = new TextInsertionService(
            platform,
            isAnotherSessionRecording: static () => true
        );

        var focused = await sut.FocusWindowAsync("predecessor-window");

        Assert.False(focused);
        Assert.Equal(0, platform.ActivationAttemptCount);
        Assert.Equal("successor-window", platform.ActiveWindowId);
    }

    [Fact]
    public async Task InsertTextAsync_recording_active_with_enter_only_command_fails_closed()
    {
        var platform = new FakeTextInsertionPlatform { ActiveWindowId = "successor-window" };
        var sut = new TextInsertionService(
            platform,
            isAnotherSessionRecording: static () => true
        );

        var result = await sut.InsertTextAsync(
            "",
            targetWindowId: "predecessor-window",
            autoEnter: true
        );

        Assert.Equal(InsertionResult.ActionFailed, result);
        Assert.False(platform.EnterSent);
        Assert.Equal(0, platform.ActivationAttemptCount);
    }

    [Fact]
    public async Task InsertTextAsync_without_target_window_never_consults_recording_predicate()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ActiveWindowId = "successor-window",
        };
        var predicateCalls = 0;
        var sut = new TextInsertionService(
            platform,
            isAnotherSessionRecording: () =>
            {
                predicateCalls++;
                return true;
            }
        );

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal(0, predicateCalls);
        Assert.True(platform.PasteSent);
    }

    [Fact]
    public async Task InsertTextAsync_recording_active_without_active_window_still_activates()
    {
        // Wayland without xdotool: the active window is unknowable and activation is a no-op,
        // so suppression must not fire — it would only degrade a benign insertion.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ActiveWindowId = null,
        };
        var sut = new TextInsertionService(
            platform,
            isAnotherSessionRecording: static () => true
        );

        var result = await sut.InsertTextAsync("new text", targetWindowId: "predecessor-window");

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Equal(1, platform.ActivationAttemptCount);
        Assert.True(platform.PasteSent);
    }

    [Fact]
    public async Task InsertTextAsync_partial_typing_failure_does_not_retry_via_clipboard_paste()
    {
        // Regression: once direct typing has already delivered part of the text
        // under a failed backend, falling through to the clipboard-paste path
        // would paste the COMPLETE text again, duplicating the already-typed
        // prefix. A partial-delivery failure must fail closed instead.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            TypeSucceeds = false,
            TypeFailureReason = InsertionFailureReason.PartialTypingFailure,
            LastTypingDeliveredPartialText = true,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("new text", targetProcessName: "codex");

        Assert.Equal(InsertionResult.Failed, result);
        Assert.Equal(0, platform.SetClipboardCount);
        Assert.False(platform.PasteSent);
        Assert.Equal("previous", platform.Clipboard);
        Assert.Equal(InsertionFailureReason.PartialTypingFailure, sut.LastFailureReason);
    }

    [Fact]
    public async Task InsertTextAsync_partial_delivery_with_structural_reason_still_suppresses_clipboard_paste()
    {
        // Regression (audit §3 M2b): a mid-sequence typing failure can record a specific
        // structural reason BEFORE FailPartway runs, so LastFailureReason is not
        // PartialTypingFailure — yet a prefix already landed. The clipboard fallback must
        // stay suppressed on the partial-delivery fact, not on the reason value, and the
        // specific reason must still win (first-specific-wins).
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            TypeSucceeds = false,
            TypeFailureReason = InsertionFailureReason.YdotoolSocketUnreachable,
            LastTypingDeliveredPartialText = true,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("new text", targetProcessName: "codex");

        Assert.Equal(InsertionResult.Failed, result);
        Assert.Equal(0, platform.SetClipboardCount);
        Assert.False(platform.PasteSent);
        Assert.Equal("previous", platform.Clipboard);
        Assert.Equal(InsertionFailureReason.YdotoolSocketUnreachable, sut.LastFailureReason);
    }

    [Fact]
    public async Task InsertTextAsync_direct_typing_failure_reason_survives_paste_fallback_overwrite()
    {
        // Regression: a specific direct-typing failure reason (e.g. ydotool socket
        // unreachable) must not be downgraded to the generic "no typing tool"
        // reason from the clipboard-paste fallback's own WalkChainAsync call —
        // otherwise the user sees the generic hint instead of "check the ydotool
        // daemon", even though ydotool is installed and the socket is the problem.
        var platform = new FakeTextInsertionPlatform
        {
            TypeSucceeds = false,
            TypeFailureReason = InsertionFailureReason.YdotoolSocketUnreachable,
            PasteSucceeds = false,
            PasteFailureReason = InsertionFailureReason.NoWaylandTypingTool,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("hello", targetProcessName: "codex");

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.YdotoolSocketUnreachable, sut.LastFailureReason);
    }

    [Fact]
    public async Task InsertTextAsync_terminal_multiline_focus_failure_fails_closed_without_typing()
    {
        // Multiline text into a terminal must NOT fall back to direct typing
        // (Shift+Return still submits partial shell commands).
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ActiveWindowId = "other",
            ActivateSucceeds = false,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "line1\nline2",
            true,
            "term-window",
            "konsole"
        );

        Assert.Equal(InsertionResult.Failed, result);
        Assert.False(platform.PasteSent);
        Assert.Null(platform.TypedText);
        // The aborted insert restores the user's clipboard rather than leaving dictated text behind.
        Assert.Equal("previous", platform.Clipboard);
        Assert.Equal(2, platform.SetClipboardCount);
    }

    [Fact]
    public async Task InsertTextAsync_terminal_multiline_verify_failure_fails_closed_without_typing()
    {
        // The clipboard never serves our text, so Ctrl+Shift+V would paste nothing/stale.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            ClipboardReadResults = new Queue<string?>(
                [
                    "previous", // snapshot
                    "previous", "previous", "previous", "previous", // verify pass 1
                    "previous", "previous", "previous", "previous", // verify pass 2 after re-set
                ]
            ),
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "line1\nline2",
            true,
            "term-window",
            "konsole"
        );

        Assert.Equal(InsertionResult.Failed, result);
        Assert.False(platform.PasteSent);
        Assert.Null(platform.TypedText);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_terminal_multiline_paste_failure_keeps_staged_text_when_no_prior_clipboard()
    {
        // The staged dictated text stays on the clipboard as a manual-paste fallback.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = null,
            ActiveWindowId = "other",
            ActivateSucceeds = false,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("line1\nline2", true, "term-window", "konsole");

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.False(platform.PasteSent);
        Assert.Null(platform.TypedText);
        Assert.Equal("line1\nline2", platform.Clipboard);
        Assert.Equal(1, platform.SetClipboardCount);
    }

    [Fact]
    public async Task InsertTextAsync_terminal_multiline_nontext_clipboard_keeps_staged_text_and_logs()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "formatted previous text",
            ClipboardHasNonTextFormats = true,
            ActiveWindowId = "other",
            ActivateSucceeds = false,
        };
        var errorLog = new RecordingErrorLogService();
        var sut = new TextInsertionService(platform, errorLog);

        var result = await sut.InsertTextAsync("line1\nline2", true, "term-window", "konsole");

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.False(platform.PasteSent);
        Assert.Equal("line1\nline2", platform.Clipboard);
        Assert.Equal(1, platform.SetClipboardCount);
        Assert.Contains(
            errorLog.AddedEntries,
            entry =>
                entry.Category == ErrorCategory.Insertion
                && entry.Message.Contains("was not restored", StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task InsertTextAsync_terminal_multiline_fail_closed_keeps_newer_clipboard_copy()
    {
        // The user copied something new after we staged the dictated text but before the
        // insert failed; the ownership check must leave that newer copy intact.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ActiveWindowId = "other",
            ActivateSucceeds = false,
            ClipboardReadResults = new Queue<string?>(
                [
                    "previous", // snapshot before staging
                    // ownership check during fail-closed restore — every retry sees the newer copy
                    "user-copied-this-later",
                    "user-copied-this-later",
                    "user-copied-this-later",
                    "user-copied-this-later",
                ]
            ),
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("line1\nline2", true, "term-window", "konsole");

        Assert.Equal(InsertionResult.Failed, result);
        Assert.False(platform.PasteSent);
        // Clipboard was last set to the staged text; the ownership check saw the newer copy
        // and declined to restore, so no further clipboard write occurred.
        Assert.Equal("line1\nline2", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_terminal_multiline_restore_failure_reports_retained_staged_text()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ActiveWindowId = "other",
            ActivateSucceeds = false,
            ClipboardSetResults = new Queue<bool>([true, false]),
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("line1\nline2", true, "term-window", "konsole");

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.False(platform.PasteSent);
        Assert.Equal("line1\nline2", platform.Clipboard);
        Assert.Equal(2, platform.SetClipboardCount);
    }

    [Fact]
    public async Task InsertTextAsync_terminal_multiline_restore_failure_without_staged_text_fails()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ActiveWindowId = "other",
            ActivateSucceeds = false,
            ClipboardSetResults = new Queue<bool>([true, false]),
            ClipboardReadResults = new Queue<string?>(
                [
                    "previous", // snapshot before staging
                    "line1\nline2", // ownership check before the restore attempt
                    "user-copied-this-later", // readback after the restore failed
                ]
            ),
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("line1\nline2", true, "term-window", "konsole");

        Assert.Equal(InsertionResult.Failed, result);
        Assert.False(platform.PasteSent);
        Assert.Equal(2, platform.SetClipboardCount);
    }

    [Fact]
    public async Task InsertTextAsync_terminal_multiline_predecessor_equal_to_staged_text_reports_clipboard_delivery()
    {
        // Restoring a predecessor identical to the dictated text leaves that text on the
        // clipboard, so the user can still paste it — that is a clipboard delivery, not a failure.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "line1\nline2",
            ActiveWindowId = "other",
            ActivateSucceeds = false,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("line1\nline2", true, "term-window", "konsole");

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.False(platform.PasteSent);
        Assert.Null(platform.TypedText);
        Assert.Equal("line1\nline2", platform.Clipboard);
        Assert.Equal(2, platform.SetClipboardCount);
    }

    [Fact]
    public async Task InsertTextAsync_terminal_multiline_ownership_check_tolerates_lagged_clipboard_read()
    {
        // The ownership check is the first read after the staging write, so wl-paste can still
        // report the pre-staging content; retrying settles on our text instead of declaring loss.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = null,
            ActiveWindowId = "other",
            ActivateSucceeds = false,
            ClipboardReadResults = new Queue<string?>(
                [
                    null, // snapshot before staging
                    "stale-pre-staging-content", // lagged first read of the ownership check
                    "line1\nline2", // the staging write has settled
                ]
            ),
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("line1\nline2", true, "term-window", "konsole");

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.False(platform.PasteSent);
        Assert.Equal("line1\nline2", platform.Clipboard);
        Assert.Equal(1, platform.SetClipboardCount);
    }

    [Fact]
    public async Task InsertTextAsync_terminal_multiline_uncapturable_nontext_clipboard_keeps_staged_text_and_logs()
    {
        // Previous clipboard held only a non-text format, so there is nothing to restore over
        // the staged text.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = null,
            ClipboardHasNonTextFormats = true,
            ActiveWindowId = "other",
            ActivateSucceeds = false,
        };
        var errorLog = new RecordingErrorLogService();
        var sut = new TextInsertionService(platform, errorLog);

        var result = await sut.InsertTextAsync("line1\nline2", true, "term-window", "konsole");

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.False(platform.PasteSent);
        Assert.Equal("line1\nline2", platform.Clipboard);
        Assert.Equal(1, platform.SetClipboardCount);
        Assert.Contains(
            errorLog.AddedEntries,
            entry =>
                entry.Category == ErrorCategory.Insertion
                && entry.Message.Contains(
                    "could not be restored",
                    StringComparison.Ordinal
                )
        );
    }

    [Fact]
    public async Task InsertTextAsync_missing_clipboard_tool_returns_specific_result()
    {
        var platform = new FakeTextInsertionPlatform
        {
            ClipboardSetAvailable = false,
            PasteAvailable = true,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.MissingClipboardTool, result);
        Assert.False(platform.PasteSent);
    }

    [Fact]
    public async Task InsertTextAsync_missing_paste_tool_returns_specific_result_when_auto_paste_enabled()
    {
        var platform = new FakeTextInsertionPlatform
        {
            ClipboardSetAvailable = true,
            PasteAvailable = false,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("new text");

        Assert.Equal(InsertionResult.MissingPasteTool, result);
        Assert.False(platform.PasteSent);
    }

    [Fact]
    public async Task InsertTextAsync_missing_paste_tool_allows_copy_only()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ClipboardSetAvailable = true,
            PasteAvailable = false,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("new text", false);

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal("new text", platform.Clipboard);
        Assert.False(platform.PasteSent);
    }

    [Fact]
    public async Task InsertTextAsync_codex_window_uses_direct_typing()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "new text",
            targetWindowTitle: "Codex"
        );

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal("new text", platform.TypedText);
        Assert.False(platform.PasteSent);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_codex_process_uses_direct_typing()
    {
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "new text",
            targetProcessName: "codex"
        );

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal("new text", platform.TypedText);
        Assert.False(platform.PasteSent);
    }

    [Theory]
    [InlineData("kitty")]
    // gnome-terminal / mate-terminal are client-server: the window-owning
    // process is "*-terminal-server", and /proc/<pid>/comm (what
    // Process.ProcessName reads) is truncated to 15 bytes — so we see these
    // mangled forms in the wild and must still type, not paste.
    [InlineData("gnome-terminal-server")]
    [InlineData("gnome-terminal-")]
    [InlineData("mate-terminal-s")]
    public async Task InsertTextAsync_terminal_process_uses_direct_typing(string processName)
    {
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "new text",
            targetProcessName: processName,
            targetWindowTitle: "typewhisper-linux"
        );

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal("new text", platform.TypedText);
        Assert.False(platform.PasteSent);
    }

    [Fact]
    public async Task InsertTextAsync_explicit_direct_typing_keeps_terminal_single_line_direct()
    {
        var platform = new FakeTextInsertionPlatform { Clipboard = "previous" };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "one line",
            targetProcessName: "kitty",
            strategy: TextInsertionStrategy.DirectTyping
        );

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal("one line", platform.TypedText);
        Assert.False(platform.PasteSent);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Theory]
    [InlineData(TextInsertionStrategy.Auto, "line one\nline two")]
    [InlineData(TextInsertionStrategy.DirectTyping, "line one\r\nline two")]
    [InlineData(TextInsertionStrategy.DirectTyping, "line one\rline two")]
    public async Task InsertTextAsync_terminal_multiline_uses_terminal_clipboard_paste(
        TextInsertionStrategy strategy,
        string text
    )
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            text,
            targetProcessName: "kitty",
            strategy: strategy
        );

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.True(platform.PasteSent);
        Assert.True(platform.LastPasteUsedTerminalShortcut);
        Assert.Null(platform.TypedText);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_non_terminal_multiline_keeps_direct_typing()
    {
        var platform = new FakeTextInsertionPlatform { Clipboard = "previous" };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "line one\nline two",
            targetProcessName: "firefox",
            targetWindowTitle: "Example"
        );

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal("line one\nline two", platform.TypedText);
        Assert.False(platform.PasteSent);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_terminal_multiline_without_clipboard_tool_fails_closed()
    {
        var platform = new FakeTextInsertionPlatform
        {
            ClipboardSetAvailable = false,
            PasteAvailable = true,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "echo unsafe\nsecond command",
            targetProcessName: "kitty",
            strategy: TextInsertionStrategy.DirectTyping
        );

        Assert.Equal(InsertionResult.MissingClipboardTool, result);
        Assert.False(platform.PasteSent);
        Assert.Null(platform.TypedText);
    }

    [Fact]
    public async Task InsertTextAsync_terminal_multiline_when_paste_chord_fails_fails_closed()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = false,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "echo unsafe\nsecond command",
            targetProcessName: "kitty"
        );

        Assert.Equal(InsertionResult.Failed, result);
        Assert.Equal(3, platform.PasteAttemptCount);
        Assert.True(platform.LastPasteUsedTerminalShortcut);
        Assert.Null(platform.TypedText);
    }

    [Fact]
    public async Task TypeStreamChunkAsync_terminal_multiline_never_reaches_direct_typing()
    {
        var platform = new FakeTextInsertionPlatform
        {
            LastTypingDeliveredPartialText = true,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.TypeStreamChunkAsync("line one\nline two", "kitty");

        Assert.False(result.Succeeded);
        Assert.False(result.DeliveredPartialText);
        Assert.Null(platform.TypedText);
    }

    [Theory]
    [InlineData(false, true, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, true, false)]
    public async Task TypeStreamChunkAsync_reports_platform_delivery_outcome(
        bool platformSucceeded,
        bool platformDeliveredPartialText,
        bool expectedSucceeded,
        bool expectedDeliveredPartialText
    )
    {
        var platform = new FakeTextInsertionPlatform
        {
            TypeSucceeds = platformSucceeded,
            LastTypingDeliveredPartialText = platformDeliveredPartialText,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.TypeStreamChunkAsync("streamed text");

        Assert.Equal(expectedSucceeded, result.Succeeded);
        Assert.Equal(expectedDeliveredPartialText, result.DeliveredPartialText);
        Assert.Equal("streamed text", platform.TypedText);
    }

    [Theory]
    [InlineData("streamed text", false)]
    [InlineData("café au lait", true)]
    public async Task TypeStreamChunkAsync_keeps_non_ascii_chunks_off_ydotool(
        string chunk,
        bool expectedUnicodeBackendsOnly
    )
    {
        var platform = new FakeTextInsertionPlatform();
        var sut = new TextInsertionService(platform);

        var result = await sut.TypeStreamChunkAsync(chunk);

        Assert.True(result.Succeeded);
        Assert.Equal(expectedUnicodeBackendsOnly, platform.LastTypeUsedUnicodeBackendsOnly);
    }

    [Theory]
    [InlineData("firefox", "Example")]
    [InlineData("zen", "Teamwork — Zen Browser")]
    [InlineData(null, "Teamwork — Zen Browser")]
    public async Task InsertTextAsync_browser_target_uses_direct_typing(
        string? processName,
        string windowTitle
    )
    {
        var platform = new FakeTextInsertionPlatform { Clipboard = "previous" };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "new text",
            targetProcessName: processName,
            targetWindowTitle: windowTitle
        );

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal("new text", platform.TypedText);
        Assert.False(platform.PasteSent);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Theory]
    [InlineData("zen", "Inbox (3,013) - chris@example.com - Mail — Zen Browser")]
    [InlineData("firefox", "Gmail - Inbox")]
    public async Task InsertTextAsync_mail_browser_target_uses_clipboard_paste(
        string? processName,
        string windowTitle
    )
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "new text",
            targetProcessName: processName,
            targetWindowTitle: windowTitle
        );

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.True(platform.PasteSent);
        Assert.False(platform.LastPasteUsedTerminalShortcut);
        Assert.Null(platform.TypedText);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_clipboard_paste_strategy_overrides_terminal_direct_typing()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "new text",
            targetProcessName: "kitty",
            targetWindowTitle: "typewhisper-linux",
            strategy: TextInsertionStrategy.ClipboardPaste
        );

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.True(platform.PasteSent);
        Assert.True(platform.LastPasteUsedTerminalShortcut);
        Assert.Null(platform.TypedText);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_direct_typing_strategy_types_for_non_terminal_app()
    {
        var platform = new FakeTextInsertionPlatform { Clipboard = "previous" };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "new text",
            targetProcessName: "firefox",
            strategy: TextInsertionStrategy.DirectTyping
        );

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal("new text", platform.TypedText);
        Assert.False(platform.PasteSent);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_unknown_target_with_ascii_text_types_directly()
    {
        // Wayland-without-xdotool: PrefersDirectTypingForUnknownTarget=true.
        // Pure-ASCII text is layout-safe for ydotool synthesis, so the
        // unknown-target path should direct-type to avoid the
        // terminal/Claude-Code Ctrl+V paste failure modes.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            PrefersDirectTypingForUnknownTarget = true,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "hello world"
        );

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal("hello world", platform.TypedText);
        Assert.False(platform.PasteSent);
    }

    [Theory]
    [InlineData("smart “quotes”")] // smart quotes
    [InlineData("em — dash")] // em dash
    [InlineData("café")] // accented letter (é)
    [InlineData("price €42")] // currency (€)
    [InlineData("emoji \U0001F600 face")] // emoji
    public async Task InsertTextAsync_unknown_target_with_non_ascii_text_falls_back_to_clipboard_paste(
        string text
    )
    {
        // Codex adversarial review finding: ydotool's `type` synthesizes
        // evdev keycodes through the user's keyboard layout, so non-ASCII
        // chars (smart quotes, em-dashes, accented letters, currency
        // symbols, emoji) can silently render as the wrong glyph on
        // non-US layouts. For unknown targets on Wayland we must fall
        // back to clipboard paste rather than risk silent corruption.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            PrefersDirectTypingForUnknownTarget = true,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            text
        );

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.True(platform.PasteSent);
        Assert.Null(platform.TypedText);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_unknown_target_ascii_safe_check_allows_tab_and_newline()
    {
        // Whitespace control chars (\t \n \r) are layout-independent —
        // ydotool synthesizes them via dedicated keycodes, no layout
        // lookup. Keep them in the direct-typing path so that dictated
        // multi-line text (common for notes / chat / code) still types
        // into terminals and Claude Code.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PrefersDirectTypingForUnknownTarget = true,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "line one\nline\ttwo"
        );

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal("line one\nline\ttwo", platform.TypedText);
    }

    [Fact]
    public async Task InsertTextAsync_known_terminal_with_non_ascii_still_direct_types()
    {
        // A typing backend that handles non-ASCII (wtype) keeps the
        // known-app direct-typing preference.
        var platform = new FakeTextInsertionPlatform { Clipboard = "previous" };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "café",
            targetProcessName: "ghostty",
            targetWindowTitle: null
        );

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal("café", platform.TypedText);
        Assert.False(platform.PasteSent);
    }

    [Theory]
    [InlineData("firefox", "QA — Mozilla Firefox", false)]
    [InlineData("firefox-bin", "QA — Mozilla Firefox", false)]
    [InlineData("ptyxis", "owned-file", true)]
    public async Task InsertTextAsync_known_app_pastes_non_ascii_when_backend_cannot_type_it(
        string processName,
        string windowTitle,
        bool expectTerminalShortcut
    )
    {
        // ydotool exits 0 after silently dropping "é Ω 東京", so Auto must not report Typed.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            CanTypeNonAscii = false,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "Bonjour café Ω 東京.",
            targetProcessName: processName,
            targetWindowTitle: windowTitle
        );

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.True(platform.PasteSent);
        Assert.Equal(expectTerminalShortcut, platform.LastPasteUsedTerminalShortcut);
        Assert.Null(platform.TypedText);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_X11_terminal_auto_pastes_single_line_unicode()
    {
        // xdotool's keycode remap also drops characters in gnome-terminal, varying run to run.
        var x11 = new LinuxTextInsertionPlatform(
            SnapshotFor("X11", true, false, "cinnamon", false, false),
            new RecordingProcessRunner().Run
        );
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            CanTypeNonAscii = x11.CanTypeNonAscii,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "Bonjour café Ω 東京 🎉 — “quoted”, done!",
            targetProcessName: "gnome-terminal-server"
        );

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Null(platform.TypedText);
        Assert.True(platform.LastPasteUsedTerminalShortcut);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_xterm_non_ascii_copies_without_sending_a_paste_shortcut()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            CanTypeNonAscii = false,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("café Ω", targetProcessName: "xterm");

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.False(platform.PasteSent);
        Assert.Null(platform.TypedText);
        Assert.Equal("café Ω", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_xterm_multiline_fails_closed_without_sending_a_paste_shortcut()
    {
        var platform = new FakeTextInsertionPlatform { Clipboard = "previous", PasteSucceeds = true };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("line1\nline2", true, "term-window", "xterm");

        Assert.Equal(InsertionResult.Failed, result);
        Assert.False(platform.PasteSent);
        Assert.Null(platform.TypedText);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_X11_firefox_auto_pastes_unicode_instead_of_remapping_keycodes()
    {
        var runner = new RecordingProcessRunner();
        var x11 = new LinuxTextInsertionPlatform(
            SnapshotFor("X11", true, false, "cinnamon", false, false),
            runner.Run
        );
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            CanTypeNonAscii = x11.CanTypeNonAscii,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "café Ω 東京 👩‍💻 e\u0301\nsecond line",
            targetProcessName: "firefox-bin"
        );

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Null(platform.TypedText);
        Assert.True(platform.PasteSent);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_known_app_types_ascii_when_backend_cannot_type_non_ascii()
    {
        var platform = new FakeTextInsertionPlatform { Clipboard = "previous", CanTypeNonAscii = false };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "The meeting is tomorrow.",
            targetProcessName: "firefox",
            targetWindowTitle: "QA — Mozilla Firefox"
        );

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal("The meeting is tomorrow.", platform.TypedText);
        Assert.False(platform.PasteSent);
    }

    [Fact]
    public async Task InsertTextAsync_direct_typing_strategy_types_non_ascii_with_unicode_backends_only()
    {
        var platform = new FakeTextInsertionPlatform { Clipboard = "previous", CanTypeNonAscii = false };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "café",
            targetProcessName: "firefox",
            strategy: TextInsertionStrategy.DirectTyping
        );

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal("café", platform.TypedText);
        Assert.True(platform.LastTypeUsedUnicodeBackendsOnly);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Theory]
    [InlineData(InsertionFailureReason.NoWaylandTypingTool)]
    [InlineData(InsertionFailureReason.WtypeCompositorUnsupported)]
    // A chain that only skipped ydotool for this text may report no reason at all.
    [InlineData(InsertionFailureReason.None)]
    public async Task InsertTextAsync_direct_typing_strategy_copies_non_ascii_when_only_ydotool_could_type_it(
        InsertionFailureReason platformReason
    )
    {
        // ydotool-only Wayland: typing "café" with ydotool would land "caf" and report Typed.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            CanTypeNonAscii = false,
            UnicodeBackendsAvailable = false,
            UnicodeOnlyFailureReason = platformReason,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "café",
            targetProcessName: "python3",
            strategy: TextInsertionStrategy.DirectTyping
        );

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.NonAsciiTypingUnavailable, sut.LastFailureReason);
        Assert.True(platform.LastTypeUsedUnicodeBackendsOnly);
        Assert.Null(platform.TypedText);
        Assert.False(platform.PasteSent);
        Assert.Equal("café", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_direct_typing_strategy_does_not_blame_ydotool_when_another_backend_failed()
    {
        // wtype-only chain: wtype ran and exited non-zero, so no ydotool was held back.
        var platform = new FakeTextInsertionPlatform { Clipboard = "previous", TypeSucceeds = false };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "café",
            targetProcessName: "python3",
            strategy: TextInsertionStrategy.DirectTyping
        );

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.None, sut.LastFailureReason);
        Assert.False(platform.PasteSent);
        Assert.Equal("café", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_direct_typing_strategy_types_ascii_with_any_backend()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            CanTypeNonAscii = false,
            UnicodeBackendsAvailable = false,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "cafe",
            targetProcessName: "python3",
            strategy: TextInsertionStrategy.DirectTyping
        );

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal("cafe", platform.TypedText);
        Assert.False(platform.LastTypeUsedUnicodeBackendsOnly);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_known_app_types_non_ascii_with_unicode_backends_only()
    {
        var platform = new FakeTextInsertionPlatform { Clipboard = "previous" };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "café",
            targetProcessName: "firefox",
            targetWindowTitle: "QA — Mozilla Firefox"
        );

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal("café", platform.TypedText);
        Assert.True(platform.LastTypeUsedUnicodeBackendsOnly);
        Assert.False(platform.PasteSent);
    }

    [Fact]
    public async Task InsertTextAsync_known_app_pastes_non_ascii_when_unicode_backends_fail()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = true,
            TypeSucceeds = false,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "café",
            targetProcessName: "firefox",
            targetWindowTitle: "QA — Mozilla Firefox"
        );

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.True(platform.LastTypeUsedUnicodeBackendsOnly);
        Assert.True(platform.PasteSent);
    }

    [Fact]
    public async Task InsertTextAsync_copy_only_strategy_ignores_auto_paste()
    {
        var platform = new FakeTextInsertionPlatform { Clipboard = "previous" };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            "new text",
            strategy: TextInsertionStrategy.CopyOnly
        );

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal("new text", platform.Clipboard);
        Assert.False(platform.PasteSent);
        Assert.Null(platform.TypedText);
    }

    [Fact]
    public async Task InsertTextAsync_empty_text_with_auto_enter_requires_paste_tool()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteAvailable = false,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("", autoEnter: true);

        Assert.Equal(InsertionResult.MissingPasteTool, result);
        Assert.False(platform.EnterSent);
        Assert.False(platform.PasteSent);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_session_locked_while_waiting_only_copies()
    {
        var restoreFloor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            DelayOverride = delay =>
                delay >= TimeSpan.FromMilliseconds(400) ? restoreFloor.Task : Task.CompletedTask,
        };
        var inputAllowed = true;
        // ReSharper disable once AccessToModifiedClosure -- the test flips inputAllowed to model a lock while the insertion waits.
        var sut = new TextInsertionService(platform, inputAllowed: () => inputAllowed);
        var request = new TextInsertionRequest(
            "text",
            TargetWindowId: "x11-target",
            Strategy: TextInsertionStrategy.ClipboardPaste
        );

        var first = sut.InsertTextAsync(request);
        var queued = sut.InsertTextAsync(request with { Text = "queued text" });
        inputAllowed = false;
        restoreFloor.SetResult();

        Assert.Equal(InsertionResult.Pasted, await first);
        Assert.Equal(InsertionResult.CopiedToClipboard, await queued);
        Assert.Equal(1, platform.PasteAttemptCount);
        Assert.Equal("queued text", platform.Clipboard);
    }

    [Theory]
    [InlineData("x11-target", InsertionResult.Pasted)]
    [InlineData(null, InsertionResult.CopiedToClipboard)]
    public async Task InsertTextAsync_queued_behind_another_insertion_pastes_only_into_a_window_it_can_reactivate(
        string? targetWindowId,
        InsertionResult expected
    )
    {
        var restoreFloor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            DelayOverride = delay =>
                delay >= TimeSpan.FromMilliseconds(400) ? restoreFloor.Task : Task.CompletedTask,
        };
        var sut = new TextInsertionService(platform);
        var request = new TextInsertionRequest(
            "text",
            TargetWindowId: targetWindowId,
            Strategy: TextInsertionStrategy.ClipboardPaste
        );

        var first = sut.InsertTextAsync(request);
        var queued = sut.InsertTextAsync(request with { Text = "queued text" });
        restoreFloor.SetResult();

        Assert.Equal(InsertionResult.Pasted, await first);
        Assert.Equal(expected, await queued);
    }

    [Theory]
    [InlineData(true, InsertionResult.Pasted)]
    [InlineData(false, InsertionResult.CopiedToClipboard)]
    public async Task InsertTextAsync_queued_behind_another_insertion_pastes_where_its_focus_check_still_passes(
        bool stillFocused,
        InsertionResult expected
    )
    {
        var restoreFloor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            DelayOverride = delay =>
                delay >= TimeSpan.FromMilliseconds(400) ? restoreFloor.Task : Task.CompletedTask,
        };
        var sut = new TextInsertionService(platform);
        var request = new TextInsertionRequest("text", Strategy: TextInsertionStrategy.ClipboardPaste);

        var first = sut.InsertTextAsync(request);
        var queued = sut.InsertTextAsync(
            request with { Text = "queued text", TargetStillFocused = () => Task.FromResult(stillFocused) }
        );
        restoreFloor.SetResult();

        Assert.Equal(InsertionResult.Pasted, await first);
        Assert.Equal(expected, await queued);
    }

    [Fact]
    public async Task CaptureSelectedTextAsync_while_an_insertion_holds_the_clipboard_sends_no_copy()
    {
        var restoreFloor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            SelectionText = "the selected text",
            DelayOverride = delay =>
                delay >= TimeSpan.FromMilliseconds(400) ? restoreFloor.Task : Task.CompletedTask,
        };
        var sut = new TextInsertionService(platform);

        var insertion = sut.InsertTextAsync(
            new TextInsertionRequest("pasted text", Strategy: TextInsertionStrategy.ClipboardPaste)
        );
        var captured = await sut.CaptureSelectedTextAsync();

        // The probe would overwrite the clipboard the insertion has yet to restore.
        Assert.Equal("", captured);
        Assert.Equal(0, platform.CopyAttemptCount);
        Assert.Equal("pasted text", platform.Clipboard);

        restoreFloor.SetResult();
        Assert.Equal(InsertionResult.Pasted, await insertion);
        Assert.Equal("previous", platform.Clipboard);
        Assert.Equal("the selected text", await sut.CaptureSelectedTextAsync());
    }

    [Fact]
    public async Task CaptureSelectedTextAsync_returns_selection_and_restores_clipboard()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            SelectionText = "the selected text",
        };
        var sut = new TextInsertionService(platform);

        var captured = await sut.CaptureSelectedTextAsync();

        Assert.Equal("the selected text", captured);
        Assert.Equal("previous", platform.Clipboard);
        // GUI targets copy with plain Ctrl+C.
        Assert.False(platform.LastCopyUsedTerminalShortcut);
    }

    [Fact]
    public async Task CaptureSelectedTextAsync_uses_terminal_copy_shortcut_for_terminal_targets()
    {
        // Terminals map plain Ctrl+C to SIGINT, so the probe must use Ctrl+Shift+C there.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            SelectionText = "the selected text",
        };
        var sut = new TextInsertionService(platform);

        var captured = await sut.CaptureSelectedTextAsync(targetIsTerminal: true);

        Assert.Equal("the selected text", captured);
        Assert.True(platform.LastCopyUsedTerminalShortcut);
    }

    [Theory]
    [InlineData("ghostty")]
    [InlineData("gnome-terminal-")]
    [InlineData("konsole")]
    [InlineData("xfce4-terminal")]
    public void IsTerminalApp_detects_terminals(string process)
    {
        Assert.True(TextInsertionService.IsTerminalApp(process));
    }

    [Theory]
    [InlineData("firefox")]
    [InlineData("code")]
    [InlineData(null)]
    public void IsTerminalApp_rejects_non_terminals(string? process)
    {
        Assert.False(TextInsertionService.IsTerminalApp(process));
    }

    [Fact]
    public async Task CaptureSelectedTextAsync_returns_empty_when_copy_leaves_clipboard_unchanged()
    {
        // No selection: Ctrl+C is a no-op, so the pre-existing clipboard content must NOT be
        // mistaken for a selection. The stale clipboard is also restored.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "stale clipboard content",
            SelectionText = null,
        };
        var sut = new TextInsertionService(platform);

        var captured = await sut.CaptureSelectedTextAsync();

        Assert.Equal("", captured);
        Assert.Equal("stale clipboard content", platform.Clipboard);
    }

    [Fact]
    public async Task CaptureSelectedTextAsync_retries_copy_until_selection_lands()
    {
        // The first two synthesized copies are dropped (ydotool race); the third lands. The
        // retry loop must ride that out rather than reporting nothing selected.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            SelectionText = "the selected text",
            CopyLandsOnAttempt = 3,
        };
        var sut = new TextInsertionService(platform);

        var captured = await sut.CaptureSelectedTextAsync();

        Assert.Equal("the selected text", captured);
        Assert.Equal("previous", platform.Clipboard);
        Assert.Equal(3, platform.CopyAttemptCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task CaptureSelectedTextAsync_canceled_sends_no_further_copy_and_restores_clipboard(int copiesBefore)
    {
        using var cancellation = new CancellationTokenSource();
        var platform = new FakeTextInsertionPlatform { Clipboard = "previous", SelectionText = null };
        if (copiesBefore == 0)
        {
            await cancellation.CancelAsync();
        }

        // ReSharper disable once AccessToDisposedClosure -- only runs inside the awaited capture.
        platform.OnDelay = _ => cancellation.Cancel();
        var sut = new TextInsertionService(platform);

        var captured = await sut.CaptureSelectedTextAsync(cancellation: cancellation.Token);

        Assert.Equal("", captured);
        Assert.Equal(copiesBefore, platform.CopyAttemptCount);
        // The sentinel and the restore; untouched when canceled before.
        Assert.Equal(copiesBefore * 2, platform.SetClipboardCount);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task CaptureSelectedTextAsync_returns_empty_when_copy_never_lands()
    {
        // With the ydotool key-delay making Ctrl+C reliable, a probe that never lands genuinely
        // means nothing is selected — capture must report empty rather than reviving a stale
        // PRIMARY selection (which had made a follow-up command act on a stale fragment).
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            SelectionText = null,
        };
        var sut = new TextInsertionService(platform);

        var captured = await sut.CaptureSelectedTextAsync();

        Assert.Equal("", captured);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task CaptureSelectedTextAsync_returns_empty_when_copy_fails()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            CopySucceeds = false,
        };
        var sut = new TextInsertionService(platform);

        var captured = await sut.CaptureSelectedTextAsync();

        Assert.Equal("", captured);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Fact]
    public async Task CaptureSelectedTextAsync_preserves_nontext_clipboard_when_no_selection()
    {
        // A null clipboard read models non-text data (image/file list). With nothing selected
        // the probe must not prime a sentinel over it or clear it — the clipboard stays intact.
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = null,
            ClipboardHasNonTextFormats = true,
            SelectionText = null,
        };
        var errorLog = new RecordingErrorLogService();
        var sut = new TextInsertionService(platform, errorLog);

        var captured = await sut.CaptureSelectedTextAsync();

        Assert.Equal("", captured);
        Assert.Null(platform.Clipboard);
        var entry = Assert.Single(errorLog.AddedEntries);
        Assert.Equal(ErrorCategory.Insertion, entry.Category);
        Assert.Contains("could not be restored", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CaptureSelectedTextAsync_richer_clipboard_restores_plain_text_and_logs_loss()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            ClipboardHasNonTextFormats = true,
            SelectionText = "the selected text",
        };
        var errorLog = new RecordingErrorLogService();
        var sut = new TextInsertionService(platform, errorLog);

        var captured = await sut.CaptureSelectedTextAsync();

        Assert.Equal("the selected text", captured);
        Assert.Equal("previous", platform.Clipboard);
        var entry = Assert.Single(errorLog.AddedEntries);
        Assert.Equal(ErrorCategory.Insertion, entry.Category);
        Assert.Contains(
            "only its plain-text content was restored",
            entry.Message,
            StringComparison.Ordinal
        );
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("text/plain;charset=utf-8\n", false)]
    [InlineData("text/plain;charset=utf-8\ntext/html\n", true)]
    [InlineData("image/png\n", true)]
    // Native GTK3 plain-text copy as wl-paste lists it, duplicates included.
    [InlineData(
        "text/plain\ntext/plain;charset=utf-8\nSTRING\nTEXT\nCOMPOUND_TEXT\nUTF8_STRING\nSTRING\nTEXT\n",
        false
    )]
    // Native GTK plain-text copy on KDE Wayland also lists SAVE_TARGETS negotiation metadata.
    [InlineData(
        "text/plain;charset=utf-8\nUTF8_STRING\nCOMPOUND_TEXT\nTEXT\ntext/plain\nSTRING\nSAVE_TARGETS\n",
        false
    )]
    [InlineData("SAVE_TARGETS\ntext/html\n", true)]
    [InlineData("COMPOUND_TEXT\ntext/html\n", true)]
    [InlineData("TARGETS\nMULTIPLE\nSTRING\nUTF8_STRING\ntext/plain\n", false)]
    [InlineData(
        "TARGETS\nMULTIPLE\nSTRING\nUTF8_STRING\ntext/plain\ntext/uri-list\n",
        true
    )]
    [InlineData(
        "TARGETS\nMULTIPLE\nSTRING\nUTF8_STRING\ntext/plain\nx-special/gnome-copied-files\n",
        true
    )]
    // ICCCM metadata / side-effect targets carry no content of their own.
    [InlineData("TARGETS\nSTRING\nLENGTH\n", false)]
    [InlineData("TARGETS\nSTRING\nDELETE\n", false)]
    [InlineData("TARGETS\nSTRING\nINSERT_SELECTION\n", false)]
    [InlineData("TARGETS\nSTRING\nINSERT_PROPERTY\n", false)]
    [InlineData(
        "TARGETS\nMULTIPLE\nTIMESTAMP\nLENGTH\nDELETE\nINSERT_SELECTION\nINSERT_PROPERTY\nSTRING\nUTF8_STRING\nTEXT\nCOMPOUND_TEXT\n",
        false
    )]
    // A real rich format alongside them still counts.
    [InlineData("TARGETS\nSTRING\nLENGTH\ntext/html\n", true)]
    // Xwayland bridges an X11 owner's targets to Wayland verbatim, TARGETS included.
    [InlineData("text/plain;charset=utf-8\nUTF8_STRING\nTARGETS\n", false)]
    [InlineData("text/plain;charset=utf-8\nUTF8_STRING\nTARGETS\ntext/html\n", true)]
    public void LinuxTextInsertionPlatform_ListingHasNonTextFormats_classifies_targets(
        string listing,
        bool expected
    )
    {
        Assert.Equal(expected, LinuxTextInsertionPlatform.ListingHasNonTextFormats(listing));
    }

    [Fact]
    public void LinuxTextInsertionPlatform_RichTargets_keeps_only_content_formats()
    {
        const string listing =
            "SAVE_TARGETS\nTIMESTAMP\nTARGETS\ntext/html\nUTF8_STRING\nCOMPOUND_TEXT\nTEXT\nSTRING\n"
            + "text/plain;charset=utf-8\nimage/png\ntext/html\n";

        Assert.Equal(["text/html", "image/png"], LinuxTextInsertionPlatform.RichTargets(listing));
    }

    [Fact]
    public void LinuxTextInsertionPlatform_ContentTargets_keeps_text_encodings_and_drops_protocol_targets()
    {
        // The Wayland snapshot is served back as captured, so the owner's text encodings must survive.
        const string listing =
            "SAVE_TARGETS\nTIMESTAMP\nTARGETS\nMULTIPLE\ntext/html\nUTF8_STRING\nCOMPOUND_TEXT\n"
            + "text/plain\ntext/plain;charset=utf-8\nimage/png\ntext/plain\n";

        Assert.Equal(
            ["text/html", "UTF8_STRING", "COMPOUND_TEXT", "text/plain", "text/plain;charset=utf-8", "image/png"],
            LinuxTextInsertionPlatform.ContentTargets(listing)
        );
    }

    [Theory]
    [InlineData("text/plain", false)]
    [InlineData("text/plain;charset=utf-8", false)]
    [InlineData("TEXT/PLAIN ; charset=utf-8", false)]
    [InlineData("UTF8_STRING", false)]
    [InlineData("text/plain-example", true)]
    [InlineData("text/plainish", true)]
    public void LinuxTextInsertionPlatform_ListingHasNonTextFormats_matches_the_plain_text_subtype(
        string target,
        bool expected
    )
    {
        Assert.Equal(expected, LinuxTextInsertionPlatform.ListingHasNonTextFormats(target + "\n"));
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_WaylandRichCapture_shares_one_budget_across_the_probe_and_reads()
    {
        // Each step fits the budget on its own; together they overrun it.
        var budget = TimeSpan.FromMilliseconds(1000);
        var step = TimeSpan.FromMilliseconds(700);
        var clock = new ManualTimeProvider();
        var probe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeProcessRunner();
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--list-types"]),
            "text/html\ntext/plain\n"
        );
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--no-newline", "-t", "text/plain"]),
            "previous"
        );
        var slowRead = runner.Hold(["--no-newline", "-t", "text/html"]);
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner,
            () => probe.Task,
            budget,
            clock
        );

        try
        {
            var capture = platform.TryCaptureRichClipboardAsync();
            clock.Advance(step);
            probe.SetResult(true);
            Assert.True(slowRead.Launched.Wait(TimeSpan.FromSeconds(10)));

            clock.Advance(step);

            Assert.Null(await capture.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            slowRead.TryExitWith();
        }
    }

    // GNOME: wl-copy and wl-paste wait for keyboard focus, so a window switch makes one call hang. The next one works.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task LinuxTextInsertionPlatform_Wayland_copies_the_text_when_one_wl_copy_hangs(int hungCalls)
    {
        var writes = 0;
        var runner = new FakeProcessRunner();
        runner.TimeOutWhen((file, _) => file == "wl-copy" && ++writes <= hungCalls);
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("Wayland", false, true), runner);

        Assert.True(await platform.SetClipboardTextAsync("dictated"));
        Assert.Equal(hungCalls + 1, runner.Invocations.Count);
        Assert.All(runner.Invocations, call => Assert.Equal(("wl-copy", "dictated"), (call.FileName, call.StandardInput)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task LinuxTextInsertionPlatform_Wayland_reads_the_clipboard_when_one_wl_paste_hangs(int hungCalls)
    {
        var reads = 0;
        var runner = new FakeProcessRunner();
        runner.TimeOutWhen((file, _) => file == "wl-paste" && ++reads <= hungCalls);
        runner.RespondWith((file, _) => file == "wl-paste", "previous");
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("Wayland", false, true), runner);

        Assert.Equal("previous", await platform.TryGetClipboardTextAsync());
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_Wayland_lists_the_formats_when_one_wl_paste_hangs()
    {
        var reads = 0;
        var runner = new FakeProcessRunner();
        runner.TimeOutWhen((file, _) => file == "wl-paste" && ++reads == 1);
        runner.RespondWith((file, _) => file == "wl-paste", "text/plain\n");
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("Wayland", false, true), runner);

        Assert.True(await platform.ClipboardOffersOnlyTextAsync());
    }

    [Theory]
    [InlineData("--list-types")]
    [InlineData("COMPOUND_TEXT")]
    public async Task LinuxTextInsertionPlatform_Wayland_decodes_COMPOUND_TEXT_when_one_wl_paste_hangs(string hungCall)
    {
        var hung = false;
        var runner = new FakeProcessRunner();
        runner.TimeOutWhen((_, args) => args.Contains(hungCall) && !hung && (hung = true));
        runner.RespondWith((_, args) => args.Contains("--list-types"), "COMPOUND_TEXT\n");
        runner.RespondWith((_, args) => args.Contains("COMPOUND_TEXT"), "previous");
        runner.RespondWith((file, _) => file == "wl-paste", "");
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("Wayland", false, true), runner);

        Assert.Equal("previous", await platform.TryGetClipboardTextAsync());
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_Wayland_gives_the_second_try_the_full_timeout()
    {
        var runner = CreateTimedOutProcessRunner();
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("Wayland", false, true), runner);

        Assert.False(await platform.SetClipboardTextAsync("dictated"));

        Assert.Equal(
            [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)],
            runner.Invocations.Select(call => call.Timeout!.Value)
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_Wayland_does_not_repeat_a_wl_copy_that_fails()
    {
        var runner = new FakeProcessRunner();
        runner.FailWhen((file, _) => file == "wl-copy", "no compositor");
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("Wayland", false, true), runner);

        Assert.False(await platform.SetClipboardTextAsync("dictated"));

        Assert.Single(runner.Invocations);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_Xclip_is_not_tried_again()
    {
        var runner = CreateTimedOutProcessRunner();
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("X11", true, false), runner);

        Assert.False(await platform.SetClipboardTextAsync("dictated"));

        var call = Assert.Single(runner.Invocations);
        Assert.Equal(("xclip", TimeSpan.FromSeconds(5)), (call.FileName, call.Timeout!.Value));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LinuxTextInsertionPlatform_Wayland_cancelled_read_stops_without_another_try(int cancelledTry)
    {
        using var cts = new CancellationTokenSource();
        var runner = new FakeProcessRunner();
        var first = runner.Hold(["--no-newline"]);
        var second = runner.Hold(["--no-newline"]);
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("Wayland", false, true), runner);

        var read = platform.TryGetClipboardTextAsync(int.MaxValue, cts.Token);
        if (cancelledTry == 2)
        {
            first.Exit.SetResult(new ProcessRunResult(true, true, -1, "", ""));
            Assert.True(second.Launched.Wait(TimeSpan.FromSeconds(10), cts.Token));
        }

        await cts.CancelAsync();

        Assert.Null(await read.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None));
        Assert.Equal(cancelledTry, runner.InvocationsSnapshot().Length);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_WaylandRichCapture_gives_up_on_a_probe_that_never_answers()
    {
        var runner = new FakeProcessRunner();
        var probe = new TaskCompletionSource<bool>();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner,
            () => probe.Task,
            TimeSpan.FromMilliseconds(200)
        );

        Assert.Null(await platform.TryCaptureRichClipboardAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_WaylandRichCapture_without_data_control_reads_nothing()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--list-types"]),
            "text/html\ntext/plain\n"
        );
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner,
            () => Task.FromResult(false)
        );

        Assert.Null(await platform.TryCaptureRichClipboardAsync());
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_WaylandRichCapture_with_data_control_reads_every_type()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--list-types"]),
            "text/html\ntext/plain\n"
        );
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--no-newline", "-t", "text/html"]),
            "<p>previous</p>"
        );
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--no-newline", "-t", "text/plain"]),
            "previous"
        );
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner,
            () => Task.FromResult(true)
        );

        var formats = await platform.TryCaptureRichClipboardAsync();

        Assert.NotNull(formats);
        Assert.Equal(["text/html", "text/plain"], formats.Select(format => format.MimeType));
        Assert.Equal("<p>previous</p>"u8.ToArray(), formats[0].Data);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_WaylandRichCapture_leaves_out_the_text_target_wl_paste_cannot_read()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--list-types"]),
            "text/html\ntext\nTEXT\ntext/plain\n"
        );
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--no-newline", "-t", "text/html"]),
            "<p>previous</p>"
        );
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--no-newline", "-t", "TEXT"]),
            "previous"
        );
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--no-newline", "-t", "text/plain"]),
            "previous"
        );
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner,
            () => Task.FromResult(true)
        );

        var formats = await platform.TryCaptureRichClipboardAsync();

        Assert.NotNull(formats);
        Assert.Equal(["text/html", "TEXT", "text/plain"], formats.Select(format => format.MimeType));
        Assert.DoesNotContain(runner.Invocations, invocation => invocation.Args.SequenceEqual(["--no-newline", "-t", "text"]));
    }

    [Theory]
    [InlineData(null, "/run/user/1000", "/run/user/1000/wayland-0")]
    [InlineData("", "/run/user/1000", null)]
    [InlineData("wayland-1", "/run/user/1000", "/run/user/1000/wayland-1")]
    [InlineData("/tmp/custom-socket", null, "/tmp/custom-socket")]
    [InlineData("wayland-1", null, null)]
    [InlineData("wayland-1", "run/user/1000", null)]
    public void WaylandDataControlClipboard_ResolveSocketPath_matches_libwayland(
        string? display,
        string? runtimeDir,
        string? expected
    )
    {
        Assert.Equal(expected, WaylandDataControlClipboard.ResolveSocketPath(display, runtimeDir));
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_X11ClipboardRead_FallsBackToCompoundText()
    {
        var runner = new FakeProcessRunner();
        runner.FailWhen(
            (file, args) => file == "xclip" && args.SequenceEqual(["-selection", "clipboard", "-o"]),
            "Error: target STRING not available"
        );
        runner.RespondWith(
            (file, args) =>
                file == "xclip"
                && args.SequenceEqual(["-selection", "clipboard", "-o", "-t", "COMPOUND_TEXT"]),
            "PRIOR \e$(BEl5~"
        );
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("X11", true, false, "xclip"), runner);

        Assert.Equal("PRIOR 東京", await platform.TryGetClipboardTextAsync());
        Assert.Equal("PRIOR 東", await platform.TryGetClipboardTextAsync(7));
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_X11ClipboardRead_TextOwnerMakesNoExtraReads()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith(
            (file, args) => file == "xclip" && args.SequenceEqual(["-selection", "clipboard", "-o"]),
            "PRIOR café"
        );
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("X11", true, false, "xclip"), runner);

        Assert.Equal("PRIOR café", await platform.TryGetClipboardTextAsync());
        Assert.Equal("PRIOR", await platform.TryGetClipboardTextAsync(5));
        Assert.All(runner.Invocations, call => Assert.Equal(["-selection", "clipboard", "-o"], call.Args));
        Assert.Equal(2, runner.Invocations.Count);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_X11ClipboardRead_EmptyTextStaysEmptyWithoutWlPaste()
    {
        var runner = new FakeProcessRunner();
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("X11", true, false, "xclip"), runner);

        Assert.Equal("", await platform.TryGetClipboardTextAsync());
        var call = Assert.Single(runner.Invocations);
        Assert.Equal("xclip", call.FileName);
    }

    private const string GnomeCompoundTextWithSaveTargets = "SAVE_TARGETS\nCOMPOUND_TEXT\nMULTIPLE\nTARGETS\nTIMESTAMP\n";
    private const string GnomeCompoundTextOnly = "COMPOUND_TEXT\nMULTIPLE\nTARGETS\nTIMESTAMP\n";

    // COMPOUND_TEXT a GTK3 owner serves: "latin" = "PRIOR café Ω 東京" (Latin-1 bytes plus escapes),
    // "escapes" = "PRIOR 東京" (7-bit escapes only, so valid UTF-8), "ascii" = "PRIOR cafe".
    private static (byte[] Bytes, string Text) CompoundTextSample(string kind) =>
        kind switch
        {
            "latin" => (
                [
                    .. "PRIOR caf"u8, 0xE9, (byte)' ', 0x1B, (byte)'-', (byte)'F', 0xD9, (byte)' ',
                    0x1B, (byte)'$', (byte)'(', (byte)'B', .. "El5~"u8,
                ],
                "PRIOR café Ω 東京"),
            "escapes" => ([.. "PRIOR "u8, 0x1B, (byte)'$', (byte)'(', (byte)'B', .. "El5~"u8], "PRIOR 東京"),
            _ => ("PRIOR cafe"u8.ToArray(), "PRIOR cafe"),
        };

    // Mutter (GNOME) and Hyprland bridge an Xwayland owner that offers only COMPOUND_TEXT with no text type.
    // wl-paste's default read returns the first listed type raw: nothing for SAVE_TARGETS or MULTIPLE, the
    // undecoded bytes when COMPOUND_TEXT comes first (GNOME without SAVE_TARGETS).
    [Theory]
    [InlineData(GnomeCompoundTextWithSaveTargets, false, "latin")]
    [InlineData(GnomeCompoundTextWithSaveTargets, false, "escapes")]
    [InlineData(GnomeCompoundTextWithSaveTargets, false, "ascii")]
    [InlineData(GnomeCompoundTextOnly, true, "latin")]
    [InlineData(GnomeCompoundTextOnly, true, "escapes")]
    [InlineData(GnomeCompoundTextOnly, true, "ascii")]
    [InlineData("MULTIPLE\nCOMPOUND_TEXT\nSAVE_TARGETS\n", false, "latin")]
    [InlineData("MULTIPLE\nCOMPOUND_TEXT\nSAVE_TARGETS\n", false, "ascii")]
    [InlineData("MULTIPLE\nCOMPOUND_TEXT\n", false, "latin")]
    [InlineData("MULTIPLE\nCOMPOUND_TEXT\n", false, "escapes")]
    public async Task LinuxTextInsertionPlatform_WaylandClipboardRead_DecodesCompoundTextOnlyOwner(
        string listing,
        bool defaultReadIsRawCompoundText,
        string kind
    )
    {
        var (bytes, text) = CompoundTextSample(kind);
        var runner = new FakeProcessRunner();
        runner.RespondWithBytes(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--no-newline"]),
            defaultReadIsRawCompoundText ? bytes : []
        );
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--list-types"]),
            listing
        );
        runner.RespondWithBytes(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--no-newline", "-t", "COMPOUND_TEXT"]),
            bytes
        );
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("Wayland", false, true), runner);

        Assert.Equal(text, await platform.TryGetClipboardTextAsync());
        Assert.Equal(text[..8], await platform.TryGetClipboardTextAsync(8));
        Assert.DoesNotContain(runner.Invocations, call => call.FileName == "xclip");
    }

    [Theory]
    [InlineData(GnomeCompoundTextWithSaveTargets, "")]
    [InlineData(GnomeCompoundTextOnly, "\e%/1")]
    public async Task LinuxTextInsertionPlatform_WaylandClipboardRead_UndecodableCompoundTextOnlyOwnerIsUnknown(
        string listing,
        string defaultRead
    )
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--no-newline"]),
            defaultRead
        );
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--list-types"]),
            listing
        );
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--no-newline", "-t", "COMPOUND_TEXT"]),
            "\e%/1"
        );
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("Wayland", false, true), runner);

        Assert.Null(await platform.TryGetClipboardTextAsync());
    }

    // Text owners as GNOME, KDE and Hyprland list them: printable text never consults the type listing.
    [Theory]
    [InlineData("text/plain;charset=utf-8\nUTF8_STRING\nCOMPOUND_TEXT\nTEXT\ntext/plain\nSTRING\nSAVE_TARGETS\n", "PRIOR cafe")]
    [InlineData("text/plain;charset=utf-8\nUTF8_STRING\nCOMPOUND_TEXT\nTEXT\ntext/plain\nSTRING\nSAVE_TARGETS\n", "PRIOR café Ω 東京")]
    [InlineData("text/plain\ntext/plain;charset=utf-8\nSTRING\nTEXT\nCOMPOUND_TEXT\nUTF8_STRING\nSAVE_TARGETS\nMULTIPLE\nTARGETS\nTIMESTAMP\n", "PRIOR café Ω 東京")]
    [InlineData("UTF8_STRING\nCOMPOUND_TEXT\nSAVE_TARGETS\nMULTIPLE\nTARGETS\nTIMESTAMP\n", "PRIOR café Ω 東京\nline2\t✓")]
    [InlineData("UTF8_STRING\nSTRING\nTEXT\ntext/plain;charset=utf-8\ntext/plain\n", "PRIOR cafe")]
    public async Task LinuxTextInsertionPlatform_WaylandClipboardRead_TextOwnerMakesNoExtraReads(
        string listing,
        string text
    )
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--no-newline"]),
            text
        );
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--list-types"]),
            listing
        );
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("Wayland", false, true), runner);

        Assert.Equal(text, await platform.TryGetClipboardTextAsync());
        Assert.Equal(text[..5], await platform.TryGetClipboardTextAsync(5));
        Assert.All(runner.Invocations, call => Assert.Equal(["--no-newline"], call.Args));
        Assert.Equal(2, runner.Invocations.Count);
    }

    // Text with escapes or invalid UTF-8 from an owner that lists a text type is returned as read.
    [Theory]
    [InlineData("text/plain;charset=utf-8\nUTF8_STRING\nCOMPOUND_TEXT\nTEXT\ntext/plain\nSTRING\n", "\e[1mbold\e[0m")]
    [InlineData("UTF8_STRING\nCOMPOUND_TEXT\nMULTIPLE\nTARGETS\nTIMESTAMP\n", "bad \uFFFD byte")]
    public async Task LinuxTextInsertionPlatform_WaylandClipboardRead_ControlTextFromTextOwnerIsUnchanged(
        string listing,
        string text
    )
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--no-newline"]),
            text
        );
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--list-types"]),
            listing
        );
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("Wayland", false, true), runner);

        Assert.Equal(text, await platform.TryGetClipboardTextAsync());
        Assert.Equal(text[..4], await platform.TryGetClipboardTextAsync(4));
        Assert.DoesNotContain(runner.Invocations, call => call.Args.Contains("COMPOUND_TEXT"));
    }

    // An owner that lists a text type really holds empty text; the GTK lists carry COMPOUND_TEXT too.
    [Theory]
    [InlineData("text/plain;charset=utf-8\nUTF8_STRING\nCOMPOUND_TEXT\nTEXT\ntext/plain\nSTRING\nSAVE_TARGETS\n")]
    [InlineData("SAVE_TARGETS\nTIMESTAMP\nTARGETS\nUTF8_STRING\nCOMPOUND_TEXT\n")]
    [InlineData("STRING\nCOMPOUND_TEXT\n")]
    [InlineData("TEXT\nCOMPOUND_TEXT\n")]
    [InlineData("application/x-zerosize\n")]
    [InlineData("")]
    public async Task LinuxTextInsertionPlatform_WaylandClipboardRead_EmptyReadWithoutCompoundTextOnlyListingStaysEmpty(
        string listing
    )
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--list-types"]),
            listing
        );
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("Wayland", false, true), runner);

        Assert.Equal("", await platform.TryGetClipboardTextAsync());
        Assert.Equal("", await platform.TryGetClipboardTextAsync(7));
        Assert.DoesNotContain(runner.Invocations, call => call.Args.Contains("COMPOUND_TEXT"));
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_WaylandClipboardRead_FailedReadStaysNullWithoutFallback()
    {
        var runner = new FakeProcessRunner();
        runner.FailWhen((file, _) => file == "wl-paste", "Nothing is copied");
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("Wayland", false, true), runner);

        Assert.Null(await platform.TryGetClipboardTextAsync());
        Assert.Null(await platform.TryGetClipboardTextAsync(7));
        Assert.Equal(2, runner.Invocations.Count);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_WaylandSessionWithXclipRoute_UsesXclipForAllClipboardOperations()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith(
            (file, args) =>
                file == "xclip" && args.SequenceEqual(["-selection", "clipboard", "-o"]),
            "clipboard text"
        );
        runner.RespondWith(
            (file, args) =>
                file == "xclip"
                && args.SequenceEqual(
                    ["-selection", "clipboard", "-o", "-t", "TARGETS"]
                ),
            "TARGETS\nUTF8_STRING\ntext/html\n"
        );
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "xclip"),
            runner
        );

        Assert.Equal("clipboard text", await platform.TryGetClipboardTextAsync());
        Assert.True(await platform.ClipboardHasNonTextFormatsAsync());
        Assert.True(await platform.SetClipboardTextAsync("replacement"));

        Assert.Collection(
            runner.Invocations,
            call =>
            {
                Assert.Equal("xclip", call.FileName);
                Assert.Equal(["-selection", "clipboard", "-o"], call.Args);
            },
            call =>
            {
                Assert.Equal("xclip", call.FileName);
                Assert.Equal(
                    ["-selection", "clipboard", "-o", "-t", "TARGETS"],
                    call.Args
                );
            },
            call =>
            {
                Assert.Equal("xclip", call.FileName);
                Assert.Equal(["-selection", "clipboard"], call.Args);
                Assert.Equal("replacement", call.StandardInput);
            }
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_WaylandSessionWithXclipRoute_DoesNotUseXdotoolPaste()
    {
        // Deliberate degradation: a Wayland session whose only clipboard tool is
        // xclip still never pastes via xdotool — XTEST can't reach native-Wayland
        // surfaces, so the clipboard fallback covers delivery instead.
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", true, false, "xclip"),
            runner.Run
        );

        Assert.False(platform.IsPasteAvailable);
        Assert.False(await platform.SendPasteAsync());
        Assert.Empty(runner.Calls);
    }

    [Theory]
    [InlineData("Wayland", false, false, "gnome", true, true, false)]
    [InlineData("Wayland", false, true, "gnome", true, true, false)]
    [InlineData("Wayland", false, true, "hyprland", true, true, true)]
    [InlineData("Wayland", false, true, "hyprland", false, false, true)]
    [InlineData("X11", true, false, "gnome", true, true, false)]
    public void LinuxTextInsertionPlatform_CanTypeNonAscii_WhenChainHasUnicodeBackend(
        string sessionType,
        bool hasXdotool,
        bool hasWtype,
        string compositor,
        bool hasYdotool,
        bool hasYdotoolSocket,
        bool expected
    )
    {
        var runner = new RecordingProcessRunner();
        ITextInsertionPlatform platform = new LinuxTextInsertionPlatform(
            SnapshotFor(sessionType, hasXdotool, hasWtype, compositor, hasYdotool, hasYdotoolSocket),
            runner.Run
        );

        Assert.Equal(expected, platform.CanTypeNonAscii);
    }

    [Theory]
    [InlineData("Wayland", false, true, true, true)]
    [InlineData("Wayland", false, false, true, true)]
    [InlineData("Wayland", false, true, false, false)]
    [InlineData("Wayland", true, true, false, false)]
    [InlineData("X11", true, false, false, true)]
    [InlineData("X11", false, false, true, false)]
    public void LinuxTextInsertionPlatform_HasAsciiOnlyTypingBackend_WhenChainHasXdotoolOrYdotool(
        string sessionType,
        bool hasXdotool,
        bool hasWtype,
        bool ydotoolUsable,
        bool expected
    )
    {
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor(sessionType, hasXdotool, hasWtype, "hyprland", ydotoolUsable, ydotoolUsable),
            new RecordingProcessRunner().Run
        );

        Assert.Equal(expected, platform.HasAsciiOnlyTypingBackend);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_ClipboardRead_UsesOneSecondForTheFirstTry()
    {
        var runner = new FakeProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner
        );

        await platform.TryGetClipboardTextAsync();

        Assert.Equal("wl-paste", runner.Invocations[0].FileName);
        Assert.Equal(["--no-newline"], runner.Invocations[0].Args);
        Assert.All(runner.Invocations, call => Assert.Equal(TimeSpan.FromSeconds(1), call.Timeout));
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_ClipboardRead_TimeoutReturnsNull()
    {
        var runner = CreateTimedOutProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner
        );

        var result = await platform.TryGetClipboardTextAsync();

        Assert.Null(result);
        Assert.Equal(2, runner.Invocations.Count);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_ClipboardRead_StartFailureTracesAndReturnsNull()
    {
        var runner = new FakeProcessRunner { Default = FakeProcessRunner.NotStarted() };
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner
        );
        await using var traceOutput = new StringWriter();
        using TraceListener traceListener = new TextWriterTraceListener(traceOutput);
        Trace.Listeners.Add(traceListener);

        string? result;
        try
        {
            result = await platform.TryGetClipboardTextAsync();
        }
        finally
        {
            Trace.Listeners.Remove(traceListener);
        }

        Assert.Null(result);
        Assert.Contains(
            "[TextInsertionService] clipboard read failed: fake: process not started",
            traceOutput.ToString(),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_ClipboardWrite_UsesOneSecondForTheFirstTry()
    {
        var runner = new FakeProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner
        );

        var result = await platform.SetClipboardTextAsync("hello");

        Assert.True(result);
        var call = Assert.Single(runner.Invocations);
        Assert.Equal("wl-copy", call.FileName);
        Assert.Equal(["--type", "text/plain;charset=utf-8"], call.Args);
        Assert.Equal("hello", call.StandardInput);
        Assert.Equal(TimeSpan.FromSeconds(1), call.Timeout);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_ClipboardWrite_TimeoutReturnsFalse()
    {
        var runner = CreateTimedOutProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner
        );

        var result = await platform.SetClipboardTextAsync("hello");

        Assert.False(result);
        Assert.Equal(2, runner.Invocations.Count);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_ClipboardWrite_StartFailureTracesAndReturnsFalse()
    {
        var runner = new FakeProcessRunner { Default = FakeProcessRunner.NotStarted() };
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner
        );
        await using var traceOutput = new StringWriter();
        using TraceListener traceListener = new TextWriterTraceListener(traceOutput);
        Trace.Listeners.Add(traceListener);

        bool result;
        try
        {
            result = await platform.SetClipboardTextAsync("hello");
        }
        finally
        {
            Trace.Listeners.Remove(traceListener);
        }

        Assert.False(result);
        Assert.Contains(
            "[TextInsertionService] clipboard write failed: fake: process not started",
            traceOutput.ToString(),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_ClipboardFormatListing_UsesOneSecondForTheFirstTry()
    {
        var runner = new FakeProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner
        );

        await platform.ClipboardHasNonTextFormatsAsync();

        var call = Assert.Single(runner.Invocations);
        Assert.Equal("wl-paste", call.FileName);
        Assert.Equal(["--list-types"], call.Args);
        Assert.Equal(TimeSpan.FromSeconds(1), call.Timeout);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_ClipboardFormatListing_KdeGtkPlainTextIsTextOnly()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--list-types"]),
            "text/plain;charset=utf-8\nUTF8_STRING\nCOMPOUND_TEXT\nTEXT\ntext/plain\nSTRING\nSAVE_TARGETS\n"
        );
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner
        );

        Assert.False(await platform.ClipboardHasNonTextFormatsAsync());

        var call = Assert.Single(runner.Invocations);
        Assert.Equal("wl-paste", call.FileName);
        Assert.Equal(["--list-types"], call.Args);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_ClipboardFormatListing_XwaylandPlainTextIsTextOnly()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--list-types"]),
            "text/plain;charset=utf-8\nUTF8_STRING\nTARGETS\n"
        );
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner
        );

        Assert.False(await platform.ClipboardHasNonTextFormatsAsync());
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_ClipboardFormatListing_TimeoutReturnsFalse()
    {
        var runner = CreateTimedOutProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner
        );

        var result = await platform.ClipboardHasNonTextFormatsAsync();

        Assert.False(result);
        Assert.Equal(2, runner.Invocations.Count);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_ClipboardOffersOnlyText_is_unknown_without_a_successful_listing()
    {
        var timedOut = new LinuxTextInsertionPlatform(SnapshotFor("Wayland", false, true), CreateTimedOutProcessRunner());
        var notStarted = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            new FakeProcessRunner { Default = FakeProcessRunner.NotStarted() }
        );
        var textOnlyRunner = new FakeProcessRunner();
        textOnlyRunner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--list-types"]),
            "text/plain;charset=utf-8\ntext/plain\nUTF8_STRING\n"
        );
        var textOnly = new LinuxTextInsertionPlatform(SnapshotFor("Wayland", false, true), textOnlyRunner);

        var richRunner = new FakeProcessRunner();
        richRunner.RespondWith(
            (file, args) => file == "wl-paste" && args.SequenceEqual(["--list-types"]),
            "text/html\ntext/plain\n"
        );
        var rich = new LinuxTextInsertionPlatform(SnapshotFor("Wayland", false, true), richRunner);

        Assert.Null(await timedOut.ClipboardOffersOnlyTextAsync());
        Assert.Null(await notStarted.ClipboardOffersOnlyTextAsync());
        Assert.True(await textOnly.ClipboardOffersOnlyTextAsync());
        Assert.False(await rich.ClipboardOffersOnlyTextAsync());
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_ClipboardFormatListing_StartFailureTracesAndReturnsFalse()
    {
        var runner = new FakeProcessRunner { Default = FakeProcessRunner.NotStarted() };
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner
        );
        await using var traceOutput = new StringWriter();
        using TraceListener traceListener = new TextWriterTraceListener(traceOutput);
        Trace.Listeners.Add(traceListener);

        bool result;
        try
        {
            result = await platform.ClipboardHasNonTextFormatsAsync();
        }
        finally
        {
            Trace.Listeners.Remove(traceListener);
        }

        Assert.False(result);
        Assert.Contains(
            "[TextInsertionService] clipboard format listing failed: fake: process not started",
            traceOutput.ToString(),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_InjectorCalls_UseSixtySecondTimeout()
    {
        var runner = new FakeProcessRunner();
        var wtypePlatform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", false, false),
            runner
        );
        var ydotoolPlatform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, false, "gnome", true, true),
            runner
        );
        var xdotoolPlatform = new LinuxTextInsertionPlatform(
            SnapshotFor("X11", true, false),
            runner
        );

        Assert.True(await wtypePlatform.TypeTextAsync("hello"));
        Assert.True(await ydotoolPlatform.TypeTextAsync("hello"));
        Assert.True(await xdotoolPlatform.TypeTextAsync("hello"));

        // Hyprland probes the focused window before trying wtype.
        Assert.Equal(["hyprctl", "wtype", "ydotool", "xdotool"], runner.Invocations.Select(i => i.FileName));
        Assert.All(
            runner.Invocations.Skip(1),
            invocation => Assert.Equal(TimeSpan.FromSeconds(60), invocation.Timeout)
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_WtypeTimeout_FailsCleanly()
    {
        var runner = CreateTimedOutProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", false, false),
            runner
        );

        var result = await platform.TypeTextAsync("hello");

        Assert.False(result);
        // The timed-out focused-window probe must not block the wtype attempt.
        Assert.Equal(["hyprctl", "wtype"], runner.Invocations.Select(i => i.FileName));
        Assert.Equal(TimeSpan.FromSeconds(60), runner.Invocations[1].Timeout);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_XdotoolTimeout_FailsCleanly()
    {
        var runner = CreateTimedOutProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("X11", true, false),
            runner
        );

        var result = await platform.TypeTextAsync("hello");

        Assert.False(result);
        var call = Assert.Single(runner.Invocations);
        Assert.Equal("xdotool", call.FileName);
        Assert.Equal(TimeSpan.FromSeconds(60), call.Timeout);
    }

    [Theory]
    [InlineData("chrome", false)]
    [InlineData("gnome-terminal", true)]
    public async Task LongX11_AutoPastesOnceWithoutTypingAPrefix(string process, bool terminal)
    {
        var text = new string('x', 16_690);
        var platform = new FakeTextInsertionPlatform { MaxDirectTypingLength = 2048, Clipboard = "previous" };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(text, targetProcessName: process);

        Assert.Equal(InsertionResult.Pasted, result);
        Assert.Null(platform.TypedText);
        Assert.Equal(1, platform.PasteAttemptCount);
        Assert.Equal(terminal, platform.LastPasteUsedTerminalShortcut);
        Assert.Equal("previous", platform.Clipboard);
    }

    [Theory]
    [InlineData("editor", "")]
    [InlineData("konsole", "\r\n")]
    public async Task LongX11_DirectCopiesEverythingBeforeAnyKeystroke(string process, string separator)
    {
        var text = new string('a', 1024) + separator + new string('z', 1025);
        var platform = new FakeTextInsertionPlatform { MaxDirectTypingLength = 2048 };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(text, targetProcessName: process,
            autoEnter: true, strategy: TextInsertionStrategy.DirectTyping);

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(text, platform.Clipboard);
        Assert.Equal(1, platform.SetClipboardCount);
        Assert.Null(platform.TypedText);
        Assert.False(platform.PasteSent);
        Assert.False(platform.EnterSent);
    }

    [Theory]
    [InlineData("xterm")]
    [InlineData("chrome")]
    public async Task LongX11_AutoDoesNotPasteOrSubmitWhenTargetCannotAcceptIt(string process)
    {
        var text = new string('x', 11_890);
        var platform = new FakeTextInsertionPlatform
        {
            MaxDirectTypingLength = 2048, ActiveWindowId = "other", ActivateSucceeds = false,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(text, targetProcessName: process, targetWindowId: "target", autoEnter: true);

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(text, platform.Clipboard);
        Assert.Null(platform.TypedText);
        Assert.False(platform.PasteSent);
        Assert.False(platform.EnterSent);
    }

    [Theory]
    [InlineData(false, InsertionResult.MissingClipboardTool)]
    [InlineData(true, InsertionResult.Failed)]
    public async Task LongX11_DirectDoesNotClaimSuccessIfCopyFails(bool available, InsertionResult expected)
    {
        var platform = new FakeTextInsertionPlatform
        {
            MaxDirectTypingLength = 2048, ClipboardSetAvailable = available, ClipboardSetResults = new Queue<bool>([false]),
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(new string('x', 16_690),
            autoEnter: true, strategy: TextInsertionStrategy.DirectTyping);

        Assert.Equal(expected, result);
        Assert.Null(platform.TypedText);
        Assert.False(platform.PasteSent);
        Assert.False(platform.EnterSent);
    }

    [Theory]
    [InlineData("possibly typed", "type")]
    [InlineData("\nnext line", "key")]
    public async Task LongX11_FirstTypingProcessTimeoutCannotReplayTheText(string text, string operation)
    {
        var runner = CreateTimedOutProcessRunner();
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("X11", true, false), runner);
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(text, targetProcessName: "firefox", autoEnter: true);

        Assert.True(sut.LastTypingDeliveredPartialText);
        Assert.Equal(InsertionResult.Failed, result);
        Assert.Equal(InsertionFailureReason.PartialTypingFailure, sut.LastFailureReason);
        Assert.Equal(["getactivewindow", operation], runner.Invocations.Select(call => call.Args[0]));
    }

    [Theory]
    [InlineData("X11", 2048, true)]
    [InlineData("X11", 2049, false)]
    [InlineData("Wayland", 2049, true)]
    public async Task LongX11_StreamChunkRespectsPlatformLimit(string session, int count, bool expected)
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(SnapshotFor(session, true, true), runner.Run);
        var sut = new TextInsertionService(platform);

        var outcome = await sut.TypeStreamChunkAsync(new string('a', count));

        Assert.Equal((expected, false), outcome);
        Assert.Equal(expected ? 1 : 0, runner.Calls.Count);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_WaylandWithWtype_PasteCallsWtype()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner.Run
        );

        Assert.True(platform.IsPasteAvailable);

        var result = await platform.SendPasteAsync();

        Assert.True(result);
        var call = Assert.Single(runner.Calls);
        Assert.Equal("wtype", call.FileName);
        Assert.Equal(["-M", "ctrl", "v", "-m", "ctrl"], call.Arguments);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_Wtype_TerminalPasteUsesCtrlShiftV()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner.Run
        );

        var result = await platform.SendPasteAsync(useTerminalShortcut: true);

        Assert.True(result);
        var call = Assert.Single(runner.Calls);
        Assert.Equal("wtype", call.FileName);
        Assert.Equal(
            ["-M", "ctrl", "-M", "shift", "v", "-m", "shift", "-m", "ctrl"],
            call.Arguments
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_Xdotool_TerminalPasteUsesCtrlShiftV()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("X11", true, false),
            runner.Run
        );

        var result = await platform.SendPasteAsync(useTerminalShortcut: true);

        Assert.True(result);
        Assert.All(runner.Calls, call => Assert.Equal("xdotool", call.FileName));
        Assert.Equal(
            [
                ["keydown", "--clearmodifiers", "Control_L"],
                ["keydown", "--clearmodifiers", "Shift_L"],
                ["key", "v"],
                ["keyup", "Shift_L"],
                ["keyup", "Control_L"],
            ],
            runner.Calls.Select(call => call.Arguments).ToArray()
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_Ydotool_TerminalPasteUsesCtrlShiftV()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, false, "gnome", true, true),
            runner.Run
        );

        var result = await platform.SendPasteAsync(useTerminalShortcut: true);

        Assert.True(result);
        var call = Assert.Single(runner.Calls);
        Assert.Equal("ydotool", call.FileName);
        Assert.Equal(
            ["key", "--key-delay", "25", "29:1", "42:1", "47:1", "47:0", "42:0", "29:0"],
            call.Arguments
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_WaylandWithOnlyXdotool_HasNoAvailablePasteBackend()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", true, false),
            runner.Run
        );

        Assert.False(platform.IsPasteAvailable);

        var result = await platform.SendPasteAsync();

        Assert.False(result);
        Assert.Empty(runner.Calls);
        Assert.Equal(
            InsertionFailureReason.NoWaylandTypingTool,
            platform.LastFailureReason
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_WaylandWithOnlyXdotool_AllInputMethodsReturnFalse()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", true, false, "unknown", false, false),
            runner.Run
        );

        Assert.False(platform.IsPasteAvailable);
        Assert.False(await platform.SendPasteAsync());
        Assert.False(await platform.SendCopyAsync(false));
        Assert.False(await platform.SendCopyAsync(true));
        Assert.False(await platform.SendEnterAsync());
        Assert.False(await platform.TypeTextAsync("anything"));
        Assert.Empty(runner.Calls);
        Assert.Equal(
            InsertionFailureReason.NoWaylandTypingTool,
            platform.LastFailureReason
        );
    }

    [Theory]
    // Regression: xdotool present on Wayland must NOT disable direct typing.
    // ydotool is usable (daemon socket up), so an unknown target is typed.
    [InlineData("Wayland", true, false, "gnome", true, true, true)]
    // ydotool usable, no xdotool — still types.
    [InlineData("Wayland", false, false, "gnome", true, true, true)]
    // wlroots with wtype and no ydotool — wtype is honoured, so types.
    [InlineData("Wayland", false, true, "wlroots", false, false, true)]
    // GNOME rejects wtype and ydotool isn't usable — no native backend, paste.
    [InlineData("Wayland", true, true, "gnome", false, false, false)]
    // Only xdotool on Wayland — XWayland-only, cannot type natively, paste.
    [InlineData("Wayland", true, false, "gnome", false, false, false)]
    // X11 never takes the unknown-target typing path.
    [InlineData("X11", true, false, "unknown", false, false, false)]
    public void LinuxTextInsertionPlatform_PrefersDirectTypingForUnknownTarget_GatesOnNativeBackend(
        string sessionType,
        bool hasXdotool,
        bool hasWtype,
        string compositor,
        bool hasYdotool,
        bool hasYdotoolSocket,
        bool expected
    )
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor(sessionType, hasXdotool, hasWtype, compositor, hasYdotool, hasYdotoolSocket),
            runner.Run
        );

        Assert.Equal(expected, platform.PrefersDirectTypingForUnknownTarget);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_X11WithXdotool_UsesXdotool()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("X11", true, false),
            runner.Run
        );

        Assert.True(platform.IsPasteAvailable);

        var typed = await platform.TypeTextAsync("hello");

        Assert.True(typed);
        var call = Assert.Single(runner.Calls);
        Assert.Equal("xdotool", call.FileName);
        Assert.Equal(
            ["type", "--clearmodifiers", "--delay", "8", "--", "hello"],
            call.Arguments
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_WaylandTypeTextPassesDoubleDashSeparator()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner.Run
        );

        var result = await platform.TypeTextAsync("--flag value");

        Assert.True(result);
        var call = Assert.Single(runner.Calls);
        Assert.Equal("wtype", call.FileName);
        Assert.Equal(["-p", "VoidSymbol", "--", "--flag value"], call.Arguments);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_WaylandSendEnterUsesWtypeKeyArgs()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner.Run
        );

        var result = await platform.SendEnterAsync();

        Assert.True(result);
        var call = Assert.Single(runner.Calls);
        Assert.Equal("wtype", call.FileName);
        Assert.Equal(["-k", "Return"], call.Arguments);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_WaylandActivateWindowReturnsTrueWithoutInvocation()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true),
            runner.Run
        );

        var activated = await platform.ActivateWindowAsync("123");

        Assert.True(activated);
        Assert.Empty(runner.Calls);
        Assert.Null(platform.GetActiveWindowId());
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_NoBackend_AllInputMethodsReturnFalse()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("X11", false, false),
            runner.Run
        );

        Assert.False(platform.IsPasteAvailable);
        Assert.False(await platform.SendPasteAsync());
        Assert.False(await platform.SendCopyAsync(false));
        Assert.False(await platform.SendCopyAsync(true));
        Assert.False(await platform.SendEnterAsync());
        Assert.False(await platform.TypeTextAsync("anything"));
        Assert.False(await platform.ActivateWindowAsync("123"));
        Assert.Null(platform.GetActiveWindowId());
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_GnomeWayland_PrefersYdotoolOverWtype()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor(
                "Wayland",
                true,
                true,
                "gnome",
                true,
                true
            ),
            runner.Run
        );

        var typed = await platform.TypeTextAsync("hi");

        Assert.True(typed);
        var call = Assert.Single(runner.Calls);
        // GNOME rejects wtype, so the chain leads with ydotool — wtype
        // should not even be attempted on the happy path.
        Assert.Equal("ydotool", call.FileName);
        // Speed flags --key-delay 2 --key-hold 2 are part of TypeArgs to
        // bring ydotool's ~40 ms/char default down to ~4 ms/char.
        Assert.Equal(
            ["type", "--key-delay", "2", "--key-hold", "2", "--", "hi"],
            call.Arguments
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_KdeWayland_PrefersYdotoolOverWtype()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor(
                "Wayland",
                false,
                true,
                "kde",
                true,
                true
            ),
            runner.Run
        );

        var result = await platform.SendPasteAsync();

        Assert.True(result);
        var call = Assert.Single(runner.Calls);
        Assert.Equal("ydotool", call.FileName);
    }

    [Fact]
    public void LinuxTextInsertionPlatform_KdeWayland_ReportsKdePlasma()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor(
                "Wayland",
                false,
                true,
                "kde",
                true,
                true
            ),
            runner.Run
        );

        Assert.True(platform.IsKdePlasma);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_HyprlandWayland_PrefersWtypeOverYdotool()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor(
                "Wayland",
                false,
                true,
                "hyprland",
                true,
                true
            ),
            runner.Run
        );

        var typed = await platform.TypeTextAsync("hi");

        Assert.True(typed);
        var call = Assert.Single(runner.Calls);
        // wlroots compositors keep wtype as the canonical fast path.
        Assert.Equal("wtype", call.FileName);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_HyprlandWayland_PastesWithYdotoolBeforeWtype()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", true, true),
            runner.Run
        );

        Assert.True(await platform.SendPasteAsync());

        // GTK3 native-Wayland windows drop wtype's Ctrl+V while wtype exits 0.
        var call = Assert.Single(runner.Calls);
        Assert.Equal("ydotool", call.FileName);
        Assert.Equal(["key", "--key-delay", "25", "29:1", "47:1", "47:0", "29:0"], call.Arguments);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_HyprlandWayland_PasteFallsBackToWtypeWhenYdotoolFails()
    {
        var calls = new List<string>();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", true, true),
            (file, _) =>
            {
                calls.Add(file);
                return Task.FromResult(file == "ydotool" ? 1 : 0);
            }
        );

        Assert.True(await platform.SendPasteAsync());

        Assert.Equal(["ydotool", "wtype"], calls);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_HyprlandXWaylandTarget_SkipsWtypeForYdotool()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", true, true),
            (file, args, _) => runner.Run(file, args),
            async (file, args) => (await runner.Run(file, args), string.Empty),
            () => Task.FromResult(true)
        );

        Assert.True(await platform.TypeTextAsync("QA abc 123"));
        Assert.True(await platform.SendPasteAsync());

        Assert.All(runner.Calls, call => Assert.Equal("ydotool", call.FileName));
        Assert.Equal(2, runner.Calls.Count);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_HyprlandXWaylandTargetWithOnlyWtype_ReportsFailure()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", false, false),
            (file, args, _) => runner.Run(file, args),
            async (file, args) => (await runner.Run(file, args), string.Empty),
            () => Task.FromResult(true)
        );

        Assert.False(await platform.TypeTextAsync("QA abc 123"));
        Assert.Equal(InsertionFailureReason.WtypeXWaylandTarget, platform.LastFailureReason);
        Assert.False(await platform.SendPasteAsync());
        Assert.Equal(InsertionFailureReason.WtypeXWaylandTarget, platform.LastFailureReason);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_HyprlandXWaylandTargetWithNonAsciiText_ReportsNoSetupGap()
    {
        // Auto keeps non-ASCII off ydotool, but ydotool is set up, so no setup hint applies.
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", true, true),
            (file, args, _) => runner.Run(file, args),
            async (file, args) => (await runner.Run(file, args), string.Empty),
            () => Task.FromResult(true)
        );

        Assert.False(await platform.TypeTextAsync("café", unicodeBackendsOnly: true));

        Assert.Equal(InsertionFailureReason.None, platform.LastFailureReason);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_HyprlandNativeWaylandTarget_KeepsWtype()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", true, true),
            (file, args, _) => runner.Run(file, args),
            async (file, args) => (await runner.Run(file, args), string.Empty),
            () => Task.FromResult(false)
        );

        Assert.True(await platform.TypeTextAsync("hi"));
        Assert.Equal("wtype", Assert.Single(runner.Calls).FileName);
    }

    [Fact]
    public async Task WtypeTarget_LabwcIndeterminateFocusDoesNotSendOrClaimXWayland()
    {
        var runner = new FakeProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "labwc", false, false), runner,
            readXInputFocus: () => Task.FromResult<uint?>(null));

        Assert.False(await platform.TypeTextAsync("hello"));
        Assert.False(await platform.SendPasteAsync());
        Assert.False(await platform.SendEnterAsync());
        Assert.Equal(InsertionFailureReason.WtypeTargetUnverified, platform.LastFailureReason);
        Assert.Empty(runner.Invocations);
    }

    [Theory]
    [InlineData(null, 4194308, false)]
    [InlineData("broken", 4194308, false)]
    [InlineData("{}", null, false)]
    [InlineData("{}", 1, true)]
    public async Task WtypeTarget_SwayFallsBackToInputFocusWithoutATree(string? tree, int? focus, bool expected)
    {
        var runner = tree is null ? CreateTimedOutProcessRunner() : new FakeProcessRunner();
        if (tree is not null)
            runner.RespondWith((file, _) => file == "swaymsg", tree);
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "sway", false, false), runner,
            readXInputFocus: () => Task.FromResult((uint?)focus));

        Assert.Equal(expected, await platform.TypeTextAsync("hello"));
        Assert.Equal(expected ? 1 : 0, runner.Invocations.Count(call => call.FileName == "wtype"));
        if (focus > 1)
            Assert.Equal(InsertionFailureReason.WtypeXWaylandTarget, platform.LastFailureReason);
    }

    [Fact]
    public async Task WtypeTarget_LabwcFollowsLiveInputFocusWithoutXdotool()
    {
        var runner = new FakeProcessRunner();
        var focus = new Queue<uint?>([4194308, 1, 0, 4194308, 4194308]);
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "labwc", false, false), runner,
            readXInputFocus: () => Task.FromResult(focus.Dequeue()));

        Assert.False(await platform.TypeTextAsync("Hello abc def."));
        Assert.Equal(InsertionFailureReason.WtypeXWaylandTarget, platform.LastFailureReason);
        Assert.Empty(runner.Invocations);
        // The old X client still exists. PointerRoot and None indicate it no longer owns input.
        Assert.True(await platform.SendPasteAsync());
        Assert.True(await platform.TypeTextAsync("Native"));
        Assert.False(await platform.SendPasteAsync());
        Assert.False(await platform.SendEnterAsync());
        Assert.Equal(InsertionFailureReason.WtypeXWaylandTarget, platform.LastFailureReason);
        Assert.Equal(["wtype", "wtype"], runner.Invocations.Select(call => call.FileName));
        Assert.Empty(focus);
    }

    [Theory]
    [InlineData(InsertionFailureReason.YdotoolSocketUnreachable)]
    [InlineData(InsertionFailureReason.SessionLocked)]
    public async Task WtypeTarget_BlockedDirectAttemptCopiesOnceWithoutEnter(InsertionFailureReason reason)
    {
        var platform = new FakeTextInsertionPlatform { TypeSucceeds = false, TypeFailureReason = reason };
        var service = new TextInsertionService(platform);

        var result = await service.InsertTextAsync(new TextInsertionRequest(
            "hello", AutoEnter: true, Strategy: TextInsertionStrategy.DirectTyping));

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(reason, service.LastFailureReason);
        Assert.Equal(1, platform.SetClipboardCount);
        Assert.Equal("hello", platform.Clipboard);
        Assert.False(platform.PasteSent);
        Assert.False(platform.EnterSent);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4194308)]
    public async Task WtypeTarget_LockDuringProbeBlocksBothInputBackends(int focus)
    {
        var runner = new FakeProcessRunner();
        var locked = false;
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "labwc", true, true), runner,
            readXInputFocus: () =>
            {
                locked = true;
                return Task.FromResult<uint?>((uint)focus);
            }, inputAllowed: () => !locked);

        Assert.False(await platform.TypeTextAsync("hello"));
        Assert.Equal(InsertionFailureReason.SessionLocked, platform.LastFailureReason);
        Assert.Empty(runner.Invocations);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4194308)]
    public async Task WtypeTarget_CancelDuringProbeSendsNoCopyWithEitherInputBackend(int focus)
    {
        var runner = new FakeProcessRunner();
        using var cancellation = new CancellationTokenSource();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "labwc", true, true), runner,
            readXInputFocus: () =>
            {
                // ReSharper disable once AccessToDisposedClosure -- only runs inside the awaited copy.
                cancellation.Cancel();
                return Task.FromResult<uint?>((uint)focus);
            });

        Assert.False(await platform.SendCopyAsync(false, cancellation.Token));
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task WtypeTarget_LabwcUsesYdotoolInsteadOfTypingIntoXWayland()
    {
        var runner = new FakeProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", true, true, "labwc", true, true), runner,
            readXInputFocus: () => Task.FromResult<uint?>(4194308));

        Assert.True(await platform.TypeTextAsync("hello"));
        Assert.True(await platform.SendPasteAsync());
        Assert.Equal(["ydotool", "ydotool"], runner.Invocations.Select(call => call.FileName));
    }

    [Theory]
    [InlineData("unknown", "labwc:wlroots", null, "labwc")]
    [InlineData("unknown", "wlroots:Labwc", null, "labwc")]
    [InlineData("unknown", null, "10", "labwc")]
    [InlineData("unknown", "not-labwc", null, "unknown")]
    [InlineData("sway", "labwc", "10", "sway")]
    public void WtypeTarget_DetectsLabwcForInput(string desktop, string? current, string? pid, string expected) =>
        Assert.Equal(expected, SystemCommandAvailabilityService.InputCompositor(desktop, current, pid));

    [Fact]
    public async Task WtypeTarget_SwayXWaylandBlocksTypingAndAllChordsWithoutAnInjector()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith((file, args) => file == "swaymsg" && args.SequenceEqual(["-t", "get_tree", "-r"]),
            """
            {"nodes":[{"nodes":[{"shell":"xdg_shell","focused":false}],
                "floating_nodes":[{"shell":"xwayland","focused":true}]}]}
            """);
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", true, true, "sway", false, false), runner);

        Assert.False(await platform.TypeTextAsync("Hello abc def."));
        Assert.False(platform.LastTypingDeliveredPartialText);
        Assert.Equal(InsertionFailureReason.WtypeXWaylandTarget, platform.LastFailureReason);
        Assert.False(await platform.SendPasteAsync());
        Assert.Equal(InsertionFailureReason.WtypeXWaylandTarget, platform.LastFailureReason);
        Assert.False(await platform.SendCopyAsync(false));
        Assert.False(await platform.SendEnterAsync());
        Assert.Equal(4, runner.Invocations.Count);
        Assert.All(runner.Invocations, call =>
        {
            Assert.Equal("swaymsg", call.FileName);
            Assert.Equal(TimeSpan.FromSeconds(1), call.Timeout);
        });
    }

    [Fact]
    public async Task WtypeTarget_SwayRereadsFocusWhenReturningToNativeWayland()
    {
        var runner = new FakeProcessRunner();
        var calls = 0;
        runner.RespondWith((file, _) => file == "swaymsg" && ++calls == 1,
            """{"nodes":[{"focused":true,"shell":"xwayland","window":123}]}""");
        runner.RespondWith((file, _) => file == "swaymsg",
            """{"nodes":[{"focused":false,"shell":"xwayland"},{"focused":true,"shell":"xdg_shell"}]}""");
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "sway", false, false), runner);

        Assert.False(await platform.TypeTextAsync("X"));
        Assert.True(await platform.TypeTextAsync("Native"));
        Assert.True(await platform.SendPasteAsync());
        Assert.Equal(["swaymsg", "swaymsg", "wtype", "swaymsg", "wtype"],
            runner.Invocations.Select(call => call.FileName));
    }

    [Fact]
    public async Task WtypeTarget_SwayXWaylandUsesYdotoolWhenAvailable()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith((file, _) => file == "swaymsg", """{"focused":true,"shell":"xwayland"}""");
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", true, true, "sway", true, true), runner);

        Assert.True(await platform.TypeTextAsync("Hello"));
        Assert.True(await platform.SendPasteAsync());
        Assert.Equal(["swaymsg", "ydotool", "ydotool"], runner.Invocations.Select(call => call.FileName));
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_SwayGtk3TargetWithOnlyWtype_ReportsPasteFailureButStillTypes()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "sway", false, false),
            (file, args, _) => runner.Run(file, args),
            async (file, args) => (await runner.Run(file, args), string.Empty),
            focusedWindowIsGtk3: () => Task.FromResult(true)
        );

        Assert.False(await platform.SendPasteAsync());
        Assert.Equal(InsertionFailureReason.WtypeGtk3PasteTarget, platform.LastFailureReason);
        Assert.Empty(runner.Calls);

        Assert.True(await platform.TypeTextAsync("hi"));
        Assert.Equal("wtype", Assert.Single(runner.Calls).FileName);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_SwayGtk3Target_PastesWithYdotool()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "sway", true, true),
            (file, args, _) => runner.Run(file, args),
            async (file, args) => (await runner.Run(file, args), string.Empty),
            focusedWindowIsGtk3: () => Task.FromResult(true)
        );

        Assert.True(await platform.SendPasteAsync());
        Assert.Equal("ydotool", Assert.Single(runner.Calls).FileName);
    }

    [Fact]
    public async Task InsertTextAsync_gtk3_paste_target_copies_once_without_retrying()
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            PasteSucceeds = false,
            PasteFailureReason = InsertionFailureReason.WtypeGtk3PasteTarget,
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync("hello", targetProcessName: "gedit");

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.WtypeGtk3PasteTarget, sut.LastFailureReason);
        Assert.Equal(1, platform.PasteAttemptCount);
        Assert.Equal("hello", platform.Clipboard);
    }

    [Fact]
    public void FindSwayFocus_ReturnsFocusedXdgShellPid()
    {
        const string tree = """
            {"type":"root","focused":false,"nodes":[{"type":"output","focused":false,"nodes":[
              {"type":"workspace","focused":false,"nodes":[
                {"type":"con","focused":false,"shell":"xdg_shell","pid":11,"nodes":[]},
                {"type":"con","focused":false,"shell":"xwayland","pid":12,"nodes":[]}
              ],"floating_nodes":[
                {"type":"floating_con","focused":true,"shell":"xdg_shell","pid":13,"nodes":[]}
              ]}]}]}
            """;

        Assert.Equal(13, LinuxTextInsertionPlatform.FindSwayFocus(tree)?.NativePid);
    }

    [Theory]
    [InlineData("xwayland", 12)]
    [InlineData("xdg_shell", 0)]
    public void FindSwayFocus_IgnoresXWaylandAndMissingPid(string shell, int pid)
    {
        var tree = $$"""{"focused":false,"nodes":[{"focused":true,"shell":"{{shell}}","pid":{{pid}}}]}""";

        Assert.Null(LinuxTextInsertionPlatform.FindSwayFocus(tree)?.NativePid);
    }

    [Theory]
    [InlineData(true, "/usr/lib/x86_64-linux-gnu/libgtk-3.so.0.2404.29")]
    [InlineData(false, "/usr/lib/x86_64-linux-gnu/libgtk-3.so.0.2404.29", "/usr/lib/firefox/libxul.so")]
    [InlineData(false, "/usr/lib/x86_64-linux-gnu/libgtk-3.so.0.2404.29", "/opt/App/icudtl.dat")]
    [InlineData(false, "/usr/lib/x86_64-linux-gnu/libgtk-3.so.0.2404.29", "/usr/lib/libQt6Core.so.6.4.2")]
    [InlineData(false, "/usr/lib/x86_64-linux-gnu/libgtk-4.so.1.600.9")]
    public void IsGtk3WidgetProcess_MatchesOnlyGtk3Toolkit(bool expected, params string[] mappedFiles)
    {
        var maps = mappedFiles.Select(file => $"7f0000000000-7f0000001000 r--p 00000000 103:06 42  {file}");

        Assert.Equal(expected, LinuxTextInsertionPlatform.IsGtk3WidgetProcess(maps));
    }

    private static readonly string[] s_firefoxMaps =
        ["7f0000000000-7f0000001000 r--p 00000000 103:06 42  /usr/lib/firefox/libxul.so"];

    [Fact]
    public async Task IsGtk3OrUnverifiableTarget_TreatsUnreadableMapsAsGtk3()
    {
        Assert.True(await LinuxTextInsertionPlatform.IsGtk3OrUnverifiableTargetAsync(
            () => throw new UnauthorizedAccessException("Access to the path '/proc/42/maps' is denied.")));
        Assert.True(await LinuxTextInsertionPlatform.IsGtk3OrUnverifiableTargetAsync(
            () => throw new FileNotFoundException("/proc/42/maps")));
        Assert.False(await LinuxTextInsertionPlatform.IsGtk3OrUnverifiableTargetAsync(
            () => Task.FromResult(s_firefoxMaps)));
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_HyprlandProbe_ReadsXWaylandFlagFromHyprctl()
    {
        var runner = new FakeProcessRunner();
        runner.RespondWith(
            (file, args) => file == "hyprctl" && args.SequenceEqual(["activewindow", "-j"]),
            """{"address":"0x1","class":"python3","xwayland":true}"""
        );
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", false, false),
            runner
        );

        Assert.False(await platform.TypeTextAsync("QA abc 123"));

        Assert.Equal(InsertionFailureReason.WtypeXWaylandTarget, platform.LastFailureReason);
        Assert.Equal("hyprctl", Assert.Single(runner.Invocations).FileName);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_GnomeWaylandWithoutYdotoolSocket_FallsThroughChain()
    {
        // ydotool binary installed but socket missing — ydotool is
        // un-runnable, so the chain must skip it and try wtype next.
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor(
                "Wayland",
                false,
                true,
                "gnome",
                true,
                false
            ),
            runner.Run
        );

        var typed = await platform.TypeTextAsync("hi");

        Assert.True(typed);
        var call = Assert.Single(runner.Calls);
        Assert.Equal("wtype", call.FileName);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_YdotoolFailure_KeepsReasonAndDisablesBackend()
    {
        // Regression: when ydotool exits non-zero (stale socket, EACCES
        // on /dev/uinput, etc.) the platform must record a
        // ydotool-specific reason. A following wtype attempt with
        // compositor-rejection must NOT overwrite that reason —
        // otherwise the user sees "Set up ydotool" advice when ydotool
        // is the actual broken thing. xdotool is deliberately never a
        // Wayland candidate because its success cannot prove delivery
        // to the native focused surface.
        var runner = new ScriptedProcessRunner();
        runner.Queue.Enqueue(("ydotool", 1, string.Empty));
        runner.Queue.Enqueue(
            ("wtype", 1, "Compositor does not support the virtual keyboard protocol")
        );

        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor(
                "Wayland",
                true,
                true,
                "gnome",
                true,
                true
            ),
            (file, args, _) => runner.Run(file, args),
            runner.RunWithStderr
        );

        var ok = await platform.TypeTextAsync("hi");

        Assert.False(ok);
        Assert.Equal(
            ["ydotool", "wtype"],
            runner.Calls.Select(c => c.FileName).ToArray()
        );
        Assert.Equal(
            InsertionFailureReason.YdotoolSocketUnreachable,
            platform.LastFailureReason
        );

        // Second dictation: the failed ydotool and wtype are now disabled.
        runner.Calls.Clear();
        var ok2 = await platform.TypeTextAsync("hello");

        Assert.False(ok2);
        Assert.Empty(runner.Calls);
        Assert.Equal(
            InsertionFailureReason.NoWaylandTypingTool,
            platform.LastFailureReason
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_YdotoolFailure_ReasonNotOverwrittenByWtype()
    {
        // Tightly scoped: just verify wtype's reason-setter respects a
        // prior reason. ydotool fails (no xdotool fallback) → wtype
        // tries and rejects → reason must remain YdotoolSocketUnreachable.
        var runner = new ScriptedProcessRunner();
        runner.Queue.Enqueue(("ydotool", 1, string.Empty));
        runner.Queue.Enqueue(
            ("wtype", 1, "Compositor does not support the virtual keyboard protocol")
        );

        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor(
                "Wayland",
                false,
                true,
                "gnome",
                true,
                true
            ),
            (file, args, _) => runner.Run(file, args),
            runner.RunWithStderr
        );

        var ok = await platform.TypeTextAsync("hi");

        Assert.False(ok);
        Assert.Equal(InsertionFailureReason.YdotoolSocketUnreachable, platform.LastFailureReason);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_ApplyRefreshedSnapshot_RebuildsChainOnSameInstance()
    {
        // Regression for the Codex-flagged race: TextInsertionService is a
        // DI singleton that constructs its platform once at startup. If
        // YdotoolSetupHelper.SetUpAsync installs ydotool after the user
        // clicks the one-click setup button, the live platform must pick
        // up the new backend on the *same* instance — otherwise the UI
        // reports "ydotool is ready" but auto-paste keeps falling back
        // until the next app restart.
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor(
                "Wayland",
                false,
                true,
                "gnome",
                false,
                false
            ),
            runner.Run
        );

        // Pre-refresh: GNOME with no ydotool falls back to wtype.
        Assert.True(await platform.TypeTextAsync("before"));
        Assert.Equal("wtype", Assert.Single(runner.Calls).FileName);
        runner.Calls.Clear();

        platform.ApplyRefreshedSnapshot(
            SnapshotFor(
                "Wayland",
                false,
                true,
                "gnome",
                true,
                true
            )
        );

        // Post-refresh: GNOME now prefers ydotool — same instance.
        Assert.True(await platform.TypeTextAsync("after"));
        Assert.Equal("ydotool", Assert.Single(runner.Calls).FileName);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_SnapshotChangedSubscription_TriggersChainRebuild()
    {
        // End-to-end check that the SystemCommandAvailabilityService
        // event wiring works: subscribing via the DI ctor must update
        // the live chain when RefreshSnapshot fires the event.
        var commands = new SystemCommandAvailabilityService();
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            commands,
            (file, args, _) => runner.Run(file, args),
            async (file, args) => (await runner.Run(file, args).ConfigureAwait(false), string.Empty)
        );

        platform.ApplyRefreshedSnapshot(
            SnapshotFor(
                "Wayland",
                false,
                true,
                "gnome",
                false,
                false
            )
        );
        Assert.True(await platform.TypeTextAsync("before"));
        Assert.Equal("wtype", Assert.Single(runner.Calls).FileName);
        runner.Calls.Clear();

        // Fire the event directly: this models what RefreshSnapshot
        // does after YdotoolSetupHelper installs the daemon.
        var refreshed = SnapshotFor(
            "Wayland",
            false,
            true,
            "gnome",
            true,
            true
        );
        commands.RaiseSnapshotChangedForTests(refreshed);

        Assert.True(await platform.TypeTextAsync("after"));
        Assert.Equal("ydotool", Assert.Single(runner.Calls).FileName);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_Wtype_TypesNewlineAsShiftEnter()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", false, false),
            runner.Run
        );

        var result = await platform.TypeTextAsync("line one\nline two");

        Assert.True(result);
        Assert.All(runner.Calls, call => Assert.Equal("wtype", call.FileName));
        Assert.Equal(
            [
                ["-p", "VoidSymbol", "--", "line one"],
                ["-M", "shift", "-k", "Return", "-m", "shift"],
                ["-p", "VoidSymbol", "--", "line two"],
            ],
            runner.Calls.Select(c => c.Arguments).ToArray()
        );
    }

    [Theory]
    [InlineData("line one\nline two", 1)]
    [InlineData("line one\nline two", 2)]
    [InlineData("abcdefghijklmnop", 1)]
    public async Task LinuxTextInsertionPlatform_Typing_StopsBetweenOperationsWhenCanceled(string text, int typedBefore)
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", false, false),
            runner.Run
        );

        await Assert.ThrowsAsync<OperationCanceledException>(() => platform.TypeTextAsync(text, false, () =>
        {
            if (runner.Calls.Count == typedBefore)
                throw new OperationCanceledException();
        }));

        Assert.Equal(typedBefore, runner.Calls.Count);
    }

    [Theory]
    [InlineData("Müller läuft über die Straße.")]
    [InlineData("日本語の文")]
    [InlineData("Привет мир")]
    [InlineData("Hello 👋")]
    [InlineData("ASCII first\r\nthen cafe\u0301")]
    public async Task LinuxTextInsertionPlatform_XdotoolSkipsEntireUnicodeTextBeforeAnyKeystroke(string text)
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(SnapshotFor("X11", true, false), runner.Run);
        var insertion = new TextInsertionService(platform);

        var (success, partial) = await insertion.TypeStreamChunkAsync(text);

        Assert.False(success);
        Assert.False(partial);
        Assert.Equal(InsertionFailureReason.None, platform.LastFailureReason);
        Assert.Empty(runner.Calls);
        // Skipping a single string must leave the backend available for ASCII.
        Assert.True(await platform.TypeTextAsync("next"));
        Assert.Equal("xdotool", Assert.Single(runner.Calls).FileName);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_UnicodeOnlyTyping_SkipsYdotoolWhenWtypeFails()
    {
        // ydotool would drop "é" and still exit 0, so a wtype failure must surface instead.
        var runner = new ScriptedProcessRunner();
        runner.Queue.Enqueue(("wtype", 1, string.Empty));

        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", true, true),
            (file, args, _) => runner.Run(file, args),
            runner.RunWithStderr
        );

        var result = await platform.TypeTextAsync("café", unicodeBackendsOnly: true);

        Assert.False(result);
        var call = Assert.Single(runner.Calls);
        Assert.Equal("wtype", call.FileName);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_UnicodeOnlyTyping_RunsNothingWhenYdotoolIsTheOnlyBackend()
    {
        var runner = new ScriptedProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, false, "hyprland", true, true),
            (file, args, _) => runner.Run(file, args),
            runner.RunWithStderr
        );

        var result = await platform.TypeTextAsync("café", unicodeBackendsOnly: true);

        Assert.False(result);
        Assert.Empty(runner.Calls);
        Assert.False(platform.LastTypingDeliveredPartialText);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_MultilineTyping_PartialDeliveryStopsChainInsteadOfRetyping()
    {
        // Regression (audit §3 M2): wtype types "line one" successfully, then fails
        // the Shift+Enter before "line two" can be sent. Retrying with the next
        // backend (ydotool) would retype the whole text from the start, duplicating
        // "line one" in the target app. The chain must stop here instead.
        var runner = new ScriptedProcessRunner();
        runner.Queue.Enqueue(("wtype", 0, string.Empty)); // "line one" succeeds
        runner.Queue.Enqueue(("wtype", 1, string.Empty)); // Shift+Enter fails

        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", true, true),
            (file, args, _) => runner.Run(file, args),
            runner.RunWithStderr
        );

        var result = await platform.TypeTextAsync("line one\nline two");

        Assert.False(result);
        Assert.Equal(2, runner.Calls.Count);
        Assert.All(runner.Calls, call => Assert.Equal("wtype", call.FileName));
        Assert.Equal(InsertionFailureReason.PartialTypingFailure, platform.LastFailureReason);
        Assert.True(platform.LastTypingDeliveredPartialText);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_Wtype_SplitsTextSoNoCharacterReachesChromiumBackspaceKeycode()
    {
        // Regression #389: typed in one wtype run, "." took evdev code 14, which Chromium reads
        // as Backspace, so "Talk to the meeting. " arrived as "Talk to the meetin ".
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", false, false),
            runner.Run
        );

        var result = await platform.TypeTextAsync("Talk to the meeting. ");

        Assert.True(result);
        Assert.All(runner.Calls, call => Assert.Equal("wtype", call.FileName));
        Assert.Equal(
            [
                ["-p", "VoidSymbol", "--", "Talk to the meetin"],
                ["-p", "VoidSymbol", "--", "g. "],
            ],
            runner.Calls.Select(c => c.Arguments).ToArray()
        );
    }

    [Fact]
    public void SplitForWtypeKeycodes_CapsDistinctCharactersPerRunAndKeepsSurrogatePairsWhole()
    {
        const string text = "abcdefghijk🎉🎉l🎉m, abc";

        var runs = LinuxTextInsertionPlatform.SplitForWtypeKeycodes(text);

        Assert.Equal(["abcdefghijk🎉🎉", "l🎉m, abc"], runs);
        Assert.Equal(text, string.Concat(runs));
        Assert.All(
            runs,
            run => Assert.True(
                run.EnumerateRunes().Distinct().Count()
                <= LinuxTextInsertionPlatform.MaxDistinctCharactersPerWtypeRun
            )
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_Wtype_LaterRunFailureStopsChainInsteadOfRetyping()
    {
        // The first run already reached the target, so falling through to ydotool would
        // retype it from the start.
        var runner = new ScriptedProcessRunner();
        runner.Queue.Enqueue(("wtype", 0, string.Empty));
        runner.Queue.Enqueue(("wtype", 1, string.Empty));

        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", true, true),
            (file, args, _) => runner.Run(file, args),
            runner.RunWithStderr
        );

        var result = await platform.TypeTextAsync("Talk to the meeting. ");

        Assert.False(result);
        Assert.Equal(2, runner.Calls.Count);
        Assert.All(runner.Calls, call => Assert.Equal("wtype", call.FileName));
        Assert.Equal(InsertionFailureReason.PartialTypingFailure, platform.LastFailureReason);
        Assert.True(platform.LastTypingDeliveredPartialText);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_MultilineTyping_LeadingNewlineDeliveredBeforeFailureStopsChain()
    {
        // Regression (audit §3 M2, leading-blank-line variant): the first segment is
        // empty (input begins with a newline), so the Shift+Enter — not a text segment —
        // is the first thing to land in the target. When the following segment then fails,
        // that already-delivered newline must count as partial delivery: the chain must
        // stop rather than retype "\nline two" via the next backend and duplicate the
        // newline.
        var runner = new ScriptedProcessRunner();
        runner.Queue.Enqueue(("wtype", 0, string.Empty)); // Shift+Enter lands the leading newline
        runner.Queue.Enqueue(("wtype", 1, string.Empty)); // "line two" fails

        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", true, true),
            (file, args, _) => runner.Run(file, args),
            runner.RunWithStderr
        );

        var result = await platform.TypeTextAsync("\nline two");

        Assert.False(result);
        Assert.Equal(2, runner.Calls.Count);
        Assert.All(runner.Calls, call => Assert.Equal("wtype", call.FileName));
        Assert.Equal(InsertionFailureReason.PartialTypingFailure, platform.LastFailureReason);
        Assert.True(platform.LastTypingDeliveredPartialText);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_MultilineTyping_StructuralReasonBeforeAbort_KeepsReasonAndFlagsPartial()
    {
        // Regression (audit §3 M2b): ydotool types "line one", then Shift+Enter exits
        // non-zero — RunYdotoolAsync records YdotoolSocketUnreachable BEFORE FailPartway
        // fires, whose "== None" guard leaves that specific reason in place. A prefix
        // already landed, so LastTypingDeliveredPartialText must still report it and the
        // chain must abort rather than retype the whole text via wtype.
        var runner = new ScriptedProcessRunner();
        runner.Queue.Enqueue(("ydotool", 0, string.Empty)); // "line one" types
        runner.Queue.Enqueue(("ydotool", 1, string.Empty)); // Shift+Enter fails non-zero

        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "gnome", true, true),
            (file, args, _) => runner.Run(file, args),
            runner.RunWithStderr
        );

        var result = await platform.TypeTextAsync("line one\nline two");

        Assert.False(result);
        Assert.Equal(2, runner.Calls.Count);
        Assert.All(runner.Calls, call => Assert.Equal("ydotool", call.FileName));
        Assert.Equal(InsertionFailureReason.YdotoolSocketUnreachable, platform.LastFailureReason);
        Assert.True(platform.LastTypingDeliveredPartialText);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_MultilineTyping_NoProgressYetStillFallsBackToNextBackend()
    {
        // A backend that fails before typing anything (dead binary, immediate
        // rejection) is still safe to retry from scratch with the next backend —
        // nothing has been delivered yet to duplicate.
        var runner = new ScriptedProcessRunner();
        runner.Queue.Enqueue(("wtype", 1, string.Empty)); // fails before typing "line one" at all

        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", true, true),
            (file, args, _) => runner.Run(file, args),
            runner.RunWithStderr
        );

        var result = await platform.TypeTextAsync("line one\nline two");

        Assert.True(result);
        Assert.Equal("wtype", runner.Calls[0].FileName);
        Assert.All(runner.Calls.Skip(1), call => Assert.Equal("ydotool", call.FileName));
        Assert.Equal(InsertionFailureReason.None, platform.LastFailureReason);
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_Ydotool_TypesNewlineAsShiftEnter()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, false, "gnome", true, true),
            runner.Run
        );

        var result = await platform.TypeTextAsync("line one\nline two");

        Assert.True(result);
        Assert.All(runner.Calls, call => Assert.Equal("ydotool", call.FileName));
        Assert.Equal(
            [
                ["type", "--key-delay", "2", "--key-hold", "2", "--", "line one"],
                // LEFTSHIFT(42)+ENTER(28) press/release pairs, with an inter-event delay so the
                // Shift modifier reliably registers before Enter.
                ["key", "--key-delay", "25", "42:1", "28:1", "28:0", "42:0"],
                ["type", "--key-delay", "2", "--key-hold", "2", "--", "line two"],
            ],
            runner.Calls.Select(c => c.Arguments).ToArray()
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_Xdotool_TypesNewlineAsShiftEnter()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("X11", true, false),
            runner.Run
        );

        var result = await platform.TypeTextAsync("line one\nline two");

        Assert.True(result);
        Assert.All(runner.Calls, call => Assert.Equal("xdotool", call.FileName));
        Assert.Equal(
            [
                ["type", "--clearmodifiers", "--delay", "8", "--", "line one"],
                ["key", "--clearmodifiers", "shift+Return"],
                ["type", "--clearmodifiers", "--delay", "8", "--", "line two"],
            ],
            runner.Calls.Select(c => c.Arguments).ToArray()
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_ParagraphBreak_EmitsTwoShiftEntersAndSkipsEmptySegment()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", false, false),
            runner.Run
        );

        // "\n\n" yields segments ["first", "", "second"] — the empty middle
        // segment is skipped but both line breaks still emit a Shift+Enter.
        var result = await platform.TypeTextAsync("first\n\nsecond");

        Assert.True(result);
        Assert.Equal(
            [
                ["-p", "VoidSymbol", "--", "first"],
                ["-M", "shift", "-k", "Return", "-m", "shift"],
                ["-M", "shift", "-k", "Return", "-m", "shift"],
                ["-p", "VoidSymbol", "--", "second"],
            ],
            runner.Calls.Select(c => c.Arguments).ToArray()
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_CrlfNewline_NormalizedToSingleShiftEnter()
    {
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", false, false),
            runner.Run
        );

        var result = await platform.TypeTextAsync("a\r\nb");

        Assert.True(result);
        Assert.Equal(
            [
                ["-p", "VoidSymbol", "--", "a"],
                ["-M", "shift", "-k", "Return", "-m", "shift"],
                ["-p", "VoidSymbol", "--", "b"],
            ],
            runner.Calls.Select(c => c.Arguments).ToArray()
        );
    }

    [Fact]
    public async Task LinuxTextInsertionPlatform_NoNewline_TypesInSingleCall()
    {
        // Regression: the common (no-newline) path must remain a single
        // type() invocation — no Shift+Enter machinery, no extra calls.
        var runner = new RecordingProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "hyprland", false, false),
            runner.Run
        );

        var result = await platform.TypeTextAsync("just one line");

        Assert.True(result);
        var call = Assert.Single(runner.Calls);
        Assert.Equal("wtype", call.FileName);
        Assert.Equal(["-p", "VoidSymbol", "--", "just one line"], call.Arguments);
    }

    private static LinuxCapabilitySnapshot SnapshotFor(
        string sessionType,
        bool hasXdotool,
        bool hasWtype,
        string? clipboardToolName = null
    )
    {
        // ReSharper disable once IntroduceOptionalParameters.Local — keeping this
        // convenience overload (three required flags plus an optional
        // clipboardToolName) separate reads clearer than defaulting the
        // compositor/ydotool params on the full form; merging would also turn the
        // existing "…, false, false" call sites into redundant-argument warnings.
        return SnapshotFor(
            sessionType,
            hasXdotool,
            hasWtype,
            "unknown",
            false,
            false,
            clipboardToolName
        );
    }

    private static LinuxCapabilitySnapshot SnapshotFor(
        string sessionType,
        bool hasXdotool,
        bool hasWtype,
        string compositor,
        bool hasYdotool,
        bool hasYdotoolSocket,
        string? clipboardToolName = null
    )
    {
        return new LinuxCapabilitySnapshot(
            sessionType,
            true,
            clipboardToolName ?? (sessionType == "Wayland" ? "wl-clipboard" : "xclip"),
            hasXdotool,
            hasWtype,
            false,
            false,
            null,
            false,
            false,
            false,
            false,
            false,
            compositor,
            hasYdotool,
            hasYdotoolSocket,
            hasYdotoolSocket ? "/run/user/1000/.ydotool_socket" : null
        );
    }

    private static FakeProcessRunner CreateTimedOutProcessRunner()
    {
        return new FakeProcessRunner
        {
            Default = new ProcessRunResult(
                true,
                true,
                -1,
                string.Empty,
                string.Empty
            ),
        };
    }

    private sealed class RecordingProcessRunner
    {
        public List<(string FileName, string[] Arguments)> Calls { get; } = [];

        public Task<int> Run(string fileName, IReadOnlyList<string> args)
        {
            Calls.Add((fileName, args.ToArray()));
            return Task.FromResult(0);
        }
    }

    /// <summary>
    ///     Process runner that returns scripted (exit, stderr) tuples from a
    ///     queue, in order. Lets failure-surfacing tests model a sequence of
    ///     per-backend outcomes inside a single insertion attempt.
    /// </summary>
    private sealed class ScriptedProcessRunner
    {
        public List<(string FileName, string[] Arguments)> Calls { get; } = [];
        public Queue<(string Expected, int ExitCode, string Stderr)> Queue { get; } = new();

        public Task<int> Run(string fileName, IReadOnlyList<string> args)
        {
            Calls.Add((fileName, args.ToArray()));
            var next =
                Queue.Count > 0
                    ? Queue.Dequeue()
                    : (Expected: fileName, ExitCode: 0, Stderr: string.Empty);
            return Task.FromResult(next.ExitCode);
        }

        public Task<(int exitCode, string stderr)> RunWithStderr(
            string fileName,
            IReadOnlyList<string> args
        )
        {
            Calls.Add((fileName, args.ToArray()));
            var next =
                Queue.Count > 0
                    ? Queue.Dequeue()
                    : (Expected: fileName, ExitCode: 0, Stderr: string.Empty);
            return Task.FromResult((next.ExitCode, next.Stderr));
        }
    }

    private sealed class RecordingErrorLogService : IErrorLogService
    {
        public List<(string Message, string Category)> AddedEntries { get; } = [];

        public IReadOnlyList<ErrorLogEntry> Entries => [];

        public event Action? EntriesChanged;

        public void AddEntry(string message, string category = ErrorCategory.General)
        {
            AddedEntries.Add((message, category));
            EntriesChanged?.Invoke();
        }

        public void ClearAll()
        {
            AddedEntries.Clear();
            EntriesChanged?.Invoke();
        }

        public string ExportDiagnostics()
        {
            return string.Empty;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InsertTextAsync_TypingWithFocusCheck_SendsTheSameTextInPieces(bool checkAnswersAtOnce)
    {
        var platform = new FakeTextInsertionPlatform();
        // Both pairs straddle the end of a 20-character piece.
        const string text = "1234567890123456789\r\nab\tc Ünï 123456789\U0001F600 the end";

        var result = await TypeAsync(platform, text, () => true, checkAnswersAtOnce);

        Assert.Equal(InsertionResult.Typed, result);
        Assert.Equal(text, platform.TypedText);
        Assert.True(platform.TypedPieces.Count > 1);
        Assert.DoesNotContain(platform.TypedPieces, piece => piece.EndsWith('\r') || char.IsHighSurrogate(piece[^1]));
        Assert.True(platform.EnterSent);
        Assert.Equal(0, platform.SetClipboardCount);
    }

    [Theory]
    [InlineData(true, 40)]
    [InlineData(false, 60)]
    public async Task InsertTextAsync_FocusLeavesWhileTyping_CopiesOnlyTheRest(bool checkAnswersAtOnce, int typed)
    {
        var platform = new FakeTextInsertionPlatform();
        var text = new string('a', 30) + new string('b', 70);

        // The user leaves while the second piece is typed.
        var result = await TypeAsync(platform, text, () => platform.TypedPieces.Count < 2, checkAnswersAtOnce);

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(text[..typed], platform.TypedText);
        Assert.Equal(text[typed..], platform.Clipboard);
        Assert.False(platform.EnterSent);
    }

    // A first check still pending when it returns, like a compositor query, makes the later ones overlap the typing.
    private static async Task<InsertionResult> TypeAsync(
        FakeTextInsertionPlatform platform,
        string text,
        Func<bool> focused,
        bool checkAnswersAtOnce
    )
    {
        var first = new TaskCompletionSource<bool>();
        var asked = false;
        var insertion = new TextInsertionService(platform).InsertTextAsync(TypingRequest(text, Check) with { AutoEnter = true });
        first.TrySetResult(true);
        return await insertion;

        Task<bool> Check()
        {
            var isFirst = !asked;
            asked = true;
            return isFirst && !checkAnswersAtOnce ? first.Task : Task.FromResult(focused());
        }
    }

    // Alt+Tab: the window changes when Alt is let go, so typing resumes, and checks, only after that.
    [Fact]
    public async Task InsertTextAsync_ModifierPressedWhileTyping_WaitsForItsRelease()
    {
        var focused = true;
        var platform = new FakeTextInsertionPlatform();
        platform.OnTypeText = () => platform.IsModifierHeld = true;
        var polls = 0;
        platform.OnDelay = _ =>
        {
            polls += platform.IsModifierHeld ? 1 : 0;
            if (polls != 3)
            {
                return;
            }

            platform.IsModifierHeld = false;
            focused = false;
        };
        var text = new string('a', 50);

        var result = await new TextInsertionService(platform).InsertTextAsync(TypingRequest(text, () => Task.FromResult(focused)));

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(text[..20], platform.TypedText);
        Assert.Equal(text[20..], platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_ModifierNeverReleased_CopiesTheRest()
    {
        var platform = new FakeTextInsertionPlatform();
        platform.OnTypeText = () => platform.IsModifierHeld = true;
        var sut = new TextInsertionService(platform);
        var text = new string('a', 50);

        var result = await sut.InsertTextAsync(TypingRequest(text, () => Task.FromResult(true)));

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.None, sut.LastFailureReason);
        Assert.Equal(text[..20], platform.TypedText);
        Assert.Equal(text[20..], platform.Clipboard);
    }

    // A failed piece was not typed, so it stays with the rest; a switch explains the failure better than the backend.
    [Theory]
    [InlineData(1, false, InsertionFailureReason.FocusFailed)]
    [InlineData(2, false, InsertionFailureReason.FocusFailed)]
    [InlineData(2, true, InsertionFailureReason.WtypeXWaylandTarget)]
    public async Task InsertTextAsync_PieceFails_CopiesTheRest(int failingPiece, bool focused, InsertionFailureReason reason)
    {
        var platform = new FakeTextInsertionPlatform
        {
            FailingTypingPiece = failingPiece, TypeFailureReason = InsertionFailureReason.WtypeXWaylandTarget,
        };
        var sut = new TextInsertionService(platform);
        var text = new string('a', 30) + new string('b', 30);

        var result = await sut.InsertTextAsync(
            TypingRequest(text, () => Task.FromResult(focused || platform.TypedPieces.Count < failingPiece))
        );

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(reason, sut.LastFailureReason);
        Assert.Equal(text[((failingPiece - 1) * 20)..], platform.Clipboard);
        Assert.False(platform.PasteSent);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task InsertTextAsync_PartlyTypedPieceNeverCopiesAnUncertainSuffix(int failingPiece, bool focused)
    {
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "previous",
            FailingTypingPiece = failingPiece,
            LastTypingDeliveredPartialText = true,
            TypeFailureReason = InsertionFailureReason.PartialTypingFailure,
        };
        var sut = new TextInsertionService(platform);
        var text = new string('a', 20) + "b\nmore";

        var result = await sut.InsertTextAsync(
            TypingRequest(text, () => Task.FromResult(focused || platform.TypedPieces.Count < failingPiece))
        );

        Assert.Equal(InsertionResult.Failed, result);
        Assert.True(sut.LastTypingDeliveredPartialText);
        Assert.Equal(focused ? InsertionFailureReason.PartialTypingFailure : InsertionFailureReason.FocusFailed, sut.LastFailureReason);
        Assert.Equal("previous", platform.Clipboard);
        Assert.Equal(0, platform.SetClipboardCount);
        Assert.False(platform.PasteSent);
    }

    [Fact]
    public async Task InsertTextAsync_FocusLeavesAfterTheText_SkipsEnter()
    {
        var typing = new FakeTextInsertionPlatform();
        var typed = await new TextInsertionService(typing).InsertTextAsync(
            TypingRequest("short", () => Task.FromResult(typing.TypedPieces.Count == 0)) with { AutoEnter = true }
        );
        var pasting = new FakeTextInsertionPlatform { Clipboard = "user" };
        var pasted = await new TextInsertionService(pasting).InsertTextAsync(
            new TextInsertionRequest("short", AutoEnter: true, TargetStillFocused: () => Task.FromResult(!pasting.PasteSent))
        );

        Assert.Equal((InsertionResult.Typed, InsertionResult.Pasted), (typed, pasted));
        Assert.False(typing.EnterSent);
        Assert.False(pasting.EnterSent);
        Assert.Equal("user", pasting.Clipboard);
    }

    // Tracked focus still names the locked field, so only the window check can see the switch.
    [Theory]
    [InlineData(TextInsertionStrategy.DirectTyping)]
    [InlineData(TextInsertionStrategy.ClipboardPaste)]
    public async Task InsertTextAsync_WindowSwitchDuringTheFieldReads_SkipsEnter(TextInsertionStrategy strategy)
    {
        var focused = true;
        var client = new FakeAtSpiEventClient { CurrentFocusedElement = new AtSpiElementRef("app", "/field") };
        var platform = new FakeTextInsertionPlatform();
        client.OnEditableRead = () => focused = platform is { PasteSent: false, TypedPieces.Count: 0 };

        await new TextInsertionService(platform, atSpiClient: client).InsertTextAsync(
            new TextInsertionRequest("short", AutoEnter: true, Strategy: strategy,
                LockedFocusTarget: new LockedFocusTarget(new AtSpiElementRef("app", "/field")),
                TargetStillFocused: () => Task.FromResult(focused))
        );

        Assert.True(platform.PasteSent || platform.TypedPieces.Count == 1);
        Assert.False(focused);
        Assert.False(platform.EnterSent);
    }

    [Theory]
    [InlineData(TextInsertionStrategy.DirectTyping, false)]
    [InlineData(TextInsertionStrategy.DirectTyping, true)]
    [InlineData(TextInsertionStrategy.ClipboardPaste, false)]
    [InlineData(TextInsertionStrategy.ClipboardPaste, true)]
    public async Task InsertTextAsync_FieldSwitchDuringTheWindowCheck_SkipsEnter(TextInsertionStrategy strategy, bool windowOnly)
    {
        var field = new AtSpiElementRef("app", "/field");
        var client = new FakeAtSpiEventClient { CurrentFocusedElement = field };
        var platform = new FakeTextInsertionPlatform();

        await new TextInsertionService(platform, atSpiClient: client).InsertTextAsync(
            new TextInsertionRequest("short", AutoEnter: true, Strategy: strategy,
                LockedFocusTarget: windowOnly ? LockedFocusTarget.Window : new LockedFocusTarget(field),
                TargetStillFocused: () =>
                {
                    if (platform.PasteSent || platform.TypedPieces.Count > 0)
                        client.CurrentFocusedElement = new AtSpiElementRef("app", "/other");
                    return Task.FromResult(true);
                })
        );

        Assert.True(platform.PasteSent || platform.TypedPieces.Count == 1);
        Assert.False(platform.EnterSent);
    }

    // No field has focus, so the unchanged focus can't reveal that the listener stopped.
    [Theory]
    [InlineData(TextInsertionStrategy.DirectTyping)]
    [InlineData(TextInsertionStrategy.ClipboardPaste)]
    public async Task InsertTextAsync_ListenerStopsDuringTheWindowCheck_SkipsEnter(TextInsertionStrategy strategy)
    {
        var client = new FakeAtSpiEventClient { CurrentFocusedElement = null };
        var platform = new FakeTextInsertionPlatform();

        await new TextInsertionService(platform, atSpiClient: client).InsertTextAsync(
            new TextInsertionRequest("short", AutoEnter: true, Strategy: strategy,
                LockedFocusTarget: LockedFocusTarget.Window,
                TargetStillFocused: () =>
                {
                    if (platform.PasteSent || platform.TypedPieces.Count > 0)
                        client.IsRunning = false;
                    return Task.FromResult(true);
                })
        );

        Assert.True(platform.PasteSent || platform.TypedPieces.Count == 1);
        Assert.False(client.IsRunning);
        Assert.False(platform.EnterSent);
    }

    // The session can lock while the window check waits, and unlock before the next backend.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PasteChord_IsNotSentIfTheSessionLocksDuringTheFocusCheck(bool unlocksAtOnce)
    {
        var locked = false;
        var checks = 0;
        var runner = new FakeProcessRunner();
        var platform = new LinuxTextInsertionPlatform(
            SnapshotFor("Wayland", false, true, "labwc", true, true), runner,
            readXInputFocus: () => Task.FromResult<uint?>(0),
            inputAllowed: () =>
            {
                var allowed = !locked;
                locked = locked && !unlocksAtOnce;
                return allowed;
            });

        var sent = await platform.SendPasteAsync(false, () =>
        {
            locked = ++checks == 1;
            return Task.FromResult(true);
        });

        Assert.False(sent);
        Assert.Equal(1, checks);
        Assert.Equal(InsertionFailureReason.SessionLocked, platform.LastFailureReason);
        Assert.Empty(runner.Invocations);
    }

    // Hyprland is asked about XWayland before wtype may send the chord; the user can switch meanwhile.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PasteChord_IsSentOnlyIfFocusHeldThroughTheBackendProbe(bool staysFocused)
    {
        var focused = true;
        var runner = new FakeProcessRunner();
        runner.RespondWith(
            (file, _) =>
            {
                if (file != "hyprctl")
                {
                    return false;
                }

                focused = staysFocused;
                return true;
            },
            "{}"
        );
        var sut = new TextInsertionService(
            new LinuxTextInsertionPlatform(SnapshotFor("Wayland", false, true, "hyprland", false, false), runner)
        );
        var sent = await (Task<bool>)typeof(TextInsertionService)
            .GetMethod("TrySendPasteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(sut, [false, (Func<Task<bool>>)Check, null, null])!;

        Assert.Equal(staysFocused, sent);
        Assert.Equal(staysFocused, runner.Invocations.Any(invocation => invocation.FileName == "wtype"));
        Assert.Equal(staysFocused ? InsertionFailureReason.None : InsertionFailureReason.FocusFailed, sut.LastFailureReason);
        return;

        Task<bool> Check() => Task.FromResult(focused);
    }

    // The second backend's check can't read the window, which alone would allow the chord.
    [Fact]
    public async Task InsertTextAsync_PasteRefusedForOneBackend_IsNotSentByTheNext()
    {
        var platform = new FakeTextInsertionPlatform { PasteBackends = 2 };
        var checks = 0;

        var result = await new TextInsertionService(platform).InsertTextAsync(
            new TextInsertionRequest("text", TargetStillFocused: () => Task.FromResult(++checks != 2))
        );

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.False(platform.PasteSent);
        Assert.Equal("text", platform.Clipboard);
    }

    // The new window made the platform skip its only backend, so the check before the chord never ran.
    [Fact]
    public async Task InsertTextAsync_SwitchLeavesNoPasteBackend_KeepsMultilineTerminalTextOnTheClipboard()
    {
        var focused = true;
        var selections = 0;
        var platform = new FakeTextInsertionPlatform
        {
            Clipboard = "user", PasteBackends = 0, PasteFailureReason = InsertionFailureReason.WtypeXWaylandTarget,
            OnSelectPasteBackend = () =>
            {
                selections++;
                focused = false;
            },
        };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            new TextInsertionRequest("one\ntwo", TargetProcessName: "konsole", TargetStillFocused: () => Task.FromResult(focused))
        );

        Assert.Equal(1, selections);
        Assert.False(platform.PasteSent);
        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.FocusFailed, sut.LastFailureReason);
        Assert.Equal("one\ntwo", platform.Clipboard);
    }

    // The overlapping check saw the first window; the switch came while the piece was typed.
    [Fact]
    public async Task InsertTextAsync_FirstPieceFailsAfterASwitch_CopiesTheText()
    {
        var platform = new FakeTextInsertionPlatform { FailingTypingPiece = 1 };
        var text = new string('a', 50);

        var result = await TypeAsync(platform, text, () => platform.TypedPieces.Count == 0, checkAnswersAtOnce: false);

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(text, platform.Clipboard);
    }

    [Fact]
    public async Task InsertTextAsync_FocusLeavesBeforePasteRetry_KeepsTheTextOnTheClipboard()
    {
        var platform = new FakeTextInsertionPlatform { Clipboard = "user", PasteSucceeds = false };
        var sut = new TextInsertionService(platform);

        var result = await sut.InsertTextAsync(
            new TextInsertionRequest("text", TargetStillFocused: () => Task.FromResult(!platform.PasteSent))
        );

        Assert.Equal(InsertionResult.CopiedToClipboard, result);
        Assert.Equal(InsertionFailureReason.FocusFailed, sut.LastFailureReason);
        Assert.Equal(1, platform.PasteAttemptCount);
        Assert.Equal("text", platform.Clipboard);
    }

    private static TextInsertionRequest TypingRequest(string text, Func<Task<bool>> targetStillFocused) =>
        new(text, Strategy: TextInsertionStrategy.DirectTyping, TargetStillFocused: targetStillFocused);

    private sealed class FakeTextInsertionPlatform : ITextInsertionPlatform
    {
        public string? Clipboard { get; set; }
        public bool ClipboardHasNonTextFormats { get; set; }
        public string? ActiveWindowId { get; set; }
        public bool ClipboardSetAvailable { get; init; } = true;
        public bool PasteAvailable { get; init; } = true;
        public bool ActivateSucceeds { get; init; } = true;
        public bool PasteSucceeds { get; init; } = true;
        public bool TypeSucceeds { get; init; } = true;
        public InsertionFailureReason TypeFailureReason { get; init; } =
            InsertionFailureReason.None;

        // Models a direct-typing attempt that aborted mid-sequence after already
        // delivering part of the text (real flow: TypeWithNewlinesAsync.FailPartway).
        public bool LastTypingDeliveredPartialText { get; init; }

        public InsertionFailureReason PasteFailureReason { get; init; } =
            InsertionFailureReason.None;
        public Queue<bool>? PasteResults { get; init; }
        public bool PasteSent { get; private set; }
        public int PasteAttemptCount { get; private set; }
        public int ActivationAttemptCount { get; private set; }
        public bool LastPasteUsedTerminalShortcut { get; private set; }
        public bool EnterSent { get; private set; }
        public string? TypedText => TypedPieces.Count == 0 ? null : string.Concat(TypedPieces);
        public List<string> TypedPieces { get; } = [];

        // One-based piece whose typing fails.
        public int? FailingTypingPiece { get; init; }

        // When set, a Ctrl+C copy lands this text on the clipboard (models a real selection).
        // When null, SendCopyAsync leaves the clipboard untouched (nothing selected / copy ignored).
        public string? SelectionText { get; init; }
        public bool CopySucceeds { get; init; } = true;

        // When non-null, each TryGetClipboardTextAsync dequeues the next scripted read
        // (models wl-paste racing wl-copy: reads that lag behind what was just set).
        // An exhausted queue falls back to the live Clipboard value.
        public Queue<string?>? ClipboardReadResults { get; init; }
        public Queue<bool>? ClipboardSetResults { get; init; }
        public int SetClipboardCount { get; private set; }

        // Every DelayAsync is recorded so tests can assert which waits ran
        // (e.g. the 500 ms restore floor must be skipped on a confirmed paste).
        public List<TimeSpan> Delays { get; } = [];
        public Action<TimeSpan>? OnDelay { get; set; }
        public Func<TimeSpan, Task>? DelayOverride { get; init; }
        public Action? OnEnterSent { get; init; }
        public Action? OnActivateWindow { get; init; }

        public bool IsClipboardSetAvailable => ClipboardSetAvailable;

        public bool IsPasteAvailable => PasteAvailable;

        public bool IsKdePlasma { get; init; }
        public int MaxDirectTypingLength { get; init; } = int.MaxValue;

        public bool IsModifierHeld { get; set; }

        public bool PrefersDirectTypingForUnknownTarget { get; init; }

        public bool CanTypeNonAscii { get; init; } = true;

        public InsertionFailureReason LastFailureReason { get; private set; }

        public Task<string?> TryGetClipboardTextAsync(
            int maxChars = int.MaxValue,
            CancellationToken ct = default
        )
        {
            return Task.FromResult(
                ClipboardReadResults is { Count: > 0 } ? ClipboardReadResults.Dequeue() : Clipboard
            );
        }

        public Task<bool> SetClipboardTextAsync(string text)
        {
            SetClipboardCount++;
            var succeeds =
                ClipboardSetResults is not { Count: > 0 } || ClipboardSetResults.Dequeue();
            if (!succeeds)
            {
                return Task.FromResult(false);
            }

            Clipboard = text;
            ClipboardHasNonTextFormats = false;
            return Task.FromResult(true);
        }

        public Task<bool> ClipboardHasNonTextFormatsAsync()
        {
            return Task.FromResult(ClipboardHasNonTextFormats);
        }

        // Models a format listing that times out.
        public bool ClipboardFormatsUnknown { get; set; }

        public Task<bool?> ClipboardOffersOnlyTextAsync()
        {
            return Task.FromResult<bool?>(ClipboardFormatsUnknown ? null : !ClipboardHasNonTextFormats);
        }

        public IReadOnlyList<ClipboardFormatData>? RichFormats { get; init; }
        public bool RichRestoreSucceeds { get; init; } = true;
        public IReadOnlyList<ClipboardFormatData>? RestoredRichFormats { get; private set; }

        public Task<IReadOnlyList<ClipboardFormatData>?> TryCaptureRichClipboardAsync()
        {
            return Task.FromResult(RichFormats);
        }

        // A copy another app makes while the rich restore is being set up.
        public string? CopyDuringRichRestoreSetup { get; init; }
        public bool CopyDuringRichRestoreSetupHasNonTextFormats { get; init; }
        public bool FormatsUnknownDuringRichRestoreSetup { get; init; }

        // A copy that replaces the restored selection right after the claim.
        public string? CopyAfterRichRestoreClaim { get; init; }

        public async Task<RichClipboardRestoreResult> TryRestoreRichClipboardAsync(
            string? text,
            IReadOnlyList<ClipboardFormatData> formats,
            Func<Task<bool?>> stillOwnsClipboard
        )
        {
            if (!RichRestoreSucceeds)
            {
                return RichClipboardRestoreResult.Failed;
            }

            if (CopyDuringRichRestoreSetup is not null)
            {
                Clipboard = CopyDuringRichRestoreSetup;
                ClipboardHasNonTextFormats = CopyDuringRichRestoreSetupHasNonTextFormats;
            }

            ClipboardFormatsUnknown = FormatsUnknownDuringRichRestoreSetup;
            switch (await stillOwnsClipboard())
            {
                case null:
                    return RichClipboardRestoreResult.OwnershipUnknown;
                case false:
                    return RichClipboardRestoreResult.Superseded;
            }

            if (CopyAfterRichRestoreClaim is not null)
            {
                Clipboard = CopyAfterRichRestoreClaim;
                return RichClipboardRestoreResult.Superseded;
            }

            Clipboard = text;
            RestoredRichFormats = formats;
            return RichClipboardRestoreResult.Restored;
        }

        public Task DelayAsync(TimeSpan delay)
        {
            Delays.Add(delay);
            OnDelay?.Invoke(delay);
            return DelayOverride?.Invoke(delay) ?? Task.CompletedTask;
        }

        public Action? OnGetActiveWindowId { get; set; }

        public string? GetActiveWindowId()
        {
            OnGetActiveWindowId?.Invoke();
            return ActiveWindowId;
        }

        public Task<bool> ActivateWindowAsync(string windowId)
        {
            ActivationAttemptCount++;
            OnActivateWindow?.Invoke();
            if (ActivateSucceeds)
            {
                ActiveWindowId = windowId;
            }

            return Task.FromResult(ActivateSucceeds);
        }

        // Invoked on every SendPasteAsync — lets tests record ordering relative to the
        // paste keystroke (the confirmation watch must be armed before it) or raise an
        // AT-SPI event "during" the paste.
        public Action? OnPasteSent { get; set; }

        // Backends that ask before sending the chord; 0 models a platform that skips every one.
        public int PasteBackends { get; init; } = 1;

        public Action? OnSelectPasteBackend { get; init; }

        public async Task<bool> SendPasteAsync(bool useTerminalShortcut, Func<Task<bool>> maySend)
        {
            OnSelectPasteBackend?.Invoke();
            for (var backend = 0; backend < PasteBackends; backend++)
            {
                if (await maySend())
                {
                    return await SendPasteAsync(useTerminalShortcut);
                }
            }

            LastFailureReason = PasteFailureReason;
            return false;
        }

        public Task<bool> SendPasteAsync(bool useTerminalShortcut = false)
        {
            PasteSent = true;
            PasteAttemptCount++;
            LastPasteUsedTerminalShortcut = useTerminalShortcut;
            OnPasteSent?.Invoke();
            var succeeded = PasteResults?.Count > 0 ? PasteResults.Dequeue() : PasteSucceeds;
            LastFailureReason = succeeded ? InsertionFailureReason.None : PasteFailureReason;
            return Task.FromResult(succeeded);
        }

        public Action? OnTypeText { get; set; }

        public bool LastTypeUsedUnicodeBackendsOnly { get; private set; }

        // false models a chain whose only backend is ydotool, which unicode-only typing skips.
        public bool UnicodeBackendsAvailable { get; init; } = true;

        public bool HasAsciiOnlyTypingBackend => !UnicodeBackendsAvailable;

        public InsertionFailureReason UnicodeOnlyFailureReason { get; init; } =
            InsertionFailureReason.NoWaylandTypingTool;

        public Task<bool> TypeTextAsync(string text, bool unicodeBackendsOnly)
        {
            LastTypeUsedUnicodeBackendsOnly = unicodeBackendsOnly;
            if (!unicodeBackendsOnly || UnicodeBackendsAvailable)
            {
                return TypeTextAsync(text);
            }

            LastFailureReason = UnicodeOnlyFailureReason;
            return Task.FromResult(false);
        }

        public Task<bool> TypeTextAsync(string text)
        {
            TypedPieces.Add(text);
            OnTypeText?.Invoke();
            var succeeded = TypeSucceeds && TypedPieces.Count != FailingTypingPiece;
            LastFailureReason = succeeded
                ? InsertionFailureReason.None
                : TypeFailureReason;
            return Task.FromResult(succeeded);
        }

        // Models a compositor/app dropping the first N synthesized copies before one lands —
        // the ydotool race the retry loop is meant to ride out. 0 = every attempt lands.
        public int CopyLandsOnAttempt { get; init; }
        public int CopyAttemptCount { get; private set; }

        public bool LastCopyUsedTerminalShortcut { get; private set; }

        public Task<bool> SendCopyAsync(bool useTerminalShortcut = false)
        {
            LastCopyUsedTerminalShortcut = useTerminalShortcut;
            CopyAttemptCount++;
            if (CopySucceeds && SelectionText is not null && CopyAttemptCount >= CopyLandsOnAttempt)
            {
                Clipboard = SelectionText;
            }

            return Task.FromResult(CopySucceeds);
        }

        public Task<bool> SendEnterAsync()
        {
            EnterSent = true;
            OnEnterSent?.Invoke();
            return Task.FromResult(true);
        }
    }

    private sealed class FakePasteConfirmationSource : IPasteConfirmationSource
    {
        // Scripted outcome of the vended watch: true = insertion observed; null =
        // indeterminate (window elapsed). Never false — mirrors the contract.
        public bool? Result { get; init; }

        // When true, BeginWatch returns null — models the AT-SPI client not running.
        public bool SourceNotRunning { get; init; }

        public bool TargetHasConfirmed { get; init; } = true;

        // Invoked from BeginWatch so ordering tests can record when arming happened
        // relative to the platform's paste call.
        public Action? OnBeginWatch { get; init; }

        // Forwarded to the watch so ordering tests can observe entry into the delivery gate.
        public Action? OnWait { get; init; }

        public bool BeginWatchCalled { get; private set; }
        public string? LastExpectedText { get; private set; }
        public FakePasteWatch? LastWatch { get; private set; }

        // ReSharper disable once UnusedAutoPropertyAccessor.Local — configurable surface mirroring
        // the fake's other init properties and IPasteConfirmationSource; no test sets it yet.
        public bool? HasFocusedElement { get; init; }

        public IPasteWatch? BeginWatch(string expectedText, string? targetProcessName)
        {
            BeginWatchCalled = true;
            LastExpectedText = expectedText;
            OnBeginWatch?.Invoke();
            if (SourceNotRunning)
            {
                return null;
            }

            LastWatch = new FakePasteWatch { Result = Result, OnWait = OnWait, TargetHasConfirmed = TargetHasConfirmed };
            return LastWatch;
        }
    }

    private sealed class FakePasteWatch : IPasteWatch
    {
        public bool? Result { get; init; }
        public Action? OnWait { get; init; }
        public bool TargetHasConfirmed { get; init; }

        public bool WaitCalled { get; private set; }
        public int WaitCallCount { get; private set; }
        public bool Disposed { get; private set; }
        public TimeSpan LastTimeout { get; private set; }

        public Task<bool?> WaitAsync(TimeSpan timeout, CancellationToken ct)
        {
            OnWait?.Invoke();
            WaitCalled = true;
            WaitCallCount++;
            LastTimeout = timeout;
            return Task.FromResult(Result);
        }

        public void Dispose()
        {
            Disposed = true;
        }
    }

    /// <summary>
    ///     Minimal AT-SPI client fake for driving the real <see cref="AtSpiPasteConfirmation" />:
    ///     always reports running and lets a test raise <see cref="TextChanged" /> at a
    ///     chosen moment (e.g. mid-paste, before the restore step awaits the watch).
    /// </summary>
    private sealed class FakeAtSpiEventClient : IAtSpiEventClient
    {
        // Interface-required; the paste confirmer never subscribes to focus changes.
        public event Action<AtSpiElementRef>? FocusChanged
        {
            add { }
            remove { }
        }

        public event Action<AtSpiElementRef, AtSpiTextEdit?>? TextChanged;

        public AtSpiElementRef? CurrentFocusedElement { get; set; }

        public bool IsRunning { get; set; } = true;

        public Dictionary<AtSpiElementRef, string?> TextByElement { get; } = [];
        public List<(AtSpiElementRef Element, int MaxLength)> TextReadRequests { get; } = [];

        // Password-role verdicts per element. Absent entries default to false (positively
        // non-password); set true (or null for unreadable) to exercise the privacy gate.
        public Dictionary<AtSpiElementRef, bool?> PasswordRoleByElement { get; } = [];

        public IReadOnlyList<AtSpiElementRef> GetRecentFocusedElements()
        {
            return [];
        }

        public Task PokeAccessibilityTreesAsync()
        {
            return Task.CompletedTask;
        }

        public Task<AtSpiElementRef?> TryBootstrapFocusAsync()
        {
            return Task.FromResult<AtSpiElementRef?>(null);
        }

        public bool HasTextChangedSubscribers => TextChanged is not null;

        // Total AcquireTextChangedEvents calls and how many leases remain undisposed. The paste
        // watch must acquire in its constructor and release in Dispose, so ActiveAcquisitions
        // returns to 0 once the watch is disposed.
        public int AcquireCount { get; private set; }
        public int ActiveAcquisitions { get; private set; }

        public IDisposable AcquireTextChangedEvents()
        {
            AcquireCount++;
            ActiveAcquisitions++;
            return new Lease(this);
        }

        public Task<bool> EnsureStartedAsync()
        {
            return Task.FromResult(true);
        }

        public Task StopAsync()
        {
            return Task.CompletedTask;
        }

        public Task<TypeWhisper.Core.Services.DictationInsertionContext?> TryReadTextAroundCaretAsync(
            AtSpiElementRef element, int contextLength, CancellationToken cancellationToken) =>
            Task.FromResult<TypeWhisper.Core.Services.DictationInsertionContext?>(null);

        public Task<string?> TryReadTextAsync(AtSpiElementRef element, int maxLength)
        {
            TextReadRequests.Add((element, maxLength));
            return Task.FromResult(TextByElement.GetValueOrDefault(element));
        }

        public event Action? RunningChanged
        {
            add { }
            remove { }
        }

        public bool? FocusedResult { get; set; } = true;
        public bool? EditableResult { get; init; } = true;
        public bool? PasswordResult { get; init; } = false;
        public bool GrabFocusResult { get; init; } = true;
        public int FocusReadCount { get; private set; }
        public int GrabFocusCount { get; private set; }
        public int EligibilityReadCount { get; private set; }
        public Action? OnGrabFocus { get; set; }
        public Action? OnFocusRead { get; init; }
        public Action? OnPasswordRead { get; set; }
        public Action? OnEditableRead { get; set; }

        public Task<bool?> IsElementFocusedAsync(AtSpiElementRef element)
        {
            FocusReadCount++;
            OnFocusRead?.Invoke();
            return Task.FromResult(FocusedResult);
        }

        public Task<bool?> IsElementEditableAsync(AtSpiElementRef element)
        {
            EligibilityReadCount++;
            OnEditableRead?.Invoke();
            return Task.FromResult(EditableResult);
        }

        public Task<bool> TryGrabFocusAsync(AtSpiElementRef element)
        {
            GrabFocusCount++;
            OnGrabFocus?.Invoke();
            return Task.FromResult(GrabFocusResult);
        }

        public Task<bool?> IsPasswordFieldAsync(AtSpiElementRef element)
        {
            EligibilityReadCount++;
            OnPasswordRead?.Invoke();
            return Task.FromResult(PasswordRoleByElement.GetValueOrDefault(element, PasswordResult));
        }

        public Task<AtSpiScreenRect?> TryGetScreenExtentsAsync(AtSpiElementRef element)
        {
            return Task.FromResult<AtSpiScreenRect?>(null);
        }

        public void RaiseTextChanged(AtSpiElementRef element)
        {
            TextChanged?.Invoke(element, null);
        }

        // Idempotent, mirroring the real handle.
        private sealed class Lease(FakeAtSpiEventClient owner) : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                owner.ActiveAcquisitions--;
            }
        }
    }
}
