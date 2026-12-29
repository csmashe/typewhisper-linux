using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>Bringing a profile's target app forward for a dictation and returning to the window it started in.</summary>
public sealed class TargetAppSwitcherTests
{
    private static readonly AtSpiElementRef s_gameField = new(":1.5", "/game");
    private static readonly AtSpiElementRef s_chatField = new(":1.9", "/chat");

    [Fact]
    public async Task NoBackend_IsUnsupported()
    {
        var sut = new TargetAppSwitcher(() => null, () => null, () => false, Matcher, NoDelay);

        Assert.Equal(TargetAppOutcome.Unsupported, (await sut.ActivateAsync("discord", CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task AppWithoutWindow_IsNotOpen()
    {
        var windows = new FakeWindows { Active = "game", AppWindow = null };

        var activation = await Create(windows).ActivateAsync("discord", CancellationToken.None);

        Assert.Equal(TargetAppOutcome.NotOpen, activation.Outcome);
        Assert.False(activation.CanInsert);
        Assert.Empty(windows.Activations);
    }

    [Fact]
    public async Task AnotherDictationRecording_LeavesTheWindowsAlone()
    {
        var windows = new FakeWindows { Active = "game", AppWindow = "chat" };

        var activation = await Create(windows, recording: true).ActivateAsync("discord", CancellationToken.None);

        Assert.Equal(TargetAppOutcome.ActivationFailed, activation.Outcome);
        Assert.Empty(windows.Activations);
    }

    [Fact]
    public async Task ActivatesTheAppAndReturnsAfterwards()
    {
        var windows = new FakeWindows { Active = "game", AppWindow = "chat" };
        var sut = Create(windows);

        var activation = await sut.ActivateAsync("discord", CancellationToken.None);
        Assert.Equal(TargetAppOutcome.Activated, activation.Outcome);
        Assert.Equal("chat", windows.Active);
        Assert.False(activation.FieldConfirmed);

        await sut.ReturnAsync(activation);
        Assert.Equal(["chat", "game"], windows.Activations);
        Assert.Equal("game", windows.Active);
    }

    [Fact]
    public async Task WindowThatNeverTakesTheFocus_FailsWithoutInserting()
    {
        var windows = new FakeWindows { Active = "game", AppWindow = "chat", ActivationMovesFocus = false };

        var activation = await Create(windows).ActivateAsync("discord", CancellationToken.None);

        Assert.Equal(TargetAppOutcome.ActivationFailed, activation.Outcome);
        Assert.False(activation.CanInsert);
        Assert.Equal("game", windows.Active);
    }

    [Fact]
    public async Task AppAlreadyInFront_InsertsWithoutSwitchingOrReturning()
    {
        var windows = new FakeWindows { Active = "chat", AppWindow = "chat" };
        var sut = Create(windows);

        var activation = await sut.ActivateAsync("discord", CancellationToken.None);
        await sut.ReturnAsync(activation);

        Assert.Equal(TargetAppOutcome.AlreadyInFront, activation.Outcome);
        Assert.True(activation.CanInsert);
        Assert.Empty(windows.Activations);
    }

    [Fact]
    public async Task UserWhoMovedOn_KeepsTheirWindow()
    {
        var windows = new FakeWindows { Active = "game", AppWindow = "chat" };
        var sut = Create(windows);
        var activation = await sut.ActivateAsync("discord", CancellationToken.None);

        windows.Active = "browser";
        await sut.ReturnAsync(activation);

        Assert.Equal("browser", windows.Active);
        Assert.Equal(["chat"], windows.Activations);
    }

    [Fact]
    public async Task NewDictationRecording_KeepsTheFocusOnReturn()
    {
        var windows = new FakeWindows { Active = "game", AppWindow = "chat" };
        var recording = false;
        // ReSharper disable once AccessToModifiedClosure -- the test flips recording after activation on purpose.
        var sut = new TargetAppSwitcher(() => new TargetAppBackend(windows, windows), () => null, () => recording, Matcher, NoDelay);
        var activation = await sut.ActivateAsync("discord", CancellationToken.None);

        recording = true;
        Assert.False(await sut.IsStillInFrontAsync(activation, CancellationToken.None));
        await sut.ReturnAsync(activation);

        Assert.Equal("chat", windows.Active);
    }

    [Fact]
    public async Task NewerDictationThatAlreadyFinished_KeepsTheFocusOnReturn()
    {
        var windows = new FakeWindows { Active = "game", AppWindow = "chat" };
        var session = 4;
        // ReSharper disable once AccessToModifiedClosure -- the test starts and stops a newer dictation after activation on purpose.
        var sut = new TargetAppSwitcher(() => new TargetAppBackend(windows, windows), () => null, () => false, Matcher, NoDelay, () => session);
        var activation = await sut.ActivateAsync("discord", CancellationToken.None);

        session += 2;
        await sut.ReturnAsync(activation);

        Assert.Equal("chat", windows.Active);
        Assert.Equal(["chat"], windows.Activations);
    }

    [Fact]
    public async Task EditableFieldTakingTheFocus_IsConfirmed()
    {
        var windows = new FakeWindows { Active = "game", AppWindow = "chat" };
        var atSpi = AtSpi(windows, s_chatField, password: false, editable: true);

        var activation = await Create(windows, atSpi).ActivateAsync("discord", CancellationToken.None);

        Assert.Equal(TargetAppOutcome.Activated, activation.Outcome);
        Assert.True(activation.FieldConfirmed);
    }

    [Fact]
    public async Task FocusThatStaysOnTheGamesField_IsNotConfirmed()
    {
        var windows = new FakeWindows { Active = "game", AppWindow = "chat" };
        var atSpi = AtSpi(windows, focusAfterActivation: s_gameField, password: false, editable: true);

        var activation = await Create(windows, atSpi).ActivateAsync("discord", CancellationToken.None);

        Assert.Equal(TargetAppOutcome.Activated, activation.Outcome);
        Assert.False(activation.FieldConfirmed);
    }

    [Fact]
    public async Task UnreadableRole_RefusesAndReturns()
    {
        var windows = new FakeWindows { Active = "game", AppWindow = "chat" };
        var atSpi = AtSpi(windows, s_chatField, password: null, editable: true);

        var activation = await Create(windows, atSpi).ActivateAsync("discord", CancellationToken.None);

        Assert.Equal(TargetAppOutcome.FieldUnchecked, activation.Outcome);
        Assert.False(activation.CanInsert);
        Assert.Equal("game", windows.Active);
    }

    [Fact]
    public async Task RoleCheckThatThrows_RefusesAndReturns()
    {
        var windows = new FakeWindows { Active = "game", AppWindow = "chat" };
        var atSpi = Mock.Get(AtSpi(windows, s_chatField, password: false, editable: true));
        atSpi.Setup(client => client.IsPasswordFieldAsync(It.IsAny<AtSpiElementRef>())).ThrowsAsync(new InvalidOperationException());

        var activation = await Create(windows, atSpi.Object).ActivateAsync("discord", CancellationToken.None);

        Assert.Equal(TargetAppOutcome.FieldUnchecked, activation.Outcome);
        Assert.Equal("game", windows.Active);
    }

    [Fact]
    public async Task PasswordField_RefusesAndReturns()
    {
        var windows = new FakeWindows { Active = "game", AppWindow = "chat" };
        var atSpi = AtSpi(windows, s_chatField, password: true, editable: true);

        var activation = await Create(windows, atSpi).ActivateAsync("discord", CancellationToken.None);

        Assert.Equal(TargetAppOutcome.PasswordField, activation.Outcome);
        Assert.False(activation.CanInsert);
        Assert.Equal("game", windows.Active);
    }

    [Theory]
    [InlineData(nameof(FocusedField.Password), nameof(TargetAppOutcome.PasswordField), false)]
    [InlineData(nameof(FocusedField.Unchecked), nameof(TargetAppOutcome.FieldUnchecked), false)]
    [InlineData(nameof(FocusedField.Editable), nameof(TargetAppOutcome.Activated), true)]
    [InlineData(nameof(FocusedField.NotEditable), nameof(TargetAppOutcome.Activated), false)]
    [InlineData(nameof(FocusedField.NotFound), nameof(TargetAppOutcome.Activated), false)]
    public async Task WithoutCorrectionLearning_TheTargetIsAskedForItsFocusedField(string field, string outcome, bool confirmed)
    {
        var windows = new FakeWindows { Active = "game", AppWindow = "chat" };
        var probe = new FakeProbe(Enum.Parse<FocusedField>(field));

        var activation = await Create(windows, probe: probe).ActivateAsync("discord", CancellationToken.None);

        Assert.Equal(outcome, activation.Outcome.ToString());
        Assert.Equal(confirmed, activation.FieldConfirmed);
        Assert.Equal("chat", probe.AskedTitle);
        Assert.Equal(activation.CanInsert ? "chat" : "game", windows.Active);
    }

    [Theory]
    [InlineData(nameof(FocusedField.Password), false)]
    [InlineData(nameof(FocusedField.Unchecked), false)]
    [InlineData(nameof(FocusedField.Editable), true)]
    [InlineData(nameof(FocusedField.NotEditable), true)]
    [InlineData(nameof(FocusedField.NotFound), true)]
    public async Task FieldThatTakesTheFocusAfterTheFirstCheck_IsCheckedAgainOnce(string field, bool canInsert)
    {
        var windows = new FakeWindows { Active = "game", AppWindow = "chat" };
        var probe = new FakeProbe(FocusedField.Editable);
        var sut = Create(windows, probe: probe);
        var activation = await sut.ActivateAsync("discord", CancellationToken.None);
        Assert.True(probe.Waited);

        probe.Field = Enum.Parse<FocusedField>(field);

        Assert.Equal(canInsert, await sut.CanStillInsertAsync(activation, CancellationToken.None));
        Assert.False(probe.Waited);

        windows.Active = "browser";
        Assert.False(await sut.CanStillInsertAsync(activation, CancellationToken.None));
    }

    [Fact]
    public async Task PasswordFieldWithoutAFocusEvent_IsRefused()
    {
        // GTK4 stops sending focus events after a dictation, so the last known field stays the game's.
        var windows = new FakeWindows { Active = "game", AppWindow = "chat" };
        var atSpi = AtSpi(windows, focusAfterActivation: s_gameField, password: false, editable: true);

        var activation = await Create(windows, atSpi, probe: new FakeProbe(FocusedField.Password))
            .ActivateAsync("discord", CancellationToken.None);

        Assert.Equal(TargetAppOutcome.PasswordField, activation.Outcome);
        Assert.Equal("game", windows.Active);
    }

    [Fact]
    public async Task AppAlreadyInFrontWithAPasswordField_IsRefusedDespiteAnOldFocusEvent()
    {
        var windows = new FakeWindows { Active = "chat", AppWindow = "chat" };
        var atSpi = AtSpi(windows, s_chatField, password: false, editable: true);

        var activation = await Create(windows, atSpi, probe: new FakeProbe(FocusedField.Password))
            .ActivateAsync("discord", CancellationToken.None);

        Assert.Equal(TargetAppOutcome.PasswordField, activation.Outcome);
        Assert.Empty(windows.Activations);
    }

    [Fact]
    public async Task CancelDuringTheLookup_IsNotTakenForAFailedLookup()
    {
        using var cts = new CancellationTokenSource();
        var windows = new FakeWindows { Active = "game", AppWindow = "chat", OnLookup = cts.Cancel };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create(windows).ActivateAsync("discord", cts.Token));
        Assert.Empty(windows.Activations);
    }

    [Fact]
    public async Task CancelAfterActivation_ReturnsToTheStartingWindow()
    {
        var windows = new FakeWindows { Active = "game", AppWindow = "chat" };
        using var cts = new CancellationTokenSource();
        var atSpi = new Mock<IAtSpiEventClient>();
        atSpi.SetupGet(client => client.IsRunning).Returns(true);
        atSpi.SetupGet(client => client.CurrentFocusedElement).Returns(() =>
        {
            // The user cancels while the switcher waits for the chat's field.
            if (windows.Active == "chat")
            {
                // ReSharper disable once AccessToDisposedClosure -- the activation awaited below runs this before the using ends.
                cts.Cancel();
            }

            return s_gameField;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Create(windows, atSpi.Object).ActivateAsync("discord", cts.Token));
        Assert.Equal("game", windows.Active);
    }

    private static TargetAppSwitcher Create(FakeWindows windows, IAtSpiEventClient? atSpi = null, bool recording = false, IFocusedFieldProbe? probe = null)
    {
        return new TargetAppSwitcher(() => new TargetAppBackend(windows, windows), () => atSpi, () => recording, Matcher, NoDelay, focusedField: probe);
    }

    private static IAtSpiEventClient AtSpi(
        FakeWindows windows,
        AtSpiElementRef focusAfterActivation,
        bool? password,
        bool editable
    )
    {
        var atSpi = new Mock<IAtSpiEventClient>();
        atSpi.SetupGet(client => client.IsRunning).Returns(true);
        atSpi.SetupGet(client => client.CurrentFocusedElement)
            .Returns(() => windows.Active == "chat" ? focusAfterActivation : s_gameField);
        atSpi.Setup(client => client.IsPasswordFieldAsync(It.IsAny<AtSpiElementRef>())).ReturnsAsync(password);
        atSpi.Setup(client => client.IsElementFocusedAsync(It.IsAny<AtSpiElementRef>())).ReturnsAsync(true);
        atSpi.Setup(client => client.IsElementEditableAsync(It.IsAny<AtSpiElementRef>())).ReturnsAsync(editable);
        return atSpi.Object;
    }

    private static TargetAppMatcher Matcher(string app)
    {
        return new TargetAppMatcher(app, "/nonexistent-proc");
    }

    private static Task NoDelay(TimeSpan delay, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    private sealed class FakeProbe(FocusedField field) : IFocusedFieldProbe
    {
        public FocusedField Field { get; set; } = field;
        public string? AskedTitle { get; private set; }
        public bool Waited { get; private set; }

        public Task<FocusedField> CheckAsync(int? processId, string? windowTitle, bool waitForFocus, CancellationToken ct)
        {
            AskedTitle = windowTitle;
            Waited = waitForFocus;
            return Task.FromResult(Field);
        }
    }

    private sealed class FakeWindows : IActiveWindowProvider, IAppWindowLocator
    {
        public string? Active { get; set; }
        public string? AppWindow { get; init; }
        public bool ActivationMovesFocus { get; init; } = true;
        public Action? OnLookup { get; init; }
        public List<string> Activations { get; } = [];

        public string Name => "fake";

        public bool IsApplicable()
        {
            return true;
        }

        public Task<ActiveWindowSnapshot?> TryGetActiveWindowAsync(CancellationToken ct)
        {
            return Task.FromResult(
                Active is null ? null : new ActiveWindowSnapshot(Active, Active, Active, null, Name));
        }

        public Task<string?> TryFindAppWindowAsync(TargetAppMatcher app, CancellationToken ct)
        {
            OnLookup?.Invoke();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(AppWindow);
        }

        public Task<bool> TryActivateAppWindowAsync(string windowId, CancellationToken ct)
        {
            Activations.Add(windowId);
            if (ActivationMovesFocus)
            {
                Active = windowId;
            }

            return Task.FromResult(true);
        }
    }
}
