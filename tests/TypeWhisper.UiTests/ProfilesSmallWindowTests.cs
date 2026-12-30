using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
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
using TypeWhisper.Linux.Views;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class ProfilesSmallWindowTests(UiSession ui)
{
    [Fact]
    public async Task InvalidSavedWebsiteRuleCanBeRemovedWithoutShowingItsCredentials()
    {
        await ui.Session.Dispatch(() =>
        {
            var main = ui.Services.GetRequiredService<MainWindowViewModel>();
            var nav = main.NavItems.Single(item => item.Content is ProfilesSectionViewModel);
            var profiles = (ProfilesSectionViewModel)nav.Content!;
            var service = ui.Services.GetRequiredService<IProfileService>();
            var profile = new Profile { Id = "bad-url", Name = "Test",
                UrlPatterns = ["https://user:private-key@example.test/" + new string('a', 500)] };
            service.AddProfile(profile);
            var window = new MainWindow(main) { Width = 800, Height = 600 };
            window.Show();
            try
            {
                main.SelectedItem = nav;
                MainWindowRenderTests.Settle();
                profiles.SelectedProfile = profile;
                MainWindowRenderTests.Settle();
                var remove = window.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Command == profiles.RemoveUrlPatternChipCommand);
                remove.BringIntoView();
                MainWindowRenderTests.Settle();
                var bounds = remove.GetTransformedBounds()!.Value;
                Assert.True(bounds.Bounds.TransformToAABB(bounds.Transform).Intersect(bounds.Clip).Width >= remove.Bounds.Width - 0.5);
                Assert.DoesNotContain("private-key", ControlAutomationPeer.CreatePeerForElement(remove).GetName());
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Text?.Contains("private-key", StringComparison.Ordinal) == true);
                Assert.False(profiles.IsGlobalFallbackProfile);
                remove.Command!.Execute(remove.CommandParameter);
                Assert.Empty(profiles.UrlPatternChips);
            }
            finally
            {
                window.Close();
                service.DeleteProfile(profile.Id);
            }
        }, CancellationToken.None);
    }

    [Theory]
    [MemberData(nameof(MainWindowRenderTests.Languages), MemberType = typeof(MainWindowRenderTests))]
    public async Task WebsiteRules_ShowInvalidInputAndCaptureOnlyTheDomain(string language)
    {
        await ui.Session.Dispatch(() =>
        {
            var originalLanguage = Loc.Instance.CurrentLanguage;
            Loc.Instance.CurrentLanguage = language;
            var main = ui.Services.GetRequiredService<MainWindowViewModel>();
            var nav = main.NavItems.Single(item => item.Content is ProfilesSectionViewModel);
            var profiles = (ProfilesSectionViewModel)nav.Content!;
            var window = new MainWindow(main) { Width = 800, Height = 600 };
            window.Show();
            try
            {
                main.SelectedItem = nav;
                profiles.AddProfileCommand.Execute(null);
                MainWindowRenderTests.Settle();
                var field = window.GetVisualDescendants().OfType<TextBox>()
                    .Single(box => AutomationProperties.GetName(box) == Loc.Instance["Profiles.UrlPatterns"]);
                field.BringIntoView();
                field.Focus();
                window.KeyTextInput("*example.test");
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                MainWindowRenderTests.Settle();

                var error = Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.IsEffectivelyVisible && text.Text == Loc.Instance["Profiles.InvalidUrlPattern"]);
                var bounds = error.GetTransformedBounds()!.Value;
                Assert.True(bounds.Bounds.TransformToAABB(bounds.Transform).Intersect(bounds.Clip).Height >= error.Bounds.Height - 0.5);
                Assert.Equal("*example.test", field.Text);
                Assert.Empty(profiles.UrlPatternChips);

                field.Text = "";
                profiles.CurrentUrl = "https://www.example.test:8443/path?token=private";
                var capture = window.GetVisualDescendants().OfType<Button>()
                    .Last(button => Label(button) == Loc.Instance["Profiles.CaptureCurrent"]);
                capture.Command!.Execute(null);
                profiles.SaveProfileCommand.Execute(null);
                MainWindowRenderTests.Settle();
                Assert.False(error.IsEffectivelyVisible);
                Assert.Equal(["www.example.test"], profiles.SelectedProfile!.UrlPatterns);
            }
            finally
            {
                window.Close();
                profiles.DeleteSelectedProfileCommand.Execute(null);
                Loc.Instance.CurrentLanguage = originalLanguage;
            }
        }, CancellationToken.None);
    }

    [Theory]
    [MemberData(nameof(MainWindowRenderTests.Languages), MemberType = typeof(MainWindowRenderTests))]
    public async Task SetupButtonsFitTheProfileEditorInASmallWindow(string language)
    {
        var overflow = await ui.Session.Dispatch(() =>
        {
            Loc.Instance.CurrentLanguage = language;
            // The Window Calls install button needs the detection banner on GNOME.
            var desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP");
            Environment.SetEnvironmentVariable("XDG_CURRENT_DESKTOP", "GNOME");
            var failures = ui.Services.GetRequiredService<IDetectionFailureTracker>();
            var viewModel = ui.Services.GetRequiredService<MainWindowViewModel>();
            var profiles = (ProfilesSectionViewModel)viewModel.NavItems.First(item => item.Content is ProfilesSectionViewModel).Content!;
            var statusMessage = profiles.BrowserAccessibilityStatusMessage;
            var canEnable = profiles.CanEnableBrowserAccessibility;
            var canRevert = profiles.CanRevertBrowserAccessibility;
            var window = new MainWindow(viewModel) { Width = 800, Height = 600 };
            window.Show();
            try
            {
                viewModel.SelectedItem = viewModel.NavItems.First(item => ReferenceEquals(item.Content, profiles));
                if (!profiles.HasSelectedProfile)
                    profiles.AddProfileCommand.Execute(null);
                for (var i = 0; i < 10; i++)
                    failures.RecordFailure("gnome-shell", "Window detection is unavailable");
                MainWindowRenderTests.Settle();
                profiles.BrowserAccessibilityStatusMessage = Loc.Instance["Profiles.BrowserStatusPartial"];
                profiles.CanEnableBrowserAccessibility = true;
                profiles.CanRevertBrowserAccessibility = true;
                MainWindowRenderTests.Settle();

                string[] keys = ["Profiles.InstallWindowCallsExtension", "Profiles.EnableBrowserUrlDetection", "Profiles.RevertBrowserUrlDetection"];
                var labels = keys.Select(key => Loc.Instance[key]).ToHashSet(StringComparer.Ordinal);
                var buttons = window.GetVisualDescendants().OfType<Button>()
                    .Where(button => button.IsEffectivelyVisible && Label(button) is { } label && labels.Contains(label))
                    .ToList();
                Assert.True(labels.Count == buttons.Count, "found: " + string.Join(" | ", buttons.Select(Label)));

                buttons[^1].BringIntoView();
                MainWindowRenderTests.Settle();
                window.CaptureRenderedFrame()?.Save(
                    Path.Join(UiEnvironment.SnapshotDir, $"Profiles-setup-{language}-800x600.png"), PngBitmapEncoderOptions.Default);

                // A button can be cut off by the scroll viewport, or its text inside the button.
                var cutOff = buttons
                    .Select(button =>
                    {
                        var viewer = button.FindAncestorOfType<ScrollViewer>()!;
                        var right = button.TranslatePoint(new Point(button.Bounds.Width, 0), viewer)!.Value.X;
                        return (Label: Label(button), Overflow: right - viewer.Viewport.Width);
                    })
                    .Where(item => item.Overflow > 0.5)
                    .Select(item => $"'{item.Label}' extends {item.Overflow:0.#}px past the viewport");
                var clipped = buttons
                    .SelectMany(button => UiInspector.Inspect(button, new HashSet<string>()))
                    .Where(finding => finding.Kind == UiInspector.ClippedText)
                    .Select(finding => $"{finding.Kind}: {finding.Detail}");
                var unnamed = buttons
                    .Where(button => ControlAutomationPeer.CreatePeerForElement(button).GetName() != Label(button))
                    .Select(button => $"'{Label(button)}' has no matching accessible name");
                return cutOff.Concat(clipped).Concat(unnamed).ToList();
            }
            finally
            {
                window.Close();
                failures.RecordSuccess();
                profiles.BrowserAccessibilityStatusMessage = statusMessage;
                profiles.CanEnableBrowserAccessibility = canEnable;
                profiles.CanRevertBrowserAccessibility = canRevert;
                Environment.SetEnvironmentVariable("XDG_CURRENT_DESKTOP", desktop);
                Loc.Instance.CurrentLanguage = "en";
            }
        }, CancellationToken.None);

        Assert.True(overflow.Count == 0, string.Join("\n", overflow));
    }

    [Theory]
    [MemberData(nameof(MainWindowRenderTests.Languages), MemberType = typeof(MainWindowRenderTests))]
    public async Task AutoEnterModeShowsTheProfileChoiceInTheEditor(string language)
    {
        var findings = await ui.Session.Dispatch(() =>
        {
            Loc.Instance.CurrentLanguage = language;
            var viewModel = ui.Services.GetRequiredService<MainWindowViewModel>();
            var profiles = (ProfilesSectionViewModel)viewModel.NavItems.First(item => item.Content is ProfilesSectionViewModel).Content!;
            var window = new MainWindow(viewModel) { Width = 800, Height = 600 };
            window.Show();
            try
            {
                viewModel.SelectedItem = viewModel.NavItems.First(item => ReferenceEquals(item.Content, profiles));
                if (!profiles.HasSelectedProfile)
                    profiles.AddProfileCommand.Execute(null);
                MainWindowRenderTests.Settle();

                var name = Loc.Instance["Profiles.AutoEnterMode"];
                var combo = Assert.Single(window.GetVisualDescendants().OfType<ComboBox>(),
                    box => AutomationProperties.GetName(box) == name);
                combo.BringIntoView();
                MainWindowRenderTests.Settle();
                window.CaptureRenderedFrame()?.Save(
                    Path.Join(UiEnvironment.SnapshotDir, $"Profiles-auto-enter-{language}-800x600.png"), PngBitmapEncoderOptions.Default);

                Assert.True(combo.IsEffectivelyVisible);
                Assert.Equal(Loc.Instance["Profiles.AutoEnterSpokenCommand"],
                    Assert.IsType<ProfileAutoEnterModeOption>(combo.SelectedItem).Label);
                return UiInspector.Inspect(combo, new HashSet<string>())
                    .Where(finding => finding.Kind == UiInspector.ClippedText)
                    .Select(finding => $"{finding.Kind}: {finding.Detail}")
                    .ToList();
            }
            finally
            {
                window.Close();
                Loc.Instance.CurrentLanguage = "en";
            }
        }, CancellationToken.None);

        Assert.True(findings.Count == 0, string.Join("\n", findings));
    }

    [Fact]
    public async Task UrlPatternsCanBeAddedOnWaylandWithoutBrowserAccessibility()
    {
        // The browser extension reports the active tab, so URL rules don't depend on browser accessibility.
        var visible = await ui.Session.Dispatch(() =>
        {
            var sessionType = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE");
            Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", "wayland");
            var viewModel = ui.Services.GetRequiredService<MainWindowViewModel>();
            var profiles = (ProfilesSectionViewModel)viewModel.NavItems.First(item => item.Content is ProfilesSectionViewModel).Content!;
            var window = new MainWindow(viewModel) { Width = 800, Height = 600 };
            window.Show();
            try
            {
                viewModel.SelectedItem = viewModel.NavItems.First(item => ReferenceEquals(item.Content, profiles));
                profiles.AddProfileCommand.Execute(null);
                MainWindowRenderTests.Settle();

                var watermark = Loc.Instance["Profiles.UrlPatternWatermark"];
                return Assert.Single(window.GetVisualDescendants().OfType<TextBox>(),
                    box => box.PlaceholderText == watermark).IsEffectivelyVisible;
            }
            finally
            {
                window.Close();
                Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", sessionType);
            }
        }, CancellationToken.None);

        Assert.True(visible);
    }

    [Fact]
    public async Task CaptureCurrentAddsTheRuleAndSaveKeepsIt()
    {
        await ui.Session.Dispatch(() =>
        {
            var viewModel = ui.Services.GetRequiredService<MainWindowViewModel>();
            var profiles = (ProfilesSectionViewModel)viewModel.NavItems.First(item => item.Content is ProfilesSectionViewModel).Content!;
            var window = new MainWindow(viewModel) { Width = 800, Height = 600 };
            window.Show();
            try
            {
                viewModel.SelectedItem = viewModel.NavItems.First(item => ReferenceEquals(item.Content, profiles));
                profiles.AddProfileCommand.Execute(null);
                MainWindowRenderTests.Settle();
                var capture = window.GetVisualDescendants().OfType<Button>()
                    .Where(button => Label(button) == Loc.Instance["Profiles.CaptureCurrent"]).ToList();
                Assert.Equal(2, capture.Count);

                // Nothing detected yet: "-" must not become a rule.
                profiles.CurrentProcessName = "-";
                profiles.CurrentUrl = "-";
                capture.ForEach(button => button.Command!.Execute(null));
                Assert.Empty(profiles.ProcessNameChips);
                Assert.Empty(profiles.UrlPatternChips);

                var captureUrl = capture.Single(button => ReferenceEquals(button.Command, profiles.AddCurrentUrlRuleCommand));
                profiles.CurrentUrl = "chrome://newtab";
                MainWindowRenderTests.Settle();
                Assert.False(captureUrl.IsEffectivelyEnabled);

                profiles.CurrentProcessName = "firefox";
                profiles.CurrentUrl = "https://github.com/typewhisper";
                MainWindowRenderTests.Settle();
                Assert.True(captureUrl.IsEffectivelyEnabled);
                profiles.ProcessNameInput = "kate";
                profiles.UrlPatternInput = "slack.com";
                capture.ForEach(button => button.Command!.Execute(null));
                Assert.Equal(["firefox"], profiles.ProcessNameChips);
                Assert.Equal(["github.com"], profiles.UrlPatternChips);

                profiles.SaveProfileCommand.Execute(null);
                Assert.Equal(["firefox", "kate"], profiles.SelectedProfile!.ProcessNames);
                Assert.Equal(["github.com", "slack.com"], profiles.SelectedProfile.UrlPatterns);
            }
            finally
            {
                window.Close();
                profiles.DeleteSelectedProfileCommand.Execute(null);
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("-", null, false)]
    [InlineData("about:blank", "about:blank", false)]
    [InlineData("https://www.example.test/page", "www.example.test", true)]
    public async Task LiveContextWindowShowsADetectedUrlEvenWhenItCannotBecomeARule(string url, string? shown, bool canAdd)
    {
        await ui.Session.Dispatch(() =>
        {
            var viewModel = ui.Services.GetRequiredService<MainWindowViewModel>();
            var profiles = (ProfilesSectionViewModel)viewModel.NavItems.First(item => item.Content is ProfilesSectionViewModel).Content!;
            var window = new ProfilesContextWindow(profiles);
            window.Show();
            try
            {
                profiles.CurrentUrl = url;
                MainWindowRenderTests.Settle();

                var texts = window.GetVisualDescendants().OfType<TextBlock>()
                    .Where(text => text.IsEffectivelyVisible).Select(text => text.Text).ToList();
                Assert.Equal(shown is null, texts.Contains(Loc.Instance["ProfilesContext.NoBrowserUrl"]));
                if (shown is not null)
                    Assert.Contains(shown, texts);
                var use = window.GetVisualDescendants().OfType<Button>()
                    .Single(button => ReferenceEquals(button.Command, profiles.AddCurrentUrlRuleCommand));
                Assert.Equal(canAdd, use.IsEffectivelyVisible);
            }
            finally
            {
                window.Close();
                profiles.CurrentUrl = "-";
            }
        }, CancellationToken.None);
    }

    private static string? Label(Button button) => button.Content switch
    {
        string text => text,
        TextBlock block => block.Text,
        _ => null,
    };
}
