using System.Windows;
using Microsoft.Win32;
using System.IO;

namespace InstallerBuilder.App.Services;

public sealed class ProjectDialogs(Window owner) : IProjectDialogs
{
    private const string Filter = "Проект установщика (*.installer.json)|*.installer.json|JSON (*.json)|*.json";
    public string? OpenPath()
    {
        var dialog = new OpenFileDialog { Filter = Filter, Title = "Открыть проект" };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }
    public string? SavePath(string? currentPath)
    {
        var dialog = new SaveFileDialog
        {
            Filter = Filter, DefaultExt = ".installer.json", AddExtension = true,
            FileName = currentPath ?? "Project.installer.json", Title = "Сохранить проект"
        };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }
    public string? ChooseSourceDirectory(string currentPath)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Выберите папку с файлами проекта",
            InitialDirectory = Directory.Exists(currentPath) ? currentPath : ""
        };
        return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
    }
    public string? ChooseMainFile(string sourceDirectory)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Главный файл внутри исходной папки",
            InitialDirectory = Directory.Exists(sourceDirectory) ? sourceDirectory : "",
            Filter = "Программы и сценарии (*.exe;*.bat;*.cmd)|*.exe;*.bat;*.cmd|Все файлы (*.*)|*.*"
        };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }
    public string? ChooseLibraryFile(string sourceDirectory) => ChooseIntegrationFile(sourceDirectory,
        "Библиотека для регистрации из состава проекта", "Библиотеки COM (*.dll;*.ocx)|*.dll;*.ocx");
    public string? ChooseAssociationExecutable(string sourceDirectory) => ChooseIntegrationFile(sourceDirectory,
        "EXE для открытия файлов из состава проекта", "Приложения (*.exe)|*.exe");
    private string? ChooseIntegrationFile(string sourceDirectory, string title, string filter)
    {
        var dialog = new OpenFileDialog
        {
            Title = title, Filter = filter, CheckFileExists = true, Multiselect = false,
            InitialDirectory = Directory.Exists(sourceDirectory) ? sourceDirectory : ""
        };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }
    public string? ChooseIcon(string currentPath)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Иконка будущего установщика",
            Filter = "Иконка Windows (*.ico)|*.ico",
            FileName = File.Exists(currentPath) ? currentPath : ""
        };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }
    public string? ChooseImage(string title, string currentPath)
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = "Изображения (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp",
            FileName = File.Exists(currentPath) ? currentPath : ""
        };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }
    public string? ChooseLicenseText()
    {
        var dialog = new OpenFileDialog { Title = "Лицензия или Readme", Filter = "Текст (*.txt)|*.txt" };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }
    public string? ChooseInstallerOutput()
    {
        var dialog = new SaveFileDialog { Title = "Сохранить установщик", Filter = "Установщик (*.exe)|*.exe", DefaultExt = ".exe", FileName = "Setup.exe" };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }
    public string? ChooseRegistryFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Импорт записей из .reg в проект",
            Filter = "Файл реестра (*.reg)|*.reg|Все файлы (*.*)|*.*",
            CheckFileExists = true, Multiselect = false
        };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }
    public string? ChooseLogOutput()
    {
        var dialog = new SaveFileDialog { Title = "Сохранить журнал", Filter = "Журнал (*.log)|*.log", DefaultExt = ".log", FileName = "build.log" };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }
    public string? ChooseInventoryReportOutput()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Сохранить отчёт о составе", Filter = "Текстовый отчёт (*.txt)|*.txt",
            DefaultExt = ".txt", AddExtension = true, FileName = "package-report.txt"
        };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }
    public string? ChooseComparisonDirectory()
    {
        var dialog = new OpenFolderDialog { Title = "Папка с полной копией всех компонентов" };
        return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
    }
    public UnsavedChoice ConfirmUnsaved() => MessageBox.Show(owner,
        "Сохранить изменения текущего проекта?", "Несохранённые изменения",
        MessageBoxButton.YesNoCancel, MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => UnsavedChoice.Save,
            MessageBoxResult.No => UnsavedChoice.Discard,
            _ => UnsavedChoice.Cancel
        };
    public void ShowError(string message) => MessageBox.Show(owner, message,
        "Ошибка настройки проекта", MessageBoxButton.OK, MessageBoxImage.Error);
}
