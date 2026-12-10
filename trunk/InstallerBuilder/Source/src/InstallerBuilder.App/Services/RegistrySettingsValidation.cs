using InstallerBuilder.App.Models;
using InstallerBuilder.Package;

namespace InstallerBuilder.App.Services;

// Контракт текстовых значений сессии; не обращается к реестру Windows.
// Разбор общий с мастером установки, чтобы значения читались одинаково.
public static class RegistryValueCodec
{
    public static IReadOnlyList<string> Kinds => SetupValueCodec.Kinds;

    public static bool TryParse(string? kind, string? text, out object? value, out string error)
        => SetupValueCodec.TryParse(kind, text, out value, out error);

    public static string Hint(string? kind) => kind switch
    {
        "SZ" => "Обычная строка; пустое значение допустимо.",
        "EXPAND_SZ" => "Строка с переменными, например %LocalAppData%\\MyProduct. Здесь переменные не раскрываются.",
        "MULTI_SZ" => "Одна непустая строка на элемент, без завершающего переноса. Пустое поле — пустой список.",
        "DWORD" => "Беззнаковое 32-битное число: 42 или 0x2A.",
        "QWORD" => "Беззнаковое 64-битное число: 42 или 0x2A.",
        "BINARY" => "Байты в hex: 00 FF 2A или 00FF2A. Разрешены пробелы и переносы строк.",
        _ => "Тип из загруженного проекта не поддерживается. Выберите тип из списка."
    };
}

public static class RegistrySettingsValidation
{
    public static IReadOnlyList<ValidationIssue> Validate(ProjectDocument project, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var issues = new List<ValidationIssue>();
        var ids = new HashSet<string>(project.Components.Select(component => component.Id), StringComparer.OrdinalIgnoreCase);
        // Идентичная цель в разных компонентах тоже неоднозначна при совместной установке.
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < project.Registry.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = project.Registry[index];
            var prefix = $"Запись {index + 1}: ";
            void Error(string code, string message) => issues.Add(new(code, "Реестр", prefix + message));
            var validTarget = true;
            if (entry.Hive is not ("HKCU" or "HKLM"))
            { Error("REGISTRY", "выберите ветку HKCU или HKLM."); validTarget = false; }
            var key = entry.Key;
            var root = key?.Split('\\')[0];
            if (string.IsNullOrWhiteSpace(key) || key.Contains('/') || key.Any(char.IsControl) ||
                key.Split('\\').Any(part => part.Length == 0) ||
                new[] { "HKCU", "HKLM", "HKEY_CURRENT_USER", "HKEY_LOCAL_MACHINE" }.Contains(root, StringComparer.OrdinalIgnoreCase))
            { Error("REGISTRY", "укажите путь внутри ветки, например Software\\MyProduct, без префикса HKCU/HKLM, пустых частей и завершающего \\."); validTarget = false; }
            if (entry.Name is null || entry.Name.Contains('\0') || entry.Name.Length > 16383)
            { Error("REGISTRY_NAME", "имя параметра должно быть без нулевого символа и не длиннее 16383 символов. Пустое имя — параметр по умолчанию."); validTarget = false; }
            if (!RegistryValueCodec.TryParse(entry.Kind, entry.Value, out _, out var error))
                Error("REGISTRY_VALUE", error);
            if (entry.ComponentId is not null && !ids.Contains(entry.ComponentId))
                Error("ACTION_COMPONENT", $"неизвестный компонент «{entry.ComponentId}». Выберите существующий компонент или «Для всех компонентов».");
            if (validTarget && !targets.Add($"{entry.Hive}\0{entry.Key}\0{entry.Name}"))
                Error("REGISTRY_DUPLICATE", $"повторная запись в {entry.Hive}\\{entry.Key}, параметр «{(string.IsNullOrEmpty(entry.Name) ? "(по умолчанию)" : entry.Name)}». Уберите дубликат, в том числе между компонентами.");
        }
        return issues;
    }
}
