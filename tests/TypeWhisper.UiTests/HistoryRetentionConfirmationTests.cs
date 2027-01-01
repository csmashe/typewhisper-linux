using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Views;
using TypeWhisper.Linux.Views.Sections;
using Xunit;

namespace TypeWhisper.UiTests;

/// <summary>History retention on the real Advanced page, with real history, recordings and retention policy.</summary>
[Collection("ui")]
public sealed class HistoryRetentionConfirmationTests(UiSession ui)
{
    private const int Day = 24 * 60;

    // 90 days keeps 8 of these, 30 days 6, 7 days 4 and 1 day 2.
    private static readonly double[] s_agesInDays = [0.1, 0.5, 2, 5, 10, 20, 45, 70, 120, 400];

    [Fact]
    public async Task ArrowKey_AsksWithTheCount_AndCancelKeepsEverything() =>
        await OnAdvancedPage(page =>
        {
            page.Press(Key.Up, PhysicalKey.ArrowUp);

            page.AssertStored(HistoryRetentionMode.Forever, entries: 10);
            Assert.Contains("older than 90 days", page.DialogMessage(), StringComparison.Ordinal);
            Assert.Contains("deleted now: 2.", page.DialogMessage(), StringComparison.Ordinal);
            page.Answer("CancelButton");

            page.AssertStored(HistoryRetentionMode.Forever, entries: 10);
            Assert.Equal("Forever", page.Combo.SelectedItem?.ToString());
        });

    [Fact]
    public async Task ChoosingFromTheList_AsksWithTheCount_AndConfirmDeletes() =>
        await OnAdvancedPage(page =>
        {
            page.PickFromList(stepsUp: 3);

            page.AssertStored(HistoryRetentionMode.Forever, entries: 10);
            Assert.Contains("older than 7 days", page.DialogMessage(), StringComparison.Ordinal);
            Assert.Contains("deleted now: 6.", page.DialogMessage(), StringComparison.Ordinal);
            page.Answer("OkButton");

            page.AssertStored(HistoryRetentionMode.Duration, entries: 4);
            Assert.Equal(7 * Day, page.Settings.Current.HistoryRetentionMinutes);
            Assert.Equal("7 days", page.Combo.SelectedItem?.ToString());
        });

    [Fact]
    public async Task UntilAppCloses_AsksWhenPicked_AndDeletesOnlyAtClose() =>
        await OnAdvancedPage(page =>
        {
            page.Press(Key.Down, PhysicalKey.ArrowDown);

            page.AssertStored(HistoryRetentionMode.Forever, entries: 10);
            Assert.Contains("saved now: 10.", page.DialogMessage(), StringComparison.Ordinal);
            Assert.Contains("Every time TypeWhisper closes", page.DialogMessage(), StringComparison.Ordinal);
            page.Answer("OkButton");
            page.AssertStored(HistoryRetentionMode.UntilAppCloses, entries: 10);

            page.Retention.HandleShutdown();
            page.AssertStored(HistoryRetentionMode.UntilAppCloses, entries: 0);
        });

    [Fact]
    public async Task SettingChangedSinceTheQuestion_IsKept() =>
        await OnAdvancedPage(page =>
        {
            page.PickFromList(stepsUp: 3);
            page.Window.Hide();
            page.Settings.Update(current => current with
            {
                HistoryRetentionMode = HistoryRetentionMode.Duration,
                HistoryRetentionMinutes = 3650 * Day,
            });

            page.Answer("OkButton");

            page.AssertStored(HistoryRetentionMode.Duration, entries: 10);
            Assert.Equal(3650 * Day, page.Settings.Current.HistoryRetentionMinutes);
        });

    [Fact]
    public async Task GoingBackToTheStoredChoice_CancelsTheQuestion() =>
        await OnAdvancedPage(page =>
        {
            var stored = page.Combo.SelectedItem;
            page.PickFromList(stepsUp: 3);
            page.Combo.SelectedItem = stored;

            page.Answer("OkButton");

            page.AssertStored(HistoryRetentionMode.Forever, entries: 10);
        });

    [Fact]
    public async Task ShorterTimeThatDeletesNothing_IsSavedWithoutAsking() =>
        await OnAdvancedPage(page =>
        {
            page.PickFromList(stepsUp: 3);

            Assert.Empty(page.Dialogs);
            page.AssertStored(HistoryRetentionMode.Duration, entries: 4);
            Assert.Equal(7 * Day, page.Settings.Current.HistoryRetentionMinutes);
        }, s_agesInDays[..4]);

    [Fact]
    public async Task SettingChangedElsewhere_AppliesWithoutAsking() =>
        await OnAdvancedPage(page =>
        {
            page.Settings.Update(current => current with
            {
                HistoryRetentionMode = HistoryRetentionMode.Duration,
                HistoryRetentionMinutes = Day,
            });
            MainWindowRenderTests.Settle();

            Assert.Empty(page.Dialogs);
            page.AssertStored(HistoryRetentionMode.Duration, entries: 2);
            Assert.Equal("1 day", page.Combo.SelectedItem?.ToString());
        });

    private async Task OnAdvancedPage(Action<Page> test, double[]? agesInDays = null) =>
        await ui.Session.Dispatch(() =>
        {
            Loc.Instance.CurrentLanguage = "en";
            var settings = ui.Services.GetRequiredService<ISettingsService>();
            var history = ui.Services.GetRequiredService<IHistoryService>();
            var retention = ui.Services.GetRequiredService<HistoryRetentionCoordinator>();
            var original = settings.Current;
            settings.Update(current => current with { HistoryRetentionMode = HistoryRetentionMode.Forever });
            history.ClearAll();
            foreach (var age in agesInDays ?? s_agesInDays)
                AddEntry(history, age);
            retention.Initialize();

            var section = new AdvancedSection { DataContext = ui.Services.GetRequiredService<AdvancedSectionViewModel>() };
            var window = new Window { Width = 1000, Height = 780, Content = section };
            var opened = new List<MessageDialogWindow>();
            using var subscription = Window.WindowOpenedEvent.AddClassHandler<MessageDialogWindow>((dialog, _) => opened.Add(dialog));
            // The dialog is modal to the main window, as in the app.
            var lifetime = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
            lifetime.MainWindow = window;
            window.Show();
            try
            {
                MainWindowRenderTests.Settle();
                var combo = window.GetVisualDescendants().OfType<ComboBox>()
                    .Single(c => AutomationProperties.GetName(c) == "History retention");
                combo.BringIntoView();
                combo.Focus();
                MainWindowRenderTests.Settle();
                test(new Page(window, combo, settings, history, retention, opened));
            }
            finally
            {
                foreach (var dialog in opened)
                    dialog.Close();
                window.Close();
                lifetime.MainWindow = null;
                retention.Dispose();
                history.ClearAll();
                settings.Update(_ => original);
                MainWindowRenderTests.Settle();
            }
        }, CancellationToken.None);

    private static void AddEntry(IHistoryService history, double ageInDays)
    {
        var id = Guid.NewGuid().ToString("N");
        var created = DateTime.UtcNow.AddDays(-ageInDays);
        File.WriteAllText(Path.Join(TypeWhisperEnvironment.AudioPath, $"retention-{id}.wav"), "");
        history.AddRecord(new TranscriptionRecord
        {
            Id = id,
            Timestamp = created,
            CreatedAt = created,
            RawText = "synthetic",
            FinalText = "synthetic",
            AudioFileName = $"retention-{id}.wav",
        });
    }

    private sealed record Page(
        Window Window,
        ComboBox Combo,
        ISettingsService Settings,
        IHistoryService History,
        HistoryRetentionCoordinator Retention,
        List<MessageDialogWindow> Dialogs)
    {
        public void Press(Key key, PhysicalKey physical)
        {
            Window.KeyPress(key, RawInputModifiers.None, physical, null);
            MainWindowRenderTests.Settle();
        }

        public void PickFromList(int stepsUp)
        {
            Combo.IsDropDownOpen = true;
            MainWindowRenderTests.Settle();
            for (var i = 0; i < stepsUp; i++)
                Press(Key.Up, PhysicalKey.ArrowUp);
            Press(Key.Enter, PhysicalKey.Enter);
        }

        public string DialogMessage() =>
            Assert.Single(Dialogs).FindControl<TextBlock>("MessageTextBlock")!.Text!;

        public void Answer(string button)
        {
            Assert.Single(Dialogs).FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            MainWindowRenderTests.Settle();
        }

        public void AssertStored(HistoryRetentionMode mode, int entries)
        {
            var recordings = Directory.GetFiles(TypeWhisperEnvironment.AudioPath, "retention-*.wav").Length;
            Assert.Equal(
                $"{mode}, {entries} entries, {entries} recordings",
                $"{Settings.Current.HistoryRetentionMode}, {History.Records.Count} entries, {recordings} recordings");
        }
    }
}
