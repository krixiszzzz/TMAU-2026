using System.IO;
using System.Text.RegularExpressions;
using InstallerBuilder.App.Models;

namespace InstallerBuilder.App.Services;

public enum IssueSeverity { Error, Warning }

public sealed record ValidationIssue(string Code, string Section, string Message, IssueSeverity Severity = IssueSeverity.Error)
{
    public string SeverityLabel => Severity == IssueSeverity.Error ? "Ошибка" : "Предупреждение";
}

public sealed record ProjectValidationReport(IReadOnlyList<ValidationIssue> Issues)
{
    public int ErrorCount => Issues.Count(i => i.Severity == IssueSeverity.Error);
    public int WarningCount => Issues.Count(i => i.Severity == IssueSeverity.Warning);
    public bool HasErrors => ErrorCount > 0;
}

// Только чтение и диагностика. Применение системных действий остаётся задачей установщика.
public sealed class ProjectValidationService
{
    public ProjectValidationReport Validate(ProjectDocument project, CancellationToken cancellationToken = default)
    {
        var issues = new List<ValidationIssue>();
        void Error(string code, string section, string message) => issues.Add(new(code, section, message));
        void Warning(string code, string section, string message) => issues.Add(new(code, section, message, IssueSeverity.Warning));
        cancellationToken.ThrowIfCancellationRequested();
        if (project.SchemaVersion != 1) Error("SCHEMA", "Проект", "Версия формата проекта не поддерживается.");
        if (string.IsNullOrWhiteSpace(project.Metadata.Name)) Error("NAME", "Проект", "Укажите название продукта.");
        if (string.IsNullOrWhiteSpace(project.Metadata.Version)) Error("VERSION", "Проект", "Укажите версию продукта.");
        if (!string.IsNullOrWhiteSpace(project.Metadata.Website) &&
            (!Uri.TryCreate(project.Metadata.Website, UriKind.Absolute, out var website) || website.Scheme is not ("http" or "https")))
            Error("WEBSITE", "Проект", "Адрес сайта должен начинаться с http:// или https://.");

        var installation = InstallationValidation.Validate(project);
        if (installation.DirectoryError.Length > 0) Error("INSTALL_PATH", "Установка и ярлыки", installation.DirectoryError);
        if (string.IsNullOrWhiteSpace(project.SourceDirectory)) Error("SOURCE", "Файлы и компоненты", "Выберите исходную папку в разделе «Файлы и компоненты».");
        else if (installation.SourceError.Length > 0) Error("SOURCE", "Файлы и компоненты", installation.SourceError);
        if (installation.MainFileError.Length > 0) Error("MAIN_FILE", "Установка и ярлыки", installation.MainFileError);
        if (installation.IconError.Length > 0) Error("ICON", "Установка и ярлыки", installation.IconError);

        if (project.Appearance.Theme is not ("System" or "Light" or "Dark")) Error("THEME", "Оформление", "Выберите поддерживаемую тему.");
        if (!Regex.IsMatch(project.Appearance.AccentColor ?? "", "^#[0-9a-fA-F]{6}$")) Error("COLOR", "Оформление", "Основной цвет должен иметь формат #RRGGBB.");
        var images = new ImagePreviewService();
        var banner = images.Load(project.Appearance.BannerPath);
        var logo = images.Load(project.Appearance.HeaderImagePath);
        if (banner.Error.Length > 0) Error("BANNER", "Оформление", "Баннер: " + banner.Error);
        if (logo.Error.Length > 0) Error("LOGO", "Оформление", "Логотип: " + logo.Error);

        cancellationToken.ThrowIfCancellationRequested();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<(string ComponentId, string Path, bool IsDirectory, bool Required)>();
        if (project.Components.Count == 0) Error("COMPONENTS", "Файлы и компоненты", "Добавьте хотя бы один компонент и назначьте ему файлы или папки в разделе «Файлы и компоненты».");
        foreach (var component in project.Components)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(component.Id) || !ids.Add(component.Id)) Error("COMPONENT_ID", "Файлы и компоненты", "ID компонентов должны быть непустыми и уникальными.");
            if (string.IsNullOrWhiteSpace(component.Name)) Error("COMPONENT_NAME", "Файлы и компоненты", "Укажите название каждого компонента.");
            if (component.RelativePaths.Count == 0) Error("COMPONENT_EMPTY", "Файлы и компоненты", $"В компоненте «{component.Name}» нет файлов или папок.");
            foreach (var path in component.RelativePaths)
            {
                if (!ComponentPaths.TryResolve(project.SourceDirectory, path, out var fullPath))
                {
                    Error("COMPONENT_PATH", "Файлы и компоненты", $"Недопустимый путь в компоненте «{component.Name}»: {path}");
                    continue;
                }
                var directory = Directory.Exists(fullPath);
                if (!directory && !File.Exists(fullPath)) Error("COMPONENT_MISSING", "Файлы и компоненты", $"Не найдено содержимое компонента «{component.Name}»: {path}");
                else entries.Add((component.Id, fullPath, directory, component.Required));
            }
        }
        for (var i = 0; i < entries.Count; i++)
            for (var j = i + 1; j < entries.Count; j++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ComponentPaths.Overlaps(entries[i].Path, entries[j].Path))
                    Error("COMPONENT_OVERLAP", "Файлы и компоненты", $"Пересекаются назначения: {entries[i].Path} и {entries[j].Path}. Каждый путь должен входить только в одно назначение; разделите корень и необязательные папки.");
            }
        if (!string.IsNullOrWhiteSpace(project.Installation.MainFile) &&
            InstallationValidation.TryResolveMainFile(project.SourceDirectory, project.Installation.MainFile, out var main))
        {
            var owners = entries.Where(e => e.Path.Equals(main, StringComparison.OrdinalIgnoreCase) || (e.IsDirectory && ComponentPaths.Covers(e.Path, main))).ToList();
            if (owners.Count == 0) Error("MAIN_NOT_PACKAGED", "Файлы и компоненты", "Главный файл не включён ни в один компонент.");
            else if (!owners.Any(e => e.Required) && (project.Installation.DesktopShortcut || project.Installation.StartMenuShortcut || project.Installation.QuickLaunchShortcut))
                Warning("MAIN_OPTIONAL", "Установка и ярлыки", "Главный файл входит только в необязательные компоненты. Установщик должен учитывать это при создании ярлыков.");
        }

        issues.AddRange(RegistrySettingsValidation.Validate(project, cancellationToken));
        issues.AddRange(EnvironmentSettingsValidation.Validate(project, cancellationToken));
        issues.AddRange(SystemIntegrationValidation.Validate(project, cancellationToken));
        if (project.Registry.Count + project.Environment.Count + project.RegisteredLibraries.Count + project.FileAssociations.Count > 0)
            Warning("SYSTEM_ACTIONS", "Окружение", "Системные действия требуют дополнительной проверки в движке: типы данных, права, конфликты, откат и удаление.");
        if (!string.IsNullOrWhiteSpace(project.SourceDirectory) && installation.SourceError.Length == 0)
        {
            var inventory = new PackageInventoryService().Scan(project, cancellationToken);
            if (inventory.UnassignedCount > 0)
                Warning("UNASSIGNED_FILES", "Файлы и компоненты", $"Найдено файлов без компонента: {inventory.UnassignedCount}. Они не попадут в установщик. Посмотрите вкладку «Проверка состава» в разделе «Файлы и компоненты».");
            foreach (var issue in inventory.Issues)
                issues.Add(new("PACKAGE_SCAN", "Файлы и компоненты", issue.Description,
                    issue.BlocksBuild ? IssueSeverity.Error : IssueSeverity.Warning));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(issues);
    }

}
