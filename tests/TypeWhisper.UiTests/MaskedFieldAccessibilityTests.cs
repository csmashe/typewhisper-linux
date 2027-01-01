using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.VisualTree;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Views.Sections;
using TypeWhisper.PluginSDK;
using Xunit;

namespace TypeWhisper.UiTests;

/// <summary>What other programs can read of a plugin's secret fields over the accessibility interface.</summary>
[Collection("ui")]
public sealed class MaskedFieldAccessibilityTests(UiSession ui)
{
    private const string Secret = "madeup-0123456789-key";
    private const string Label = "API key";

    [Theory]
    [InlineData(PluginSettingKind.Secret)]
    [InlineData(PluginSettingKind.Multiline)]
    public Task Masked_field_exposes_its_text_only_while_revealed(PluginSettingKind kind) =>
        RunAsync(kind, isSecret: true, (_, box) =>
        {
            var mask = new string(box.PasswordChar, Secret.Length);
            Assert.Equal(mask, ExposedText(box));

            box.RevealPassword = true;
            Assert.Equal(Secret, ExposedText(box));

            box.RevealPassword = false;
            Assert.Equal(mask, ExposedText(box));
        });

    [Theory]
    [InlineData(PluginSettingKind.Secret)]
    [InlineData(PluginSettingKind.Multiline)]
    public Task Typing_in_a_masked_field_announces_only_mask_characters(PluginSettingKind kind) =>
        RunAsync(kind, isSecret: true, (window, box) =>
        {
            var announced = new List<string>();
            ControlAutomationPeer.CreatePeerForElement(box).PropertyChanged += (_, e) =>
            {
                if (e.Property == ValuePatternIdentifiers.ValueProperty)
                {
                    announced.Add($"{e.OldValue}{e.NewValue}");
                }
            };

            box.Focus();
            box.SelectAll();
            window.KeyTextInput("zq");
            MainWindowRenderTests.Settle();

            Assert.Equal("zq", box.Text);
            Assert.NotEmpty(announced);
            Assert.All(announced, text => Assert.Equal(new string(box.PasswordChar, text.Length), text));
        });

    [Theory]
    [InlineData(PluginSettingKind.Text)]
    [InlineData(PluginSettingKind.Multiline)]
    public Task Ordinary_field_exposes_its_text(PluginSettingKind kind) =>
        RunAsync(kind, isSecret: false, (_, box) => Assert.Equal(Secret, ExposedText(box)));

    private static string? ExposedText(TextBox box) =>
        ControlAutomationPeer.CreatePeerForElement(box).GetProvider<IValueProvider>()?.Value;

    private Task RunAsync(PluginSettingKind kind, bool isSecret, Action<Window, TextBox> test) =>
        ui.Session.Dispatch(() =>
        {
            var row = new PluginSettingFieldRow("key", Label, "", "", [], isSecret, kind, Secret);
            Assert.True(new PluginsSection().TryFindResource("PluginSettingFieldTemplate", out var template));
            var window = new Window
            {
                Width = 600,
                Height = 300,
                Content = new ItemsControl
                {
                    ItemsSource = new[] { row },
                    ItemTemplate = Assert.IsType<IDataTemplate>(template, exactMatch: false),
                },
            };
            window.Show();
            try
            {
                MainWindowRenderTests.Settle();
                test(window, Assert.Single(window.GetVisualDescendants().OfType<TextBox>(),
                    box => box.IsEffectivelyVisible && AutomationProperties.GetName(box) == Label));
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
}
