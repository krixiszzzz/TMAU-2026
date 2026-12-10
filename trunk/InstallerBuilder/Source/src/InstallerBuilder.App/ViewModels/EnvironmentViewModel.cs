using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using InstallerBuilder.App.Infrastructure;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;

namespace InstallerBuilder.App.ViewModels;

public sealed class EnvironmentComponentChoice(string? id, string label) : ObservableObject
{
    private string _label = label;
    public string? Id { get; } = id;
    public string Label { get => _label; internal set => SetProperty(ref _label, value); }
}
public sealed record EnvironmentScopeChoice(string? Id, string Label);

public sealed class EnvironmentEntryViewModel(EnvironmentSetting settings, Action changed) : ObservableObject
{
    public EnvironmentSetting Settings { get; } = settings;
    public string Name { get => Settings.Name; set => Update(Settings.Name, value, v => Settings.Name = v); }
    public string Value { get => Settings.Value; set => Update(Settings.Value, value, v => Settings.Value = v); }
    public string Scope { get => Settings.Scope; set => Update(Settings.Scope, value, v => Settings.Scope = v); }
    public string? ComponentId
    {
        get => Settings.ComponentId;
        set { if (Settings.ComponentId == value) return; Settings.ComponentId = value; OnPropertyChanged(); changed(); }
    }
    public bool AppendToPath
    {
        get => Settings.AppendToPath;
        set
        {
            if (Settings.AppendToPath == value) return;
            Settings.AppendToPath = value;
            // Меняем имя только по явному действию пользователя, а не при загрузке JSON.
            if (value) { Settings.Name = "PATH"; OnPropertyChanged(nameof(Name)); }
            OnPropertyChanged(); OnPropertyChanged(nameof(CanEditName)); OnPropertyChanged(nameof(ActionLabel));
            OnPropertyChanged(nameof(ValueHint)); changed();
        }
    }
    public bool CanEditName => !AppendToPath;
    public string ScopeLabel => Scope switch { "User" => "Пользователь", "Machine" => "Система", _ => $"Неизвестно: {Scope}" };
    public string ActionLabel => AppendToPath ? "Добавить в PATH" : "Задать переменную";
    public string ValueHint => AppendToPath
        ? @"Один каталог, например %InstallDir%\bin. Прежний PATH сохраняется. Каталог может появиться только после установки."
        : @"Например %InstallDir%. Установщик подставит папку установки; другие ссылки вида %NAME% сохранятся в значении.";

    private void Update(string? old, string? value, Action<string> assign, [CallerMemberName] string? property = null)
    {
        value ??= "";
        if (old == value) return;
        assign(value); OnPropertyChanged(property);
        if (property == nameof(Scope)) OnPropertyChanged(nameof(ScopeLabel));
        changed();
    }
}

public sealed class EnvironmentViewModel : ObservableObject
{
    private readonly ProjectDocument _document;
    private readonly Action _changed;
    private readonly Func<bool> _canEdit;
    private EnvironmentEntryViewModel? _selected;
    private IReadOnlyList<EnvironmentScopeChoice> _scopes = [];
    private string _validationMessage = "";
    public ObservableCollection<EnvironmentEntryViewModel> Entries { get; }
    public ObservableCollection<EnvironmentComponentChoice> ComponentChoices { get; } = [];
    public IReadOnlyList<EnvironmentScopeChoice> Scopes => _scopes;
    public string ValidationMessage { get => _validationMessage; private set => SetProperty(ref _validationMessage, value); }
    public string Summary => $"Настроек окружения: {Entries.Count}. Изменения сохраняются в проекте JSON.";
    public bool HasSelection => SelectedEntry is not null;
    public RelayCommand AddVariableCommand { get; }
    public RelayCommand AddPathCommand { get; }
    public RelayCommand RemoveCommand { get; }

    public EnvironmentViewModel(ProjectDocument document, Action changed, Func<bool>? canEdit = null)
    {
        _document = document; _changed = changed; _canEdit = canEdit ?? (() => true);
        Entries = new(document.Environment.Select(e => new EnvironmentEntryViewModel(e, Changed)));
        _selected = Entries.FirstOrDefault();
        AddVariableCommand = new(() => Add(false), _canEdit);
        AddPathCommand = new(() => Add(true), _canEdit);
        RemoveCommand = new(Remove, () => _canEdit() && HasSelection);
        Refresh();
    }

    public EnvironmentEntryViewModel? SelectedEntry
    {
        get => _selected;
        set
        {
            if (!SetProperty(ref _selected, value)) return;
            OnPropertyChanged(nameof(HasSelection)); OnPropertyChanged(nameof(SelectedComponent)); OnPropertyChanged(nameof(SelectedScope));
            RemoveCommand.RaiseCanExecuteChanged();
        }
    }
    public EnvironmentComponentChoice? SelectedComponent
    {
        get => HasSelection ? ComponentChoices.FirstOrDefault(c => string.Equals(c.Id, SelectedEntry!.ComponentId, StringComparison.OrdinalIgnoreCase)) : null;
        set
        {
            if (value is null || SelectedEntry is null || string.Equals(value.Id, SelectedEntry.ComponentId, StringComparison.OrdinalIgnoreCase)) return;
            SelectedEntry.ComponentId = value.Id; OnPropertyChanged();
        }
    }
    public EnvironmentScopeChoice? SelectedScope
    {
        get => HasSelection ? Scopes.FirstOrDefault(s => s.Id == SelectedEntry!.Scope) : null;
        set
        {
            if (value is null || SelectedEntry is null || value.Id == SelectedEntry.Scope) return;
            SelectedEntry.Scope = value.Id ?? ""; OnPropertyChanged();
        }
    }
    public void Refresh()
    {
        var components = new List<(string? Id, string Label)> { (null, "Для всех компонентов") };
        components.AddRange(_document.Components.Select(c => ((string?)c.Id, c.Name)));
        foreach (var entry in Entries)
            if (entry.ComponentId is { } id && !components.Any(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)))
                components.Add((id, $"Неизвестный компонент: {id}"));
        // Сохраняем и коллекцию, и объекты выбора при переименовании/добавлении компонентов.
        // Замена ItemsSource сбрасывает видимый SelectedItem в ComboBox.
        foreach (var desired in components)
        {
            var choice = ComponentChoices.FirstOrDefault(c => string.Equals(c.Id, desired.Id, StringComparison.OrdinalIgnoreCase));
            if (choice is null) ComponentChoices.Add(new(desired.Id, desired.Label));
            else choice.Label = desired.Label;
        }
        foreach (var stale in ComponentChoices.Where(c => !components.Any(d => string.Equals(d.Id, c.Id, StringComparison.OrdinalIgnoreCase))).ToArray())
            ComponentChoices.Remove(stale);
        var scopes = new List<EnvironmentScopeChoice> { new("User", "Пользователь"), new("Machine", "Система (для всех пользователей)") };
        foreach (var entry in Entries)
            if (!scopes.Any(s => s.Id == entry.Scope)) scopes.Add(new(entry.Scope, $"Неизвестная область: {entry.Scope}"));
        if (!scopes.SequenceEqual(_scopes)) { _scopes = scopes; OnPropertyChanged(nameof(Scopes)); }
        OnPropertyChanged(nameof(SelectedComponent)); OnPropertyChanged(nameof(SelectedScope)); OnPropertyChanged(nameof(Summary));
        ValidationMessage = string.Join('\n', EnvironmentSettingsValidation.Validate(_document).Select(i => i.Message));
    }
    public void RefreshAvailability()
    {
        AddVariableCommand.RaiseCanExecuteChanged(); AddPathCommand.RaiseCanExecuteChanged(); RemoveCommand.RaiseCanExecuteChanged();
    }
    private void Changed() { Refresh(); _changed(); }
    private void Add(bool path)
    {
        var name = "MYPRODUCT_HOME";
        var suffix = 2;
        while (!path && Entries.Any(e => e.Scope == "User" && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)))
            name = "MYPRODUCT_HOME_" + suffix++;
        var settings = new EnvironmentSetting { Name = path ? "PATH" : name, Value = path ? @"%InstallDir%\bin" : "%InstallDir%", AppendToPath = path };
        _document.Environment.Add(settings);
        var editor = new EnvironmentEntryViewModel(settings, Changed);
        Entries.Add(editor); SelectedEntry = editor; Changed();
    }
    private void Remove()
    {
        if (SelectedEntry is not { } entry) return;
        var index = Entries.IndexOf(entry);
        _document.Environment.Remove(entry.Settings); Entries.Remove(entry);
        SelectedEntry = Entries.Count == 0 ? null : Entries[Math.Min(index, Entries.Count - 1)];
        Changed();
    }
}
