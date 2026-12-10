using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using InstallerBuilder.App.Services;
using InstallerBuilder.Package;
using InstallerBuilder.SetupStub.Services;

namespace InstallerBuilder.Checks;

internal static class LibraryProcessChecks
{
    // A separate copy of the checks executable acts as an inert hung DLL call.
    // It never loads a library or changes the registry and exits after 30 seconds even if abandoned.
    public static async Task RunProbeAsync(string[] args)
    {
        if (args.Length != 3 || args[1] is not ("wait" or "tree" or "success" or "failure"))
            throw new ArgumentException("Invalid probe arguments.");
        var marker = Path.GetFullPath(args[2]);
        var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
        var relative = Path.GetRelativePath(temp, marker).Replace('\\', '/');
        if (!marker.StartsWith(temp, StringComparison.OrdinalIgnoreCase) ||
            !relative.StartsWith("InstallerBuilderChecks-", StringComparison.Ordinal) ||
            !relative.Contains("/library-process/", StringComparison.Ordinal))
            throw new ArgumentException("Probe marker is outside the owned fixture.");
        using var child = args[1] == "tree" ? Process.Start(StartInfo("wait", marker + ".child")) : null;
        if (child is not null) WaitForMarker(marker + ".child");
        // Publish only a closed file: on Windows a reader can otherwise race the
        // write handle and get a sharing violation after File.Exists succeeds.
        File.WriteAllText(marker + ".writing", Environment.ProcessId.ToString());
        File.Move(marker + ".writing", marker);
        if (args[1] == "success") return;
        if (args[1] == "failure") { Environment.ExitCode = 17; return; }
        await Task.Delay(TimeSpan.FromSeconds(30));
    }

    public static async Task RunAsync(string folder, Action<bool, string> check)
    {
        var permitted = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        var root = Path.GetFullPath(Path.Combine(folder, "library-process"));
        if (!root.StartsWith(permitted, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid test directory.");
        try { await RunCoreAsync(root, check); }
        finally
        {
            if (root.StartsWith(permitted, StringComparison.OrdinalIgnoreCase) && Directory.Exists(root)) Directory.Delete(root, true);
        }
        check(!Directory.Exists(root), "Library process: fixtures are cleaned before returning to the suite");
    }

    private static async Task RunCoreAsync(string root, Action<bool, string> check)
    {
        Directory.CreateDirectory(root);
        var started = false;
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            var exception = Capture(() => LibraryProcess.Run(StartInfo("wait", Path.Combine(root, "pre-canceled")),
                TimeSpan.FromSeconds(2), canceled.Token, () => started = true, "pre-canceled"));
            check(exception is OperationCanceledException && !started && !File.Exists(Path.Combine(root, "pre-canceled")),
                "Library process: pre-canceled request does not start a process");
        }
        check(Capture(() => LibraryProcess.Run(StartInfo("wait", Path.Combine(root, "invalid-timeout")),
            TimeSpan.Zero, default, () => started = true, "invalid timeout")) is ArgumentOutOfRangeException,
            "Library process: invalid timeout is rejected before launch");
        started = false;
        check(Capture(() => LibraryProcess.Run(new ProcessStartInfo(Path.Combine(root, "missing.exe")) { UseShellExecute = false },
            TimeSpan.FromSeconds(2), default, () => started = true, "missing")) is Win32Exception && !started,
            "Library process: launch failure does not mark a DLL as attempted");
        foreach (var mode in new[] { "success", "failure" })
        {
            var notified = 0;
            var marker = Path.Combine(root, mode + " с пробелами.pid");
            var result = LibraryProcess.Run(StartInfo(mode, marker), TimeSpan.FromSeconds(10),
                default, () => notified++, mode);
            check(result == (mode == "success") && notified == 1 && File.Exists(marker),
                $"Library process: {mode} returns the actual exit status with Unicode and spaces in arguments");
        }
        foreach (var cancel in new[] { false, true })
        {
            using var probe = new Probe(root, cancel ? "cancel-tree" : "timeout-tree", "tree");
            using var cancellation = new CancellationTokenSource();
            var watch = Stopwatch.StartNew();
            var exception = Capture(() => probe.Run(cancellation.Token, () => { if (cancel) cancellation.Cancel(); }));
            if (cancel ? exception is not OperationCanceledException : exception is not TimeoutException)
                throw new InvalidOperationException("Unexpected process interruption result.", exception);
            check(cancel ? exception is OperationCanceledException : exception is TimeoutException,
                $"Library process: {(cancel ? "cancellation" : "timeout")} is reported distinctly");
            check(probe.AllExited && probe.ProcessCount == 2,
                $"Library process: {(cancel ? "canceled" : "timed-out")} parent and its owned child have exited before return");
            check(watch.Elapsed < TimeSpan.FromSeconds(15), "Library process: interrupted wait is bounded");
        }
        foreach (var scenario in new[] { "cancel", "timeout", "rollback-timeout", "not-started", "still-running" })
            await CheckInstallAsync(root, scenario, check);
        foreach (var scenario in new[] { "timeout", "cancel", "failure", "still-running" })
            await CheckUninstallAsync(root, scenario, check);
    }

    private static async Task CheckInstallAsync(string root, string scenario, Action<bool, string> check)
    {
        var work = Path.Combine(root, "install-" + scenario); Directory.CreateDirectory(work);
        var source = Path.Combine(work, "library.dll"); File.WriteAllText(source, "new");
        var target = Path.Combine(work, "target"); Directory.CreateDirectory(target);
        var dll = Path.Combine(target, "library.dll"); File.WriteAllText(dll, "old");
        InstallRecordFile.Save(target, new InstallRecord { ProductCode = scenario, Name = scenario, InstallDirectory = target, Libraries = ["library.dll"] });
        var originalRecord = File.ReadAllText(InstallRecordFile.PathFor(target));
        var manifest = new SetupManifest
        {
            ProductCode = scenario, Name = scenario, Components = [new() { Id = "core", Name = "Core", Required = true }],
            Libraries = ["library.dll"],
            Files = [new() { Path = "library.dll", ComponentId = "core", Size = 3, Sha256 = FileFingerprintService.Compute(source).Sha256 }]
        };
        var zip = Path.Combine(work, "package.zip");
        SetupPackageWriter.Write(zip, manifest, [new("library.dll", source)], []);
        var exe = Path.Combine(work, "package.exe"); File.WriteAllBytes(exe, [0x4d, 0x5a, 0, 0]);
        SetupPackageWriter.AppendToExecutable(exe, zip);
        using var package = SetupPackage.Open(exe);
        using var cancellation = new CancellationTokenSource();
        using var probe = new Probe(root, "install-" + scenario, "wait");
        var undoCount = 0; var oldRegistered = false; var undoAfterStop = true; var cleanupIgnoresCancellation = true;
        bool Registrar(string path, bool unregister, CancellationToken token, Action notify)
        {
            if (File.ReadAllText(path) == "old") { oldRegistered = true; notify(); return true; }
            if (unregister)
            {
                undoCount++; undoAfterStop &= probe.AllExited; cleanupIgnoresCancellation &= !token.CanBeCanceled;
                if (scenario == "rollback-timeout") return probe.Run(token, notify);
                notify(); return true;
            }
            if (scenario == "not-started") return false;
            if (scenario == "still-running") { notify(); throw new LibraryProcessStillRunningException("simulated live DLL process"); }
            if (scenario == "rollback-timeout") { notify(); cancellation.Cancel(); return true; }
            return probe.Run(token, () => { notify(); if (scenario == "cancel") cancellation.Cancel(); });
        }
        Exception? failure = null;
        try
        {
            await SetupHost.InstallForTestsAsync(package, target, ["core"], new SilentProgress(), null,
                new SetupInstallOptions(CreateShortcuts: false, CopyUninstaller: false, LibraryRegistrar: Registrar), cancellation.Token);
        }
        catch (Exception ex) { failure = ex; }
        check(scenario switch
        {
            "cancel" => failure is OperationCanceledException,
            "timeout" => failure is TimeoutException && failure.Message.Contains("test library"),
            "rollback-timeout" or "still-running" => failure is InvalidOperationException && failure.Message.Contains("Откат выполнен не полностью"),
            _ => failure is InvalidOperationException
        }, $"Library process install {scenario}: reports the correct failure");
        var preserved = scenario is "rollback-timeout" or "still-running";
        check(File.ReadAllText(dll) == (preserved ? "new" : "old") &&
              Directory.GetFiles(target, "*.ib-backup-*").Length == (preserved ? 1 : 0),
            $"Library process install {scenario}: payload and old backup are retained only when cleanup is unsafe");
        check(File.ReadAllText(InstallRecordFile.PathFor(target)) == originalRecord,
            $"Library process install {scenario}: previous journal survives");
        check(undoCount == (scenario is "not-started" or "still-running" ? 0 : 1) && undoAfterStop && cleanupIgnoresCancellation &&
              oldRegistered == (!preserved && scenario != "not-started"),
            $"Library process install {scenario}: undo follows process exit and restores only an attempted old registration");
        check(probe.AllExited, $"Library process install {scenario}: no owned helper is left running");
    }

    private static async Task CheckUninstallAsync(string root, string scenario, Action<bool, string> check)
    {
        var target = Path.Combine(root, "uninstall-" + scenario); Directory.CreateDirectory(target);
        var dll = Path.Combine(target, "library.dll"); File.WriteAllText(dll, "inert");
        InstallRecordFile.Save(target, new InstallRecord
        {
            ProductCode = scenario, Name = scenario, InstallDirectory = target, Libraries = ["library.dll"],
            Files = [new() { RelativePath = "library.dll", Size = 5 }]
        });
        var journal = File.ReadAllText(InstallRecordFile.PathFor(target));
        using var cancellation = new CancellationTokenSource();
        using var probe = new Probe(root, "uninstall-" + scenario, "wait");
        bool Registrar(string path, bool unregister, CancellationToken token, Action notify)
        {
            if (scenario == "failure") { notify(); return false; }
            if (scenario == "still-running") { notify(); throw new LibraryProcessStillRunningException("simulated live DLL process"); }
            return probe.Run(token, () => { notify(); if (scenario == "cancel") cancellation.Cancel(); });
        }
        UninstallResult? result = null; Exception? failure = null;
        try { result = await SetupHost.UninstallForTestsAsync(target, new SilentProgress(), Registrar, cancellation.Token); }
        catch (Exception ex) { failure = ex; }
        check(scenario == "cancel" ? failure is OperationCanceledException :
                failure is null && result is { CleanupComplete: false, RemovedFiles: 0 } && result.Warnings.Any(w => w.Contains("library.dll")),
            $"Library process uninstall {scenario}: reports interruption or incomplete cleanup");
        check(File.ReadAllText(dll) == "inert" && File.ReadAllText(InstallRecordFile.PathFor(target)) == journal && probe.AllExited,
            $"Library process uninstall {scenario}: preserves payload and journal for retry");
        var retried = await SetupHost.UninstallForTestsAsync(target, new SilentProgress(), (_, _, _, notify) => { notify(); return true; }, default);
        check(retried.CleanupComplete && retried.RemovedFiles == 1 && !File.Exists(dll) && !File.Exists(InstallRecordFile.PathFor(target)),
            $"Library process uninstall {scenario}: retry completes cleanup");
    }

    private static ProcessStartInfo StartInfo(string mode, string marker)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test executable.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (var arg in new[] { "--library-process-probe", mode, marker }) start.ArgumentList.Add(arg);
        return start;
    }

    private static int WaitForMarker(string marker)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (File.Exists(marker) && int.TryParse(File.ReadAllText(marker), out var pid)) return pid;
            Thread.Sleep(10);
        }
        throw new TimeoutException("Test helper did not become ready: " + marker);
    }

    private sealed class Probe(string root, string name, string mode) : IDisposable
    {
        private readonly string _marker = Path.Combine(root, name + ".pid");
        private readonly List<Process> _processes = [];
        public int ProcessCount => _processes.Count;
        public bool AllExited => _processes.All(p => p.WaitForExit(5000));
        public bool Run(CancellationToken token, Action started)
            => LibraryProcess.Run(StartInfo(mode, _marker), TimeSpan.FromSeconds(2), token, () =>
            {
                started();
                _processes.Add(Process.GetProcessById(WaitForMarker(_marker)));
                if (mode == "tree") _processes.Add(Process.GetProcessById(WaitForMarker(_marker + ".child")));
            }, "test library " + name);
        public void Dispose()
        {
            foreach (var process in _processes)
            {
                try { if (!process.HasExited) { process.Kill(true); process.WaitForExit(5000); } }
                finally { process.Dispose(); }
            }
        }
    }

    private static Exception? Capture(Func<bool> action)
    {
        try { action(); return null; } catch (Exception ex) { return ex; }
    }
    private sealed class SilentProgress : IProgress<InstallProgress> { public void Report(InstallProgress value) { } }
}
