using System.IO;

namespace InstallerBuilder.Package;

// Относительные пути пакета всегда используют "/" и не могут выйти за корень.
public static class PackagePath
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string NormalizeRelative(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) throw new InvalidDataException("Пустой относительный путь в пакете.");
        var value = relative.Replace('\\', '/');
        if (value.StartsWith('/') || value.Contains(':') || value.Contains('\0'))
            throw new InvalidDataException($"Недопустимый относительный путь в пакете: {relative}");
        var parts = value.Split('/');
        foreach (var part in parts)
        {
            if (part.Length == 0 || part is "." or "..")
                throw new InvalidDataException($"Недопустимый относительный путь в пакете: {relative}");
            if (part.EndsWith(' ') || part.EndsWith('.'))
                throw new InvalidDataException($"Имя файла не должно заканчиваться пробелом или точкой: {relative}");
            if (part.Any(c => c < 32 || "<>\"|?*".Contains(c)))
                throw new InvalidDataException($"Недопустимый символ в имени файла: {relative}");
            var stem = part.Split('.')[0];
            if (ReservedNames.Contains(stem))
                throw new InvalidDataException($"Зарезервированное имя файла Windows: {relative}");
        }
        return string.Join('/', parts);
    }

    public static string CombineUnderRoot(string root, string relative)
    {
        var normalized = NormalizeRelative(relative);
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));
        var check = Path.GetRelativePath(fullRoot, fullPath);
        if (check == ".." || check.StartsWith(".." + Path.DirectorySeparatorChar) || Path.IsPathRooted(check))
            throw new InvalidDataException($"Путь выходит за пределы папки установки: {relative}");
        return fullPath;
    }

    public static string ToPackagePath(string relative) => NormalizeRelative(relative).Replace('\\', '/');

    // Проверяет всю существующую цепочку от корня диска до назначения.
    // Родитель папки установки тоже может быть junction, поэтому начинать
    // проверку с самой папки недостаточно. Новые каталоги проверяются повторно
    // после создания.
    public static void EnsureNoReparsePoints(string root, string path)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullPath = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(fullRoot, fullPath);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) || Path.IsPathRooted(relative))
            throw new InvalidDataException($"Путь выходит за пределы папки установки: {path}");

        var pathRoot = Path.GetPathRoot(fullPath)
            ?? throw new InvalidDataException($"Не удалось определить корень пути: {path}");
        var current = pathRoot;
        if (IsReparsePoint(current))
            throw new InvalidDataException($"Ссылка или junction в корне пути: {current}");
        foreach (var segment in fullPath[pathRoot.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!Directory.Exists(current) && !File.Exists(current)) break;
            if (IsReparsePoint(current))
                throw new InvalidDataException($"Ссылка или junction в пути установки: {current}");
        }
    }

    public static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or ArgumentException)
        {
            return false;
        }
    }
}
