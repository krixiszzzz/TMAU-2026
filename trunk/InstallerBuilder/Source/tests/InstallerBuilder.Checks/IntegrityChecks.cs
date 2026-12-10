using System.IO;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;
using InstallerBuilder.App.ViewModels;

internal static class IntegrityChecks
{
    public static async Task RunAsync(string testRoot, Action<bool, string> check)
    {
        var folder = Path.Combine(testRoot, "integrity-fixture");
        var source = Path.Combine(folder, "source");
        var copy = Path.Combine(folder, "copy");
        Directory.CreateDirectory(Path.Combine(source, "Docs"));
        Directory.CreateDirectory(Path.Combine(copy, "Docs"));
        var mainPath = Path.Combine(source, "app.custom");
        var copiedMain = Path.Combine(copy, "app.custom");
        File.WriteAllText(mainPath, "abc");
        File.WriteAllText(Path.Combine(source, "Docs", "empty.txt"), "");
        File.WriteAllText(Path.Combine(source, "spare.txt"), "unassigned");
        File.WriteAllText(copiedMain, "abc");
        File.WriteAllText(Path.Combine(copy, "Docs", "empty.txt"), "");
        File.WriteAllText(Path.Combine(copy, "extra.txt"), "generated uninstall data");
        var project = new ProjectDocument
        {
            SourceDirectory = source,
            Components = [new() { Id = "core", Name = "Программа", Required = true, RelativePaths = ["app.custom"] },
                new() { Id = "docs", Name = "Документы", SelectedByDefault = false, RelativePaths = ["Docs"] }]
        };
        try
        {
            var fingerprint = FileFingerprintService.Compute(mainPath);
            check(fingerprint.SizeBytes == 3 && fingerprint.Sha256 == "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD",
                "SHA256 matches standard abc test vector with exact byte length");
            check(FileFingerprintService.Compute(Path.Combine(source, "Docs", "empty.txt")).Sha256 ==
                "E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855",
                "SHA256 supports empty files");
            var scanner = new PackageInventoryService();
            var ordinary = scanner.Scan(project);
            check(!ordinary.HashesRequested && !ordinary.HasCompleteHashes && ordinary.Files.All(f => f.Sha256 == ""),
                "Ordinary inventory avoids reading file contents for hashes");
            var report = scanner.ScanWithHashes(project);
            check(report.HasCompleteHashes && report.Files.Count == 3 && report.Files.All(f => f.Sha256.Length == 64),
                "Hash-enabled inventory fingerprints all found files including unassigned ones");
            var verifier = new PackageIntegrityService();
            var result = verifier.Compare(report, copy);
            check(result.Passed && result.CheckedCount == 2 && result.MatchingCount == 2,
                "Full copy comparison includes optional component and ignores unassigned and extra files");
            File.WriteAllText(copiedMain, "abd");
            result = verifier.Compare(report, copy);
            check(!result.Passed && result.MatchingCount == 1 && result.Issues.Single().RelativePath == "app.custom",
                "SHA256 detects corruption even when file size stays identical");
            File.WriteAllText(copiedMain, "abc");
            File.Delete(Path.Combine(copy, "Docs", "empty.txt"));
            result = verifier.Compare(report, copy);
            check(!result.Passed && result.Issues.Single().Message.Contains("отсутствует"), "Copy comparison reports missing assigned file");
            File.WriteAllText(Path.Combine(copy, "Docs", "empty.txt"), "");
            using (var locked = new FileStream(copiedMain, FileMode.Open, FileAccess.Read, FileShare.None))
                check(verifier.Compare(report, copy).Issues.Any(i => i.Message.Contains("прочитать")),
                    "Copy comparison reports unreadable file without crashing");
            check(!verifier.Compare(ordinary, copy).Passed && !verifier.Compare(report, Path.Combine(copy, "missing")).Passed,
                "Comparison cannot succeed without hashes or a valid target folder");
            var forged = new PackageInventoryReport([new(@"..\outside", 3, ["Core"], fingerprint.Sha256)], [], true);
            check(verifier.Compare(forged, copy).Issues.Single().Message.Contains("Недопустимый"),
                "Comparison rejects traversal from forged inventory paths");
            var invalidHash = new PackageInventoryReport([new("app.custom", 3, ["Core"], new string('Z', 64))], [], true);
            check(!invalidHash.HasCompleteHashes && !verifier.Compare(invalidHash, copy).Passed,
                "Malformed digest cannot enable comparison");
            using (var locked = new FileStream(mainPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var incomplete = scanner.ScanWithHashes(project);
                check(!incomplete.IsComplete && !incomplete.HasCompleteHashes && !verifier.Compare(incomplete, copy).Passed,
                    "Unreadable source prevents claiming a complete hash baseline");
            }
            using (var cancellation = new CancellationTokenSource())
            {
                cancellation.Cancel();
                var stopped = false;
                try { FileFingerprintService.Compute(mainPath, cancellation.Token); } catch (OperationCanceledException) { stopped = true; }
                check(stopped, "File fingerprint honors cancellation");
                stopped = false;
                try { verifier.Compare(report, copy, cancellation.Token); } catch (OperationCanceledException) { stopped = true; }
                check(stopped, "Copy comparison honors cancellation");
            }
            var files = new ProjectFileService();
            var dialogs = new FakeDialogs();
            var vm = new PackageInventoryViewModel(() => files.CreateSnapshot(project), dialogs: dialogs);
            await vm.ScanAsync();
            check(!vm.CanCompareCopy, "Comparison stays disabled for metadata-only inventory");
            var originalSettings = files.Serialize(project);
            vm.IncludeHashes = true;
            check(!vm.HasReport && files.Serialize(project) == originalSettings, "Hash option invalidates report without changing JSON settings");
            await vm.ScanAsync();
            check(vm.CanCompareCopy && vm.Report!.HasCompleteHashes, "Complete hash scan enables comparison command");
            await vm.CompareCopyAsync();
            check(vm.CanCompareCopy && vm.ComparisonStatus == "", "Cancelled comparison folder selection preserves baseline");
            dialogs.ComparisonDirectory = copy;
            await vm.CompareCopyAsync();
            check(vm.ComparisonIssues.Count == 0 && vm.ComparisonStatus.Contains("совпало 2") && vm.Status.Contains("SHA-256"),
                "Comparison view reports matching files against captured baseline");
            File.WriteAllText(copiedMain, "abd");
            await vm.CompareCopyAsync();
            check(vm.ComparisonIssues.Count == 1 && vm.HasReport, "Comparison view retains baseline and displays changed file");
            File.WriteAllText(copiedMain, "abc");
            dialogs.InventoryOutput = Path.Combine(testRoot, "sha256-report.txt");
            vm.ExportReportCommand.Execute(null);
            check(File.ReadAllText(dialogs.InventoryOutput).Contains(fingerprint.Sha256), "Exported TXT includes computed SHA256 values");
            vm.Invalidate();
            check(!vm.CanCompareCopy && vm.ComparisonIssues.Count == 0 && vm.ComparisonStatus == "", "Configuration change clears stale comparison result");

            var controlled = new ControlledVerifier();
            var waiting = new PackageInventoryViewModel(() => files.CreateSnapshot(project), dialogs: dialogs, integrity: controlled) { IncludeHashes = true };
            await waiting.ScanAsync();
            var pending = waiting.CompareCopyAsync();
            await controlled.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            check(waiting.IsBusy && !waiting.ScanCommand.CanExecute(null) && !waiting.ExportReportCommand.CanExecute(null) && !waiting.CanCompareCopy,
                "Active comparison disables conflicting actions and export");
            waiting.Cancel();
            controlled.Release.SetResult(new(2, 2, []));
            await pending;
            check(waiting.HasReport && waiting.Status.Contains("отменено") && waiting.ComparisonStatus == "" && waiting.CanCompareCopy,
                "Cancelled comparison discards late success and keeps baseline for retry");
            controlled = new ControlledVerifier();
            waiting = new(() => files.CreateSnapshot(project), dialogs: dialogs, integrity: controlled) { IncludeHashes = true };
            await waiting.ScanAsync();
            pending = waiting.CompareCopyAsync();
            await controlled.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            waiting.Invalidate();
            controlled.Release.SetResult(new(2, 2, []));
            await pending;
            check(!waiting.HasReport && waiting.ComparisonStatus == "" && waiting.Status.Contains("Настройки изменились"),
                "Changed configuration cannot display late copy verification success");
            check(File.ReadAllText(mainPath) == "abc" && File.ReadAllText(Path.Combine(copy, "extra.txt")) == "generated uninstall data",
                "Hashing and comparison preserve source and additional target files");
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class ControlledVerifier : IPackageIntegrityVerifier
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<PackageIntegrityReport> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PackageIntegrityReport Compare(PackageInventoryReport inventory, string directory, CancellationToken token = default)
        {
            Started.TrySetResult();
            return Release.Task.GetAwaiter().GetResult();
        }
    }
}
