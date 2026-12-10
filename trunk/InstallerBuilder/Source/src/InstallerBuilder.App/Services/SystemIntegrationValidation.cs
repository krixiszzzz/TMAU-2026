using System.IO;
using InstallerBuilder.App.Models;
using InstallerBuilder.Package;

namespace InstallerBuilder.App.Services;

public sealed record SystemIntegrationFile(string RelativePath, string FullPath, IReadOnlyList<ComponentSettings> Components);

// Общая проверка редактора и сборки; не загружает библиотеки и не меняет реестр.
public static class SystemIntegrationValidation
{
    public static IReadOnlyList<ValidationIssue> Validate(ProjectDocument project, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var issues = new List<ValidationIssue>();
        void Error(string code, string message) => issues.Add(new(code, "Интеграция", message));
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < project.RegisteredLibraries.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = project.RegisteredLibraries[index];
            if (!TryFile(project, path, true, out var file, out var message, allowAbsolute: true))
                Error("LIBRARY_FILE", $"Библиотека {index + 1}: {message}");
            else if (!libraries.Add(file.RelativePath))
                Error("LIBRARY_DUPLICATE", $"Библиотека {index + 1}: файл уже добавлен для регистрации: {path}");
        }
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var progIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < project.FileAssociations.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = project.FileAssociations[index];
            var prefix = $"Ассоциация {index + 1}: ";
            var extension = entry.Extension ?? "";
            if (extension.Length is < 2 or > 255 || extension[0] != '.' ||
                !extension.Skip(1).All(c => char.IsLetterOrDigit(c) || c is '_' or '-'))
                Error("ASSOCIATION_EXTENSION", prefix + "укажите одно расширение: точка, буквы, цифры, _ или -, например .myfile.");
            else
            {
                if (!extensions.Add(extension))
                    Error("ASSOCIATION_DUPLICATE", prefix + "это расширение уже настроено, в том числе в другом компоненте.");
                // Движок заменяет знаки на '_' в суффиксе ProgID: .a-b и .a_b
                // иначе перезаписали бы команду открытия друг друга.
                var suffix = new string(extension[1..].Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
                if (!progIds.Add(suffix) && !issues.Any(i => i.Code == "ASSOCIATION_DUPLICATE" && i.Message.StartsWith(prefix)))
                    Error("ASSOCIATION_CONFLICT", prefix + "расширение конфликтует с другим именем обработчика (например .a-b и .a_b).");
            }
            if (entry.Description is null || entry.Description.Length > 32766 || entry.Description.Contains('\0'))
                Error("ASSOCIATION_DESCRIPTION", prefix + "описание должно быть текстом без NUL длиной до 32766 символов.");
            var component = entry.ComponentId is null ? null : project.Components.FirstOrDefault(c =>
                string.Equals(c.Id, entry.ComponentId, StringComparison.OrdinalIgnoreCase));
            if (entry.ComponentId is not null && component is null)
                Error("ACTION_COMPONENT", prefix + $"неизвестный компонент: {entry.ComponentId}");
            if (!TryFile(project, entry.ExecutableRelativePath, false, out var executable, out var error))
                Error("ASSOCIATION_FILE", prefix + error);
            else if (component is not null && !executable.Components[0].Required &&
                     !string.Equals(executable.Components[0].Id, component.Id, StringComparison.OrdinalIgnoreCase))
                Error("ASSOCIATION_COMPONENT", prefix + "EXE находится в другом необязательном компоненте. Выберите компонент EXE или общее действие.");
        }
        return issues;
    }

    public static bool TryFile(ProjectDocument project, string? path, bool library, out SystemIntegrationFile file,
        out string message, bool allowAbsolute = false)
    {
        file = null!;
        message = "";
        try
        {
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("укажите файл внутри исходной папки проекта.");
            if (!Path.IsPathFullyQualified(project.SourceDirectory) || !Directory.Exists(project.SourceDirectory))
                throw new InvalidDataException("сначала выберите существующую исходную папку в разделе «Файлы и компоненты».");
            var source = Path.GetFullPath(project.SourceDirectory);
            var full = allowAbsolute && Path.IsPathFullyQualified(path)
                ? Path.GetFullPath(path)
                : PackagePath.CombineUnderRoot(source, path);
            var relative = PackagePath.ToPackagePath(Path.GetRelativePath(source, full));
            PackagePath.EnsureNoReparsePoints(source, full);
            if (!File.Exists(full)) throw new InvalidDataException("файл не найден в исходной папке: " + path);
            var extension = Path.GetExtension(full);
            if (library ? !extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".ocx", StringComparison.OrdinalIgnoreCase)
                        : !extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(library ? "выберите файл DLL или OCX." : "выберите исполняемый файл EXE.");
            var owners = project.Components.Where(c => c.RelativePaths.Any(p =>
                    ComponentPaths.TryResolve(source, p, out var assigned) &&
                    (assigned.Equals(full, StringComparison.OrdinalIgnoreCase) || Directory.Exists(assigned) && ComponentPaths.Covers(assigned, full))))
                .DistinctBy(c => c.Id, StringComparer.OrdinalIgnoreCase).ToArray();
            if (owners.Length != 1)
                throw new InvalidDataException("файл должен входить ровно в один компонент. Назначьте его в разделе «Файлы и компоненты».");
            file = new(relative, full, owners);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                                       or System.Security.SecurityException)
        {
            message = ex.Message;
            return false;
        }
    }
}
