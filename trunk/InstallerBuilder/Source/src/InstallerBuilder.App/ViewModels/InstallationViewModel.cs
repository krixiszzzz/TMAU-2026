using System.IO;
using InstallerBuilder.App.Infrastructure;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;

namespace InstallerBuilder.App.ViewModels;

public sealed class InstallationViewModel : ObservableObject
{
    private readonly ProjectDocument _document;
    private readonly IProjectDialogs _dialogs;
    private readonly Action _changed;
    private InstallationSettings Settings => _document.Installation;
    public InstallationValidationResult Validation { get; private set; }

    public InstallationViewModel(ProjectDocument document, IProjectDialogs dialogs, Action changed)
    {
        _document = document;
        _dialogs = dialogs;
        _changed = changed;
        Validation = InstallationValidation.Validate(document);
        BrowseSourceCommand = new RelayCommand(BrowseSource);
        BrowseMainFileCommand = new RelayCommand(BrowseMainFile);
        BrowseIconCommand = new RelayCommand(() =>
        {
            var path = _dialogs.ChooseIcon(IconPath);
            if (path is not null) IconPath = path;
        });
    }

    public string DefaultDirectory { get => Settings.DefaultDirectory; set { if (Settings.DefaultDirectory == value) return; Settings.DefaultDirectory = value; Changed(); } }
    public string SourceDirectory { get => _document.SourceDirectory; set { if (_document.SourceDirectory == value) return; _document.SourceDirectory = value; Changed(); } }
    public string MainFile { get => Settings.MainFile; set { if (Settings.MainFile == value) return; Settings.MainFile = value; Changed(); } }
    public string IconPath { get => Settings.IconPath; set { if (Settings.IconPath == value) return; Settings.IconPath = value; Changed(); } }
    public bool DesktopShortcut { get => Settings.DesktopShortcut; set { if (Settings.DesktopShortcut == value) return; Settings.DesktopShortcut = value; Changed(); } }
    public bool StartMenuShortcut { get => Settings.StartMenuShortcut; set { if (Settings.StartMenuShortcut == value) return; Settings.StartMenuShortcut = value; Changed(); } }
    public bool QuickLaunchShortcut { get => Settings.QuickLaunchShortcut; set { if (Settings.QuickLaunchShortcut == value) return; Settings.QuickLaunchShortcut = value; Changed(); } }

    public RelayCommand BrowseSourceCommand { get; }
    public RelayCommand BrowseMainFileCommand { get; }
    public RelayCommand BrowseIconCommand { get; }

    public void Refresh()
    {
        Validation = InstallationValidation.Validate(_document);
        OnPropertyChanged(string.Empty);
    }

    private void Changed() => _changed();

    private void BrowseSource()
    {
        var path = _dialogs.ChooseSourceDirectory(SourceDirectory);
        if (path is not null) SourceDirectory = path;
    }

    private void BrowseMainFile()
    {
        var source = SourceDirectory;
        if (!Directory.Exists(source))
        {
            source = _dialogs.ChooseSourceDirectory(source);
            if (source is null) return;
        }
        var path = _dialogs.ChooseMainFile(source);
        if (path is null) return;
        var relative = Path.GetRelativePath(source, path);
        if (!InstallationValidation.TryResolveMainFile(source, relative, out _))
        {
            _dialogs.ShowError("Главный файл должен находиться внутри выбранной исходной папки.");
            return;
        }
        // Исходную папку меняем только после успешного выбора файла: отмена не изменяет проект.
        SourceDirectory = source;
        MainFile = relative;
    }
}
