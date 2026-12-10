using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InstallerBuilder.SetupStub.Services;

// Журнал фактической установки. Хранится рядом с uninstall.exe и используется
// для полного удаления и восстановления прежних значений реестра/окружения.
public sealed class InstallRecord
{
    public int SchemaVersion { get; set; } = 1;
    public string ProductCode { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string InstallDirectory { get; set; } = "";
    public string MainFile { get; set; } = "";
    public string InstallDate { get; set; } = "";
    public string UninstallerPath { get; set; } = "";
    public long TotalBytes { get; set; }
    public List<InstalledFileRecord> Files { get; set; } = [];
    public List<string> Shortcuts { get; set; } = [];
    public List<string> Libraries { get; set; } = [];
    public List<RegistryBackup> Registry { get; set; } = [];
    public List<string> CreatedKeys { get; set; } = [];
    public List<string> CreatedDirectories { get; set; } = [];
}

public sealed class InstalledFileRecord
{
    public string RelativePath { get; set; } = "";
    public string ComponentId { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
}

public sealed class RegistryBackup
{
    public string Hive { get; set; } = "";
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Existed { get; set; }
    public string Kind { get; set; } = "";
    public string? StringValue { get; set; }
    public string[]? MultiValue { get; set; }
    public uint? DWordValue { get; set; }
    public ulong? QWordValue { get; set; }
    public byte[]? BinaryValue { get; set; }

    public static RegistryBackup Capture(string hive, string key, string name)
    {
        var backup = new RegistryBackup { Hive = hive, Key = key, Name = name };
        using var baseKey = RegistryWriter.OpenBase(hive);
        using var subKey = baseKey.OpenSubKey(key, false);
        if (subKey is null) return backup;
        try
        {
            backup.Existed = true;
            backup.Kind = subKey.GetValueKind(name).ToString();
            var value = subKey.GetValue(name, null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames);
            switch (backup.Kind)
            {
                case nameof(Microsoft.Win32.RegistryValueKind.String):
                case nameof(Microsoft.Win32.RegistryValueKind.ExpandString):
                    backup.StringValue = value as string ?? "";
                    break;
                case nameof(Microsoft.Win32.RegistryValueKind.MultiString):
                    backup.MultiValue = value as string[] ?? [];
                    break;
                case nameof(Microsoft.Win32.RegistryValueKind.DWord):
                    backup.DWordValue = value is int number ? unchecked((uint)number) : 0;
                    break;
                case nameof(Microsoft.Win32.RegistryValueKind.QWord):
                    backup.QWordValue = value is long longNumber ? unchecked((ulong)longNumber) : 0;
                    break;
                case nameof(Microsoft.Win32.RegistryValueKind.Binary):
                    backup.BinaryValue = value as byte[] ?? [];
                    break;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException
                                       or IOException or ArgumentException)
        {
            // Значение исчезло между чтением и получением типа либо недоступно.
            backup.Existed = false;
        }
        return backup;
    }

    public object ValueForWrite()
    {
        var kind = Enum.TryParse<Microsoft.Win32.RegistryValueKind>(Kind, out var parsed)
            ? parsed : Microsoft.Win32.RegistryValueKind.String;
        return kind switch
        {
            Microsoft.Win32.RegistryValueKind.String or Microsoft.Win32.RegistryValueKind.ExpandString =>
                StringValue ?? "",
            Microsoft.Win32.RegistryValueKind.MultiString => MultiValue ?? [],
            Microsoft.Win32.RegistryValueKind.DWord => unchecked((int)(DWordValue ?? 0)),
            Microsoft.Win32.RegistryValueKind.QWord => unchecked((long)(QWordValue ?? 0)),
            Microsoft.Win32.RegistryValueKind.Binary => BinaryValue ?? [],
            _ => StringValue ?? ""
        };
    }

    public string DisplayValue()
    {
        if (!Existed) return "(значение отсутствует)";
        return Kind switch
        {
            nameof(Microsoft.Win32.RegistryValueKind.MultiString) => string.Join(" | ", MultiValue ?? []),
            nameof(Microsoft.Win32.RegistryValueKind.Binary) => Convert.ToHexString(BinaryValue ?? []),
            nameof(Microsoft.Win32.RegistryValueKind.DWord) => (DWordValue ?? 0).ToString(),
            nameof(Microsoft.Win32.RegistryValueKind.QWord) => (QWordValue ?? 0).ToString(),
            _ => StringValue ?? ""
        };
    }
}

public static class InstallRecordFile
{
    public const string FileName = "install-manifest.json";
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static string PathFor(string installDirectory) => Path.Combine(installDirectory, FileName);

    public static void Save(string installDirectory, InstallRecord record)
    {
        var path = PathFor(installDirectory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(record, Options));
            File.Move(temp, path, true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    public static InstallRecord Load(string installDirectory)
    {
        var path = PathFor(installDirectory);
        if (!File.Exists(path)) throw new FileNotFoundException("Не найден журнал установки. Удаление невозможно.", path);
        var record = JsonSerializer.Deserialize<InstallRecord>(File.ReadAllText(path), Options)
            ?? throw new InvalidDataException("Журнал установки пуст.");
        if (record.SchemaVersion != 1) throw new InvalidDataException("Версия журнала установки не поддерживается.");
        return record;
    }

    public static InstallRecord? LoadOptional(string installDirectory)
    {
        var path = PathFor(installDirectory);
        return File.Exists(path) ? Load(installDirectory) : null;
    }
}
