using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using TypeWhisper.Linux;
using TypeWhisper.Linux.Services.Localization;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class UnreadableFileMessageTests(UiSession ui)
{
    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ja")]
    [InlineData("ru")]
    [InlineData("zh")]
    public async Task Message_names_the_file_in_the_interface_language_and_closes(string language)
    {
        const string path = "/home/someone-with-a-long-name/.local/share/TypeWhisper/Data/prompt-actions.json";
        await ui.Session.Dispatch(() =>
        {
            var oldLanguage = Loc.Instance.CurrentLanguage;
            var oldSystemLanguage = Loc.SystemLanguage;
            var dialog = App.ShowUnreadableFile(path, language);
            try
            {
                MainWindowRenderTests.Settle();
                dialog.CaptureRenderedFrame()?.Save(
                    Path.Join(UiEnvironment.SnapshotDir, $"Unreadable-file-{language}.png"), PngBitmapEncoderOptions.Default);

                Assert.True(dialog.IsVisible);
                Assert.Equal(Loc.Instance["Startup.FileUnreadableTitle"], dialog.Title);
                Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), block => block.Text?.Contains(path) == true);
                Assert.DoesNotContain(UiInspector.Inspect(dialog, new HashSet<string>()), finding => finding.Kind == UiInspector.ClippedText);

                dialog.FindControl<Button>("OkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                MainWindowRenderTests.Settle();
                Assert.False(dialog.IsVisible);
            }
            finally
            {
                dialog.Close();
                Loc.Instance.CurrentLanguage = oldLanguage;
                Loc.SystemLanguage = oldSystemLanguage;
            }
        }, CancellationToken.None);
    }
}
