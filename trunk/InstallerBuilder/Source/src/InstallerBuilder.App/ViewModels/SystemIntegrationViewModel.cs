using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using InstallerBuilder.App.Infrastructure;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;

namespace InstallerBuilder.App.ViewModels;

public sealed class IntegrationComponentChoice(string? id, string label) : ObservableObject
{
    private string _label = label;
    public string? Id { get; } = id;
    public string Label { get => _label; internal set => SetProperty(ref _label, value); }
}

public sealed class LibraryEntryViewModel(string path, Action changed, Func<bool> canEdit) : ObservableObject
{
    private string _path = path;
    private string _componentLabel = "";
    public string Path { get => _path; set { if (canEdit() && SetProperty(ref _path, value ?? "")) changed(); } }
    public string ComponentLabel { get => _componentLabel; internal set => SetProperty(ref _componentLabel, value); }
}

public sealed class AssociationEntryViewModel(FileAssociationSettings settings, Action changed, Func<bool> canEdit) : ObservableObject
{
    public FileAssociationSettings Settings { get; } = settings;
    public string Extension { get => Settings.Extension; set => Update(Settings.Extension, value, v => Settings.Extension = v); }
    public string Description { get => Settings.Description; set => Update(Settings.Description, value, v => Settings.Description = v); }
    public string ExecutableRelativePath { get => Settings.ExecutableRelativePath; set => Update(Settings.ExecutableRelativePath, value, v => Settings.ExecutableRelativePath = v); }
    public string? ComponentId
    {
        get => Settings.ComponentId;
        set { if (!canEdit() || Settings.ComponentId == value) return; Settings.ComponentId = value; OnPropertyChanged(); changed(); }
    }
    private void Update(string? old, string? value, Action<string> assign, [CallerMemberName] string? property = null)
    {
        value ??= "";
        if (!canEdit() || old == value) return;
        assign(value); OnPropertyChanged(property); changed();
    }
}

public sealed class SystemIntegrationViewModel : ObservableObject
{
    private readonly ProjectDocument _document;
    private readonly IProjectDialogs _dialogs;
    private readonly Action _changed;
    private readonly Func<bool> _canEdit;
    private LibraryEntryViewModel? _selectedLibrary;
    private AssociationEntryViewModel? _selectedAssociation;
    private string _libraryValidation = "", _associationValidation = "";
    public ObservableCollection<LibraryEntryViewModel> Libraries { get; }
    public ObservableCollection<AssociationEntryViewModel> Associations { get; }
    public ObservableCollection<IntegrationComponentChoice> ComponentChoices { get; } = [];
    public RelayCommand AddLibraryCommand { get; }
    public RelayCommand RemoveLibraryCommand { get; }
    public RelayCommand BrowseLibraryCommand { get; }
    public RelayCommand AddAssociationCommand { get; }
    public RelayCommand RemoveAssociationCommand { get; }
    public RelayCommand BrowseExecutableCommand { get; }
    public string LibraryValidationMessage { get => _libraryValidation; private set => SetProperty(ref _libraryValidation, value); }
    public string AssociationValidationMessage { get => _associationValidation; private set => SetProperty(ref _associationValidation, value); }
    public string Summary => $"Библиотек: {Libraries.Count} · Ассоциаций: {Associations.Count}";
    public bool HasLibrary => SelectedLibrary is not null;
    public bool HasAssociation => SelectedAssociation is not null;

    public SystemIntegrationViewModel(ProjectDocument document, IProjectDialogs dialogs, Action changed, Func<bool>? canEdit = null)
    {
        _document = document; _dialogs = dialogs; _changed = changed; _canEdit = canEdit ?? (() => true);
        Libraries = new(document.RegisteredLibraries.Select(p => new LibraryEntryViewModel(p, LibrariesChanged, _canEdit)));
        Associations = new(document.FileAssociations.Select(a => new AssociationEntryViewModel(a, Changed, _canEdit)));
        _selectedLibrary = Libraries.FirstOrDefault(); _selectedAssociation = Associations.FirstOrDefault();
        AddLibraryCommand = new(AddLibrary, _canEdit);
        RemoveLibraryCommand = new(RemoveLibrary, () => _canEdit() && HasLibrary);
        BrowseLibraryCommand = new(() => Browse(true), () => _canEdit() && HasLibrary);
        AddAssociationCommand = new(AddAssociation, _canEdit);
        RemoveAssociationCommand = new(RemoveAssociation, () => _canEdit() && HasAssociation);
        BrowseExecutableCommand = new(() => Browse(false), () => _canEdit() && HasAssociation);
        Refresh();
    }
    public LibraryEntryViewModel? SelectedLibrary
    {
        get => _selectedLibrary;
        set { if (!SetProperty(ref _selectedLibrary, value)) return; OnPropertyChanged(nameof(HasLibrary)); RefreshAvailability(); }
    }
    public AssociationEntryViewModel? SelectedAssociation
    {
        get => _selectedAssociation;
        set
        {
            if (!SetProperty(ref _selectedAssociation, value)) return;
            OnPropertyChanged(nameof(HasAssociation)); OnPropertyChanged(nameof(SelectedComponent)); RefreshAvailability();
        }
    }
    public IntegrationComponentChoice? SelectedComponent
    {
        get => SelectedAssociation is { } entry ? ComponentChoices.FirstOrDefault(c => string.Equals(c.Id, entry.ComponentId, StringComparison.OrdinalIgnoreCase)) : null;
        set
        {
            if (value is null || SelectedAssociation is null || !_canEdit() ||
                string.Equals(value.Id, SelectedAssociation.ComponentId, StringComparison.OrdinalIgnoreCase)) return;
            SelectedAssociation.ComponentId = value.Id; OnPropertyChanged();
        }
    }
    public void Refresh()
    {
        var choices = new List<(string? Id, string Label)> { (null, "Общее действие (если установлен EXE)") };
        choices.AddRange(_document.Components.Select(c => ((string?)c.Id, c.Name)));
        foreach (var entry in Associations)
            if (entry.ComponentId is { } id && !choices.Any(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)))
                choices.Add((id, "Неизвестный компонент: " + id));
        // Сохраняем объекты и коллекцию: пересоздание сбрасывает видимый выбор ComboBox.
        foreach (var desired in choices)
        {
            var choice = ComponentChoices.FirstOrDefault(c => string.Equals(c.Id, desired.Id, StringComparison.OrdinalIgnoreCase));
            if (choice is null) ComponentChoices.Add(new(desired.Id, desired.Label));
            else choice.Label = desired.Label;
        }
        foreach (var stale in ComponentChoices.Where(c => !choices.Any(d => string.Equals(d.Id, c.Id, StringComparison.OrdinalIgnoreCase))).ToArray())
            ComponentChoices.Remove(stale);
        foreach (var entry in Libraries)
            entry.ComponentLabel = SystemIntegrationValidation.TryFile(_document, entry.Path, true, out var file, out var error, allowAbsolute: true)
                ? file.Components[0].Name : error;
        var issues = SystemIntegrationValidation.Validate(_document);
        LibraryValidationMessage = string.Join('\n', issues.Where(i => i.Code.StartsWith("LIBRARY_")).Select(i => i.Message));
        AssociationValidationMessage = string.Join('\n', issues.Where(i => !i.Code.StartsWith("LIBRARY_")).Select(i => i.Message));
        OnPropertyChanged(nameof(SelectedComponent)); OnPropertyChanged(nameof(Summary));
    }
    public void RefreshAvailability()
    {
        AddLibraryCommand.RaiseCanExecuteChanged(); RemoveLibraryCommand.RaiseCanExecuteChanged(); BrowseLibraryCommand.RaiseCanExecuteChanged();
        AddAssociationCommand.RaiseCanExecuteChanged(); RemoveAssociationCommand.RaiseCanExecuteChanged(); BrowseExecutableCommand.RaiseCanExecuteChanged();
    }
    private void Changed() { Refresh(); _changed(); }
    private void LibrariesChanged()
    {
        _document.RegisteredLibraries.Clear(); _document.RegisteredLibraries.AddRange(Libraries.Select(e => e.Path)); Changed();
    }
    private void AddLibrary()
    {
        var entry = new LibraryEntryViewModel("", LibrariesChanged, _canEdit);
        Libraries.Add(entry); SelectedLibrary = entry; LibrariesChanged();
    }
    private void RemoveLibrary()
    {
        if (SelectedLibrary is not { } entry) return;
        var index = Libraries.IndexOf(entry); Libraries.Remove(entry);
        SelectedLibrary = Libraries.Count == 0 ? null : Libraries[Math.Clamp(index, 0, Libraries.Count - 1)];
        LibrariesChanged();
    }
    private void AddAssociation()
    {
        var extension = ".myfile"; var suffix = 2;
        while (Associations.Any(e => string.Equals(e.Extension, extension, StringComparison.OrdinalIgnoreCase))) extension = ".myfile" + suffix++;
        var entry = new FileAssociationSettings { Extension = extension };
        _document.FileAssociations.Add(entry);
        var editor = new AssociationEntryViewModel(entry, Changed, _canEdit);
        Associations.Add(editor); SelectedAssociation = editor; Changed();
    }
    private void RemoveAssociation()
    {
        if (SelectedAssociation is not { } entry) return;
        var index = Associations.IndexOf(entry);
        _document.FileAssociations.Remove(entry.Settings); Associations.Remove(entry);
        SelectedAssociation = Associations.Count == 0 ? null : Associations[Math.Clamp(index, 0, Associations.Count - 1)]; Changed();
    }
    private void Browse(bool library)
    {
        var path = library ? _dialogs.ChooseLibraryFile(_document.SourceDirectory) : _dialogs.ChooseAssociationExecutable(_document.SourceDirectory);
        if (path is null || !_canEdit()) return;
        if (!SystemIntegrationValidation.TryFile(_document, path, library, out var file, out var error, allowAbsolute: true))
        { _dialogs.ShowError(error); return; }
        if (library && SelectedLibrary is not null) SelectedLibrary.Path = file.RelativePath;
        else if (!library && SelectedAssociation is not null) SelectedAssociation.ExecutableRelativePath = file.RelativePath;
    }
}
