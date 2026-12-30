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

    /// <summary>Settings rows put the text above the control when there is too little room beside it.</summary>
    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ru")]
    [InlineData("ja")]
    [InlineData("zh")]
    public async Task SettingsRowsAreReadableInNarrowWindows(string language)
    {
        var issues = await ui.Session.Dispatch(() => MeasureRows(language), CancellationToken.None);
        Assert.True(issues.Count == 0, string.Join("\n", issues));
    }

    private List<string> MeasureRows(string language)
    {
        var originalLanguage = Loc.Instance.CurrentLanguage;
        Loc.Instance.CurrentLanguage = language;
        var main = ui.Services.GetRequiredService<MainWindowViewModel>();
        var shortcuts = ui.Services.GetRequiredService<ShortcutsSectionViewModel>();
        var appearance = ui.Services.GetRequiredService<AppearanceSectionViewModel>();
        var advanced = ui.Services.GetRequiredService<AdvancedSectionViewModel>();
        var oldPlacement = appearance.SelectedLiveTextPlacement;
        var oldLog = advanced.DiagnosticLogEnabled;
        var window = new MainWindow(main) { Height = 600 };
        var issues = new List<string>();
        window.Show();
        try
        {
            // Rows that are hidden by default.
            appearance.SelectedLiveTextPlacement = appearance.LiveTextPlacements.Single(option => option.IsFloating);
            advanced.DiagnosticLogEnabled = true;
            foreach (var page in new object[] { shortcuts, appearance, advanced })
            {
                main.SelectedItem = main.NavItems.Single(item => ReferenceEquals(item.Content, page));
                MainWindowRenderTests.Settle();
                var section = window.GetVisualDescendants().OfType<UserControl>().Single(control => ReferenceEquals(control.DataContext, page));
                if (page == shortcuts)
                    // Collapsed by default, and whether integration is offered depends on the machine.
                    foreach (var hidden in section.GetVisualDescendants().OfType<Button>()
                                 .Where(button => button.Command == shortcuts.RemoveIntegrationCommand)
                                 .SelectMany(button => button.GetVisualAncestors().TakeWhile(ancestor => ancestor != section)))
                        hidden.IsVisible = true;
                foreach (var width in new[] { 780, 800, 900, 960 })
                {
                    window.Width = width;
                    MainWindowRenderTests.Settle();
                    Assert.Equal(width, window.ClientSize.Width);
                    issues.AddRange(RowIssues(section, language).Select(issue => $"{section.GetType().Name} {width}: {issue}"));
                }
            }
            return issues;
        }
        finally
        {
            window.Close();
            appearance.SelectedLiveTextPlacement = oldPlacement;
            advanced.DiagnosticLogEnabled = oldLog;
            Loc.Instance.CurrentLanguage = originalLanguage;
        }
    }

    private static IEnumerable<string> RowIssues(Control section, string language)
    {
        foreach (var text in section.GetVisualDescendants().OfType<TextBlock>()
                     // Shell commands are one long line at every width.
                     .Where(text => text is { IsEffectivelyVisible: true, Text.Length: > 0 } and not SelectableTextBlock))
        {
            var lines = text.TextLayout.TextLines;
            if (text.Bounds.Width < 1 || text.TextLayout.Width > text.Bounds.Width + 1.5 || lines.Any(line => line.HasCollapsed))
                yield return $"'{text.Text}' needs {text.TextLayout.Width:F0}px but has {text.Bounds.Width:F0}px";
            else if (lines.Count >= 4 && text.Bounds.Width < 5 * text.FontSize)
                yield return $"'{text.Text}' takes {lines.Count} lines in {text.Bounds.Width:F0}px";
            // Japanese and Chinese wrap between any two characters.
            if (language is not ("ja" or "zh") && lines.Select(line => line.FirstTextSourceIndex + line.Length).Any(end =>
                    end > 0 && end < text.Text!.Length && char.IsLetter(text.Text[end - 1]) && char.IsLetter(text.Text[end])))
                yield return $"'{text.Text}' has a word split across lines in {text.Bounds.Width:F0}px";
        }

        foreach (var control in section.GetVisualDescendants().OfType<Control>()
                     .Where(control => control is { IsEffectivelyVisible: true, TemplatedParent: null }
                         && control.FindAncestorOfType<ScrollViewer>() is not null))
        {
            var card = control.GetVisualAncestors().OfType<Border>()
                .FirstOrDefault(border => border is { TemplatedParent: null, CornerRadius.TopLeft: > 0 });
            if (card is not null && control is not SelectableTextBlock
                && control.TranslatePoint(new Point(control.Bounds.Width, 0), card)!.Value.X > card.Bounds.Width + 0.5)
                yield return $"{control.GetType().Name} '{AutomationProperties.GetName(control) ?? (control as ContentControl)?.Content}' extends past its card";
        }

        foreach (var row in section.GetVisualDescendants().OfType<Grid>().Where(grid => grid is { IsEffectivelyVisible: true, TemplatedParent: null }))
        {
            var children = row.Children.Where(child => child.IsVisible).ToArray();
            for (var i = 0; i < children.Length; i++)
                if (children.Skip(i + 1).Any(other => other.Bounds.Intersects(children[i].Bounds)))
                    yield return $"'{children[i].GetVisualDescendants().Prepend(children[i]).OfType<TextBlock>().FirstOrDefault()?.Text}' overlaps the control beside it";
        }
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
