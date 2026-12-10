using System.IO;
using InstallerBuilder.App.Models;

namespace InstallerBuilder.App.Services;

public sealed record PackageFile(string RelativePath, long SizeBytes, IReadOnlyList<string> ComponentNames, string Sha256 = "")
{
    public bool IsAssigned => ComponentNames.Count > 0;
    public string Assignment => IsAssigned ? string.Join(", ", ComponentNames) : "Не назначен";
    public string SizeLabel => $"{SizeBytes:N0} Б";
    public string HashLabel => Sha256.Length > 0 ? Sha256 : "—";
}

public sealed record PackageScanIssue(string RelativePath, string Message, bool BlocksBuild = true)
{
    public string Description => $"{RelativePath}: {Message}";
}

public sealed record PackageInventoryReport(IReadOnlyList<PackageFile> Files, IReadOnlyList<PackageScanIssue> Issues, bool HashesRequested = false)
{
    public int AssignedCount => Files.Count(file => file.IsAssigned);
    public int UnassignedCount => Files.Count - AssignedCount;
    public bool IsComplete => Issues.Count == 0;
    public long TotalBytes => Files.Sum(file => file.SizeBytes);
    public bool HasCompleteHashes => HashesRequested && IsComplete && Files.All(file => file.Sha256.Length == 64 && file.Sha256.All(Uri.IsHexDigit));
}

public interface IPackageInventoryScanner
{
    PackageInventoryReport Scan(ProjectDocument project, CancellationToken cancellationToken = default);
    PackageInventoryReport ScanWithHashes(ProjectDocument project, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Этот сканер не поддерживает SHA-256.");
}

public sealed class PackageInventoryService : IPackageInventoryScanner
{
    public PackageInventoryReport Scan(ProjectDocument project, CancellationToken cancellationToken = default) => ScanCore(project, false, cancellationToken);
    public PackageInventoryReport ScanWithHashes(ProjectDocument project, CancellationToken cancellationToken = default) => ScanCore(project, true, cancellationToken);

    private static PackageInventoryReport ScanCore(ProjectDocument project, bool hashes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var files = new List<PackageFile>();
        var issues = new List<PackageScanIssue>();
        var assignments = new List<(string Path, bool Directory, string Id, string Name)>();
        var source = project.SourceDirectory;
        if (!ComponentPaths.TryResolve(source, ".", out var root) || !Directory.Exists(root))
            return new(files, [new(".", "Исходная папка не найдена. Выберите существующую папку.")], hashes);

        foreach (var component in project.Components)
            foreach (var relative in component.RelativePaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ComponentPaths.TryResolve(root, relative, out var full) || (!File.Exists(full) && !Directory.Exists(full)))
                    issues.Add(new(relative, $"Назначение компонента «{component.Name}» недоступно или находится вне исходной папки."));
                else assignments.Add((full, Directory.Exists(full), component.Id, component.Name));
            }

        bool AffectsAssignment(string path) => assignments.Any(a => ComponentPaths.Overlaps(a.Path, path));
        void ReadProblem(string path, string message) => issues.Add(new(Path.GetRelativePath(root, path), message, AffectsAssignment(path)));

        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Повторная проверка нужна и при извлечении папки из очереди:
                // junction/symlink нельзя обходить даже при назначенном родителе.
                if (ComponentPaths.HasLinkInPath(root, directory))
                { ReadProblem(directory, "Ссылка или junction пропущены; обход ссылок не поддерживается."); continue; }
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var attributes = File.GetAttributes(path);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        { ReadProblem(path, "Ссылка или junction пропущены; обход ссылок не поддерживается."); continue; }
                        if ((attributes & FileAttributes.Directory) != 0) { pending.Push(path); continue; }
                        var owners = assignments.Where(a => a.Path.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                                (a.Directory && ComponentPaths.Covers(a.Path, path)))
                            .DistinctBy(a => a.Id, StringComparer.OrdinalIgnoreCase).Select(a => a.Name).ToList();
                        var fingerprint = hashes ? FileFingerprintService.Compute(path, cancellationToken) : null;
                        files.Add(new(Path.GetRelativePath(root, path), fingerprint?.SizeBytes ?? new FileInfo(path).Length, owners, fingerprint?.Sha256 ?? ""));
                    }
                    catch (Exception ex) when (IsReadError(ex)) { ReadProblem(path, $"Не удалось прочитать файл или папку: {ex.Message}"); }
                }
            }
            catch (Exception ex) when (IsReadError(ex)) { ReadProblem(directory, $"Не удалось прочитать папку полностью: {ex.Message}"); }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(files.OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase).ToList(), issues, hashes);
    }

    private static bool IsReadError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or System.Security.SecurityException;
}
