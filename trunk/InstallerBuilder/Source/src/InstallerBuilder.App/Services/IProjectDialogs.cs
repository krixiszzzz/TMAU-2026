namespace InstallerBuilder.App.Services;

public enum UnsavedChoice { Save, Discard, Cancel }

public interface IProjectDialogs
{
    string? OpenPath();
    string? SavePath(string? currentPath);
    string? ChooseSourceDirectory(string currentPath);
    string? ChooseMainFile(string sourceDirectory);
    string? ChooseLibraryFile(string sourceDirectory) => ChooseMainFile(sourceDirectory);
    string? ChooseAssociationExecutable(string sourceDirectory) => ChooseMainFile(sourceDirectory);
    string? ChooseIcon(string currentPath);
    string? ChooseImage(string title, string currentPath);
    string? ChooseLicenseText();
    string? ChooseRegistryFile();
    string? ChooseInstallerOutput();
    string? ChooseLogOutput();
    string? ChooseInventoryReportOutput();
    string? ChooseComparisonDirectory();
    UnsavedChoice ConfirmUnsaved();
    void ShowError(string message);
}
