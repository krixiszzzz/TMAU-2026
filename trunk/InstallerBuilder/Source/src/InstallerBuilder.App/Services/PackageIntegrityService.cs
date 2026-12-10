using System.IO;

namespace InstallerBuilder.App.Services;

public sealed record PackageIntegrityReport(int CheckedCount, int MatchingCount, IReadOnlyList<PackageScanIssue> Issues)
{
    public bool Passed => CheckedCount > 0 && Issues.Count == 0;
}

public interface IPackageIntegrityVerifier
{
    PackageIntegrityReport Compare(PackageInventoryReport inventory, string directory, CancellationToken token = default);
}

public sealed class PackageIntegrityService : IPackageIntegrityVerifier
{
    // Сравнивается полная копия всех назначенных компонентов; лишние файлы не удаляются.
    public PackageIntegrityReport Compare(PackageInventoryReport inventory, string directory, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!inventory.HasCompleteHashes || inventory.AssignedCount == 0)
            return new(0, 0, [new(".", "Сначала выполните полную проверку состава с SHA-256 и назначенными файлами.")]);
        if (!ComponentPaths.TryResolve(directory, ".", out var root) || !Directory.Exists(root))
            return new(0, 0, [new(".", "Папка для сравнения не найдена.")]);
        var issues = new List<PackageScanIssue>();
        var checkedCount = 0;
        var matching = 0;
        foreach (var file in inventory.Files.Where(file => file.IsAssigned))
        {
            token.ThrowIfCancellationRequested();
            checkedCount++;
            try
            {
                if (!ComponentPaths.TryResolve(root, file.RelativePath, out var path))
                { issues.Add(new(file.RelativePath, "Недопустимый относительный путь.")); continue; }
                if (!File.Exists(path))
                { issues.Add(new(file.RelativePath, "Файл отсутствует.")); continue; }
                if (ComponentPaths.HasLinkInPath(root, path))
                { issues.Add(new(file.RelativePath, "Ссылка или junction не проверяются.")); continue; }
                var fingerprint = FileFingerprintService.Compute(path, token);
                if (fingerprint.SizeBytes != file.SizeBytes || !fingerprint.Sha256.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                    issues.Add(new(file.RelativePath, "Содержимое отличается от исходного файла."));
                else matching++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or System.Security.SecurityException)
            { issues.Add(new(file.RelativePath, $"Не удалось прочитать: {ex.Message}")); }
        }
        token.ThrowIfCancellationRequested();
        return new(checkedCount, matching, issues);
    }
}
