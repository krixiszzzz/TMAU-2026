using System.IO;
using System.Runtime.InteropServices;

namespace InstallerBuilder.SetupStub.Services;

// Ярлыки создаются через WScript.Shell (COM), без сторонних библиотек.
public static class ShortcutService
{
    public static void Create(string shortcutPath, string targetPath, string workingDirectory, string description)
    {
        var directory = Path.GetDirectoryName(shortcutPath)
            ?? throw new InvalidDataException("Не удалось определить папку ярлыка.");
        Directory.CreateDirectory(directory);
        var type = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("Компонент WScript.Shell недоступен.");
        object? shell = null;
        object? link = null;
        try
        {
            shell = Activator.CreateInstance(type)
                ?? throw new InvalidOperationException("Не удалось создать WScript.Shell.");
            dynamic dynamicShell = shell;
            link = dynamicShell.CreateShortcut(shortcutPath);
            dynamic dynamicLink = link;
            dynamicLink.TargetPath = targetPath;
            dynamicLink.WorkingDirectory = workingDirectory;
            dynamicLink.Description = description;
            dynamicLink.IconLocation = targetPath + ",0";
            dynamicLink.Save();
        }
        finally
        {
            if (link is not null && Marshal.IsComObject(link)) Marshal.FinalReleaseComObject(link);
            if (shell is not null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
        }
    }

    public static void Delete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Путь ярлыка мог быть уже удалён пользователем.
        }
    }
}
