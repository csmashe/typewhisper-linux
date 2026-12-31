using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Views;
using TypeWhisper.Linux.Views.Sections;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class DialogLocalizationTests(UiSession ui)
{
    private static readonly string[] s_languages = ["de", "es", "ja", "ru", "zh", "en"];

    [Theory]
    [InlineData("OnClearAll", "History.ClearAllTitle", "History.ClearAllMessage", "History.ClearAll")]
    [InlineData("OnDeleteRecord", "History.DeleteEntryTitle", "History.DeleteEntryMessage", "Common.Delete")]
    [InlineData("OnDeleteProfile", "Profiles.DeleteTitle", "Profiles.DeleteMessage", "Common.Delete")]
    public async Task Confirmations_UseLocalizedTextAndButtons(
        string handler, string title, string message, string confirm)
    {
        await ui.Session.Dispatch(() =>
        {
            var language = Loc.Instance.CurrentLanguage;
            // ProfilesSection resolves its operation guard through the application service provider.
            var services = typeof(Program).GetProperty(nameof(Program.Services))!;
            var previous = Program.Services;
            var profiles = ui.Services.GetRequiredService<ProfilesSectionViewModel>();
            var opened = new List<MessageDialogWindow>();
            using var subscription = Window.WindowOpenedEvent.AddClassHandler<MessageDialogWindow>(
                (dialog, _) => opened.Add(dialog));
            try
            {
                services.SetValue(null, ui.Services);
                profiles.SelectedProfile = new Profile { Id = "fixture", Name = "sample" };
                var history = ui.Services.GetRequiredService<HistorySectionViewModel>();
                var record = new TranscriptionRecord
                {
                    Id = "fixture", Timestamp = DateTime.UtcNow, RawText = "sample", FinalText = "sample",
                };
                var button = new Button { Tag = new HistoryRecordRow(record, history) };
                Control section = handler == "OnDeleteProfile"
                    ? new ProfilesSection { DataContext = profiles }
                    : new HistorySection { DataContext = history };
                var method = section.GetType().GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)!;
                foreach (var code in s_languages)
                {
                    Loc.Instance.CurrentLanguage = code;
                    method.Invoke(section, [button, new RoutedEventArgs()]);
                    Dispatcher.UIThread.RunJobs();
                    var dialog = Assert.Single(opened);
                    Assert.NotEqual(title, dialog.Title);
                    Assert.Equal(Loc.Instance[title], dialog.Title);
                    Assert.Equal(Loc.Instance.GetString(message, "sample"), dialog.FindControl<TextBlock>("MessageTextBlock")!.Text);
                    Assert.Equal(Loc.Instance[confirm], dialog.FindControl<Button>("OkButton")!.Content);
                    Assert.Equal(Loc.Instance["Common.Cancel"], dialog.FindControl<Button>("CancelButton")!.Content);
                    dialog.Close();
                    opened.Clear();
                }
            }
            finally
            {
                foreach (var dialog in opened)
                    dialog.Close();
                services.SetValue(null, previous);
                profiles.SelectedProfile = null;
                Loc.Instance.CurrentLanguage = language;
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RunningPalette_InterpolatesActionAndEscapeHint()
    {
        await ui.Session.Dispatch(() =>
        {
            var language = Loc.Instance.CurrentLanguage;
            var palette = new PromptPaletteWindow();
            try
            {
                Loc.Instance.CurrentLanguage = "de";
                typeof(PromptPaletteWindow).GetMethod("BeginRunning", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(palette, ["Probe {0}"]);
                var text = palette.FindControl<TextBlock>("StatusText")!.Text;
                Assert.Contains("Probe {0}", text);
                Assert.Contains("Esc", text);
                Assert.Contains("abbrechen", text);
            }
            finally
            {
                palette.Close();
                Loc.Instance.CurrentLanguage = language;
            }
        }, CancellationToken.None);
    }
}
