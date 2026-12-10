using System.IO;
using System.Text;
using InstallerBuilder.Package;
using Microsoft.Win32;

namespace InstallerBuilder.SetupStub.Services;

public sealed record RegistryConflict(string Hive, string Key, string Name, string Existing, string NewValue);
public enum ConflictChoice { Yes, No, SkipAll, Cancel }

// Пишет реестр и запоминает прежние значения. Все изменения можно откатить.
public sealed class RegistryWriter
{
    private readonly Func<RegistryConflict, ConflictChoice>? _resolver;
    private readonly HashSet<string> _skipped = new(StringComparer.OrdinalIgnoreCase);
    private bool _skipAll;

    public RegistryWriter(Func<RegistryConflict, ConflictChoice>? resolver)
        => _resolver = resolver;

    public List<RegistryBackup> Backups { get; } = [];
    public List<string> CreatedKeys { get; } = [];
    public int SkippedCount { get; private set; }

    public bool Set(string hive, string key, string name, string kind, string text, bool ask)
    {
        if (!SetupValueCodec.TryParse(kind, text, out var value, out var error))
            throw new InvalidDataException($"Недопустимое значение реестра {hive}\\{key}\\{name}: {error}");
        return SetValue(hive, key, name, kind, value!, ask);
    }

    public bool SetValue(string hive, string key, string name, string kindName, object value, bool ask)
    {
        var target = $"{hive}\0{key}\0{name}";
        if (_skipped.Contains(target)) return false;
        var previous = RegistryBackup.Capture(hive, key, name);
        var kind = ToKind(kindName);
        // Проверяем преобразование до создания каких-либо разделов.
        var normalized = Normalize(value, kind);
        if (ask && previous.Existed && !Equivalent(previous, kind, value))
        {
            if (_skipAll)
            {
                _skipped.Add(target);
                SkippedCount++;
                return false;
            }
            var decision = _resolver?.Invoke(new RegistryConflict(hive, key,
                string.IsNullOrEmpty(name) ? "(по умолчанию)" : name, previous.DisplayValue(), Format(value))) ?? ConflictChoice.Yes;
            switch (decision)
            {
                case ConflictChoice.No:
                    _skipped.Add(target);
                    SkippedCount++;
                    return false;
                case ConflictChoice.SkipAll:
                    _skipAll = true;
                    _skipped.Add(target);
                    SkippedCount++;
                    return false;
                case ConflictChoice.Cancel:
                    throw new OperationCanceledException("Установка отменена из-за конфликта реестра.");
            }
        }

        using var baseKey = OpenBase(hive);
        using var subKey = OpenOrCreateKey(baseKey, hive, key);
        subKey.SetValue(name, normalized!, kind);
        if (!Backups.Any(backup => backup.Hive.Equals(hive, StringComparison.OrdinalIgnoreCase) &&
                                   backup.Key.Equals(key, StringComparison.OrdinalIgnoreCase) &&
                                   backup.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            Backups.Add(previous);
        return true;
    }

    private RegistryKey OpenOrCreateKey(RegistryKey baseKey, string hive, string key)
    {
        var existing = baseKey.OpenSubKey(key, true);
        if (existing is not null) return existing;

        // CreateSubKey("A\\B\\C") может создать сразу три уровня, но не сообщает
        // их прежнее состояние. Создаём по одному и сразу записываем каждый
        // новый уровень: журнал сохранит его и при ошибке на следующем шаге.
        var canonicalHive = hive.Equals("HKCU", StringComparison.OrdinalIgnoreCase) ||
                            hive.Equals("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase) ? "HKCU" : "HKLM";
        var current = "";
        foreach (var part in key.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            current = current.Length == 0 ? part : current + "\\" + part;
            using var found = baseKey.OpenSubKey(current, false);
            if (found is not null) continue;
            using var created = baseKey.CreateSubKey(current, true)
                ?? throw new UnauthorizedAccessException($"Не удалось создать раздел реестра {hive}\\{current}.");
            var entry = canonicalHive + "\\" + current;
            if (!CreatedKeys.Contains(entry, StringComparer.OrdinalIgnoreCase)) CreatedKeys.Add(entry);
        }
        return baseKey.OpenSubKey(key, true)
            ?? throw new UnauthorizedAccessException($"Не удалось открыть раздел реестра {hive}\\{key}.");
    }

    public void RestoreAll(List<string> errors)
    {
        for (var index = Backups.Count - 1; index >= 0; index--)
        {
            var backup = Backups[index];
            try
            {
                using var baseKey = OpenBase(backup.Hive);
                if (!backup.Existed)
                {
                    using var key = baseKey.OpenSubKey(backup.Key, true);
                    key?.DeleteValue(backup.Name, false);
                    continue;
                }
                using var target = baseKey.CreateSubKey(backup.Key, true);
                target?.SetValue(backup.Name, backup.ValueForWrite(),
                    Enum.TryParse<RegistryValueKind>(backup.Kind, out var kind) ? kind : RegistryValueKind.String);
            }
            catch (Exception ex)
            {
                errors.Add($"Реестр {backup.Hive}\\{backup.Key}\\{backup.Name}: {ex.Message}");
            }
        }
        // Длинный HKEY_CURRENT_USER у родителя не должен обогнать короткий
        // HKCU у потомка в прежних журналах: важна глубина, а не длина строки.
        foreach (var created in CreatedKeys.Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderByDescending(key => key.Count(c => c == '\\')))
            TryDeleteEmptyKey(created, errors);
    }

    public static void TryDeleteEmptyKey(string hiveAndKey, List<string>? errors = null)
    {
        try
        {
            var split = hiveAndKey.IndexOf('\\');
            if (split < 0) return;
            var hive = hiveAndKey[..split];
            var key = hiveAndKey[(split + 1)..];
            using var baseKey = OpenBase(hive);
            using (var subKey = baseKey.OpenSubKey(key, false))
            {
                if (subKey is null || subKey.SubKeyCount > 0 || subKey.ValueCount > 0) return;
            }
            baseKey.DeleteSubKey(key, false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            errors?.Add($"Не удалось удалить пустой раздел {hiveAndKey}: {ex.Message}");
        }
    }

    public static RegistryKey OpenBase(string hive) => hive.ToUpperInvariant() switch
    {
        "HKCU" or "HKEY_CURRENT_USER" => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64),
        "HKLM" or "HKEY_LOCAL_MACHINE" => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64),
        _ => throw new InvalidDataException($"Неподдерживаемая ветка реестра: {hive}")
    };

    private static RegistryValueKind ToKind(string kind) => kind switch
    {
        "SZ" => RegistryValueKind.String,
        "EXPAND_SZ" => RegistryValueKind.ExpandString,
        "MULTI_SZ" => RegistryValueKind.MultiString,
        "DWORD" => RegistryValueKind.DWord,
        "QWORD" => RegistryValueKind.QWord,
        "BINARY" => RegistryValueKind.Binary,
        _ => throw new InvalidDataException($"Неподдерживаемый тип реестра: {kind}")
    };

    private static object Normalize(object value, RegistryValueKind kind) => kind switch
    {
        RegistryValueKind.DWord => unchecked((int)Convert.ToUInt32(value)),
        RegistryValueKind.QWord => unchecked((long)Convert.ToUInt64(value)),
        RegistryValueKind.MultiString => (string[])value,
        RegistryValueKind.Binary => (byte[])value,
        _ => value as string ?? ""
    };

    private static bool Equivalent(RegistryBackup previous, RegistryValueKind kind, object value)
    {
        if (!Enum.TryParse<RegistryValueKind>(previous.Kind, out var previousKind) || previousKind != kind) return false;
        return kind switch
        {
            RegistryValueKind.DWord => previous.DWordValue == Convert.ToUInt32(value),
            RegistryValueKind.QWord => previous.QWordValue == Convert.ToUInt64(value),
            RegistryValueKind.MultiString => (previous.MultiValue ?? []).SequenceEqual((string[])value),
            RegistryValueKind.Binary => (previous.BinaryValue ?? []).SequenceEqual((byte[])value),
            _ => string.Equals(previous.StringValue ?? "", value as string ?? "", StringComparison.Ordinal)
        };
    }

    private static string Format(object value) => value switch
    {
        string[] lines => string.Join(" | ", lines),
        byte[] bytes => Convert.ToHexString(bytes),
        byte b => b.ToString(),
        _ => value.ToString() ?? ""
    };
}
