using System.IO;

namespace InstallerBuilder.SetupStub.Services;

// Повторная установка не должна терять историю первой. Новые данные дополняют
// прежний журнал; для совпавших целей остаются самые ранние резервные значения.
public static class InstallRecordMerger
{
    public static InstallRecord Merge(InstallRecord? previous, InstallRecord current)
    {
        if (previous is null) return current;
        if (!previous.InstallDirectory.Equals(current.InstallDirectory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Прежний журнал установки относится к другой папке.");
        if (!previous.ProductCode.Equals(current.ProductCode, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("В папке уже установлен другой продукт. Выберите другую папку установки.");

        var files = previous.Files.ToDictionary(file => file.RelativePath, StringComparer.OrdinalIgnoreCase);
        foreach (var file in current.Files) files[file.RelativePath] = file;
        var registry = MergeRegistry(previous.Registry, current.Registry);

        return new InstallRecord
        {
            ProductCode = current.ProductCode,
            Name = current.Name,
            Version = current.Version,
            Publisher = current.Publisher,
            InstallDirectory = current.InstallDirectory,
            MainFile = string.IsNullOrWhiteSpace(current.MainFile) ? previous.MainFile : current.MainFile,
            InstallDate = current.InstallDate,
            UninstallerPath = current.UninstallerPath,
            TotalBytes = files.Values.Sum(file => file.Size),
            Files = files.Values.OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase).ToList(),
            Shortcuts = Union(previous.Shortcuts, current.Shortcuts),
            Libraries = Union(previous.Libraries, current.Libraries),
            Registry = registry,
            CreatedKeys = Union(previous.CreatedKeys, current.CreatedKeys),
            CreatedDirectories = Union(previous.CreatedDirectories, current.CreatedDirectories)
        };
    }

    private static List<string> Union(IEnumerable<string> first, IEnumerable<string> second)
        => first.Concat(second).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static List<RegistryBackup> MergeRegistry(IEnumerable<RegistryBackup> previous,
        IEnumerable<RegistryBackup> current)
    {
        var merged = new List<RegistryBackup>();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var backup in previous.Concat(current))
        {
            var target = $"{backup.Hive}\0{backup.Key}\0{backup.Name}";
            if (targets.Add(target)) merged.Add(backup);
        }
        return merged;
    }
}
