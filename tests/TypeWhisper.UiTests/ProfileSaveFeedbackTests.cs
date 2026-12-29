using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels;
using TypeWhisper.Linux.ViewModels.Sections;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class ProfileSaveFeedbackTests(UiSession ui)
{
    [Theory]
    [InlineData("en", 1200, 780)]
    [InlineData("en", 800, 600)]
    [InlineData("de", 800, 600)]
    [InlineData("es", 800, 600)]
    [InlineData("ru", 800, 600)]
    [InlineData("ja", 800, 600)]
    [InlineData("zh", 800, 600)]
    public async Task RefusalsAreVisibleBesideSaveWithTheHotkeyScrolledAway(string language, int width, int height)
    {
        await ui.Session.Dispatch(() =>
        {
            var previousLanguage = Loc.Instance.CurrentLanguage;
            Loc.Instance.CurrentLanguage = language;
            var service = ui.Services.GetRequiredService<IProfileService>();
            var other = new Profile { Id = "save-other", Name = "Other", HotkeyData = "Alt+F8" };
            var original = new Profile { Id = "save-draft", Name = "Original" };
            service.AddProfile(other);
            service.AddProfile(original);
            var main = ui.Services.GetRequiredService<MainWindowViewModel>();
            var nav = main.NavItems.Single(item => item.Content is ProfilesSectionViewModel);
            var editor = (ProfilesSectionViewModel)nav.Content!;
            var window = new MainWindow(main) { Width = width, Height = height };
            window.Show();
            try
            {
                main.SelectedItem = nav;
                MainWindowRenderTests.Settle();
                editor.SelectedProfile = editor.Profiles.Single(profile => profile.Id == original.Id);
                MainWindowRenderTests.Settle();
                var fields = window.GetVisualDescendants().OfType<TextBox>().ToList();
                var hotkey = fields.Single(box => AutomationProperties.GetName(box) == Loc.Instance["Profiles.ProfileHotkey"]);
                var name = fields.Single(box => AutomationProperties.GetName(box) == Loc.Instance["Profiles.Name"]);
                var save = window.GetVisualDescendants().OfType<Button>().Single(button => button.Command == editor.SaveProfileCommand);
                name.BringIntoView();
                MainWindowRenderTests.Settle();
                Assert.True(hotkey.TranslatePoint(default, window)!.Value.Y > window.ClientSize.Height);

                name.Text = " ";
                CheckRefusal("Profiles.NameRequired");
                name.Text = "Draft";
                hotkey.Text = "Alt+F8";
                CheckRefusal("Profiles.HotkeyCollision");
                hotkey.Text = "Ctrl+Alt+F2";
                CheckRefusal("Shortcuts.HotkeyReservedBySystem");
                hotkey.Text = "Ctrl+BadKey";
                CheckRefusal("Profiles.HotkeyMalformed");
                hotkey.Text = "Meta+F9";
                editor.EditHotkeyBehavior = ProfileHotkeyBehavior.ProcessSelectedText;
                CheckRefusal("Profiles.HotkeyPromptActionRequired");

                hotkey.Text = "";
                ClickSave();
                Assert.Equal("Draft", service.Profiles.Single(profile => profile.Id == original.Id).Name);
                Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                    block => block.IsEffectivelyVisible && block.Text == Loc.Instance["Profiles.SaveHint"]);

                void ClickSave()
                {
                    MainWindowRenderTests.Settle();
                    var point = save.TranslatePoint(new Point(save.Bounds.Width / 2, save.Bounds.Height / 2), window)!.Value;
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                    MainWindowRenderTests.Settle();
                }

                void CheckRefusal(string key)
                {
                    ClickSave();
                    Assert.Equal(original.Name, service.Profiles.Single(profile => profile.Id == original.Id).Name);
                    Assert.NotEqual(key, Loc.Instance[key]);
                    var reason = Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(), block =>
                        block.IsEffectivelyVisible && block.Text == Loc.Instance[key] && block.FindAncestorOfType<ScrollViewer>() is null);
                    Assert.DoesNotContain(reason.TextLayout.TextLines, line => line.HasCollapsed);
                    if (key is "Profiles.NameRequired" or "Profiles.HotkeyCollision")
                        window.CaptureRenderedFrame()?.Save(Path.Join(UiEnvironment.SnapshotDir,
                            $"{key}-{language}-{width}.png"), PngBitmapEncoderOptions.Default);
                    Assert.Equal(reason.Text, AutomationProperties.GetHelpText(save));
                    AssertVisible(reason);
                    AssertVisible(save);
                }
            }
            finally
            {
                window.Close();
                service.DeleteProfile(original.Id);
                service.DeleteProfile(other.Id);
                Loc.Instance.CurrentLanguage = previousLanguage;
            }
        }, CancellationToken.None);
    }

    private static void AssertVisible(Control control)
    {
        var bounds = control.GetTransformedBounds()!.Value;
        var expected = bounds.Bounds.TransformToAABB(bounds.Transform);
        var shown = expected.Intersect(bounds.Clip);
        var location = $"{control.GetType().Name} expected={expected}, visible={shown}, bounds={control.Bounds}";
        Assert.True(shown.Width > 0 && shown.Width >= expected.Width - 0.5, location);
        Assert.True(shown.Height > 0 && shown.Height >= expected.Height - 0.5, location);
    }
}
