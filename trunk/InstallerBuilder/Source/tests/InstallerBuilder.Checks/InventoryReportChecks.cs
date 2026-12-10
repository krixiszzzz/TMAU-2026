using System.IO;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;
using InstallerBuilder.App.ViewModels;

internal static class InventoryReportChecks
{
    public static async Task RunAsync(string testRoot, Action<bool, string> check)
    {
        var source = Path.Combine(testRoot, "report-source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "input.txt"), "Source must stay intact");
        var project = new ProjectDocument { SourceDirectory = source, Metadata = new() { Name = "Отчёт проекта", Version = "2.3" } };
        var report = new PackageInventoryReport([
            new("Program/app.bin", 7, ["Программа"]), new("Docs/guide.txt", 3, [])], []);
        var incomplete = report with { Issues = [new("locked", "Нет доступа"), new("link", "Ссылка пропущена", false)] };
        var service = new PackageInventoryReportService();
        var time = new DateTimeOffset(2026, 11, 30, 10, 20, 30, TimeSpan.FromHours(3));
        try
        {
            var text = service.Format(project, report, time);
            check(text.Contains("Отчёт проекта") && text.Contains("Версия: 2.3") && text.Contains(source) && text.Contains("2026-11-30 07:20:30 UTC"),
                "Inventory export records product metadata, source and scan time with explicit timezone");
            check(text.Contains("Файлов: 2; назначено: 1; не назначено: 1") && text.Contains("10 Б") &&
                text.Contains("Program/app.bin | 7 | Программа") && text.Contains("Docs/guide.txt | 3 | Не назначен"),
                "Inventory export includes exact totals and every assigned and unassigned file");
            var partialText = service.Format(project, incomplete, time);
            check(partialText.Contains("неполная") && partialText.Contains("Ошибка: locked") && partialText.Contains("Предупреждение: link"),
                "Incomplete exported inventory preserves errors and warnings");
            var output = Path.Combine(testRoot, "inventory-report.txt");
            service.Save(output, project, report, time);
            check(File.ReadAllText(output) == text, "TXT inventory report preserves Unicode and full contents");
            using (var locked = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var failed = false;
                try { service.Save(output, project, incomplete, time); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
                check(failed, "Locked report destination rejects export");
            }
            check(File.ReadAllText(output) == text && Directory.GetFiles(testRoot, "*.tmp").Length == 0,
                "Failed report export preserves previous file and cleans temporary result");
            foreach (var badPath in new[] { "relative.txt", Path.Combine(testRoot, "report.json"), Path.Combine(source, "input.txt") })
            {
                var rejected = false;
                try { service.Save(badPath, project, report, time); } catch (InvalidDataException) { rejected = true; }
                check(rejected, "Inventory export rejects relative, non-TXT or inside-source destinations");
            }
            check(File.ReadAllText(Path.Combine(source, "input.txt")) == "Source must stay intact", "Report export never overwrites source content");
            var dialogs = new FakeDialogs();
            var files = new ProjectFileService();
            var vm = new PackageInventoryViewModel(() => files.CreateSnapshot(project), new ReportScanner(report), dialogs);
            check(!vm.ExportReportCommand.CanExecute(null), "Inventory export is unavailable before scan");
            await vm.ScanAsync();
            var beforeProject = files.Serialize(project);
            dialogs.InventoryOutput = output;
            vm.ExportReportCommand.Execute(null);
            check(vm.ShowOnlyUnassigned && vm.VisibleFiles.Count == 1 && File.ReadAllText(output).Contains("Program/app.bin"),
                "Export includes full inventory even when screen filter hides assigned files");
            check(vm.ExportStatus.Contains(output) && files.Serialize(project) == beforeProject && vm.HasReport,
                "Successful export reports saved path without modifying project or inventory");
            dialogs.InventoryOutput = null;
            var beforeCancelled = File.ReadAllText(output);
            vm.ExportReportCommand.Execute(null);
            check(File.ReadAllText(output) == beforeCancelled && vm.HasReport, "Cancelled report chooser preserves files and report");
            dialogs.InventoryOutput = Path.Combine(testRoot, "missing", "report.txt");
            vm.ExportReportCommand.Execute(null);
            check(dialogs.Errors == 1 && vm.HasReport && vm.ExportReportCommand.CanExecute(null),
                "Export write failure shows error and allows retry with retained inventory");
            vm.Invalidate();
            check(!vm.ExportReportCommand.CanExecute(null) && vm.ExportStatus == "", "Invalidated inventory cannot export a stale report");
            await vm.ScanAsync();
            project.Metadata.Name = "Изменено вне снимка";
            dialogs.InventoryOutput = output;
            vm.ExportReportCommand.Execute(null);
            check(File.ReadAllText(output).Contains("Продукт: Отчёт проекта"), "Export uses metadata snapshot captured by scan");
        }
        finally
        {
            if (Directory.Exists(source)) Directory.Delete(source, recursive: true);
        }
    }

    private sealed class ReportScanner(PackageInventoryReport report) : IPackageInventoryScanner
    {
        public PackageInventoryReport Scan(ProjectDocument project, CancellationToken cancellationToken = default) => report;
    }
}
