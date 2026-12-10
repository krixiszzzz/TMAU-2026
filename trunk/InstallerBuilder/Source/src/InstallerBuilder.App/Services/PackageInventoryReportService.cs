using System.IO;
using System.Text;
using InstallerBuilder.App.Models;

namespace InstallerBuilder.App.Services;

public sealed class PackageInventoryReportService
{
    public void Save(string path, ProjectDocument project, PackageInventoryReport report, DateTimeOffset scannedAt)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Для отчёта выберите полный путь к файлу .txt.");
        var fullPath = Path.GetFullPath(path);
        if (ComponentPaths.TryResolve(project.SourceDirectory, ".", out var root) && ComponentPaths.Covers(root, fullPath))
            throw new InvalidDataException("Сохраните отчёт вне исходной папки, чтобы он не попал в пакет.");
        AtomicTextFile.Write(fullPath, Format(project, report, scannedAt));
    }

    public string Format(ProjectDocument project, PackageInventoryReport report, DateTimeOffset scannedAt)
    {
        var text = new StringBuilder();
        text.AppendLine("ОТЧЁТ О СОСТАВЕ ПАКЕТА — InstallerBuilder");
        text.AppendLine($"Продукт: {SingleLine(project.Metadata.Name)}");
        text.AppendLine($"Версия: {SingleLine(project.Metadata.Version)}");
        text.AppendLine($"Исходная папка: {SingleLine(project.SourceDirectory)}");
        text.AppendLine($"Момент проверки (UTC): {scannedAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC");
        text.AppendLine($"Полнота проверки: {(report.IsComplete ? "полная" : "неполная; см. замечания")}");
        text.AppendLine($"SHA-256: {(report.HasCompleteHashes ? "вычислены для всех найденных файлов" : report.HashesRequested ? "проверка хешей неполная" : "не вычислялись")}");
        text.AppendLine($"Файлов: {report.Files.Count}; назначено: {report.AssignedCount}; не назначено: {report.UnassignedCount}.");
        text.AppendLine($"Общий размер найденных файлов источника: {report.TotalBytes} Б.");
        text.AppendLine();
        text.AppendLine("ФАЙЛЫ (полный список независимо от фильтра на экране)");
        text.AppendLine("Относительный путь | Размер, байт | Компонент | SHA-256");
        foreach (var file in report.Files)
            text.AppendLine($"{SingleLine(file.RelativePath)} | {file.SizeBytes} | {SingleLine(file.Assignment)} | {file.HashLabel}");
        text.AppendLine();
        text.AppendLine("ЗАМЕЧАНИЯ");
        if (report.Issues.Count == 0) text.AppendLine("Нет.");
        foreach (var issue in report.Issues)
            text.AppendLine($"{(issue.BlocksBuild ? "Ошибка" : "Предупреждение")}: {SingleLine(issue.Description)}");
        text.AppendLine();
        text.AppendLine("Учтены все компоненты, включая необязательные с выключенным выбором по умолчанию.");
        text.AppendLine("Отчёт отражает момент проверки. Размеры файлов не подтверждают совпадение содержимого по хешам.");
        return text.ToString();
    }

    private static string SingleLine(string? value) => (value ?? "").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
}
