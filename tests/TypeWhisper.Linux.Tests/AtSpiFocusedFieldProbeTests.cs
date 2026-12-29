using TypeWhisper.Linux.Services.ActiveWindow;
using Xunit;

namespace TypeWhisper.Linux.Tests;

/// <summary>Asking a target app which field has the focus, without correction learning.</summary>
public sealed class AtSpiFocusedFieldProbeTests
{
    private const int ChatPid = 100;
    private const uint Active = 1u << 1;
    private const uint Editable = 1u << 7;
    private const uint Focused = 1u << 12;
    private const uint RolePanel = 39;
    private const uint RolePassword = 40;
    private const uint RoleText = 61;
    private const uint RoleUnknown = 67;

    [Theory]
    [InlineData(RolePassword, Focused | Editable, nameof(FocusedField.Password))]
    [InlineData(RolePassword, Focused, nameof(FocusedField.Password))]
    [InlineData(RoleText, Focused | Editable, nameof(FocusedField.Editable))]
    [InlineData(RoleUnknown, Focused | Editable, nameof(FocusedField.Unchecked))]
    [InlineData(RolePanel, Focused, nameof(FocusedField.NotEditable))]
    [InlineData(RolePassword, Editable, nameof(FocusedField.NotFound))]
    public async Task ReportsTheFocusedElement(uint role, uint states, string expected)
    {
        var tree = Chat(("field", role, states));

        Assert.Equal(expected, (await Probe(tree)).ToString());
        Assert.True(tree.Disposed);
    }

    [Fact]
    public async Task ToolkitThatCanSearch_IsNotWalked()
    {
        var tree = Chat(("field", RolePassword, Focused | Editable));
        tree.CanSearch = true;

        Assert.Equal(FocusedField.Password, await Probe(tree));
        Assert.DoesNotContain("window", tree.WalkedElements);
    }

    [Fact]
    public async Task FocusedContainer_IsSearchedForItsFocusedField()
    {
        var tree = Chat(("page", RolePanel, Focused));
        tree.CanSearch = true;
        tree.Add("page", "field", RolePassword, Focused | Editable);

        Assert.Equal(FocusedField.Password, await Probe(tree));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PasswordFieldThatReportsTheFocusAfterAnotherField_StillCounts(bool canSearch)
    {
        var tree = Chat(("field", RoleText, Focused | Editable), ("secret", RolePassword, Focused | Editable));
        tree.CanSearch = canSearch;

        Assert.Equal(FocusedField.Password, await Probe(tree));
    }

    [Fact]
    public async Task PasswordFieldFoundBySearchBehindASlowElement_StillCounts()
    {
        var tree = Chat(
            ("field", RoleText, Focused | Editable),
            ("slow", RolePanel, Focused),
            ("secret", RolePassword, Focused | Editable));
        tree.CanSearch = true;
        tree.SlowStates.Add("slow");

        Assert.Equal(FocusedField.Password, await Probe(tree));
    }

    [Theory]
    [InlineData(6, nameof(FocusedField.Editable))]
    [InlineData(7, nameof(FocusedField.Unchecked))]
    public async Task EditableField_IsConfirmedOnlyByASearchBelowItsLimit(int otherFocused, string expected)
    {
        var tree = Chat(("field", RoleText, Focused | Editable));
        tree.CanSearch = true;
        for (var i = 0; i < otherFocused; i++)
        {
            tree.Add("window", $"panel{i}", RolePanel, Focused);
        }

        if (otherFocused == 7)
        {
            tree.Add("window", "secret", RolePassword, Focused | Editable);
        }

        Assert.Equal(expected, (await Probe(tree)).ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnreadableFieldThatReportsTheFocusBesideAnotherField_IsUnchecked(bool canSearch)
    {
        var tree = Chat(("field", RoleText, Focused | Editable), ("other", RolePassword, Focused | Editable));
        tree.CanSearch = canSearch;
        tree.Roles.Remove("other");

        Assert.Equal(FocusedField.Unchecked, await Probe(tree));
    }

    [Fact]
    public async Task PasswordFieldDeeperThanAnotherFocusedField_StillCounts()
    {
        var tree = Chat(("field", RoleText, Focused | Editable), ("form", RolePanel, 0));
        tree.Add("form", "row", RolePanel, 0);
        tree.Add("row", "secret", RolePassword, Focused | Editable);

        Assert.Equal(FocusedField.Password, await Probe(tree));
    }

    [Fact]
    public async Task FocusedFieldInATreeTooLargeToWalk_IsEditable()
    {
        var tree = Chat(("field", RoleText, Focused | Editable));
        for (var i = 0; i < 1100; i++)
        {
            tree.Add("window", $"row{i}", RolePanel, 0);
        }

        Assert.Equal(FocusedField.Editable, await Probe(tree));
    }

    [Fact]
    public async Task SingleCheck_DoesNotWaitForTheFocus()
    {
        var tree = Chat(("field", RolePassword, 0));
        var waits = 0;

        Assert.Equal(FocusedField.NotFound, await Probe(tree, onDelay: () => waits++, waitForFocus: false));
        Assert.Equal(0, waits);

        tree.States["field"] = Focused;
        tree.States["window"] = 0;
        Assert.Equal(FocusedField.Password, await Probe(tree, waitForFocus: false));
    }

    [Fact]
    public async Task FocusThatArrivesLate_IsWaitedFor()
    {
        var tree = Chat(("field", RolePassword, 0));

        Assert.Equal(FocusedField.Password, await Probe(tree, onDelay: () => tree.States["field"] = Focused));
    }

    [Fact]
    public async Task AnotherAppsPasswordField_DoesNotCount()
    {
        var tree = Chat(("field", RoleText, Focused | Editable));
        tree.AddApp("game", 200, "Game", ("secret", RolePassword, Focused | Editable));

        Assert.Equal(FocusedField.Editable, await Probe(tree));
    }

    [Fact]
    public async Task AppWithAnotherProcessOnTheBus_IsFoundByItsActiveWindowsTitle()
    {
        var tree = Chat(("field", RolePassword, Focused | Editable));

        Assert.Equal(FocusedField.Password, await Probe(tree, processId: 999));
        Assert.Equal(FocusedField.Password, await Probe(tree, processId: null));
        Assert.Equal(FocusedField.NotFound, await Probe(tree, processId: 999, title: "Other"));
    }

    [Fact]
    public async Task WindowThatIsNeverMarkedActive_IsStillChecked()
    {
        var tree = Chat(("field", RolePassword, Focused | Editable));
        tree.States["window"] = 0;

        Assert.Equal(FocusedField.Password, await Probe(tree));
        Assert.Equal(FocusedField.Password, await Probe(tree, processId: 999));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WindowThatCannotBeRead_OnlyBlocksWhenNoOtherIsActive(bool otherIsActive)
    {
        var tree = Chat(("field", RoleText, Focused | Editable));
        tree.Add("chat-root", "closed", RolePanel, 0);
        tree.UnreadableStates.Add("closed");
        tree.States["window"] = otherIsActive ? Active : 0;

        Assert.Equal(otherIsActive ? FocusedField.Editable : FocusedField.Unchecked, await Probe(tree));
    }

    [Fact]
    public async Task WindowWhoseChildrenCannotBeRead_IsUnchecked()
    {
        var tree = Chat(("field", RolePassword, Focused | Editable));
        tree.UnreadableChildren.Add("window");

        Assert.Equal(FocusedField.Unchecked, await Probe(tree));
    }

    [Fact]
    public async Task FocusedElementWhoseStateCannotBeRead_IsUnchecked()
    {
        var tree = Chat(("field", RolePassword, Focused | Editable));
        tree.CanSearch = true;
        tree.UnreadableStates.Add("field");

        Assert.Equal(FocusedField.Unchecked, await Probe(tree));
    }

    [Fact]
    public async Task RoleThatCannotBeRead_IsUnchecked()
    {
        var tree = Chat(("field", RolePassword, Focused | Editable));
        tree.Roles.Remove("field");

        Assert.Equal(FocusedField.Unchecked, await Probe(tree));
    }

    [Fact]
    public async Task TreeTooLargeToWalk_IsUnchecked()
    {
        var tree = Chat();
        for (var i = 0; i < 1100; i++)
        {
            tree.Add("window", $"row{i}", RolePanel, 0);
        }

        Assert.Equal(FocusedField.Unchecked, await Probe(tree));
    }

    [Fact]
    public async Task HungTarget_IsUnchecked()
    {
        var tree = Chat(("field", RolePassword, Focused));
        tree.Hangs = true;

        Assert.Equal(FocusedField.Unchecked, await Probe(tree, budget: TimeSpan.FromMilliseconds(50)));
    }

    [Fact]
    public async Task NoAccessibilityBus_FindsNothing()
    {
        Assert.Equal(FocusedField.NotFound, await Probe(null));
        var failing = new AtSpiFocusedFieldProbe(_ => throw new InvalidOperationException());
        Assert.Equal(FocusedField.NotFound, await failing.CheckAsync(ChatPid, "Chat", true, CancellationToken.None));
    }

    [Fact]
    public async Task CanceledDictation_Throws()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var probe = new AtSpiFocusedFieldProbe(ct =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<IAccessibleTree?>(null);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.CheckAsync(ChatPid, "Chat", true, cts.Token));
    }

    private static Task<FocusedField> Probe(
        FakeTree? tree,
        int? processId = ChatPid,
        string title = "Chat",
        Action? onDelay = null,
        TimeSpan? budget = null,
        bool waitForFocus = true
    )
    {
        var probe = new AtSpiFocusedFieldProbe(_ => Task.FromResult<IAccessibleTree?>(tree), (_, _) =>
        {
            onDelay?.Invoke();
            return Task.CompletedTask;
        }, budget ?? TimeSpan.FromSeconds(30));
        return probe.CheckAsync(processId, title, waitForFocus, CancellationToken.None);
    }

    private static FakeTree Chat(params (string Name, uint Role, uint States)[] fields)
    {
        var tree = new FakeTree();
        tree.AddApp("chat", ChatPid, "Chat", fields, "window");
        return tree;
    }

    private sealed class FakeTree : IAccessibleTree
    {
        private readonly List<AtSpiElementRef> _apps = [];
        private readonly Dictionary<string, List<AtSpiElementRef>> _children = [];
        private readonly Dictionary<string, int> _pids = [];
        private readonly Dictionary<string, string> _titles = [];
        public Dictionary<string, uint> Roles { get; } = [];
        public Dictionary<string, uint> States { get; } = [];
        public HashSet<string> UnreadableStates { get; } = [];
        public HashSet<string> SlowStates { get; } = [];
        public HashSet<string> UnreadableChildren { get; } = [];
        public List<string> WalkedElements { get; } = [];
        public bool CanSearch { get; set; }
        public bool Hangs { get; set; }
        public bool Disposed { get; private set; }

        public void AddApp(
            string bus,
            int pid,
            string title,
            (string Name, uint Role, uint States) field,
            string? window = null
        )
        {
            AddApp(bus, pid, title, [field], window ?? bus + "-window");
        }

        public void AddApp(string bus, int pid, string title, (string Name, uint Role, uint States)[] fields, string window)
        {
            _apps.Add(new AtSpiElementRef(bus, bus + "-root"));
            _pids[bus] = pid;
            _titles[window] = title;
            Add(bus + "-root", window, 23, Active, bus);
            foreach (var (name, role, states) in fields)
            {
                Add(window, name, role, states, bus);
            }
        }

        public void Add(string parent, string name, uint role, uint states, string bus = "chat")
        {
            if (!_children.TryGetValue(parent, out var children))
            {
                _children[parent] = children = [];
            }

            children.Add(new AtSpiElementRef(bus, name));
            Roles[name] = role;
            States[name] = states;
        }

        public Task<List<AtSpiElementRef>> GetAppsAsync(CancellationToken ct) => Task.FromResult(_apps);
        public Task<int> GetProcessIdAsync(string busName, CancellationToken ct) => Task.FromResult(_pids[busName]);
        public Task<string> GetWindowTitleAsync(AtSpiElementRef window, CancellationToken ct) => Task.FromResult(_titles[window.ObjectPath]);
        public Task UnlockAsync(AtSpiElementRef app, CancellationToken ct) => Task.CompletedTask;

        public Task<List<AtSpiElementRef>> GetChildrenAsync(AtSpiElementRef element, CancellationToken ct)
        {
            WalkedElements.Add(element.ObjectPath);
            return UnreadableChildren.Contains(element.ObjectPath)
                ? throw new InvalidOperationException()
                : Task.FromResult(_children.GetValueOrDefault(element.ObjectPath, []));
        }

        public async Task<uint> GetStatesAsync(AtSpiElementRef element, CancellationToken ct)
        {
            if (Hangs)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            if (SlowStates.Contains(element.ObjectPath))
            {
                // Longer than the probe looks for a second field.
                await Task.Delay(400, ct);
            }

            return UnreadableStates.Contains(element.ObjectPath) ? throw new InvalidOperationException() : States[element.ObjectPath];
        }

        public Task<uint> GetRoleAsync(AtSpiElementRef element, CancellationToken ct) => Task.FromResult(Roles[element.ObjectPath]);

        public Task<List<AtSpiElementRef>> FindFocusedAsync(AtSpiElementRef window, CancellationToken ct)
        {
            return CanSearch
                ? Task.FromResult(_children[window.ObjectPath].Where(child => (States[child.ObjectPath] & Focused) != 0)
                    .Take(AtSpiAccessibleTree.MaxMatches).ToList())
                : throw new NotSupportedException();
        }

        public void Dispose()
        {
            Disposed = true;
        }
    }
}
