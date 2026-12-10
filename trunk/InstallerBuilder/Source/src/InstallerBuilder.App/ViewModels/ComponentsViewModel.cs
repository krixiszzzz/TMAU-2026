using System.Collections.ObjectModel;
using System.IO;
using InstallerBuilder.App.Infrastructure;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;

namespace InstallerBuilder.App.ViewModels;

public sealed class ComponentItemViewModel(ComponentSettings settings, Action changed) : ObservableObject
{
    public ComponentSettings Settings { get; } = settings;
    public string Id => Settings.Id;
    public string Name
    {
        get => Settings.Name;
        set { if (Settings.Name == value) return; Settings.Name = value; OnPropertyChanged(); changed(); }
    }
    public bool Required
    {
        get => Settings.Required;
        set
        {
            if (Settings.Required == value) return;
            Settings.Required = value;
            if (value) Settings.SelectedByDefault = true;
            OnPropertyChanged(); OnPropertyChanged(nameof(SelectedByDefault)); OnPropertyChanged(nameof(CanChooseDefault));
            changed();
        }
    }
    public bool SelectedByDefault
    {
        get => Settings.Required || Settings.SelectedByDefault;
        set
        {
            if (Settings.Required || Settings.SelectedByDefault == value) return;
            Settings.SelectedByDefault = value; OnPropertyChanged(); changed();
        }
    }
    public bool CanChooseDefault => !Required;
    public ObservableCollection<string> Paths { get; } = new(settings.RelativePaths);
}

public sealed class SourceNodeViewModel : ObservableObject
{
    private readonly string _source;
    private readonly SourceTreeService _reader;
    private bool _loaded;
    private bool _loading;
    private bool _expanded;
    private string _error = "";
    public SourceEntry Entry { get; }
    public string DisplayName => Entry.Name + (Entry.IsLink ? " (ссылка)" : "");
    public string Kind => Entry.IsDirectory ? "Папка" : "Файл";
    public string Error { get => _error; private set => SetProperty(ref _error, value); }
    public bool IsExpanded { get => _expanded; set => SetProperty(ref _expanded, value); }
    public bool CanAssign => !Entry.IsLink && Entry.RelativePath.Length > 0;
    public ObservableCollection<SourceNodeViewModel> Children { get; } = [];

    public SourceNodeViewModel(string source, SourceEntry entry, SourceTreeService reader)
    {
        _source = source; Entry = entry; _reader = reader;
        if (entry.IsDirectory && !entry.IsLink)
            Children.Add(new(source, new("Загрузка…", "", false), reader));
    }

    public async Task LoadAsync()
    {
        if (_loaded || _loading || !Entry.IsDirectory || Entry.IsLink) return;
        _loading = true;
        try
        {
            var listing = await Task.Run(() => _reader.ReadDirectory(_source, Entry.RelativePath));
            Children.Clear();
            foreach (var item in listing.Entries) Children.Add(new(_source, item, _reader));
            Error = listing.Error;
            _loaded = true;
        }
        finally { _loading = false; }
    }
}

public sealed class ComponentsViewModel : ObservableObject
{
    private readonly ProjectDocument _document;
    private readonly IProjectDialogs _dialogs;
    private readonly Action _changed;
    private readonly SourceTreeService _reader = new();
    private string _observedSource;
    private ComponentItemViewModel? _selectedComponent;
    private SourceNodeViewModel? _selectedNode;
    private string? _selectedPath;
    private string _message = "Выберите папку и распределите файлы по компонентам.";
    private int _treeVersion;
    private bool _loading;
    public ObservableCollection<ComponentItemViewModel> Components { get; }
    public ObservableCollection<SourceNodeViewModel> Roots { get; } = [];
    public PackageInventoryViewModel Inventory { get; }
    public RelayCommand AddComponentCommand { get; }
    public RelayCommand RemoveComponentCommand { get; }
    public RelayCommand AssignCommand { get; }
    public RelayCommand RemovePathCommand { get; }
    public AsyncRelayCommand BrowseSourceCommand { get; }
    public AsyncRelayCommand RefreshTreeCommand { get; }

    public ComponentsViewModel(ProjectDocument document, IProjectDialogs dialogs, Action changed)
    {
        _document = document; _dialogs = dialogs; _changed = changed;
        _observedSource = document.SourceDirectory;
        var projectFiles = new ProjectFileService();
        Inventory = new(() => projectFiles.CreateSnapshot(document), dialogs: dialogs);
        Components = new(document.Components.Select(item => new ComponentItemViewModel(item, changed)));
        _selectedComponent = Components.FirstOrDefault();
        AddComponentCommand = new(AddComponent);
        RemoveComponentCommand = new(RemoveComponent, () => SelectedComponent is not null);
        AssignCommand = new(Assign, () => SelectedComponent is not null && SelectedNode?.CanAssign == true);
        RemovePathCommand = new(RemovePath, () => SelectedComponent is not null && SelectedPath is not null);
        BrowseSourceCommand = new(async () =>
        {
            var source = _dialogs.ChooseSourceDirectory(SourceDirectory);
            if (source is null) return;
            SourceDirectory = source;
            await RefreshTreeAsync();
        }, () => !_loading);
        RefreshTreeCommand = new(RefreshTreeAsync, () => !_loading);
    }

    public string SourceDirectory
    {
        get => _document.SourceDirectory;
        set { if (_document.SourceDirectory == value) return; _document.SourceDirectory = value; Refresh(); _changed(); }
    }
    public string SourceError => InstallationValidation.Validate(_document).SourceError;
    public string Message { get => _message; private set => SetProperty(ref _message, value); }
    public bool HasSelectedComponent => SelectedComponent is not null;
    public ComponentItemViewModel? SelectedComponent
    {
        get => _selectedComponent;
        set
        {
            if (!SetProperty(ref _selectedComponent, value)) return;
            SelectedPath = null; OnPropertyChanged(nameof(HasSelectedComponent)); UpdateCommands();
        }
    }
    public SourceNodeViewModel? SelectedNode
    {
        get => _selectedNode;
        set { if (SetProperty(ref _selectedNode, value)) { OnPropertyChanged(nameof(SelectedSourcePath)); UpdateCommands(); } }
    }
    public string SelectedSourcePath => SelectedNode?.Entry.RelativePath ?? "Выберите файл или папку в дереве.";
    public string? SelectedPath
    {
        get => _selectedPath;
        set { if (SetProperty(ref _selectedPath, value)) UpdateCommands(); }
    }

    public void Refresh()
    {
        Inventory.Invalidate();
        if (_observedSource != SourceDirectory)
        {
            _observedSource = SourceDirectory;
            _treeVersion++;
            Roots.Clear(); SelectedNode = null;
            Message = "Исходная папка изменена. Обновите дерево и проверьте прежние назначения: они сохранены.";
        }
        OnPropertyChanged(nameof(SourceDirectory)); OnPropertyChanged(nameof(SourceError));
    }

    public Task EnsureTreeAsync() => Roots.Count == 0 && !_loading && !string.IsNullOrWhiteSpace(SourceDirectory)
        ? RefreshTreeAsync() : Task.CompletedTask;

    public async Task RefreshTreeAsync()
    {
        if (_loading) return;
        Inventory.Invalidate();
        var version = ++_treeVersion;
        var source = SourceDirectory;
        Roots.Clear(); SelectedNode = null;
        if (string.IsNullOrWhiteSpace(source) || SourceError.Length > 0)
        {
            Message = "Сначала выберите существующую исходную папку.";
            return;
        }
        _loading = true; UpdateCommands(); Message = "Чтение исходной папки…";
        try
        {
            var root = new SourceNodeViewModel(source, new("Вся исходная папка (.)", ".", true), _reader);
            await root.LoadAsync();
            // Результат чтения старого пути не должен подменить дерево нового проекта.
            if (version != _treeVersion || source != SourceDirectory) return;
            root.IsExpanded = true; Roots.Add(root);
            Message = root.Error.Length > 0 ? root.Error : "Дерево обновлено. Папка включает всё вложенное содержимое; ссылки не обходятся.";
        }
        finally { _loading = false; UpdateCommands(); }
    }

    private void AddComponent()
    {
        var index = Components.Count + 1;
        while (Components.Any(c => c.Name == $"Компонент {index}")) index++;
        var item = new ComponentSettings { Name = $"Компонент {index}" };
        _document.Components.Add(item);
        var editor = new ComponentItemViewModel(item, _changed);
        Components.Add(editor); SelectedComponent = editor;
        Message = "Компонент добавлен. Укажите имя и назначьте файлы из дерева.";
        _changed();
    }

    private void RemoveComponent()
    {
        if (SelectedComponent is not { } selected) return;
        var id = selected.Id;
        if (_document.Registry.Any(r => string.Equals(r.ComponentId, id, StringComparison.OrdinalIgnoreCase)) ||
            _document.Environment.Any(e => string.Equals(e.ComponentId, id, StringComparison.OrdinalIgnoreCase)) ||
            _document.FileAssociations.Any(a => string.Equals(a.ComponentId, id, StringComparison.OrdinalIgnoreCase)))
        {
            Message = "Компонент используется системными действиями. Сначала измените их привязки в разделах «Реестр», «Окружение» или «Интеграция».";
            return;
        }
        _document.Components.Remove(selected.Settings); Components.Remove(selected);
        SelectedComponent = Components.FirstOrDefault();
        Message = "Компонент удалён из проекта. Исходные файлы остаются на диске.";
        _changed();
    }

    private void Assign()
    {
        if (SelectedComponent is not { } selected || SelectedNode is not { CanAssign: true } node) return;
        try
        {
            if (!ComponentPaths.TryResolve(SourceDirectory, node.Entry.RelativePath, out var full) ||
                (!File.Exists(full) && !Directory.Exists(full)))
            { Message = "Файл или папка больше не доступны. Обновите дерево."; return; }
            if (ComponentPaths.HasLinkInPath(SourceDirectory, full))
            { Message = "Ссылки и junction нельзя назначать компонентам."; return; }
            foreach (var component in Components)
                foreach (var existing in component.Settings.RelativePaths)
                    if (ComponentPaths.TryResolve(SourceDirectory, existing, out var other) && ComponentPaths.Overlaps(full, other))
                    {
                        Message = $"Пересечение с «{component.Name}»: {existing}. Сначала уберите прежнее назначение. Для отдельных Docs не назначайте весь корень (.).";
                        return;
                    }
            var relative = Path.GetRelativePath(SourceDirectory, full);
            selected.Settings.RelativePaths.Add(relative); selected.Paths.Add(relative);
            Message = $"Добавлено в «{selected.Name}»: {relative}";
            _changed();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or NotSupportedException or System.Security.SecurityException)
        { Message = $"Не удалось назначить путь: {ex.Message}"; }
    }

    private void RemovePath()
    {
        if (SelectedComponent is not { } selected || SelectedPath is not { } path) return;
        selected.Settings.RelativePaths.Remove(path); selected.Paths.Remove(path); SelectedPath = null;
        Message = "Назначение убрано. Исходные файлы остаются на диске.";
        _changed();
    }

    private void UpdateCommands()
    {
        RemoveComponentCommand?.RaiseCanExecuteChanged(); AssignCommand?.RaiseCanExecuteChanged();
        RemovePathCommand?.RaiseCanExecuteChanged(); BrowseSourceCommand?.RaiseCanExecuteChanged(); RefreshTreeCommand?.RaiseCanExecuteChanged();
    }
}
