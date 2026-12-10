using System.IO;
using System.Text.Json;

namespace InstallerBuilder.App.Services;

public interface IRecentProjectsStore
{
    IReadOnlyList<string> Load();
    void Save(IReadOnlyList<string> paths);
}

// История принадлежит профилю пользователя и не входит в формат проекта.
public sealed class RecentProjectsService(string filePath) : IRecentProjectsStore
{
    public const int MaximumCount = 10;
    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "InstallerBuilder", "recent-projects.json");

    public IReadOnlyList<string> Load()
    {
        string json;
        try { json = File.ReadAllText(filePath); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return []; }
        var paths = JsonSerializer.Deserialize<List<string?>>(json) ?? throw new InvalidDataException("Список недавних проектов пуст или повреждён.");
        return Normalize(paths);
    }

    public void Save(IReadOnlyList<string> paths)
    {
        var fullPath = Path.GetFullPath(filePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        AtomicTextFile.Write(fullPath, JsonSerializer.Serialize(Normalize(paths), new JsonSerializerOptions { WriteIndented = true }));
    }

    private static IReadOnlyList<string> Normalize(IEnumerable<string?> paths)
    {
        var result = new List<string>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) continue;
            try
            {
                var fullPath = Path.GetFullPath(path);
                if (!result.Contains(fullPath, StringComparer.OrdinalIgnoreCase)) result.Add(fullPath);
                if (result.Count == MaximumCount) break;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { }
        }
        return result;
    }
}
