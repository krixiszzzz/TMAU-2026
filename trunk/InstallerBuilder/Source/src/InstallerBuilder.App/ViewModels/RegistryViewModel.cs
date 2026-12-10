using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.IO;
using InstallerBuilder.App.Infrastructure;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;

namespace InstallerBuilder.App.ViewModels;

public sealed record RegistryComponentChoice(string? Id, string Label);

public sealed class RegistryEntryViewModel(RegistrySetting settings, Action changed) : ObservableObject
{
    public RegistrySetting Settings { get; } = settings;
    public string Hive { get => Settings.Hive; set => Update(Settings.Hive, value, text => Settings.Hive = text); }
    public string Key { get => Settings.Key; set => Update(Settings.Key, value, text => Settings.Key = text); }
    public string Name { get => Settings.Name; set => Update(Settings.Name, value, text => Settings.Name = text); }
    public string Kind { get => Settings.Kind; set => Update(Settings.Kind, value, text => Settings.Kind = text); }
    public string Value { get => Settings.Value; set => Update(Settings.Value, value, text => Settings.Value = text); }
    public string? ComponentId
    {
        get => Settings.ComponentId;
        set
        {
            if (Settings.ComponentId == value) return;
            Settings.ComponentId = value; OnPropertyChanged(); changed();
        }
    }
    public string NameLabel => string.IsNullOrEmpty(Name) ? "(по умолчанию)" : Name;
    public string ValueHint => RegistryValueCodec.Hint(Kind);

    private void Update(string? current, string? value, Action<string> assign, [CallerMemberName] string? property = null)
    {
        value ??= "";
        if (current == value) return;
        assign(value); OnPropertyChanged(property);
        if (property == nameof(Name)) OnPropertyChanged(nameof(NameLabel));
        if (property == nameof(Kind)) OnPropertyChanged(nameof(ValueHint));
        changed();
    }
}

public sealed class RegistryViewModel : ObservableObject
{
    private readonly ProjectDocument _document;
    private readonly Action _changed;
    private readonly IProjectDialogs? _dialogs;
    private readonly Func<bool> _canEdit;
    private RegistryEntryViewModel? _selectedEntry;
    private IReadOnlyList<RegistryComponentChoice> _componentChoices = [];
    private string _validationMessage = "";
    private string _importMessage = "";
    public ObservableCollection<RegistryEntryViewModel> Entries { get; }
    public IReadOnlyList<string> Hives { get; } = ["HKCU", "HKLM"];
    public IReadOnlyList<string> Kinds => RegistryValueCodec.Kinds;
    public IReadOnlyList<RegistryComponentChoice> ComponentChoices => _componentChoices;
    public string ValidationMessage { get => _validationMessage; private set => SetProperty(ref _validationMessage, value); }
    public string ImportMessage { get => _importMessage; private set => SetProperty(ref _importMessage, value); }
    public bool HasSelection => SelectedEntry is not null;
    public string Summary => $"Записей: {Entries.Count}. Изменения сохраняются в проекте JSON.";
    public RelayCommand AddCommand { get; }
    public RelayCommand RemoveCommand { get; }
    public RelayCommand ImportCommand { get; }

    public RegistryViewModel(ProjectDocument document, Action changed, IProjectDialogs? dialogs = null, Func<bool>? canEdit = null)
    {
        _document = document; _changed = changed;
        _dialogs = dialogs; _canEdit = canEdit ?? (() => true);
        Entries = new(document.Registry.Select(entry => new RegistryEntryViewModel(entry, Changed)));
        _selectedEntry = Entries.FirstOrDefault();
        AddCommand = new(Add);
        RemoveCommand = new(Remove, () => HasSelection);
        ImportCommand = new(Import, () => _dialogs is not null && _canEdit());
        Refresh();
    }

    public RegistryEntryViewModel? SelectedEntry
    {
        get => _selectedEntry;
        set
        {
            if (!SetProperty(ref _selectedEntry, value)) return;
            OnPropertyChanged(nameof(HasSelection)); OnPropertyChanged(nameof(SelectedComponent));
            RemoveCommand.RaiseCanExecuteChanged();
        }
    }

    public RegistryComponentChoice? SelectedComponent
    {
        get => HasSelection ? ComponentChoices.FirstOrDefault(choice =>
            string.Equals(choice.Id, SelectedEntry!.ComponentId, StringComparison.OrdinalIgnoreCase)) : null;
        set
        {
            // При обновлении ItemsSource WPF временно сбрасывает SelectedItem.
            // Общая запись представлена отдельным объектом с Id=null, а не null-выбором.
            if (value is null || SelectedEntry is null ||
                string.Equals(value.Id, SelectedEntry.ComponentId, StringComparison.OrdinalIgnoreCase)) return;
            SelectedEntry.ComponentId = value.Id;
            OnPropertyChanged();
        }
    }

    public void Refresh()
    {
        var choices = new List<RegistryComponentChoice> { new(null, "Для всех компонентов") };
        choices.AddRange(_document.Components.Select(component => new RegistryComponentChoice(component.Id, component.Name)));
        foreach (var entry in Entries)
            if (entry.ComponentId is { } id && !choices.Any(choice => string.Equals(choice.Id, id, StringComparison.OrdinalIgnoreCase)))
                choices.Add(new(id, $"Неизвестный компонент: {id}"));
        if (!choices.SequenceEqual(_componentChoices))
        {
            _componentChoices = choices;
            OnPropertyChanged(nameof(ComponentChoices));
        }
        OnPropertyChanged(nameof(SelectedComponent));
        ValidationMessage = string.Join("\n", RegistrySettingsValidation.Validate(_document).Select(issue => issue.Message));
        OnPropertyChanged(nameof(Summary));
    }

    private void Changed() { Refresh(); _changed(); }
    private void Import()
    {
        var path = _dialogs!.ChooseRegistryFile();
        if (path is null) return;
        try
        {
            // Сначала разбираем и проверяем весь файл. До завершения проверки модель не меняется.
            var imported = RegistryImportService.Load(path);
            var targets = new HashSet<string>(_document.Registry.Select(RegistryImportService.Target), StringComparer.OrdinalIgnoreCase);
            foreach (var entry in imported)
                if (!targets.Add(RegistryImportService.Target(entry.Setting)))
                    throw new RegistryImportException(entry.Line,
                        $"Параметр «{(entry.Setting.Name.Length == 0 ? "(по умолчанию)" : entry.Setting.Name)}» уже есть в проекте. Измените или удалите дубликат перед импортом.");
            var editors = imported.Select(entry => new RegistryEntryViewModel(entry.Setting, Changed)).ToList();
            _document.Registry.AddRange(imported.Select(entry => entry.Setting));
            foreach (var editor in editors) Entries.Add(editor);
            SelectedEntry = editors[0];
            ImportMessage = $"Добавлено записей: {editors.Count}. Файл: {Path.GetFileName(path)}. Привязка — для всех компонентов.";
            Changed();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or FormatException or System.Security.SecurityException)
        {
            ImportMessage = $"Импорт не выполнен: {ex.Message}";
            _dialogs.ShowError(ImportMessage);
        }
    }
    private void Add()
    {
        var number = Entries.Count + 1;
        while (Entries.Any(entry => string.Equals(entry.Name, $"Параметр {number}", StringComparison.OrdinalIgnoreCase))) number++;
        var setting = new RegistrySetting { Key = @"Software\MyProduct", Name = $"Параметр {number}" };
        _document.Registry.Add(setting);
        var entry = new RegistryEntryViewModel(setting, Changed);
        Entries.Add(entry); SelectedEntry = entry; Changed();
    }
    private void Remove()
    {
        if (SelectedEntry is not { } entry) return;
        var index = Entries.IndexOf(entry);
        _document.Registry.Remove(entry.Settings); Entries.Remove(entry);
        SelectedEntry = Entries.Count == 0 ? null : Entries[Math.Min(index, Entries.Count - 1)];
        Changed();
    }
}
