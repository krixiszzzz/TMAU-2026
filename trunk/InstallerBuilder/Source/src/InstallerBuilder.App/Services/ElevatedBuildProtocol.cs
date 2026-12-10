using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using InstallerBuilder.App.Models;

namespace InstallerBuilder.App.Services;

// Обмен между обычным конструктором и его копией, запущенной через UAC.
public sealed class ElevatedBuildRequest
{
    public ProjectDocument Project { get; set; } = new();
    public string OutputFile { get; set; } = "";
    public string ResultFile { get; set; } = "";
}

public sealed class ElevatedBuildResult
{
    public bool Success { get; set; }
    public string OutputFile { get; set; } = "";
    public string Error { get; set; } = "";
}

public static class ElevatedBuildProtocol
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public static void Write<T>(string path, T value)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(value, Options));
            File.Move(temp, path, true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    public static T Read<T>(string path)
    {
        var value = JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options);
        return value ?? throw new InvalidDataException("Пустой запрос повышенных прав.");
    }
}
