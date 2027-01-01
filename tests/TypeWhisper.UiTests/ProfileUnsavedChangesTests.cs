using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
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

/// <summary>Leaving a profile with unsaved edits asks first; the real main window and view model.</summary>
[Collection("ui")]
public sealed class ProfileUnsavedChangesTests(UiSession ui)
{
    [Theory]
    [InlineData("click", null)]
    [InlineData("refused-save-then-click", null)]
    [InlineData("arrow-key", null)]
    [InlineData("new", null)]
    [InlineData("duplicate", null)]
    [InlineData("deselect", null)]
    [InlineData("click", "Key A")]
    [InlineData("arrow-key", "Key A")]
    [InlineData("new", "New profile")]
    [InlineData("duplicate", "Key B Copy")]
    public Task LeavingUnsavedEditsAsksFirst(string action, string? selectedAfterDiscard) => Run(page =>
    {
        page.Edit(action == "refused-save-then-click" ? "" : "Key B edited");
        var name = page.ViewModel.EditName;
        if (action == "refused-save-then-click")
            page.ViewModel.SaveProfileCommand.Execute(null);
        page.Leave(action);

        var dialog = Assert.Single(page.Dialogs);
        Assert.Equal(Loc.Instance["Profiles.DiscardTitle"], dialog.Title);
        Assert.Equal("Key B", page.ListedSelection);
        var profileCount = page.Service.Profiles.Count;
        if (selectedAfterDiscard is null)
        {
            Page.Press(dialog, "Profiles.DiscardKeepEditing");
            page.AssertEditing(name);
            Assert.Equal(profileCount, page.Service.Profiles.Count);
        }
        else
        {
            Page.Press(dialog, "Profiles.DiscardConfirm");
            Assert.Equal(selectedAfterDiscard, page.ViewModel.EditName);
            Assert.Equal(selectedAfterDiscard, page.ListedSelection);
            Assert.DoesNotContain("newapp", page.ViewModel.ProcessNameChips);
            page.ClickProfile("Key B");
            Assert.Equal("Key B", page.ViewModel.EditName);
        }

        Assert.Single(page.Dialogs);
        Assert.Equal("Key B", page.Stored("key-b").Name);
    });

    [Fact]
    public Task KeepEditingReturnsTheFocusSoTheNextArrowKeyAsksAgain() => Run(page =>
    {
        page.Edit("Key B edited");
        for (var asked = 1; asked <= 2; asked++)
        {
            page.Leave(asked == 1 ? "arrow-key" : "arrow-key-again");
            Assert.Equal(asked, page.Dialogs.Count);
            Page.Press(page.Dialogs[^1], "Profiles.DiscardKeepEditing");
            Assert.True(page.Item("Key B").IsFocused);
            page.AssertEditing("Key B edited");
        }
    });

    [Fact]
    public Task ASecondRequestBeforeTheDialogOpensAsksOnce() => Run(page =>
    {
        page.Edit("Key B edited");
        page.Item("Key A").Focus();
        page.ViewModel.ListSelection = page.Stored("key-a");
        page.ViewModel.ListSelection = page.Stored("key-c");
        page.ViewModel.AddProfileCommand.Execute(null);
        MainWindowRenderTests.Settle();
        Page.Press(Assert.Single(page.Dialogs), "Profiles.DiscardKeepEditing");
        Assert.Single(page.Dialogs);
        page.AssertEditing("Key B edited");
    });

    [Theory]
    [InlineData("own-switch")]
    [InlineData("other-switch")]
    [InlineData("other-switch-refused")]
    [InlineData("api-toggles-edited")]
    [InlineData("profile-added-outside")]
    [InlineData("model-moved-outside")]
    [InlineData("other-page")]
    [InlineData("window-reopened")]
    public Task UnsavedEditsSurviveWithoutAQuestion(string action) => Run(page =>
    {
        page.Edit("Key B edited");
        switch (action)
        {
            case "own-switch": page.ClickSwitch("Key B"); break;
            case "other-switch": page.ClickSwitch("Key A"); break;
            case "other-switch-refused": page.ClickSwitch("Key C"); break;
            case "api-toggles-edited": page.Service.ToggleProfileEnabled("key-b"); break;
            case "profile-added-outside":
                page.Service.AddProfile(new Profile { Id = "key-d", Name = "Key D" });
                break;
            case "model-moved-outside":
                page.Service.UpdateProfile(page.Stored("key-b") with { TranscriptionModelOverride = "plugin:gone:new" });
                break;
            case "other-page":
                page.ClickNav("Nav.Snippets");
                Assert.IsType<SnippetsSectionViewModel>(page.Main.CurrentSection);
                page.ClickNav("Nav.Profiles");
                break;
            case "window-reopened": page.Reopen(); break;
        }

        MainWindowRenderTests.Settle();
        page.AssertEditing("Key B edited");
        if (action == "other-switch-refused")
        {
            // The refusal still says why, without opening the refused profile over the draft.
            Assert.Equal("Key C", Assert.Single(page.Dialogs).Title);
            Assert.False(page.Switch("Key C").IsChecked);
            Assert.False(page.Stored("key-c").IsEnabled);
            return;
        }

        Assert.Empty(page.Dialogs);
        Assert.Equal(action is not ("own-switch" or "api-toggles-edited"), page.ViewModel.EditIsEnabled);
        page.ViewModel.SaveProfileCommand.Execute(null);
        MainWindowRenderTests.Settle();
        var saved = page.Stored("key-b");
        Assert.Equal(("Key B edited", page.ViewModel.EditIsEnabled), (saved.Name, saved.IsEnabled));
        Assert.Equal(action == "model-moved-outside" ? "plugin:gone:new" : null, saved.TranscriptionModelOverride);
        page.ClickProfile("Key A");
        Assert.Empty(page.Dialogs);
    });

    [Theory]
    [InlineData("untouched")]
    [InlineData("changed-back")]
    [InlineData("saved")]
    [InlineData("deleted")]
    [InlineData("toggled")]
    public Task NothingUnsavedAsksNothing(string action) => Run(page =>
    {
        var editor = page.ViewModel;
        switch (action)
        {
            case "changed-back":
                editor.EditName = "Other";
                editor.EditName = "Key B";
                editor.RemoveProcessNameChipCommand.Execute("first");
                editor.ProcessNameInput = "first";
                editor.AddProcessNameChipCommand.Execute(null);
                editor.EditTargetApp = "kate";
                editor.EditTargetApp = "";
                editor.EditHotkeyData = "Alt+F8";
                editor.EditHotkeyData = "";
                break;
            case "saved":
                page.Edit("Key B edited");
                editor.SaveProfileCommand.Execute(null);
                MainWindowRenderTests.Settle();
                page.AssertEditing("Key B edited");
                break;
            case "deleted":
                page.Edit("Key B edited");
                editor.DeleteProfileCommand.Execute(editor.SelectedProfile);
                break;
            case "toggled": page.ClickSwitch("Key B"); break;
        }

        MainWindowRenderTests.Settle();
        page.ClickProfile("Key C");
        Assert.Equal("Key C", editor.EditName);
        Assert.Equal("Key C", page.ListedSelection);
        Assert.Empty(page.Dialogs);
    });

    [Theory]
    [InlineData("app-text")]
    [InlineData("website-text")]
    [InlineData("priority")]
    [InlineData("on-off")]
    public Task EveryKindOfEditCounts(string edit) => Run(page =>
    {
        switch (edit)
        {
            case "app-text": page.ViewModel.ProcessNameInput = "half"; break;
            case "website-text": page.ViewModel.UrlPatternInput = "half"; break;
            case "priority": page.ViewModel.EditPriority = 7; break;
            case "on-off": page.ViewModel.EditIsEnabled = false; break;
        }

        page.ClickProfile("Key A");
        Assert.Single(page.Dialogs);
        Assert.Equal("Key B", page.ListedSelection);
    });

    private Task Run(Action<Page> test) => ui.Session.Dispatch(() =>
    {
        Loc.Instance.CurrentLanguage = "en";
        var service = ui.Services.GetRequiredService<IProfileService>();
        foreach (var old in service.Profiles.ToArray())
            service.DeleteProfile(old.Id);
        service.AddProfile(new Profile { Id = "key-a", Name = "Key A" });
        service.AddProfile(new Profile { Id = "key-b", Name = "Key B", ProcessNames = ["first", "second"] });
        // Off with an unusable shortcut, so its list switch is refused.
        service.AddProfile(new Profile { Id = "key-c", Name = "Key C", IsEnabled = false, HotkeyData = "not a hotkey" });
        MainWindowRenderTests.Settle();

        var dialogs = new List<MessageDialogWindow>();
        using var subscription = Window.WindowOpenedEvent.AddClassHandler<MessageDialogWindow>((d, _) => dialogs.Add(d));
        var page = new Page(ui.Services.GetRequiredService<MainWindowViewModel>(), service, dialogs);
        try
        {
            page.ClickProfile("Key B");
            Assert.Equal("Key B", page.ViewModel.EditName);
            test(page);
        }
        finally
        {
            foreach (var dialog in dialogs)
                dialog.Close();
            page.Window.Close();
            UiTestApp.SetMainWindow(null);
            Loc.Instance.CurrentLanguage = "en";
            foreach (var profile in service.Profiles.ToArray())
                service.DeleteProfile(profile.Id);
            MainWindowRenderTests.Settle();
        }
    }, CancellationToken.None);

    private sealed class Page
    {
        public Page(MainWindowViewModel main, IProfileService service, List<MessageDialogWindow> dialogs)
        {
            Main = main;
            Service = service;
            Dialogs = dialogs;
            var nav = main.NavItems.Single(item => item.Content is ProfilesSectionViewModel);
            ViewModel = (ProfilesSectionViewModel)nav.Content!;
            main.SelectedItem = nav;
            Window = Open();
        }

        public MainWindowViewModel Main { get; }
        public IProfileService Service { get; }
        public List<MessageDialogWindow> Dialogs { get; }
        public ProfilesSectionViewModel ViewModel { get; }
        public MainWindow Window { get; private set; }

        public Profile Stored(string id) => Service.Profiles.Single(p => p.Id == id);

        public void Reopen()
        {
            Window.Close();
            MainWindowRenderTests.Settle();
            Window = Open();
        }

        public ListBoxItem Item(string name) => Window.GetVisualDescendants().OfType<ListBoxItem>()
            .Single(item => item.DataContext is Profile profile && profile.Name == name);

        public ToggleSwitch Switch(string name) =>
            Item(name).GetVisualDescendants().OfType<ToggleSwitch>().Single();

        public string? ListedSelection => (Window.GetVisualDescendants().OfType<ListBox>()
            .Single(list => list.Classes.Contains("profile-list")).SelectedItem as Profile)?.Name;

        public void ClickProfile(string name) => Click(NameText(name));

        public void ClickSwitch(string name) => Click(Switch(name));

        private TextBlock NameText(string name) =>
            Item(name).GetVisualDescendants().OfType<TextBlock>().First(text => text.Text == name);

        public void Leave(string action)
        {
            switch (action)
            {
                case "click" or "refused-save-then-click": ClickProfile("Key A"); break;
                case "deselect": Click(NameText("Key B"), RawInputModifiers.Control); break;
                case "arrow-key" or "arrow-key-again":
                    if (action == "arrow-key")
                        Item("Key B").Focus();
                    Window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
                    MainWindowRenderTests.Settle();
                    break;
                case "new":
                    Click(Window.GetVisualDescendants().OfType<Button>()
                        .Single(button => button.Command == ViewModel.AddProfileCommand));
                    break;
                case "duplicate":
                    ViewModel.DuplicateProfileCommand.Execute(null);
                    MainWindowRenderTests.Settle();
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(action), action, null);
            }
        }

        /// <summary>Reaches a dialog button with Tab and presses it, as a keyboard user does.</summary>
        public static void Press(MessageDialogWindow dialog, string key)
        {
            var button = dialog.GetVisualDescendants().OfType<Button>()
                .Single(b => b.IsEffectivelyVisible && (string?)b.Content == Loc.Instance[key]);
            for (var i = 0; i < 4 && !button.IsFocused; i++)
                dialog.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            Assert.True(button.IsFocused);
            dialog.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            MainWindowRenderTests.Settle();
            Assert.False(dialog.IsVisible);
        }

        public void Edit(string name)
        {
            TypeName(name);
            ViewModel.ProcessNameInput = "newapp";
            ViewModel.AddProcessNameChipCommand.Execute(null);
        }

        public void AssertEditing(string name)
        {
            Assert.Equal("key-b", ViewModel.SelectedProfile?.Id);
            Assert.Equal(Stored("key-b").Name, ListedSelection);
            Assert.Equal(name, ViewModel.EditName);
            Assert.Equal(["first", "second", "newapp"], ViewModel.ProcessNameChips);
        }

        public void ClickNav(string key) => Click(Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b is { IsEffectivelyVisible: true, DataContext: NavItem } && AutomationProperties.GetName(b) == Loc.Instance[key]));

        private void TypeName(string text)
        {
            var box = Window.GetVisualDescendants().OfType<TextBox>()
                .First(b => b.IsEffectivelyVisible && b.Text == ViewModel.EditName);
            Click(box);
            box.SelectAll();
            Window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
            if (text.Length > 0)
                Window.KeyTextInput(text);
            MainWindowRenderTests.Settle();
            Assert.Equal(text, ViewModel.EditName);
        }

        private void Click(Control control, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            control.BringIntoView();
            MainWindowRenderTests.Settle();
            var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;
            Window.MouseDown(point, MouseButton.Left, modifiers);
            Window.MouseUp(point, MouseButton.Left, modifiers);
            MainWindowRenderTests.Settle();
        }

        private MainWindow Open()
        {
            var window = new MainWindow(Main) { Width = 1200, Height = 780 };
            UiTestApp.SetMainWindow(window);
            window.Show();
            MainWindowRenderTests.Settle();
            return window;
        }
    }
}
