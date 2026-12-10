using System.IO;
using System.Security.Cryptography;
using System.Text;
using InstallerBuilder.App.Models;
using InstallerBuilder.Package;

namespace InstallerBuilder.App.Services;

public sealed record SetupPackagePlan(
    SetupManifest Manifest,
    IReadOnlyList<PackageSourceFile> Payload,
    IReadOnlyList<PackageSourceFile> Branding,
    string? IconPath);

// Собирает независимый снимок проекта в план пакета: какие файлы и оформление
// попадут в Setup.exe. Проверка путей и ссылок повторяется здесь, а не только в GUI.
public static class SetupPackagePlanner
{
    public static SetupPackagePlan Create(ProjectDocument project, CancellationToken cancellationToken = default,
        Action<int, string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        cancellationToken.ThrowIfCancellationRequested();
        var report = new ProjectValidationService().Validate(project, cancellationToken);
        if (report.HasErrors)
        {
            var details = string.Join(Environment.NewLine,
                report.Issues.Where(issue => issue.Severity == IssueSeverity.Error)
                    .Take(8).Select(issue => $"[{issue.Code}] {issue.Message}"));
            throw new InvalidDataException("Проект не прошёл проверку движка:" + Environment.NewLine + details);
        }

        var source = Path.GetFullPath(project.SourceDirectory);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException($"Исходная папка не найдена: {source}");
        progress?.Invoke(5, "Поиск назначенных файлов…");

        var assignments = new List<(string Path, bool Directory, string Id)>();
        foreach (var component in project.Components)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(component.Id))
                throw new InvalidDataException("У компонента пустой ID.");
            foreach (var relative in component.RelativePaths)
            {
                if (!ComponentPaths.TryResolve(source, relative, out var full))
                    throw new InvalidDataException($"Недопустимый путь компонента «{component.Name}»: {relative}");
                if (ComponentPaths.HasLinkInPath(source, full))
                    throw new InvalidDataException($"Ссылки и junction не поддерживаются: {relative}");
                if (Directory.Exists(full)) assignments.Add((full, true, component.Id));
                else if (File.Exists(full)) assignments.Add((full, false, component.Id));
                else throw new FileNotFoundException($"Не найдено содержимое компонента «{component.Name}»: {relative}", full);
            }
        }

        for (var i = 0; i < assignments.Count; i++)
            for (var j = i + 1; j < assignments.Count; j++)
                if (ComponentPaths.Overlaps(assignments[i].Path, assignments[j].Path))
                    throw new InvalidDataException(
                        $"Пересекаются назначения компонентов: {assignments[i].Path} и {assignments[j].Path}. " +
                        "Каждый путь должен входить только в один компонент.");

        var files = new Dictionary<string, (string Relative, string Full, string ComponentId, long Size)>(StringComparer.OrdinalIgnoreCase);
        foreach (var assignment in assignments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!assignment.Directory)
            {
                AddFile(assignment.Path, assignment.Id, source, files);
                continue;
            }
            var pending = new Stack<string>();
            pending.Push(assignment.Path);
            while (pending.TryPop(out var directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException($"Ссылка или junction не поддерживается: {path}");
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
                    else AddFile(path, assignment.Id, source, files);
                }
            }
        }

        progress?.Invoke(25, $"Файлов в пакете: {files.Count}. Расчёт SHA-256…");
        var payload = new List<PackageSourceFile>(files.Count);
        var manifestFiles = new List<SetupFile>(files.Count);
        var index = 0;
        foreach (var file in files.Values.OrderBy(item => item.Relative, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fingerprint = FileFingerprintService.Compute(file.Full, cancellationToken);
            manifestFiles.Add(new SetupFile
            {
                Path = file.Relative,
                ComponentId = file.ComponentId,
                Size = fingerprint.SizeBytes,
                Sha256 = fingerprint.Sha256
            });
            payload.Add(new PackageSourceFile(file.Relative, file.Full));
            index++;
            if (index % 24 == 0) progress?.Invoke(25 + (int)(35.0 * index / Math.Max(1, files.Count)),
                $"Подготовлено файлов: {index} из {files.Count}…");
        }

        cancellationToken.ThrowIfCancellationRequested();
        foreach (var entry in project.Environment)
        {
            if (entry.Scope is not ("User" or "Machine"))
                throw new InvalidDataException($"Неизвестная область переменной окружения: {entry.Scope}");
        }
        foreach (var entry in project.FileAssociations)
        {
            if (!ComponentPaths.TryResolve(source, entry.ExecutableRelativePath, out var executable) ||
                !File.Exists(executable))
                throw new InvalidDataException($"Исполняемый файл ассоциации не найден: {entry.ExecutableRelativePath}");
        }

        var branding = new List<PackageSourceFile>();
        var appearance = project.Appearance;
        var banner = AddBranding(appearance.BannerPath, "banner", new[] { ".png", ".jpg", ".jpeg", ".bmp" }, source, branding);
        var logo = AddBranding(appearance.HeaderImagePath, "logo", new[] { ".png", ".jpg", ".jpeg", ".bmp" }, source, branding);
        var icon = AddBranding(project.Installation.IconPath, "app", new[] { ".ico" }, source, branding);
        if (!string.IsNullOrWhiteSpace(project.Installation.IconPath))
            SetupIconValidator.Validate(Path.GetFullPath(project.Installation.IconPath));

        var manifest = new SetupManifest
        {
            SchemaVersion = 1,
            ProductCode = StableProductCode(project.Metadata.Name, project.Metadata.Publisher),
            Name = project.Metadata.Name.Trim(),
            Version = project.Metadata.Version.Trim(),
            Publisher = project.Metadata.Publisher ?? "",
            Website = project.Metadata.Website ?? "",
            InstallDirectory = project.Installation.DefaultDirectory,
            MainFile = string.IsNullOrWhiteSpace(project.Installation.MainFile)
                ? "" : PackagePath.NormalizeRelative(project.Installation.MainFile),
            DesktopShortcut = project.Installation.DesktopShortcut,
            StartMenuShortcut = project.Installation.StartMenuShortcut,
            QuickLaunchShortcut = project.Installation.QuickLaunchShortcut,
            TotalBytes = manifestFiles.Sum(file => file.Size),
            Appearance = new SetupAppearance
            {
                Theme = appearance.Theme,
                AccentColor = appearance.AccentColor,
                WelcomeText = appearance.WelcomeText ?? "",
                LicenseText = appearance.LicenseText ?? "",
                BannerFile = banner ?? "",
                LogoFile = logo ?? "",
                IconFile = icon ?? ""
            },
            Components = project.Components.Select(component => new SetupComponent
            {
                Id = component.Id,
                Name = component.Name,
                Required = component.Required,
                SelectedByDefault = component.Required || component.SelectedByDefault
            }).ToList(),
            Files = manifestFiles,
            Registry = project.Registry.Select(entry => new SetupRegistryEntry
            {
                Hive = entry.Hive,
                Key = entry.Key,
                Name = entry.Name,
                Kind = entry.Kind,
                Value = entry.Value,
                ComponentId = entry.ComponentId
            }).ToList(),
            Environment = project.Environment.Select(entry => new SetupEnvironmentEntry
            {
                Name = entry.Name,
                Value = entry.Value,
                Scope = entry.Scope,
                AppendToPath = entry.AppendToPath,
                ComponentId = entry.ComponentId
            }).ToList(),
            Associations = project.FileAssociations.Select(entry => new SetupAssociation
            {
                Extension = entry.Extension,
                Description = entry.Description,
                ExecutableRelativePath = entry.ExecutableRelativePath,
                ComponentId = entry.ComponentId
            }).ToList(),
            Libraries = project.RegisteredLibraries.Select(library => NormalizeLibrary(library, source))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList()
        };

        progress?.Invoke(65, "Пакет подготовлен к сжатию.");
        return new(manifest, payload, branding,
            icon is null ? null : Path.GetFullPath(project.Installation.IconPath));
    }

    private static void AddFile(string path, string componentId, string source,
        Dictionary<string, (string Relative, string Full, string ComponentId, long Size)> files)
    {
        var relative = PackagePath.ToPackagePath(Path.GetRelativePath(source, path));
        if (files.TryGetValue(relative, out var existing))
        {
            if (!existing.ComponentId.Equals(componentId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Файл назначен разным компонентам: {relative}");
            return;
        }
        files.Add(relative, (relative, Path.GetFullPath(path), componentId, new FileInfo(path).Length));
    }

    private static string? AddBranding(string? path, string name, string[] extensions, string source,
        List<PackageSourceFile> branding)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FileNotFoundException("Файл оформления не найден.", full);
        var extension = Path.GetExtension(full).ToLowerInvariant();
        if (!extensions.Contains(extension))
            throw new InvalidDataException($"Неподдерживаемый формат файла оформления: {path}");
        if (ComponentPaths.HasLinkInPath(Path.GetPathRoot(full) ?? source, full))
            throw new InvalidDataException($"Ссылка в пути к файлу оформления не поддерживается: {path}");
        var entryName = name + extension;
        branding.Add(new PackageSourceFile(entryName, full));
        return entryName;
    }

    private static string NormalizeLibrary(string library, string source)
    {
        if (string.IsNullOrWhiteSpace(library)) throw new InvalidDataException("Пустой путь библиотеки для regsvr32.");
        var full = Path.IsPathFullyQualified(library)
            ? Path.GetFullPath(library)
            : Path.GetFullPath(Path.Combine(source, library));
        var relative = Path.GetRelativePath(source, full);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) || Path.IsPathRooted(relative))
            throw new InvalidDataException($"Библиотека находится вне исходной папки: {library}");
        if (!File.Exists(full)) throw new FileNotFoundException($"Библиотека для регистрации не найдена: {library}", full);
        return PackagePath.ToPackagePath(relative);
    }

    private static string StableProductCode(string name, string publisher)
    {
        var seed = Encoding.UTF8.GetBytes($"InstallerBuilder|{name.Trim().ToLowerInvariant()}|{(publisher ?? "").Trim().ToLowerInvariant()}");
        var hash = SHA256.HashData(seed);
        var bytes = hash[..16];
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes).ToString("D");
    }
}
