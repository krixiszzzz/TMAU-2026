using System.IO;
using InstallerBuilder.App.Services;
using InstallerBuilder.Package;
using InstallerBuilder.SetupStub.Services;
using Microsoft.Win32;

namespace InstallerBuilder.Checks;

internal static class LibraryRollbackChecks
{
    public static async Task RunAsync(string folder, Action<bool, string> check)
    {
        var permitted = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        var root = Path.GetFullPath(Path.Combine(folder, "library-rollback"));
        if (!root.StartsWith(permitted, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid test directory.");
        try
        {
            await CheckScenario(root, "fresh-cancel", check);
            await CheckScenario(root, "overwrite-cancel", check);
            await CheckScenario(root, "second-register-fails", check);
            await CheckScenario(root, "unregister-fails", check);
            await CheckScenario(root, "unregister-throws", check);
            await CheckScenario(root, "upgrade-cancel", check);
            await CheckScenario(root, "upgrade-register-fails", check);
            await CheckScenario(root, "upgrade-first-register-fails", check);
            await CheckScenario(root, "restore-register-fails", check);
            await RegistryOverlapAsync(root, check);
        }
        finally
        {
            if (root.StartsWith(permitted, StringComparison.OrdinalIgnoreCase) && Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static async Task CheckScenario(string root, string scenario, Action<bool, string> check)
    {
        var work = Path.Combine(root, scenario);
        var source = Path.Combine(work, "source");
        var target = Path.Combine(work, "target");
        Directory.CreateDirectory(Path.Combine(source, "Program"));
        Directory.CreateDirectory(Path.Combine(source, "Optional"));
        foreach (var relative in new[] { "Program/one.dll", "Program/two.ocx", "Optional/skip.dll" })
            File.WriteAllText(Path.Combine(source, relative), "new " + relative);
        var upgrade = scenario.StartsWith("upgrade-") || scenario == "restore-register-fails";
        var overwrite = upgrade || scenario == "overwrite-cancel";
        var oldFile = Path.Combine(target, "Program", "one.dll");
        string? originalRecord = null;
        if (overwrite)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(oldFile)!);
            File.WriteAllText(oldFile, "old library");
            if (upgrade)
            {
                InstallRecordFile.Save(target, new InstallRecord
                {
                    ProductCode = scenario, Name = scenario, Version = "1.0", InstallDirectory = target,
                    Libraries = ["Program/one.dll"]
                });
                originalRecord = File.ReadAllText(InstallRecordFile.PathFor(target));
            }
        }
        var manifest = new SetupManifest
        {
            ProductCode = scenario, Name = scenario, Version = "2.0",
            Components = [new() { Id = "core", Name = "Core", Required = true }, new() { Id = "optional", Name = "Optional" }],
            Libraries = ["Program/one.dll", "Program/two.ocx", "Optional/skip.dll"],
            Files = new[] { "Program/one.dll", "Program/two.ocx", "Optional/skip.dll" }.Select(relative =>
            {
                var path = Path.Combine(source, relative);
                return new SetupFile { Path = relative, ComponentId = relative.StartsWith("Optional") ? "optional" : "core",
                    Size = new FileInfo(path).Length, Sha256 = FileFingerprintService.Compute(path).Sha256 };
            }).ToList()
        };
        var zip = Path.Combine(work, "package.zip");
        SetupPackageWriter.Write(zip, manifest, manifest.Files.Select(f => new PackageSourceFile(f.Path, Path.Combine(source, f.Path))).ToList(), []);
        var executable = Path.Combine(work, "package.exe"); File.WriteAllBytes(executable, [0x4d, 0x5a, 0, 0]);
        SetupPackageWriter.AppendToExecutable(executable, zip);
        using var package = SetupPackage.Open(executable);
        using var cancellation = new CancellationTokenSource();
        var registrations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (upgrade) registrations["Program/one.dll"] = "old library";
        var events = new List<string>();
        bool Registrar(string path, bool unregister, CancellationToken token, Action started)
        {
            token.ThrowIfCancellationRequested();
            started();
            // This is an in-memory substitute, not a COM library or regsvr32.
            if (!Path.GetFullPath(path).StartsWith(Path.GetFullPath(target) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Registrar escaped the owned test directory.");
            var relative = Path.GetRelativePath(target, path).Replace('\\', '/');
            var content = File.ReadAllText(path); // Must still be the newly installed DLL on /u.
            events.Add((unregister ? "unregister " : "register ") + content);
            if (unregister)
            {
                if (scenario == "unregister-fails") return false;
                if (scenario == "unregister-throws") throw new IOException("simulated unregister failure");
                registrations.Remove(relative); return true;
            }
            if (content == "old library" && scenario == "restore-register-fails") return false;
            if (content != "old library" && relative == "Program/one.dll" && scenario == "upgrade-first-register-fails")
            { registrations[relative] = "partially changed registration"; return false; }
            if (relative == "Program/two.ocx" && scenario is "second-register-fails" or "upgrade-register-fails") return false;
            registrations[relative] = content;
            if (relative == "Program/two.ocx") cancellation.Cancel();
            return true;
        }
        Exception? failure = null;
        try
        {
            await SetupHost.InstallForTestsAsync(package, target, ["core"], new SilentProgress(), null,
                new SetupInstallOptions(CreateShortcuts: false, CopyUninstaller: false, LibraryRegistrar: Registrar), cancellation.Token);
        }
        catch (Exception ex) { failure = ex; }
        check(failure is not null, $"Library rollback {scenario}: install stops before registry and Apps integration");
        if (scenario is "unregister-fails" or "unregister-throws" or "restore-register-fails")
        {
            check(failure is InvalidOperationException && failure.Message.Contains("Откат выполнен не полностью") &&
                  failure.Message.Contains(scenario == "restore-register-fails" ? "one.dll" : "two.ocx"),
                $"Library rollback {scenario}: failed cleanup is reported with the affected library");
        }
        else
        {
            check(registrations.Count == (upgrade ? 1 : 0) && (!upgrade || registrations["Program/one.dll"] == "old library"),
                $"Library rollback {scenario}: registrations return to their original state");
            check(scenario == "upgrade-first-register-fails"
                    ? events.Contains("register old library") && events.Contains("unregister new Program/one.dll")
                    : events.Contains("unregister new Program/one.dll") &&
                      (scenario.Contains("register-fails") || events.Contains("unregister new Program/two.ocx")),
                scenario == "upgrade-first-register-fails"
                    ? "Library rollback restores previous registration after a partially failed first registration"
                    : $"Library rollback {scenario}: unregister sees new DLL bytes before file restoration");
        }
        var preserved = scenario is "unregister-fails" or "unregister-throws";
        if (preserved)
            check(File.ReadAllText(oldFile) == "new Program/one.dll", $"Library rollback {scenario}: DLL is preserved for registration cleanup");
        else if (overwrite)
            check(File.ReadAllText(oldFile) == "old library", $"Library rollback {scenario}: previous DLL bytes are restored");
        else
            check(!File.Exists(oldFile), $"Library rollback {scenario}: new DLL file is removed");
        check(File.Exists(Path.Combine(target, "Program", "two.ocx")) == preserved && !Directory.Exists(Path.Combine(target, "Optional")),
            $"Library rollback {scenario}: OCX is retained only when its cleanup fails and excluded component is untouched");
        if (upgrade)
            check(File.ReadAllText(InstallRecordFile.PathFor(target)) == originalRecord, $"Library rollback {scenario}: previous install record is preserved");
        if (scenario == "fresh-cancel")
            check(failure is OperationCanceledException && events.SequenceEqual(new[]
            {
                "register new Program/one.dll", "register new Program/two.ocx",
                "unregister new Program/two.ocx", "unregister new Program/one.dll"
            }), "Library rollback cancels with reverse registration order");
    }

    private static async Task RegistryOverlapAsync(string root, Action<bool, string> check)
    {
        var work = Path.Combine(root, "registry-overlap"); Directory.CreateDirectory(work);
        var target = Path.Combine(work, "target"); Directory.CreateDirectory(target);
        var library = Path.Combine(target, "library.dll"); File.WriteAllText(library, "old");
        var source = Path.Combine(work, "library.dll"); File.WriteAllText(source, "new");
        InstallRecordFile.Save(target, new InstallRecord
        {
            ProductCode = "registry-overlap", Name = "Overlap", InstallDirectory = target, Libraries = ["library.dll"]
        });
        var keyPath = @"Software\InstallerBuilderRollbackCheck_" + Guid.NewGuid().ToString("N");
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        // Only this unique disposable key is ever accessed; no real COM classes.
        using var key = baseKey.CreateSubKey(keyPath, true);
        try
        {
            key.SetValue("handler", "old COM", RegistryValueKind.String);
            var manifest = new SetupManifest
            {
                ProductCode = "registry-overlap", Name = "Overlap", Version = "2.0",
                Components = [new() { Id = "core", Name = "Core", Required = true }],
                Libraries = ["library.dll"],
                Files = [new() { Path = "library.dll", ComponentId = "core", Size = new FileInfo(source).Length,
                    Sha256 = FileFingerprintService.Compute(source).Sha256 }],
                Registry = [new() { Hive = "HKCU", Key = keyPath, Name = "handler", Kind = "SZ", Value = "project override" }]
            };
            var zip = Path.Combine(work, "package.zip");
            SetupPackageWriter.Write(zip, manifest, [new("library.dll", source)], []);
            var executable = Path.Combine(work, "package.exe"); File.WriteAllBytes(executable, [0x4d, 0x5a, 0, 0]);
            SetupPackageWriter.AppendToExecutable(executable, zip);
            using var package = SetupPackage.Open(executable);
            using var cancellation = new CancellationTokenSource();
            var unregisterSawNewRegistration = false;
            var conflictSeen = false;
            bool Registrar(string path, bool unregister, CancellationToken token, Action started)
            {
                token.ThrowIfCancellationRequested();
                started();
                if (unregister)
                {
                    unregisterSawNewRegistration = (string?)key.GetValue("handler") == "new COM";
                    key.DeleteValue("handler", false);
                }
                else key.SetValue("handler", File.ReadAllText(path) == "old" ? "old COM" : "new COM", RegistryValueKind.String);
                return true;
            }
            var canceled = false;
            try
            {
                await SetupHost.InstallForTestsAsync(package, target, ["core"], new CancelBeforeEnvironment(cancellation),
                    _ => { conflictSeen = true; return ConflictChoice.Yes; },
                    new SetupInstallOptions(CreateShortcuts: false, CopyUninstaller: false, LibraryRegistrar: Registrar), cancellation.Token);
            }
            catch (OperationCanceledException) { canceled = true; }
            check(canceled && conflictSeen, "Library rollback overlap: cancellation happens after the real registry writer overrides the test value");
            check(unregisterSawNewRegistration, "Library rollback restores project registry writes before unregistering the new DLL");
            check((string?)key.GetValue("handler") == "old COM" && File.ReadAllText(library) == "old",
                "Library rollback leaves the previous DLL and its registration rather than the interim new registration");
        }
        finally
        {
            key.Dispose();
            baseKey.DeleteSubKey(keyPath, false);
        }
    }

    private sealed class CancelBeforeEnvironment(CancellationTokenSource cancellation) : IProgress<InstallProgress>
    {
        public void Report(InstallProgress value) { if (value.Percent == 78) cancellation.Cancel(); }
    }
    private sealed class SilentProgress : IProgress<InstallProgress> { public void Report(InstallProgress value) { } }
}
