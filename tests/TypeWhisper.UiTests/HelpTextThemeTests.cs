using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Linux.Services.AppImport;
using TypeWhisper.Linux.ViewModels;
using TypeWhisper.Linux.Views;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class HelpTextThemeTests(UiSession ui)
{
    [Fact]
    public async Task ImportOutcomesUseTheCurrentThemeInsideListItems()
    {
        await ui.Session.Dispatch(() =>
        {
            using var review = new AppImportViewModel(
                ui.Services.GetRequiredService<IDictionaryService>(), AppImportSource.Handy(), "example.json");
            review.Lines = [new AppImportLineItem("TypeWhisper", "Already present")];
            var window = new AppImportWindow { DataContext = review };
            window.Show();
            try
            {
                foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
                {
                    window.RequestedThemeVariant = theme;
                    MainWindowRenderTests.Settle();
                    var label = window.GetVisualDescendants().OfType<TextBlock>()
                        .Single(block => block.Text == "Already present");
                    Assert.True(window.TryFindResource("TwTextMutedBrush", theme, out var muted));
                    Assert.Same(muted, label.Foreground);
                }
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }
}
