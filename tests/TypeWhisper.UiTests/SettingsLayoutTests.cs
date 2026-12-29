using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels;
using TypeWhisper.Linux.ViewModels.Sections;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class SettingsLayoutTests(UiSession ui)
{
    [Theory]
    [InlineData("de", 780)]
    [InlineData("ru", 780)]
    [InlineData("en", 800)]
    [InlineData("de", 800)]
    [InlineData("es", 800)]
    [InlineData("ja", 800)]
    [InlineData("zh", 800)]
    [InlineData("ru", 800)]
    [InlineData("en", 960)]
    [InlineData("de", 960)]
    [InlineData("de", 1060)]
    [InlineData("en", 1200)]
    public async Task SettingsFitWithOptionalControlsVisible(string language, int width)
    {
        var issues = await ui.Session.Dispatch(() => Render(language, width), CancellationToken.None);
        Assert.True(issues.Count == 0, string.Join("\n", issues));
    }

    private List<string> Render(string language, int width)
    {
        var originalLanguage = Loc.Instance.CurrentLanguage;
        Loc.Instance.CurrentLanguage = language;
        var main = ui.Services.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow(main) { Width = width, Height = 600 };
        var issues = new List<string>();
        window.Show();
        try
        {
            Assert.Equal(width, window.ClientSize.Width);
            var dictionary = Open<DictionarySectionViewModel>();
            var oldPriority = dictionary.NewPriority;
            try
            {
                dictionary.NewPriority = 250;
                var priority = Named<NumericUpDown>("Dictionary.PriorityPlaceholder");
                Capture(priority, "priority");
                var text = priority.GetVisualDescendants().OfType<TextBox>().Single();
                var viewport = text.GetVisualDescendants().OfType<ScrollViewer>().Single().Viewport.Width;
                if (text.Text != "250" || viewport < 30)
                    issues.Add($"Priority shows '{text.Text}' in {viewport}px");
                CheckPlaceholder(Named<TextBox>("History.Original"));
                CheckPlaceholder(Named<TextBox>("Dictionary.ReplacementPlaceholder"));
                var add = window.GetVisualDescendants().OfType<Button>().Single(b => b.Command == dictionary.AddEntryCommand);
                Capture(add, "dictionary");
                CheckInView(add);
                if (InWindow(add).Right > InWindow(priority).Right + 1)
                    issues.Add("Dictionary Add extends past the right edge of the fields");
            }
            finally
            {
                dictionary.NewPriority = oldPriority;
            }

            var profiles = Open<ProfilesSectionViewModel>();
            var oldProfile = profiles.SelectedProfile;
            var profile = new Profile { Id = "layout", Name = "Layout", ProcessNames = ["editor"], UrlPatterns = ["example.test"] };
            try
            {
                profiles.Profiles.Insert(0, profile);
                profiles.SelectedProfile = profile;
                MainWindowRenderTests.Settle();
                var item = window.GetVisualDescendants().OfType<ListBoxItem>().Single(row => ReferenceEquals(row.DataContext, profile));
                Capture(item, "rules");
                var rules = item.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Classes.Contains("card-subtitle"));
                if (rules.TextLayout.TextLines.Any(line => line.HasCollapsed))
                    issues.Add("Profile rule counts are shortened");
                if (item.Presenter?.Background is ISolidColorBrush { Color.A: > 0 })
                    issues.Add("Selection background extends outside the profile tile");
            }
            finally
            {
                profiles.SelectedProfile = oldProfile;
                profiles.Profiles.Remove(profile);
            }

            var dictation = Open<DictationSectionViewModel>();
            var download = window.GetVisualDescendants().OfType<Button>().Single(b => b.Command == dictation.DownloadCudaRuntimeCommand);
            // Exercise the real template without a CUDA driver or a download.
            download.IsVisible = true;
            Capture(download, "acceleration");
            var label = window.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Text == Loc.Instance["Dictation.LocalModelAcceleration"]);
            CheckText(label);
            CheckWidth(download, 100);
            var acceleration = Named<ComboBox>("Dictation.LocalModelAcceleration");
            CheckWidth(acceleration, 130);
            CheckWidth(Named<ComboBox>("Dictation.DefaultModel"), 150);
            if (InWindow(acceleration).Intersects(InWindow(download)) || InWindow(acceleration).Intersects(InWindow(label)))
                issues.Add("Acceleration controls overlap");

            var advanced = Open<AdvancedSectionViewModel>();
            var oldLog = advanced.DiagnosticLogEnabled;
            try
            {
                advanced.DiagnosticLogEnabled = true;
                MainWindowRenderTests.Settle();
                var retention = window.GetVisualDescendants().OfType<ComboBox>()
                    .Single(box => ReferenceEquals(box.ItemsSource, advanced.DiagnosticLogRetentionOptions));
                Capture(retention, "log");
                if (ControlAutomationPeer.CreatePeerForElement(retention).GetName() != Loc.Instance["Advanced.DiagnosticLogRetention"])
                    issues.Add("Diagnostic log retention has no accessible name");
                var note = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == advanced.SpokenFeedbackHint);
                Capture(note, "spoken");
                CheckText(note);
            }
            finally
            {
                advanced.DiagnosticLogEnabled = oldLog;
            }

            var snippets = Open<SnippetsSectionViewModel>();
            snippets.BeginCreateCommand.Execute(null);
            try
            {
                var trigger = Named<ComboBox>("Snippets.TriggerModeLabel");
                Capture(trigger, "snippets");
                CheckWidth(trigger, 120);
                CheckWidth(Named<TextBox>("Snippets.TriggerPlaceholder"), 120);
                CheckWidth(Named<TextBox>("Snippets.ReplacementPlaceholder"), 150);
                CheckWidth(Named<TextBox>("Snippets.TagsPlaceholder"), 120);
                CheckWidth(Named<TextBox>("Snippets.ProfileIdsPlaceholder"), 120);
                snippets.NewReplacement = "Preview text";
                var save = window.GetVisualDescendants().OfType<Button>().Single(b => b.Command == snippets.SaveSnippetCommand);
                Capture(save, "save");
                CheckWidth(save, 100);
                CheckInView(save);
                var preview = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == snippets.PreviewText);
                Capture(preview, "preview");
                CheckInView(preview);
                trigger.BringIntoView();
                MainWindowRenderTests.Settle();
                CheckInView(trigger);
            }
            finally
            {
                snippets.CancelEditCommand.Execute(null);
            }
            return issues;
        }
        finally
        {
            window.Close();
            Loc.Instance.CurrentLanguage = originalLanguage;
        }

        T Open<T>()
        {
            main.SelectedItem = main.NavItems.Single(item => item.Content is T);
            MainWindowRenderTests.Settle();
            return (T)main.SelectedItem.Content!;
        }

        T Named<T>(string key) where T : Control =>
            window.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetName(c) == Loc.Instance[key]);

        Rect InWindow(Control control) => new(control.TranslatePoint(default, window)!.Value, control.Bounds.Size);

        void Capture(Control control, string name)
        {
            MainWindowRenderTests.Settle();
            control.BringIntoView();
            MainWindowRenderTests.Settle();
            window.CaptureRenderedFrame()?.Save(
                Path.Join(UiEnvironment.SnapshotDir, $"{name}-{language}-{width}.png"), PngBitmapEncoderOptions.Default);
        }

        void CheckText(TextBlock label)
        {
            if (label.Bounds.Width <= 0 || label.TextLayout.Width > label.Bounds.Width + 1
                || label.TextLayout.TextLines.Any(line => line.HasCollapsed))
                issues.Add($"'{label.Text}' needs {label.TextLayout.Width}px but has {label.Bounds.Width}px");
        }

        void CheckInView(Control control)
        {
            var bounds = control.GetTransformedBounds()!.Value;
            var visible = bounds.Bounds.TransformToAABB(bounds.Transform).Intersect(bounds.Clip);
            if (visible.Height < control.Bounds.Height - 0.5 || visible.Width < control.Bounds.Width - 0.5)
                issues.Add($"{control.GetType().Name} size={control.Bounds.Size}, visible={visible.Size}");
        }

        void CheckPlaceholder(TextBox box)
        {
            var available = box.GetVisualDescendants().OfType<ScrollViewer>().Single().Viewport.Width;
            var text = new FormattedText(box.PlaceholderText!, CultureInfo.CurrentCulture, box.FlowDirection,
                new Typeface(box.FontFamily, box.FontStyle, box.FontWeight), box.FontSize, Brushes.Black);
            if (text.Width > available + 1)
                issues.Add($"'{box.PlaceholderText}' needs {text.Width}px but has {available}px");
        }

        void CheckWidth(Control control, int minimum)
        {
            var right = control.TranslatePoint(new Point(control.Bounds.Width, 0), window)!.Value.X;
            if (!control.IsEffectivelyVisible || control.Bounds.Width < minimum || right > width)
                issues.Add($"{AutomationProperties.GetName(control) ?? control.GetType().Name} width={control.Bounds.Width}, right={right}");
        }
    }
}
