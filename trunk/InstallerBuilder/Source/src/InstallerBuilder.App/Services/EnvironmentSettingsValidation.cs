using System.IO;
using InstallerBuilder.App.Models;

namespace InstallerBuilder.App.Services;

// Проверяет настройки будущей установки, не читая и не изменяя окружение этого ПК.
public static class EnvironmentSettingsValidation
{
    public static IReadOnlyList<ValidationIssue> Validate(ProjectDocument project, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var issues = new List<ValidationIssue>();
        var ids = new HashSet<string>(project.Components.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
        var assignments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var appendedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < project.Environment.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = project.Environment[index];
            void Error(string code, string message) => issues.Add(new(code, "Окружение", $"Запись {index + 1}: {message}"));
            if (entry.Scope is not ("User" or "Machine"))
                Error("ENV_SCOPE", "выберите область «Пользователь» или «Система».");
            if (string.IsNullOrWhiteSpace(entry.Name) || entry.Name != entry.Name.Trim() ||
                entry.Name.Contains('=') || entry.Name.Any(char.IsControl) || entry.Name.Length > 16383)
                Error("ENV_NAME", "укажите непустое имя без знака =, управляющих символов и пробелов по краям (до 16383 символов).");
            if (entry.Value is null || entry.Value.Contains('\0') || entry.Value.Length > 32766)
                Error("ENV_VALUE", "значение должно быть без нулевого символа и не длиннее 32766 символов. Пустая строка допустима для обычной переменной.");
            if (entry.ComponentId is not null && !ids.Contains(entry.ComponentId))
                Error("ACTION_COMPONENT", $"неизвестный компонент «{entry.ComponentId}». Выберите существующий компонент или «Для всех компонентов».");
            var target = $"{entry.Scope}\0{entry.Name}";
            if (entry.AppendToPath)
            {
                if (!string.Equals(entry.Name, "PATH", StringComparison.OrdinalIgnoreCase))
                    Error("ENV_PATH_NAME", "добавление каталога поддерживается для переменной PATH.");
                var value = entry.Value;
                if (string.IsNullOrWhiteSpace(value) || value != value.Trim() || value.Contains(';') || value.Contains('"') ||
                    value.IndexOfAny(['<', '>', '|', '?', '*']) >= 0 || value.Any(char.IsControl) || !IsAbsoluteOrVariableRoot(value))
                    Error("ENV_PATH", "укажите один полный путь или путь от переменной, например %InstallDir%\\bin, без кавычек, ; и переносов строк. Для нескольких каталогов добавьте отдельные записи.");
                if (value is not null && !appendedPaths.Add(target + "\0" + value.Replace('/', '\\').TrimEnd('\\')))
                    Error("ENV_DUPLICATE", "такой каталог уже добавлен в PATH в той же области, в том числе в другом компоненте.");
                if (assignments.Contains(target))
                    Error("ENV_DUPLICATE", "нельзя одновременно заменять переменную и добавлять в неё каталог.");
            }
            else
            {
                if (string.Equals(entry.Name, "PATH", StringComparison.OrdinalIgnoreCase))
                    Error("ENV_PATH_MODE", "для PATH используйте «Добавить каталог в PATH», чтобы сохранить прежнее значение.");
                if (!assignments.Add(target) || appendedPaths.Any(path => path.StartsWith(target + "\0", StringComparison.OrdinalIgnoreCase)))
                    Error("ENV_DUPLICATE", "переменная в этой области уже настроена, в том числе в другом компоненте.");
            }
        }
        return issues;
    }

    private static bool IsAbsoluteOrVariableRoot(string value)
    {
        if (Path.IsPathFullyQualified(value)) return true;
        // Будущий путь не обязан существовать на ПК автора. Переменные здесь не раскрываем.
        if (!value.StartsWith('%')) return false;
        var end = value.IndexOf('%', 1);
        return end > 1 && (end == value.Length - 1 || value[end + 1] is '\\' or '/') &&
               !value[1..end].Any(c => c is '=' or '\\' or '/' or ':' || char.IsControl(c));
    }
}
