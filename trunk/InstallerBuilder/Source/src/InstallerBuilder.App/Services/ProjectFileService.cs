using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using InstallerBuilder.App.Models;

namespace InstallerBuilder.App.Services;

public sealed class ProjectFileService
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public string Serialize(ProjectDocument project) => JsonSerializer.Serialize(project, Options);
    public ProjectDocument CreateSnapshot(ProjectDocument project) =>
        JsonSerializer.Deserialize<ProjectDocument>(Serialize(project), Options)!;

    public ProjectDocument Load(string path)
    {
        var json = File.ReadAllText(path);
        // Версию проверяем до чтения полей: будущий формат нельзя молча перезаписать.
        using var data = JsonDocument.Parse(json);
        if (data.RootElement.ValueKind != JsonValueKind.Object ||
            !data.RootElement.TryGetProperty("schemaVersion", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1)
            throw new InvalidDataException("Неизвестная или отсутствующая версия формата проекта. Поддерживается версия 1.");

        var project = JsonSerializer.Deserialize<ProjectDocument>(json, Options)
            ?? throw new InvalidDataException("Файл проекта пуст.");
        if (project.Metadata is null || project.Appearance is null || project.Installation is null ||
            project.Components is null || project.Registry is null || project.Environment is null ||
            project.RegisteredLibraries is null || project.FileAssociations is null ||
            project.SourceDirectory is null ||
            project.Components.Any(c => c is null || c.RelativePaths is null || c.RelativePaths.Any(p => p is null)) ||
            project.Registry.Any(r => r is null) || project.Environment.Any(e => e is null) ||
            project.FileAssociations.Any(a => a is null) || project.RegisteredLibraries.Any(p => p is null))
            throw new InvalidDataException("Файл содержит пустые разделы или элементы проекта.");
        return project;
    }

    public void Save(string path, ProjectDocument project)
    {
        var fullPath = Path.GetFullPath(path);
        var tempPath = Path.Combine(Path.GetDirectoryName(fullPath)!, $".{Guid.NewGuid():N}.tmp");
        try
        {
            // Запись в соседний временный файл защищает старую сессию при ошибке записи.
            File.WriteAllText(tempPath, Serialize(project));
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }
}
