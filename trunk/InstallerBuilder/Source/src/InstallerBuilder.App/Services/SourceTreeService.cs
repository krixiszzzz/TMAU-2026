using System.IO;

namespace InstallerBuilder.App.Services;

public sealed record SourceEntry(string Name, string RelativePath, bool IsDirectory, bool IsLink = false);
public sealed record SourceDirectoryListing(IReadOnlyList<SourceEntry> Entries, string Error = "");

public sealed class SourceTreeService
{
    // Читается только один уровень. Вложенные папки раскрываются по запросу;
    // junction/symlink не обходятся, расширения файлов не фильтруются.
    public SourceDirectoryListing ReadDirectory(string source, string relative)
    {
        try
        {
            if (!ComponentPaths.TryResolve(source, relative, out var directory) || !Directory.Exists(directory))
                return new([], "Папка не найдена. Проверьте исходный путь и обновите дерево.");
            if (ComponentPaths.HasLinkInPath(source, directory))
                return new([], "Просмотр символических ссылок и junction не поддерживается.");
            var entries = new DirectoryInfo(directory).EnumerateFileSystemInfos()
                .Select(item => new SourceEntry(item.Name, Path.GetRelativePath(source, item.FullName),
                    (item.Attributes & FileAttributes.Directory) != 0,
                    (item.Attributes & FileAttributes.ReparsePoint) != 0))
                .OrderByDescending(item => item.IsDirectory)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToList();
            return new(entries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or NotSupportedException or System.Security.SecurityException)
        {
            return new([], $"Не удалось прочитать папку: {ex.Message}");
        }
    }
}
