using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Integration.Tests.TestDoubles;
using TypeWhisper.Linux;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.ViewModels;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Views;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.UiTests;

/// <summary>Messages and questions while the main window is in the tray, minimised or missing.</summary>
[Collection("ui")]
public sealed class HiddenMainWindowDialogTests(UiSession ui)
{
    public enum MainState
    {
        Visible,
        Hidden,
        Minimized,

        /// <summary>In the tray on GNOME and KDE, before X11 has reported the minimised state.</summary>
        LeavingTaskbar,
        NeverShown,
        Closed,
        None,
    }

    public static TheoryData<MainState> States => new(Enum.GetValues<MainState>());

    public static TheoryData<MainState> NotOnScreen =>
        new(Enum.GetValues<MainState>().Where(state => state != MainState.Visible));

    [Theory]
    [MemberData(nameof(States))]
    public Task Message_opens_once_and_waits_until_it_is_closed(MainState state) =>
        WithMainWindow(state, async (main, dialogs) =>
        {
            var shown = new MessageDialogWindow().ShowMessageAsync("Title", "Message");
            await SettleAsync();

            var dialog = Assert.Single(dialogs);
            AssertOnScreen(dialog, state == MainState.Visible ? main : null);
            Assert.False(shown.IsCompleted);

            Click(dialog, "OkButton");
            await shown.WaitAsync(s_limit);
        });

    [Theory]
    [MemberData(nameof(States))]
    public Task Question_returns_the_users_answer(MainState state) =>
        WithMainWindow(state, async (main, dialogs) =>
        {
            foreach (var (button, answer) in new[] { ("OkButton", true), ("CancelButton", false) })
            {
                dialogs.Clear();
                var question = new MessageDialogWindow().ShowConfirmationAsync("Title", "Delete?");
                await SettleAsync();

                var dialog = Assert.Single(dialogs);
                AssertOnScreen(dialog, state == MainState.Visible ? main : null);
                Assert.False(question.IsCompleted);

                Click(dialog, button);
                Assert.Equal(answer, await question.WaitAsync(s_limit));
            }
        });

    [Theory]
    [InlineData(MainState.Hidden, true, false)]
    [InlineData(MainState.Hidden, false, false)]
    [InlineData(MainState.Hidden, true, true)]
    [InlineData(MainState.Minimized, true, true)]
    public Task Open_question_survives_the_main_window_leaving_the_screen(
        MainState leaving, bool answer, bool answerAfterReturn) =>
        WithMainWindow(MainState.Visible, async (main, dialogs) =>
        {
            var question = new MessageDialogWindow().ShowConfirmationAsync("Title", "Delete?");
            await SettleAsync();
            var dialog = Assert.Single(dialogs);

            Leave(main!, leaving);
            await SettleAsync();
            Assert.False(question.IsCompleted);
            // A minimised window takes its dialog along and brings it back.
            AssertOnScreen(dialog, leaving == MainState.Minimized ? main : null);
            Assert.Equal(leaving == MainState.Minimized, main!.IsVisible);

            if (answerAfterReturn)
            {
                Return(main);
                await SettleAsync();
                Assert.False(question.IsCompleted);
                // Modal to the returned window again.
                Assert.True(dialog is { IsVisible: true, IsDialog: true });
                Assert.Same(main, dialog.Owner);

                Leave(main, leaving);
                Return(main);
                await SettleAsync();
                Assert.False(question.IsCompleted);
                Assert.Same(main, dialog.Owner);
            }

            Click(dialog, answer ? "OkButton" : "CancelButton");
            Assert.Equal(answer, await question.WaitAsync(s_limit));
            Assert.Equal(leaving == MainState.Minimized || answerAfterReturn, main.IsVisible);
            Assert.Single(dialogs);
        });

    [Fact]
    public Task Answered_question_does_not_come_back_with_the_main_window() =>
        WithMainWindow(MainState.Visible, async (main, dialogs) =>
        {
            var question = new MessageDialogWindow().ShowConfirmationAsync("Title", "Delete?");
            main!.Hide();
            Click(Assert.Single(dialogs), "OkButton");
            Assert.True(await question.WaitAsync(s_limit));

            Return(main);
            await SettleAsync();
            Assert.Empty(main.OwnedWindows);
            Assert.Single(dialogs);
        });

    [Fact]
    public Task Repeated_messages_do_not_stack_while_the_main_window_is_hidden() =>
        WithMainWindow(MainState.Hidden, async (main, dialogs) =>
        {
            var repeated = new[] { "disk full", "disk full", "no network", "disk full" }
                .Select(message => new MessageDialogWindow().ShowMessageAsync("Failed", message)).ToList();
            await SettleAsync();
            Assert.Equal(["disk full", "no network"], dialogs.Select(MessageOf));
            Assert.All(repeated, shown => Assert.False(shown.IsCompleted));

            Click(dialogs[0], "OkButton");
            await Task.WhenAll(repeated[0], repeated[1], repeated[3]).WaitAsync(s_limit);
            Assert.False(repeated[2].IsCompleted);

            var later = new MessageDialogWindow().ShowMessageAsync("Failed", "disk full");
            await SettleAsync();
            Assert.False(main!.IsVisible || later.IsCompleted);
            Assert.Equal(3, dialogs.Count);
        });

    [Theory]
    [InlineData(MainState.Hidden)]
    [InlineData(MainState.Minimized)]
    [InlineData(MainState.LeavingTaskbar)]
    public Task Startup_report_stays_on_screen_when_the_app_starts_in_the_tray(MainState tray) =>
        WithMainWindow(MainState.NeverShown, async (main, dialogs) =>
        {
            App.ShowMessageOnceOpened(main!, "Reset incomplete", "2 files left");
            // App registers its own one-shot handler for --minimized later.
            main!.Opened += LeaveOnce;

            main.Show();
            await SettleAsync();
            var dialog = Assert.Single(dialogs);
            AssertOnScreen(dialog, null);
            Assert.Equal(WindowStartupLocation.CenterScreen, dialog.WindowStartupLocation);

            Return(main);
            await SettleAsync();
            Assert.True(dialog.IsVisible);
            Assert.Single(dialogs);
            return;

            void LeaveOnce(object? sender, EventArgs e)
            {
                main.Opened -= LeaveOnce;
                Leave(main, tray);
            }
        });

    [Theory]
    [MemberData(nameof(NotOnScreen))]
    public Task Failures_and_palette_warnings_are_shown(MainState state) =>
        WithMainWindow(state, async (_, dialogs) =>
        {
            var failure = ui.Services.GetRequiredService<UiOperationGuard>()
                .ReportDispatcherFailureAsync(new IOException("disk full"), "Export");
            await SettleAsync();
            var dialog = Assert.Single(dialogs);
            AssertOnScreen(dialog, null);
            Assert.Contains("disk full", MessageOf(dialog));
            dialog.Close();
            await failure.WaitAsync(s_limit);

            dialogs.Clear();
            var warning = PromptPaletteService.ShowWarningAsync("TypeWhisper", "No answer");
            await SettleAsync();
            dialog = Assert.Single(dialogs);
            AssertOnScreen(dialog, null);
            dialog.Close();
            await warning.WaitAsync(s_limit);
        });

    [Theory]
    [MemberData(nameof(NotOnScreen))]
    public Task Wizard_and_live_context_open_without_an_owner(MainState state) =>
        WithMainWindow(state, async (_, _) =>
        {
            var opened = new List<Window>();
            using var subscription = Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => opened.Add(window));
            try
            {
                ui.Services.GetRequiredService<MainWindowViewModel>().OpenWizard();
                ui.Services.GetRequiredService<ProfilesSectionViewModel>().OpenLiveContextWindowCommand.Execute(null);
                await SettleAsync();

                Assert.Equal(2, opened.Count);
                Assert.All(opened, window => Assert.True(window is { IsVisible: true, Owner: null }));
            }
            finally
            {
                foreach (var window in opened)
                {
                    window.Close();
                }
            }
        });

    [Theory]
    [InlineData(MainState.Visible)]
    [InlineData(MainState.Hidden)]
    public Task Transform_selection_shows_the_real_reason_once(MainState state) =>
        WithMainWindow(state, async (_, dialogs) =>
        {
            const string reason = "No transcription model is configured.";
            var pluginManager = ui.Services.GetRequiredService<PluginManager>();
            var llmProviders = typeof(PluginManager).GetField("_llmProviders", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var originalProviders = llmProviders.GetValue(pluginManager);
            llmProviders.SetValue(pluginManager, new List<ILlmProviderRole> { new AvailableProvider() });
            var platform = new RecordingTextInsertionPlatform();
            platform.OnCopy = () => platform.SetClipboardTextAsync("selected text");
            var overlay = new OverlayCoordinator(ui.Services.GetRequiredService<ISettingsService>());
            var feedback = new List<string?>();
            overlay.PresentationChanged += (_, e) =>
            {
                if (e.State.ShowFeedback)
                {
                    feedback.Add(e.State.FeedbackText);
                }
            };
            try
            {
                using var audio = new RecordingAudioBoundary().CreateService(ui.Services.GetRequiredService<IErrorLogService>());
                var transform = ActivatorUtilities.CreateInstance<TransformSelectionService>(
                    ui.Services, new TextInsertionService(platform), audio, overlay);
                await transform.ToggleAsync().WaitAsync(s_limit);
                Assert.Empty(dialogs);

                audio.ProcessAudioBufferForTest(Enumerable.Repeat(0.2f, 16_000).ToArray());
                var stopped = transform.ToggleAsync();
                for (var i = 0; i < 100 && dialogs.Count == 0 && !stopped.IsCompleted; i++)
                {
                    await SettleAsync();
                }

                var dialog = Assert.Single(dialogs);
                Assert.Equal(reason, MessageOf(dialog));
                Assert.True(dialog is { IsVisible: true, Topmost: true });

                Click(dialog, "OkButton");
                await stopped.WaitAsync(s_limit);
                Assert.Single(dialogs);
                Assert.Equal(reason, Assert.Single(feedback));
                Assert.False(transform.IsActive);
            }
            finally
            {
                llmProviders.SetValue(pluginManager, originalProviders);
            }
        });

    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(10);

    private Task<bool> WithMainWindow(MainState state, Func<Window?, List<MessageDialogWindow>, Task> test) =>
        ui.Session.Dispatch(async () =>
        {
            var main = state == MainState.None ? null : new Window { Width = 800, Height = 600 };
            UiTestApp.SetMainWindow(main);
            var dialogs = new List<MessageDialogWindow>();
            using var subscription = Window.WindowOpenedEvent.AddClassHandler<MessageDialogWindow>((dialog, _) => dialogs.Add(dialog));
            try
            {
                if (main is not null && state != MainState.NeverShown)
                {
                    main.Show();
                    Leave(main, state);
                    // Closing the main window clears it in the lifetime.
                    UiTestApp.SetMainWindow(main);
                }

                await test(main, dialogs);
            }
            finally
            {
                foreach (var dialog in dialogs.ToList())
                {
                    dialog.Close();
                }

                main?.Close();
                UiTestApp.SetMainWindow(null);
            }

            return true;
        }, CancellationToken.None);

    private static void Leave(Window main, MainState state)
    {
        switch (state)
        {
            case MainState.Hidden:
                main.Hide();
                break;
            case MainState.Minimized:
                main.WindowState = WindowState.Minimized;
                break;
            case MainState.LeavingTaskbar:
                main.ShowInTaskbar = false;
                break;
            case MainState.Closed:
                main.Close();
                break;
        }
    }

    private static void Return(Window main)
    {
        main.ShowInTaskbar = true;
        main.WindowState = WindowState.Normal;
        main.Show();
    }

    private static void AssertOnScreen(MessageDialogWindow dialog, Window? owner)
    {
        Assert.True(dialog.IsVisible);
        Assert.Same(owner, dialog.Owner);
        if (owner is null)
        {
            Assert.True(dialog is { Topmost: true, ShowInTaskbar: true });
        }
    }

    private static string? MessageOf(MessageDialogWindow dialog) => dialog.FindControl<TextBlock>("MessageTextBlock")!.Text;

    private static void Click(MessageDialogWindow dialog, string button) =>
        dialog.FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task SettleAsync()
    {
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class AvailableProvider : ILlmProviderRole
    {
        public string PluginId => "ui.available-llm";
        public string ProviderName => "Available";
        public bool IsAvailable => true;
        public IReadOnlyList<PluginModelInfo> SupportedModels { get; } = [new("available", "Available")];

        public Task<string> ProcessAsync(string systemPrompt, string userText, string model, CancellationToken ct) =>
            Task.FromResult(userText);

        public async IAsyncEnumerable<string> ProcessStreamingAsync(
            string systemPrompt, string userText, string model, [EnumeratorCancellation] CancellationToken ct)
        {
            yield return await ProcessAsync(systemPrompt, userText, model, ct);
        }
    }
}
