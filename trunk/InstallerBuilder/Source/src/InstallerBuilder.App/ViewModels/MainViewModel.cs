using InstallerBuilder.App.Infrastructure;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Collections.ObjectModel;
namespace InstallerBuilder.App.ViewModels;
public sealed record RecentProjectItem(string Path, RelayCommand OpenCommand)
{
    public string Label => System.IO.Path.GetFileName(Path).Replace("_", "__");
}
public sealed record WorkspaceSection(string Number, string Title, string Description, bool IsMetadata = false, bool IsInstallation = false, bool IsAppearance = false, bool IsBuild = false, bool IsComponents = false, bool IsRegistry = false, bool IsEnvironment = false, bool IsIntegration = false)
{
    public string Label => $"{Number}   {Title}";
    public bool IsPlaceholder => !IsMetadata && !IsInstallation && !IsAppearance && !IsBuild && !IsComponents && !IsRegistry && !IsEnvironment && !IsIntegration;
}
public sealed class MainViewModel : ObservableObject
{
    public IReadOnlyList<WorkspaceSection> Sections { get; } =
    [
        new("01", "Проект", "Основная информация о будущем установщике.", true),
        new("02", "Файлы и компоненты", "Распределите файлы и папки по обязательным и необязательным компонентам.", IsComponents: true),
        new("03", "Оформление", "Настройте внешний вид будущего мастера установки.", IsAppearance: true),
        new("04", "Установка и ярлыки", "Настройте путь установки, главный файл, иконку и ярлыки.", IsInstallation: true),
        new("05", "Реестр", "Настройте записи HKCU/HKLM, типы значений и привязки к компонентам.", IsRegistry: true),
        new("06", "Окружение", "Настройте переменные пользователя, системы и добавление каталогов в PATH.", IsEnvironment: true),
        new("07", "Интеграция", "Настройте регистрацию DLL/OCX и открытие файлов через вашу программу.", IsIntegration: true),
        new("08", "Сборка", "Проверьте настройки проекта и просмотрите журнал операций.", IsBuild: true)
    ];
    private WorkspaceSection _selectedSection;
    private readonly ProjectFileService _files;
    private readonly IProjectDialogs _dialogs;
    private readonly IInstallerBuildEngine? _engine;
    private readonly IRecentProjectsStore? _recentStore;
    private readonly Func<ProjectDocument> _demoFactory;
    private readonly List<string> _recentPaths = [];
    private string _historyNotice = "";
    private ProjectDocument _document = new();
    private string _savedSnapshot;
    private string? _currentPath;
    public ProjectDocument Document => _document;
    public ProjectMetadata Project => _document.Metadata;
    public InstallationViewModel Installation { get; private set; }
    public AppearanceViewModel Appearance { get; private set; }
    public ComponentsViewModel Components { get; private set; }
    public RegistryViewModel Registry { get; private set; }
    public EnvironmentViewModel Environment { get; private set; }
    public SystemIntegrationViewModel Integration { get; private set; }
    public BuildViewModel Build { get; private set; }
    public bool CanEdit => !Build.IsBusy;
    public string? CurrentPath => _currentPath;
    public bool IsDirty => _files.Serialize(Document) != _savedSnapshot;
    public string WindowTitle => $"{(IsDirty ? "* " : "")}{Project.Name} — Конструктор установщиков";
    public string FileStatus => $"{(_currentPath ?? "Новый проект без файла")} · {(IsDirty ? "Есть несохранённые изменения" : "Нет изменений")}";
    public RelayCommand NewCommand { get; }
    public RelayCommand OpenCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand SaveAsCommand { get; }
    public RelayCommand ClearRecentProjectsCommand { get; }
    public RelayCommand OpenDemoCommand { get; }
    public ObservableCollection<RecentProjectItem> RecentProjects { get; } = [];
    public bool HasRecentProjects => RecentProjects.Count > 0;
    public string HistoryNotice { get => _historyNotice; private set => SetProperty(ref _historyNotice, value); }

    public MainViewModel(IProjectDialogs dialogs, ProjectFileService? files = null, IInstallerBuildEngine? engine = null,
        IRecentProjectsStore? recentStore = null, Func<ProjectDocument>? demoFactory = null)
    {
        _dialogs = dialogs;
        _files = files ?? new ProjectFileService();
        _engine = engine;
        _recentStore = recentStore;
        _demoFactory = demoFactory ?? (() => new DemoProjectService().CreateFull(DemoProjectService.DefaultFullDemoDirectory));
        _savedSnapshot = _files.Serialize(Document);
        _selectedSection = Sections[0];
        Installation = new InstallationViewModel(Document, dialogs, NotifyDocumentChanged);
        Appearance = new AppearanceViewModel(Document, dialogs, NotifyDocumentChanged);
        Components = new ComponentsViewModel(Document, dialogs, NotifyDocumentChanged);
        Registry = new RegistryViewModel(Document, NotifyDocumentChanged, dialogs, () => CanEdit);
        Environment = new EnvironmentViewModel(Document, NotifyDocumentChanged, () => CanEdit);
        Integration = new SystemIntegrationViewModel(Document, dialogs, NotifyDocumentChanged, () => CanEdit);
        Build = CreateBuildViewModel();
        Project.PropertyChanged += MetadataChanged;
        NewCommand = new RelayCommand(NewProject, () => CanEdit);
        OpenCommand = new RelayCommand(OpenProject, () => CanEdit);
        SaveCommand = new RelayCommand(() => SaveProject(), () => CanEdit);
        SaveAsCommand = new RelayCommand(() => SaveProject(saveAs: true), () => CanEdit);
        OpenDemoCommand = new RelayCommand(OpenDemo, () => CanEdit);
        ClearRecentProjectsCommand = new RelayCommand(() =>
        {
            var previous = _recentPaths.ToArray();
            _recentPaths.Clear();
            if (!PersistRecentProjects()) _recentPaths.AddRange(previous);
            PublishRecentProjects();
        }, () => CanEdit && HasRecentProjects);
        try { if (_recentStore is not null) _recentPaths.AddRange(_recentStore.Load()); }
        catch (Exception ex) when (IsFileError(ex)) { HistoryNotice = $"Не удалось прочитать список недавних проектов: {ex.Message}"; }
        PublishRecentProjects();
    }

    // Редакторы будущих разделов вызывают этот метод после изменения общей модели.
    public void NotifyDocumentChanged()
    {
        Installation.Refresh();
        Appearance.Refresh();
        Components.Refresh();
        Registry.Refresh();
        Environment.Refresh();
        Integration.Refresh();
        Build.Invalidate();
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(FileStatus));
    }

    private void MetadataChanged(object? sender, PropertyChangedEventArgs e) => NotifyDocumentChanged();

    public bool ConfirmDiscardChanges()
    {
        if (Build.IsBusy) { Build.Cancel(); return false; }
        if (!IsDirty) return true;
        return _dialogs.ConfirmUnsaved() switch
        {
            UnsavedChoice.Save => SaveProject(),
            UnsavedChoice.Discard => true,
            _ => false
        };
    }

    private void ReplaceDocument(ProjectDocument document, string? path, bool isDraft = false)
    {
        Components.Inventory.Cancel();
        Project.PropertyChanged -= MetadataChanged;
        _document = document;
        _currentPath = path;
        _savedSnapshot = _files.Serialize(isDraft ? new ProjectDocument() : document);
        Installation = new InstallationViewModel(document, _dialogs, NotifyDocumentChanged);
        Appearance = new AppearanceViewModel(document, _dialogs, NotifyDocumentChanged);
        Components = new ComponentsViewModel(document, _dialogs, NotifyDocumentChanged);
        Registry = new RegistryViewModel(document, NotifyDocumentChanged, _dialogs, () => CanEdit);
        Environment = new EnvironmentViewModel(document, NotifyDocumentChanged, () => CanEdit);
        Integration = new SystemIntegrationViewModel(document, _dialogs, NotifyDocumentChanged, () => CanEdit);
        Build.PropertyChanged -= BuildStateChanged;
        Build = CreateBuildViewModel();
        Project.PropertyChanged += MetadataChanged;
        OnPropertyChanged(nameof(Document));
        OnPropertyChanged(nameof(Project));
        OnPropertyChanged(nameof(Installation));
        OnPropertyChanged(nameof(Appearance));
        OnPropertyChanged(nameof(Components));
        OnPropertyChanged(nameof(Registry));
        OnPropertyChanged(nameof(Environment));
        OnPropertyChanged(nameof(Integration));
        OnPropertyChanged(nameof(Build));
        OnPropertyChanged(nameof(CurrentPath));
        NotifyDocumentChanged();
    }

    private void NewProject()
    {
        if (ConfirmDiscardChanges()) ReplaceDocument(new ProjectDocument(), null);
    }

    private void OpenDemo()
    {
        try
        {
            var document = _demoFactory();
            if (ConfirmDiscardChanges())
            {
                ReplaceDocument(document, null, isDraft: true);
                SelectedSection = Sections.First(section => section.IsComponents);
            }
        }
        catch (Exception ex) when (IsFileError(ex)) { _dialogs.ShowError($"Не удалось открыть демонстрационный проект.\n{ex.Message}"); }
    }

    private void OpenProject()
    {
        var path = _dialogs.OpenPath();
        if (path is null) return;
        OpenProject(path);
    }

    private void OpenProject(string path)
    {
        if (!CanEdit) return;
        try
        {
            // Сначала читаем и проверяем файл, не затрагивая текущую работу.
            _files.Load(path);
            // При сохранении текущей сессии выбранный файл мог измениться.
            if (ConfirmDiscardChanges())
            {
                ReplaceDocument(_files.Load(path), path);
                RememberProject(path);
            }
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            _dialogs.ShowError($"Не удалось открыть проект.\n{ex.Message}");
        }
    }

    public bool SaveProject(bool saveAs = false)
    {
        if (!CanEdit) return false;
        var path = saveAs || _currentPath is null ? _dialogs.SavePath(_currentPath) : _currentPath;
        if (path is null) return false;
        try
        {
            _files.Save(path, Document);
            _currentPath = path;
            _savedSnapshot = _files.Serialize(Document);
            OnPropertyChanged(nameof(CurrentPath));
            OnPropertyChanged(nameof(IsDirty));
            OnPropertyChanged(nameof(WindowTitle));
            OnPropertyChanged(nameof(FileStatus));
            RememberProject(path);
            return true;
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            _dialogs.ShowError($"Не удалось сохранить проект.\n{ex.Message}");
            return false;
        }
    }

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or JsonException or NotSupportedException or ArgumentException or System.Security.SecurityException;
    private void RememberProject(string path)
    {
        var fullPath = Path.GetFullPath(path);
        _recentPaths.RemoveAll(item => item.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
        _recentPaths.Insert(0, fullPath);
        if (_recentPaths.Count > RecentProjectsService.MaximumCount)
            _recentPaths.RemoveRange(RecentProjectsService.MaximumCount, _recentPaths.Count - RecentProjectsService.MaximumCount);
        PublishRecentProjects(); PersistRecentProjects();
    }
    private void PublishRecentProjects()
    {
        RecentProjects.Clear();
        foreach (var path in _recentPaths)
        {
            var recentPath = path;
            RecentProjects.Add(new(recentPath, new RelayCommand(() => OpenProject(recentPath), () => CanEdit)));
        }
        OnPropertyChanged(nameof(HasRecentProjects));
        ClearRecentProjectsCommand.RaiseCanExecuteChanged();
    }
    private bool PersistRecentProjects()
    {
        try { _recentStore?.Save(_recentPaths); HistoryNotice = ""; return true; }
        catch (Exception ex) when (IsFileError(ex))
        { HistoryNotice = $"Не удалось сохранить список недавних проектов: {ex.Message}"; return false; }
    }
    private BuildViewModel CreateBuildViewModel()
    {
        var build = new BuildViewModel(() => _files.CreateSnapshot(Document), _dialogs, _engine);
        build.PropertyChanged += BuildStateChanged;
        return build;
    }
    private void BuildStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(CanEdit));
        Registry.ImportCommand.RaiseCanExecuteChanged();
        Environment.RefreshAvailability();
        Integration.RefreshAvailability();
        NewCommand?.RaiseCanExecuteChanged();
        OpenCommand?.RaiseCanExecuteChanged();
        SaveCommand?.RaiseCanExecuteChanged();
        SaveAsCommand?.RaiseCanExecuteChanged();
        OpenDemoCommand?.RaiseCanExecuteChanged();
        ClearRecentProjectsCommand?.RaiseCanExecuteChanged();
        foreach (var item in RecentProjects) item.OpenCommand.RaiseCanExecuteChanged();
    }
    public WorkspaceSection SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (value is not null && SetProperty(ref _selectedSection, value) && value.IsAppearance)
                Appearance.Refresh();
        }
    }
}
