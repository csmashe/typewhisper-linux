using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.ComponentModel;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.Linux.ViewModels.Sections;

public partial class PluginCollectionRow : ObservableObject
{
    public PluginCollectionRow(
        PluginCollectionDefinition definition,
        PluginRow ownerRow,
        IReadOnlyList<PluginCollectionItem> items
    )
    {
        Key = definition.Key;
        Label = definition.Label;
        Description = definition.Description;
        AddButtonLabel = definition.AddButtonLabel ?? Loc.Instance["Plugins.AddItem"];
        ItemFields = definition.ItemFields;
        ItemLabelFieldKey = definition.ItemLabelFieldKey;
        IsSearchable = definition.IsSearchable;
        Templates = definition.Templates;
        ItemTest = definition.ItemTest;
        OwnerRow = ownerRow;
        _selectedTemplate = Templates.Count > 0 ? Templates[0] : null;

        foreach (var item in items)
        {
            Items.Add(CreateItemRow(item));
        }

        Items.CollectionChanged += (_, _) => OwnerRow.CollectionEdited();
    }

    public string Key { get; }
    public string Label { get; private set; }
    public string? Description { get; private set; }
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public string AddButtonLabel { get; private set; }
    private IReadOnlyList<PluginSettingDefinition> ItemFields { get; set; }
    private string? ItemLabelFieldKey { get; }
    public ObservableCollection<PluginCollectionItemRow> Items { get; } = [];
    public bool IsSearchable { get; }
    public IReadOnlyList<PluginCollectionTemplate> Templates { get; private set; }
    public bool HasTemplates => Templates.Count > 0;
    private PluginCollectionItemTest? ItemTest { get; set; }
    public bool CanTestItems => ItemTest is not null;
    public string TestButtonLabel => ItemTest?.ButtonLabel ?? string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedTemplateDescription))]
    [NotifyPropertyChangedFor(nameof(HasSelectedTemplateDescription))]
    [NotifyCanExecuteChangedFor(nameof(AddTemplateCommand))]
    private PluginCollectionTemplate? _selectedTemplate;

    public string SelectedTemplateDescription => SelectedTemplate?.Description ?? string.Empty;
    public bool HasSelectedTemplateDescription => !string.IsNullOrWhiteSpace(SelectedTemplate?.Description);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoMatches))]
    private string _filterText = string.Empty;

    public bool HasNoMatches => Items.Count > 0 && !Items.Any(item => item.IsMatch);
    public PluginRow OwnerRow { get; }

    /// <summary>Takes the definition's text in the current language; the items and their values stay.</summary>
    internal void Relabel(PluginCollectionDefinition definition)
    {
        Label = definition.Label;
        Description = definition.Description;
        AddButtonLabel = definition.AddButtonLabel ?? Loc.Instance["Plugins.AddItem"];
        ItemFields = definition.ItemFields;
        var oldSample = ItemTest?.SampleInput ?? string.Empty;
        ItemTest = definition.ItemTest;
        var newSample = ItemTest?.SampleInput ?? string.Empty;
        var selectedTemplateId = SelectedTemplate?.Id;
        Templates = definition.Templates;
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(HasDescription));
        OnPropertyChanged(nameof(AddButtonLabel));
        OnPropertyChanged(nameof(TestButtonLabel));
        OnPropertyChanged(nameof(Templates));
        OnPropertyChanged(nameof(HasTemplates));
        SelectedTemplate = Templates.FirstOrDefault(template => template.Id == selectedTemplateId)
            ?? (Templates.Count > 0 ? Templates[0] : null);

        foreach (var item in Items)
        {
            item.Relabel(ItemFields);
            if (item.TestInput == oldSample)
            {
                item.TestInput = newSample;
            }
        }
    }

    // Applied when the query changes, not on every edit, so a row being typed into stays visible.
    partial void OnFilterTextChanged(string value)
    {
        var query = value.Trim();
        foreach (var item in Items)
        {
            item.IsMatch = query.Length == 0 || item.Contains(query);
        }
    }

    [RelayCommand]
    private void AddItem()
    {
        AddSeededItem(CreateSeed());
    }

    // Only copies values into the draft; the plugin sees the item when the user saves.
    [RelayCommand(CanExecute = nameof(CanAddTemplate))]
    private void AddTemplate()
    {
        if (SelectedTemplate is not { } template)
        {
            return;
        }

        var seed = CreateSeed();
        foreach (var (key, value) in template.Values)
        {
            if (seed.ContainsKey(key) && !key.StartsWith("__", StringComparison.Ordinal))
            {
                seed[key] = value;
            }
        }

        AddSeededItem(seed);
    }

    private bool CanAddTemplate() => SelectedTemplate is not null;

    internal void CancelItemTests()
    {
        foreach (var item in Items)
        {
            item.CancelTest();
        }
    }

    private void AddSeededItem(Dictionary<string, string?> seed)
    {
        AddItemRow(CreateItemRow(new PluginCollectionItem(seed)));
    }

    internal void AddItemRow(PluginCollectionItemRow item)
    {
        Items.Add(item);
        OnPropertyChanged(nameof(HasNoMatches));
    }

    internal PluginCollectionItemRow CreateItemRow(PluginCollectionItem item) =>
        new(ItemFields, item, ItemLabelFieldKey)
        {
            OwnerCollection = this,
            TestInput = ItemTest?.SampleInput ?? string.Empty,
        };

    private Dictionary<string, string?> CreateSeed()
    {
        // Seed new items with sensible defaults so the UI shows valid controls
        // before the user touches anything. Fields whose key starts with "__"
        // are internal (e.g. "__id") and always get a fresh GUID.
        var seed = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var field in ItemFields)
        {
            if (field.Key.StartsWith("__", StringComparison.Ordinal))
            {
                seed[field.Key] = Guid.NewGuid().ToString("D");
                continue;
            }

            var kind = field.Kind;
            if (kind == PluginSettingKind.Auto && field.Options is { Count: > 0 })
            {
                kind = PluginSettingKind.Dropdown;
            }

            seed[field.Key] = kind switch
            {
                PluginSettingKind.Boolean => "true",
                PluginSettingKind.Dropdown when field.Options is { Count: > 0 } => field.Options[0].Value,
                _ => string.Empty,
            };
        }

        return seed;
    }

    [RelayCommand]
    private void RemoveItem(PluginCollectionItemRow item)
    {
        item.CancelTest();
        Items.Remove(item);
        OnPropertyChanged(nameof(HasNoMatches));
    }

    [RelayCommand]
    private void MoveUp(PluginCollectionItemRow item)
    {
        var index = Items.IndexOf(item);
        if (index > 0)
        {
            Items.Move(index, index - 1);
        }
    }

    [RelayCommand]
    private void MoveDown(PluginCollectionItemRow item)
    {
        var index = Items.IndexOf(item);
        if (index >= 0 && index < Items.Count - 1)
        {
            Items.Move(index, index + 1);
        }
    }
}

public partial class PluginCollectionItemRow : ObservableObject
{
    private readonly PluginSettingFieldRow? _labelField;

    public PluginCollectionItemRow(
        IReadOnlyList<PluginSettingDefinition> itemFields,
        PluginCollectionItem? source,
        string? itemLabelFieldKey
    )
    {
        var hasId = false;
        foreach (var definition in itemFields)
        {
            var value = string.Empty;
            if (source is not null && source.Values.TryGetValue(definition.Key, out var raw))
            {
                value = raw ?? string.Empty;
            }

            var field = new PluginSettingFieldRow(
                definition.Key,
                definition.Label,
                definition.Description ?? string.Empty,
                definition.Placeholder ?? string.Empty,
                definition.Options ?? [],
                definition.IsSecret,
                definition.Kind,
                value
            );
            Fields.Add(field);

            if (definition.Key == "__id")
            {
                hasId = true;
            }
        }

        if (!hasId)
        {
            var idValue = string.Empty;
            if (source is not null && source.Values.TryGetValue("__id", out var rawId))
            {
                idValue = rawId ?? string.Empty;
            }

            if (string.IsNullOrEmpty(idValue))
            {
                idValue = Guid.NewGuid().ToString("D");
            }

            Fields.Add(
                new PluginSettingFieldRow(
                    "__id",
                    "Id",
                    string.Empty,
                    string.Empty,
                    [],
                    false,
                    PluginSettingKind.Text,
                    idValue
                )
            );
        }
        else
        {
            // The plugin declares an "__id" field, but the source item may
            // carry it empty (or omit it). Generate one so HiddenId is always
            // populated and item identity stays stable across saves.
            var idField = Fields.First(f => f.Key == "__id");
            if (string.IsNullOrEmpty(idField.Value))
            {
                idField.Value = Guid.NewGuid().ToString("D");
            }
        }

        // Identity repair above is part of initial population, not a user edit.
        // Reset every field after the item has been fully initialized so only
        // subsequent changes made through the bound Value setter are tracked.
        foreach (var field in Fields)
        {
            field.ResetUserModifiedState();
            field.PropertyChanged += OnFieldChanged;
        }

        if (!string.IsNullOrEmpty(itemLabelFieldKey))
            _labelField = Fields.FirstOrDefault(f => f.Key == itemLabelFieldKey);
    }

    public ObservableCollection<PluginSettingFieldRow> Fields { get; } = [];

    public PluginCollectionRow? OwnerCollection { get; init; }

    [ObservableProperty]
    private bool _isMatch = true;

    // Test state is transient: it never reaches the settings draft or the saved items.
    [ObservableProperty]
    private string _testInput = string.Empty;

    [ObservableProperty]
    private bool _isTestRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTestMessage))]
    private string? _testMessage;

    [ObservableProperty]
    private bool _testSucceeded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTestOutput))]
    private string? _testOutput;

    public bool CanTest => OwnerCollection?.CanTestItems == true;
    public bool HasTestMessage => !string.IsNullOrEmpty(TestMessage);
    public bool HasTestOutput => TestOutput is not null;

    internal CancellationTokenSource? TestCancellation { get; set; }

    internal void CancelTest()
    {
        TestCancellation?.Cancel();
    }

    /// <summary>The item as it would be saved: untouched secrets are null, never their masked value.</summary>
    internal PluginCollectionItem ToDraft() =>
        new(
            Fields.ToDictionary(
                field => field.Key,
                string? (field) =>
                    field is { IsSecretKind: true, IsUserModified: false } ? null : field.Value
            )
        );

    // Only visible text counts: a search must not reveal a masked secret or match "true".
    internal bool Contains(string query) =>
        Fields.Any(field =>
            field is { IsHidden: false, IsSecretKind: false, IsSecretMultiline: false, IsBooleanKind: false }
            && field.Value.Contains(query, StringComparison.OrdinalIgnoreCase)
        );

    /// <summary>True when a visible text of this item is the same in <paramref name="other" />.</summary>
    internal bool SharesText(PluginCollectionItem other) =>
        Fields.Any(field =>
            field is { IsHidden: false, IsSecretMultiline: false }
            && (field.IsTextKind || field.IsMultilineKind)
            && !string.IsNullOrWhiteSpace(field.Value)
            && field.Value.Trim() == other.Values.GetValueOrDefault(field.Key)?.Trim()
        );

    public string HiddenId
    {
        get => Fields.FirstOrDefault(f => f.Key == "__id")?.Value ?? string.Empty;
        set
        {
            var idField = Fields.FirstOrDefault(f => f.Key == "__id");
            idField?.Value = value;
        }
    }

    public string HeaderText
    {
        get
        {
            var value = _labelField?.Value;
            // ReSharper disable once ConvertIfStatementToReturnStatement -- the merged ternary would nest the placeholder choice.
            if (string.IsNullOrWhiteSpace(value))
            {
                return Loc.Instance[_labelField is null ? "Plugins.NewItem" : "Plugins.UnnamedItem"];
            }

            return value;
        }
    }

    internal void Relabel(IReadOnlyList<PluginSettingDefinition> itemFields)
    {
        foreach (var definition in itemFields)
        {
            Fields.FirstOrDefault(field => field.Key == definition.Key)?.Relabel(definition);
        }

        OnPropertyChanged(nameof(HeaderText));
    }

    private void OnFieldChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PluginSettingFieldRow.Value))
            return;

        OwnerCollection?.OwnerRow.CollectionEdited();
        if (ReferenceEquals(sender, _labelField))
            OnPropertyChanged(nameof(HeaderText));
    }
}

public sealed partial class PluginSettingFieldRow
{
    public bool IsUserModified { get; private set; }

    internal void ResetUserModifiedState()
    {
        IsUserModified = false;
    }
}
