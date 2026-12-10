using System.IO;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;
using InstallerBuilder.App.ViewModels;

internal static class PackageInventoryChecks
{
    public static async Task RunAsync(string testRoot, Action<bool, string> check)
    {
        var source = Path.Combine(testRoot, "inventory-source");
        Directory.CreateDirectory(Path.Combine(source, "Docs", "nested"));
        Directory.CreateDirectory(Path.Combine(source, "Docs-other"));
        File.WriteAllBytes(Path.Combine(source, "app.bin"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(source, "Docs", "nested", "guide.custom"), [4, 5]);
        File.WriteAllBytes(Path.Combine(source, "Docs-other", "extra.txt"), []);
        try
        {
            var files = new ProjectFileService();
            var project = new ProjectDocument { SourceDirectory = source };
            project.Components.Add(new() { Id = "core", Name = "Программа", Required = true, RelativePaths = ["app.bin"] });
            project.Components.Add(new() { Id = "docs", Name = "Документы", SelectedByDefault = false, RelativePaths = ["Docs"] });
            var scanner = new PackageInventoryService();
            var report = scanner.Scan(project);
            check(report.IsComplete && report.Files.Count == 3 && report.TotalBytes == 5, "Inventory scans nested arbitrary files with exact byte sizes");
            check(report.AssignedCount == 2 && report.UnassignedCount == 1 &&
                !report.Files.Single(f => f.RelativePath == @"Docs-other\extra.txt").IsAssigned,
                "Inventory finds unassigned files without confusing folder prefixes");
            check(report.Files.Single(f => f.RelativePath == @"Docs\nested\guide.custom").Assignment == "Документы",
                "Optional component disabled by default still owns its files");
            var original = files.Serialize(project);
            scanner.Scan(project);
            check(files.Serialize(project) == original, "Inventory never modifies project settings");
            var allFiles = files.CreateSnapshot(project);
            allFiles.Components = [new() { Id = "all", Name = "Всё", RelativePaths = ["."] }];
            check(scanner.Scan(allFiles).UnassignedCount == 0, "Source root assignment covers every nested file");
            allFiles.Components[0].RelativePaths = [@".\APP.BIN"];
            check(scanner.Scan(allFiles).AssignedCount == 1, "Inventory normalizes case and dot segments in assignments");
            allFiles.Components[0].RelativePaths = [".", "Docs"];
            var duplicate = scanner.Scan(allFiles);
            check(duplicate.Files.Count == 3 && duplicate.TotalBytes == 5 && duplicate.Files.All(f => f.ComponentNames.Count == 1),
                "Overlapping assignments do not inflate physical file inventory");
            allFiles.Components[0].RelativePaths = ["missing.file", @"..\outside"];
            check(!scanner.Scan(allFiles).IsComplete && scanner.Scan(allFiles).Issues.Count == 2,
                "Missing and outside assignments cannot produce a complete inventory");
            check(!scanner.Scan(new() { SourceDirectory = Path.Combine(source, "missing") }).IsComplete,
                "Missing source produces an incomplete inventory instead of an empty success");
            using (var cancellation = new CancellationTokenSource())
            {
                cancellation.Cancel();
                var stopped = false;
                try { scanner.Scan(project, cancellation.Token); } catch (OperationCanceledException) { stopped = true; }
                check(stopped, "Inventory scanner honors cancellation");
            }
            var validation = new ProjectValidationService().Validate(project);
            check(!validation.HasErrors && validation.Issues.Single(i => i.Code == "UNASSIGNED_FILES").Severity == IssueSeverity.Warning,
                "Unassigned source files produce a nonblocking build warning");
            allFiles.Components[0].RelativePaths = ["."];
            check(!new ProjectValidationService().Validate(allFiles).Issues.Any(i => i.Code == "UNASSIGNED_FILES"),
                "Complete source coverage produces no unassigned warning");

            var inventory = new PackageInventoryViewModel(() => files.CreateSnapshot(project));
            await inventory.ScanAsync();
            check(inventory.HasReport && !inventory.IsBusy && inventory.VisibleFiles.Count == 1 && inventory.Summary.Contains("Не назначено: 1"),
                "Inventory view shows only unassigned files with totals");
            inventory.ShowOnlyUnassigned = false;
            check(inventory.VisibleFiles.Count == 3, "Inventory filter can show all files and owners");
            File.WriteAllBytes(Path.Combine(source, "new.resource"), [7]);
            await inventory.ScanAsync();
            check(inventory.Report!.Files.Count == 4 && inventory.Report.UnassignedCount == 2,
                "Repeated inventory scan detects source files added outside the app");
            inventory.Invalidate();
            check(!inventory.HasReport && inventory.VisibleFiles.Count == 0 && inventory.Status.Contains("повторно"),
                "Edited configuration clears stale inventory results");

            var controlled = new ControlledInventoryScanner();
            var waiting = new PackageInventoryViewModel(() => files.CreateSnapshot(project), controlled);
            var pending = waiting.ScanAsync();
            await controlled.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            check(waiting.IsBusy && !waiting.ScanCommand.CanExecute(null) && waiting.CancelCommand.CanExecute(null),
                "Active inventory disables duplicate scan and offers cancellation");
            await waiting.ScanAsync();
            waiting.Invalidate();
            controlled.Release.SetResult(report);
            await pending;
            check(!waiting.HasReport && !waiting.IsBusy && controlled.Calls == 1 && waiting.Status.Contains("Настройки изменились"),
                "Inventory discards late results after configuration changes");
            controlled = new ControlledInventoryScanner();
            waiting = new(() => files.CreateSnapshot(project), controlled);
            pending = waiting.ScanAsync();
            await controlled.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            waiting.Cancel();
            controlled.Release.SetResult(report);
            await pending;
            check(!waiting.HasReport && !waiting.IsBusy && waiting.Status.Contains("отменена"),
                "User cancellation cannot display a late inventory success");
            var failed = new PackageInventoryViewModel(() => throw new IOException("inventory failure"));
            await failed.ScanAsync();
            check(!failed.HasReport && !failed.IsBusy && failed.Status.Contains("inventory failure") && failed.ScanCommand.CanExecute(null),
                "Inventory failure releases controls and reports the error");

            var dialogs = new FakeDialogs();
            var main = new MainViewModel(dialogs);
            main.Components.SourceDirectory = source;
            main.Components.AddComponentCommand.Execute(null);
            await main.Components.Inventory.ScanAsync();
            var beforeFilter = files.Serialize(main.Document);
            main.Components.Inventory.ShowOnlyUnassigned = false;
            check(main.Components.Inventory.HasReport && files.Serialize(main.Document) == beforeFilter,
                "Inventory and filters stay outside saved JSON settings");
            main.Components.SelectedComponent!.Name = "Новое имя";
            check(!main.Components.Inventory.HasReport, "Component editing invalidates package inventory");
            await main.Components.Inventory.ScanAsync();
            await main.Components.RefreshTreeAsync();
            check(!main.Components.Inventory.HasReport, "Refreshing source tree invalidates earlier inventory");
            await main.Components.Inventory.ScanAsync();
            main.Installation.SourceDirectory = Path.Combine(source, "Docs");
            check(!main.Components.Inventory.HasReport, "Source changes from installation form invalidate package inventory");
        }
        finally
        {
            // Только созданная здесь папка, расположенная внутри уникального testRoot.
            if (Directory.Exists(source)) Directory.Delete(source, recursive: true);
        }
    }

    private sealed class ControlledInventoryScanner : IPackageInventoryScanner
    {
        public int Calls { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<PackageInventoryReport> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PackageInventoryReport Scan(ProjectDocument project, CancellationToken cancellationToken = default)
        {
            Calls++;
            Started.TrySetResult();
            return Release.Task.GetAwaiter().GetResult();
        }
    }
}
