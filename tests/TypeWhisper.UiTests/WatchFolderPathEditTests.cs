using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Linux;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels;
using TypeWhisper.Linux.ViewModels.Sections;
using Xunit;

namespace TypeWhisper.UiTests;

/// <summary>
///     A half-typed watch folder path can name a real folder, whose recordings would be transcribed
///     and deleted, so a path only takes effect once the edit is finished.
/// </summary>
[Collection("ui")]
public sealed class WatchFolderPathEditTests(UiSession ui)
{
    private const string WatchBox = "FileTranscription.FolderToWatch";
    private const string OutputBox = "FileTranscription.OutputFolderOptional";

    [Theory]
    [InlineData(WatchBox, "enter")]
    [InlineData(WatchBox, "tab")]
    [InlineData(WatchBox, "option")]
    [InlineData(WatchBox, "section")]
    [InlineData(OutputBox, "enter")]
    [InlineData(OutputBox, "tab")]
    public Task TypedPathAppliesOnlyWhenFinished(string boxName, string finish) =>
        Run(page =>
        {
            var typed = page.Rename(boxName, "Team", () =>
            {
                Assert.Equal(page.Inbox, page.Service.WatchPath);
                Assert.Equal([page.Inbox], Directory.GetDirectories(page.Parent));
            });

            switch (finish)
            {
                case "enter":
                    page.Press(PhysicalKey.Enter);
                    break;
                case "tab":
                    page.Press(PhysicalKey.Tab);
                    break;
                case "option":
                    page.Click(page.Find<CheckBox>("FileTranscription.DeleteSourceAfter"));
                    break;
                default:
                    page.Click(page.Named<Button>("Nav.Recorder"));
                    break;
            }

            var saved = page.Settings.Current;
            Assert.Equal(typed, boxName == WatchBox ? saved.WatchFolderPath : saved.WatchFolderOutputPath);
            Assert.Equal(boxName == WatchBox ? typed : page.Inbox, page.Service.WatchPath);
            Assert.Equal(new[] { page.Inbox, typed }.Order(), Directory.GetDirectories(page.Parent).Order());
        });

    [Fact]
    public Task LookingAtAnotherWindowKeepsTheEditOpen() =>
        Run(page =>
        {
            var halfTyped = page.Rename(WatchBox, "");

            var other = new Window { Content = new TextBox() };
            other.Show();
            other.Activate();
            ((TextBox)other.Content).Focus();
            MainWindowRenderTests.Settle();
            Assert.False(page.Named<TextBox>(WatchBox).IsFocused);
            other.Close();
            page.Window.Activate();
            MainWindowRenderTests.Settle();

            Assert.Equal(page.Inbox, page.Service.WatchPath);
            Assert.Equal(page.Inbox, page.Settings.Current.WatchFolderPath);
            Assert.Equal(halfTyped, page.Named<TextBox>(WatchBox).Text);
        });

    [Fact]
    public Task PageOpenedFromTheTrayKeepsTheEditOpen() =>
        Run(page =>
        {
            var halfTyped = page.Rename(WatchBox, "");

            page.Main.Navigate<GeneralSectionViewModel>();
            MainWindowRenderTests.Settle();
            Assert.Equal(page.Inbox, page.Service.WatchPath);

            page.Main.Navigate<FileTranscriptionSectionViewModel>();
            MainWindowRenderTests.Settle();
            page.Click(page.Find<Button>("Common.Clear"));
            Assert.Equal(page.Inbox, page.Service.WatchPath);
            Assert.Equal(halfTyped, page.Named<TextBox>(WatchBox).Text);
        });

    [Fact]
    public Task StopLeavesTheTypedPathForTheNextStart() =>
        Run(page =>
        {
            var halfTyped = page.Rename(WatchBox, "");
            var stop = page.Find<Button>("FileTranscription.Stop");

            page.MouseDown(stop);
            Assert.Equal(page.Inbox, page.Service.WatchPath);
            page.MouseUp(stop);

            Assert.False(page.Service.IsRunning);
            Assert.Equal(page.Inbox, page.Settings.Current.WatchFolderPath);

            page.Click(page.Find<Button>("FileTranscription.Start"));
            Assert.Equal(halfTyped, page.Service.WatchPath);
        });

    [Fact]
    public Task ChooseDoesNotApplyTheHalfTypedPath() =>
        Run(page =>
        {
            page.Rename(WatchBox, "");

            page.MouseDown(page.Find<Button>("FileTranscription.Choose"));

            Assert.Equal(page.Inbox, page.Service.WatchPath);
            Assert.Equal(page.Inbox, page.Settings.Current.WatchFolderPath);
        });

    [Fact]
    public Task ClearDropsTheHalfTypedOutputFolder() =>
        Run(page =>
        {
            var typed = page.Rename(OutputBox, "Tea");

            page.Click(page.Find<Button>("Common.Clear"));

            Assert.True(string.IsNullOrEmpty(page.Named<TextBox>(OutputBox).Text));
            Assert.Null(page.Settings.Current.WatchFolderOutputPath);
            Assert.False(Directory.Exists(typed));
        });

    private async Task Run(Action<EditingPage> test) =>
        await ui.Session.Dispatch(() =>
        {
            Loc.Instance.CurrentLanguage = "en";
            var viewModel = ui.Services.GetRequiredService<FileTranscriptionSectionViewModel>();
            var parent = Path.Join(UiEnvironment.Root, $"rec-{Guid.NewGuid():N}");
            var page = new EditingPage(
                parent,
                Directory.CreateDirectory(Path.Join(parent, "Inbox")).FullName,
                new MainWindow(ui.Services.GetRequiredService<MainWindowViewModel>()) { Width = 1200, Height = 1400 },
                ui.Services.GetRequiredService<WatchFolderService>(),
                ui.Services.GetRequiredService<ISettingsService>());
            var original = page.Settings.Current;
            page.Window.Show();
            try
            {
                page.Main.Navigate<FileTranscriptionSectionViewModel>();
                viewModel.SetWatchFolderPath(page.Inbox);
                viewModel.SetWatchFolderOutputPath(page.Inbox);
                viewModel.StartWatchFolderCommand.Execute(null);
                MainWindowRenderTests.Settle();
                Assert.Equal(page.Inbox, page.Service.WatchPath);
                test(page);
            }
            finally
            {
                viewModel.StopWatchFolderCommand.Execute(null);
                page.Settings.Save(original);
                page.Main.SelectedItem = page.Main.NavItems.First(item => item.Content is not null);
                MainWindowRenderTests.Settle();
                page.Window.Close();
                Directory.Delete(parent, true);
            }
        }, CancellationToken.None);

    private sealed record EditingPage(
        string Parent,
        string Inbox,
        MainWindow Window,
        WatchFolderService Service,
        ISettingsService Settings
    )
    {
        public MainWindowViewModel Main => (MainWindowViewModel)Window.DataContext!;

        public T Named<T>(string key) where T : Control =>
            Window.GetVisualDescendants().OfType<T>().First(c => AutomationProperties.GetName(c) == Loc.Instance[key]);

        public T Find<T>(string key) where T : ContentControl =>
            Window.GetVisualDescendants().OfType<T>().First(c => c.Content as string == Loc.Instance[key]);

        /// <summary>
        ///     Replaces the folder name at the end of the path one key at a time, so an edit that applies
        ///     too early stays inside the test's own folder. Returns the path in the box.
        /// </summary>
        public string Rename(string boxName, string name, Action? afterEachKey = null)
        {
            var box = Named<TextBox>(boxName);
            Click(box);
            Press(PhysicalKey.End);
            foreach (var _ in Path.GetFileName(box.Text!))
            {
                Press(PhysicalKey.Backspace);
                afterEachKey?.Invoke();
            }

            foreach (var c in name)
            {
                Window.KeyTextInput(c.ToString());
                MainWindowRenderTests.Settle();
                afterEachKey?.Invoke();
            }

            return box.Text!;
        }

        public void Press(PhysicalKey key)
        {
            Window.KeyPressQwerty(key, RawInputModifiers.None);
            Window.KeyReleaseQwerty(key, RawInputModifiers.None);
            MainWindowRenderTests.Settle();
        }

        public void Click(Control control)
        {
            MouseDown(control);
            MouseUp(control);
        }

        public void MouseDown(Control control)
        {
            control.BringIntoView();
            MainWindowRenderTests.Settle();
            Window.MouseDown(Center(control), MouseButton.Left);
            MainWindowRenderTests.Settle();
        }

        public void MouseUp(Control control)
        {
            Window.MouseUp(Center(control), MouseButton.Left);
            MainWindowRenderTests.Settle();
        }

        private Point Center(Control control) =>
            control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;
    }
}
