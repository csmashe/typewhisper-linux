using Avalonia;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Hotkey.DeSetup;
using TypeWhisper.Linux.ViewModels;
using TypeWhisper.Linux.Views;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class LiveTextWindowTests(UiSession ui)
{
    private static readonly int[] s_previewWidths = [500, 600];

    [Fact]
    public async Task IdleWindowStaysTinyAndRestoresSavedBoundsOnEveryPreview()
    {
        await ui.Session.Dispatch(() =>
        {
            var settings = new SettingsService(Path.Join(UiEnvironment.Root, "live-text.json"));
            var preview = new LiveTextPreviewService();
            var overlay = new DictationOverlayViewModel(settings, static action => action());
            var viewModel = new LiveTextWindowViewModel(overlay, settings, preview, static action => action());
            var window = new LiveTextWindow(viewModel, settings);
            try
            {
                window.Initialize();
                MainWindowRenderTests.Settle();
                if (DesktopDetector.UsesNotificationRecordingIndicator())
                {
                    Assert.False(window.IsVisible);
                    return;
                }

                AssertParked(window);
                foreach (var width in s_previewWidths)
                {
                    var saved = settings.Update(current => current with
                    {
                        LiveTextFloating = true,
                        LiveTextWindowLeft = 40,
                        LiveTextWindowTop = 60,
                        LiveTextWindowWidth = width,
                        LiveTextWindowHeight = 300,
                    });
                    MainWindowRenderTests.Settle();
                    AssertParked(window);

                    preview.Start();
                    MainWindowRenderTests.Settle();
                    Assert.Equal(new PixelPoint(40, 60), window.Position);
                    Assert.Equal(new Size(width, 300), window.ClientSize);
                    Assert.Equal(AppSettings.MinLiveTextWindowWidth, window.MinWidth);
                    Assert.Equal(AppSettings.MinLiveTextWindowHeight, window.MinHeight);
                    Assert.True(window.CanResize);
                    Assert.Equal(1, window.Opacity);
                    Assert.True(window.IsHitTestVisible);
                    Assert.False(window.ShowActivated);

                    preview.Stop();
                    MainWindowRenderTests.Settle();
                    AssertParked(window);
                    Assert.Equal(saved, settings.Current);
                }
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    private static void AssertParked(LiveTextWindow window)
    {
        Assert.True(window.IsVisible);
        Assert.False(window.IsHitTestVisible);
        Assert.Equal(0, window.Opacity);
        Assert.Equal(new Size(1, 1), window.ClientSize);
    }
}
