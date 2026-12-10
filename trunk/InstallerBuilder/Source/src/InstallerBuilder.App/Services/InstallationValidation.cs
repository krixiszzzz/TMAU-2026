using System.IO;
using InstallerBuilder.App.Models;

namespace InstallerBuilder.App.Services;

public sealed record InstallationValidationResult(
    string DirectoryError, string SourceError, string MainFileError, string IconError, string DirectoryPreview)
{
    public bool HasErrors => DirectoryError.Length + SourceError.Length + MainFileError.Length + IconError.Length > 0;
}

public static class InstallationValidation
{
    public static InstallationValidationResult Validate(ProjectDocument document)
    {
        var settings = document.Installation;
        var target = settings.DefaultDirectory ?? "";
        var expanded = Environment.ExpandEnvironmentVariables(target);
        var directoryError = string.IsNullOrWhiteSpace(target) ? "Укажите путь установки." :
            expanded.Contains('%') ? "В пути есть неизвестная или незакрытая переменная %ИМЯ%." :
            !IsAbsolutePath(expanded) ? "Укажите полный путь, например %ProgramFiles%\\MyProduct." : "";

        var source = document.SourceDirectory;
        var sourceError = string.IsNullOrWhiteSpace(source) ? "" :
            !IsAbsolutePath(source) ? "Исходная папка должна иметь полный путь." :
            !Directory.Exists(source) ? "Исходная папка не найдена на этом компьютере." : "";

        var main = settings.MainFile ?? "";
        var shortcuts = settings.DesktopShortcut || settings.StartMenuShortcut || settings.QuickLaunchShortcut;
        var mainError = string.IsNullOrWhiteSpace(main)
            ? (shortcuts ? "Для ярлыков выберите главный файл или снимите все флажки ярлыков." : "")
            : string.IsNullOrWhiteSpace(source) ? "Сначала укажите исходную папку проекта." :
              !TryResolveMainFile(source, main, out var fullPath) ? "Укажите относительный путь к файлу внутри исходной папки." :
              !File.Exists(fullPath) ? "Главный файл не найден в исходной папке." : "";

        var icon = settings.IconPath ?? "";
        var iconError = string.IsNullOrWhiteSpace(icon) ? "" :
            !IsAbsolutePath(icon) ? "Укажите полный путь к файлу иконки." :
            !Path.GetExtension(icon).Equals(".ico", StringComparison.OrdinalIgnoreCase) ? "Выберите иконку с расширением .ico." :
            !File.Exists(icon) ? "Файл иконки не найден на этом компьютере." : "";

        return new(directoryError, sourceError, mainError, iconError,
            directoryError.Length == 0 ? $"На этом компьютере: {expanded}" : "");
    }

    private static bool IsAbsolutePath(string path) => !HasInvalidCharacters(path) && Path.IsPathFullyQualified(path);

    private static bool HasInvalidCharacters(string path) =>
        path.Any(c => char.IsControl(c) || "<>\"|?*".Contains(c)) ||
        path.Select((c, i) => (c, i)).Any(x => x.c == ':' && x.i != 1);

    // Проверка границы папки по нормализованному пути, а не по строковому префиксу.
    // Политика символьных ссылок и принадлежность компонентам проверяются движком перед сборкой.
    public static bool TryResolveMainFile(string source, string relativePath, out string fullPath)
    {
        fullPath = "";
        if (!IsAbsolutePath(source) || string.IsNullOrWhiteSpace(relativePath) ||
            HasInvalidCharacters(relativePath) || relativePath.Contains(':') || Path.IsPathRooted(relativePath)) return false;
        try
        {
            var root = Path.GetFullPath(source);
            var candidate = Path.GetFullPath(Path.Combine(root, relativePath));
            var relative = Path.GetRelativePath(root, candidate);
            if (relative == "." || relative == ".." || relative.StartsWith("..\\") ||
                relative.StartsWith("../") || Path.IsPathRooted(relative)) return false;
            fullPath = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }
}
