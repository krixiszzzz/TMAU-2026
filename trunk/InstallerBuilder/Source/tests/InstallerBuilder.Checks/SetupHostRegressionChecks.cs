using System.Diagnostics;
using System.IO;
using InstallerBuilder.App.Services;
using InstallerBuilder.Package;
using InstallerBuilder.SetupStub.Services;

namespace InstallerBuilder.Checks;

// Регрессии по замечаниям к PR #6: история повторной установки,
// отмена после распаковки и junction за пределами папки установки.
internal static class SetupHostRegressionChecks
{
    public static async Task RunAsync(string folder, Action<bool, string> check)
    {
        var root = Path.Combine(folder, "setup-host-regression");
        try
        {
            Directory.CreateDirectory(root);
            await RepeatInstallKeepsHistoryAsync(root, check);
            await CancellationRollsBackAsync(root, check);
            await JunctionCannotEscapeOnInstallAsync(root, check);
            await JunctionCannotEscapeOnUninstallAsync(root, check);
            await ParentJunctionInstallAsync(root, check, createTarget: true);
            await ParentJunctionInstallAsync(root, check, createTarget: false);
            await ParentJunctionUninstallAsync(root, check);
            await EmptyShortcutFolderRemovedAsync(root, check);
            await CommonShortcutFolderPreservedAsync(root, check);
            await SpecialProductNamesAsync(root, check);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    private static async Task RepeatInstallKeepsHistoryAsync(string root, Action<bool, string> check)
    {
        var work = Path.Combine(root, "repeat");
        Directory.CreateDirectory(Path.Combine(work, "source", "Program"));
        Directory.CreateDirectory(Path.Combine(work, "source", "Docs"));
        Directory.CreateDirectory(Path.Combine(work, "source", "Saves"));
        File.WriteAllText(Path.Combine(work, "source", "Program", "app.cmd"), "core");
        File.WriteAllText(Path.Combine(work, "source", "Docs", "readme.txt"), "docs");
        File.WriteAllText(Path.Combine(work, "source", "Saves", "default.json"), "{}");

        var manifest = new SetupManifest
        {
            ProductCode = "repeat-product",
            Name = "Repeat Product",
            Version = "1.0.0",
            MainFile = "Program/app.cmd",
            Components =
            [
                new() { Id = "core", Name = "Core", Required = true },
                new() { Id = "docs", Name = "Docs", SelectedByDefault = true },
                new() { Id = "saves", Name = "Saves" }
            ],
            Files =
            [
                FileEntry("Program/app.cmd", "core", work),
                FileEntry("Docs/readme.txt", "docs", work),
                FileEntry("Saves/default.json", "saves", work)
            ]
        };
        using var package = CreatePackage(work, manifest);
        var target = Path.Combine(work, "installed");
        var options = new SetupInstallOptions(ApplySystemIntegration: false, CreateShortcuts: false,
            CopyUninstaller: false, WriteRecord: true);

        await SetupHost.InstallForTestsAsync(package, target, ["core", "docs"],
            new Progress<InstallProgress>(), null, options, CancellationToken.None);
        check(File.Exists(Path.Combine(target, "Docs", "readme.txt")), "Repeat install: Docs installed first");

        await SetupHost.InstallForTestsAsync(package, target, ["core"],
            new Progress<InstallProgress>(), null, options, CancellationToken.None);
        var record = InstallRecordFile.Load(target);
        check(record.Files.Count == 2 && File.Exists(Path.Combine(target, "Docs", "readme.txt")),
            "Repeat install keeps previous component in the merged record");

        var uninstall = await SetupHost.UninstallAsync(target, new Progress<InstallProgress>(), CancellationToken.None);
        check(!File.Exists(Path.Combine(target, "Docs", "readme.txt")) &&
              !File.Exists(Path.Combine(target, "Program", "app.cmd")) &&
              uninstall.RemovedFiles == 2 && uninstall.CleanupComplete,
            "Uninstall removes files from both installations");
    }

    private static async Task CancellationRollsBackAsync(string root, Action<bool, string> check)
    {
        var work = Path.Combine(root, "cancel");
        Directory.CreateDirectory(Path.Combine(work, "source", "Program"));
        File.WriteAllText(Path.Combine(work, "source", "Program", "app.cmd"), "cancel");
        var manifest = new SetupManifest
        {
            ProductCode = "cancel-product",
            Name = "Cancel Product",
            Version = "1.0.0",
            Components = [new() { Id = "core", Name = "Core", Required = true }],
            Files = [FileEntry("Program/app.cmd", "core", work)]
        };
        using var package = CreatePackage(work, manifest);
        var target = Path.Combine(work, "installed");
        using var cancellation = new CancellationTokenSource();
        var progress = new CancelAtRegistryProgress(cancellation);
        var options = new SetupInstallOptions(ApplySystemIntegration: false, CreateShortcuts: false,
            CopyUninstaller: false, WriteRecord: false);
        var canceled = false;
        try
        {
            await SetupHost.InstallForTestsAsync(package, target, ["core"], progress, null, options,
                cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        check(canceled && (!Directory.Exists(target) || !Directory.EnumerateFileSystemEntries(target).Any()),
            "Cancellation after extraction rolls files back");
    }

    private static async Task JunctionCannotEscapeOnInstallAsync(string root, Action<bool, string> check)
    {
        var work = Path.Combine(root, "junction-install");
        var source = Path.Combine(work, "source");
        var outside = Path.Combine(work, "outside");
        var target = Path.Combine(work, "target");
        Directory.CreateDirectory(Path.Combine(source, "nested"));
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(source, "nested", "keep.txt"), "inside payload");
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "outside sentinel");
        var link = Path.Combine(target, "nested");
        if (!CreateJunction(link, outside))
        {
            check(true, "Junction install test skipped: mklink /J unavailable");
            return;
        }
        try
        {
            var manifest = new SetupManifest
            {
                ProductCode = "junction-install",
                Name = "Junction Install",
                Version = "1.0.0",
                Components = [new() { Id = "core", Name = "Core", Required = true }],
                Files = [FileEntry("nested/keep.txt", "core", work)]
            };
            using var package = CreatePackage(work, manifest);
            var blocked = false;
            try
            {
                await SetupHost.InstallForTestsAsync(package, target, ["core"],
                    new Progress<InstallProgress>(), null,
                    new SetupInstallOptions(false, false, false, false), CancellationToken.None);
            }
            catch (InvalidDataException)
            {
                blocked = true;
            }
            check(blocked && File.ReadAllText(Path.Combine(outside, "keep.txt")) == "outside sentinel",
                "Install through junction is rejected without touching outside");
        }
        finally
        {
            RemoveJunction(link);
        }
    }

    private static async Task JunctionCannotEscapeOnUninstallAsync(string root, Action<bool, string> check)
    {
        var work = Path.Combine(root, "junction-uninstall");
        var outside = Path.Combine(work, "outside");
        var target = Path.Combine(work, "target");
        Directory.CreateDirectory(Path.Combine(outside, "nested"));
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(outside, "nested", "keep.txt"), "outside sentinel");
        var link = Path.Combine(target, "nested");
        if (!CreateJunction(link, Path.Combine(outside, "nested")))
        {
            check(true, "Junction uninstall test skipped: mklink /J unavailable");
            return;
        }
        try
        {
            InstallRecordFile.Save(target, new InstallRecord
            {
                ProductCode = "junction-uninstall",
                Name = "Junction Uninstall",
                Version = "1.0.0",
                InstallDirectory = target,
                Files = [new() { RelativePath = "nested/keep.txt", ComponentId = "core", Size = 15, Sha256 = "" }]
            });
            var result = await SetupHost.UninstallAsync(target, new Progress<InstallProgress>(), CancellationToken.None);
            check(File.ReadAllText(Path.Combine(outside, "nested", "keep.txt")) == "outside sentinel" &&
                  !result.CleanupComplete && result.Warnings.Count > 0 &&
                  File.Exists(Path.Combine(target, "install-manifest.json")),
                "Uninstall through junction is blocked and keeps the record");
        }
        finally
        {
            RemoveJunction(link);
        }
    }

    private static async Task ParentJunctionInstallAsync(string root, Action<bool, string> check, bool createTarget)
    {
        var name = createTarget ? "parent-junction-existing" : "parent-junction-missing";
        var work = Path.Combine(root, name);
        var realParent = Path.Combine(work, "real-parent");
        var linkParent = Path.Combine(work, "parent-link");
        var source = Path.Combine(work, "source");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(realParent);
        File.WriteAllText(Path.Combine(source, "keep.txt"), "payload");
        var target = Path.Combine(linkParent, createTarget ? "child" : "new-child");
        if (createTarget)
        {
            Directory.CreateDirectory(Path.Combine(realParent, "child"));
            File.WriteAllText(Path.Combine(realParent, "child", "keep.txt"), "outside sentinel");
        }
        if (!CreateJunction(linkParent, realParent))
        {
            check(true, "Parent junction install test skipped: mklink /J unavailable");
            return;
        }
        try
        {
            var manifest = new SetupManifest
            {
                ProductCode = "parent-junction-" + name,
                Name = "Parent Junction",
                Version = "1.0.0",
                Components = [new() { Id = "core", Name = "Core", Required = true }],
                Files = [FileEntry("keep.txt", "core", work)]
            };
            using var package = CreatePackage(work, manifest);
            var blocked = false;
            try
            {
                await SetupHost.InstallForTestsAsync(package, target, ["core"],
                    new Progress<InstallProgress>(), null,
                    new SetupInstallOptions(false, false, false, false), CancellationToken.None);
            }
            catch (InvalidDataException)
            {
                blocked = true;
            }
            var expected = createTarget
                ? File.ReadAllText(Path.Combine(realParent, "child", "keep.txt")) == "outside sentinel"
                : !Directory.Exists(Path.Combine(realParent, "new-child"));
            check(blocked && expected,
                createTarget
                    ? "Parent junction above existing install folder is rejected"
                    : "Parent junction above missing install folder is rejected");
        }
        finally
        {
            RemoveJunction(linkParent);
        }
    }

    private static async Task ParentJunctionUninstallAsync(string root, Action<bool, string> check)
    {
        var work = Path.Combine(root, "parent-junction-uninstall");
        var realParent = Path.Combine(work, "real-parent");
        var targetReal = Path.Combine(realParent, "child");
        var linkParent = Path.Combine(work, "parent-link");
        Directory.CreateDirectory(targetReal);
        File.WriteAllText(Path.Combine(targetReal, "keep.txt"), "outside sentinel");
        InstallRecordFile.Save(targetReal, new InstallRecord
        {
            ProductCode = "parent-junction-uninstall",
            Name = "Parent Junction Uninstall",
            Version = "1.0.0",
            InstallDirectory = targetReal,
            Files = [new() { RelativePath = "keep.txt", ComponentId = "core", Size = 15, Sha256 = "" }]
        });
        if (!CreateJunction(linkParent, realParent))
        {
            check(true, "Parent junction uninstall test skipped: mklink /J unavailable");
            return;
        }
        try
        {
            var targetLink = Path.Combine(linkParent, "child");
            var blocked = false;
            try
            {
                await SetupHost.UninstallAsync(targetLink, new Progress<InstallProgress>(), CancellationToken.None);
            }
            catch (InvalidDataException)
            {
                blocked = true;
            }
            check(blocked && File.Exists(Path.Combine(targetReal, "keep.txt")) &&
                  File.Exists(Path.Combine(targetReal, "install-manifest.json")),
                "Parent junction above install folder blocks uninstall");
        }
        finally
        {
            RemoveJunction(linkParent);
        }
    }

    private static async Task EmptyShortcutFolderRemovedAsync(string root, Action<bool, string> check)
    {
        var target = Path.Combine(root, "empty-shortcut-folder");
        var product = "IB Empty Shortcut " + Guid.NewGuid().ToString("N")[..8];
        var startMenuPrograms = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs");
        var productFolder = Path.Combine(startMenuPrograms, product);
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(productFolder);
        var shortcut = Path.Combine(productFolder, product + ".lnk");
        File.WriteAllText(shortcut, "not a real shortcut");
        try
        {
            InstallRecordFile.Save(target, new InstallRecord
            {
                ProductCode = "empty-shortcut-folder",
                Name = product,
                Version = "1.0.0",
                InstallDirectory = target,
                Shortcuts = [shortcut]
            });
            var result = await SetupHost.UninstallAsync(target, new Progress<InstallProgress>(), CancellationToken.None);
            check(!Directory.Exists(productFolder) && result.CleanupComplete,
                "Uninstall removes empty product folder in Start Menu");
        }
        finally
        {
            try { if (Directory.Exists(productFolder)) Directory.Delete(productFolder, true); } catch { }
        }
    }

    private static async Task CommonShortcutFolderPreservedAsync(string root, Action<bool, string> check)
    {
        foreach (var folderName in new[] { "Desktop", "Quick Launch" })
        {
            var work = Path.Combine(root, "common-folder-" + folderName.Replace(' ', '-'));
            var target = Path.Combine(work, "target");
            var commonFolder = Path.Combine(work, folderName);
            Directory.CreateDirectory(target);
            Directory.CreateDirectory(commonFolder);
            var shortcut = Path.Combine(commonFolder, folderName + ".lnk");
            File.WriteAllText(shortcut, "not a real shortcut");
            InstallRecordFile.Save(target, new InstallRecord
            {
                ProductCode = "common-folder-" + folderName,
                Name = folderName,
                Version = "1.0.0",
                InstallDirectory = target,
                Shortcuts = [shortcut]
            });
            var result = await SetupHost.UninstallAsync(target, new Progress<InstallProgress>(), CancellationToken.None);
            check(Directory.Exists(commonFolder) && result.CleanupComplete,
                $"Uninstall preserves common {folderName} folder");
        }
    }

    private static async Task SpecialProductNamesAsync(string root, Action<bool, string> check)
    {
        var programs = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"));
        check(SetupHost.SafeName(".") == "Application" && SetupHost.SafeName("..") == "Application",
            "Special product names . and .. do not become path segments");

        var specialFolder = SetupHost.StartMenuProductFolder(".");
        check(!specialFolder.Equals(programs, StringComparison.OrdinalIgnoreCase) &&
              specialFolder.StartsWith(programs + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "Special product folder is a strict child of Start Menu Programs");

        var work = Path.Combine(root, "special-product-name");
        var target = Path.Combine(work, "target");
        Directory.CreateDirectory(target);
        var shortcut = Path.Combine(programs, "IB Special Dot " + Guid.NewGuid().ToString("N")[..8] + ".lnk");
        File.WriteAllText(shortcut, "not a real shortcut");
        try
        {
            InstallRecordFile.Save(target, new InstallRecord
            {
                ProductCode = "special-product-name",
                Name = ".",
                Version = "1.0.0",
                InstallDirectory = target,
                Shortcuts = [shortcut]
            });
            var result = await SetupHost.UninstallAsync(target, new Progress<InstallProgress>(), CancellationToken.None);
            check(Directory.Exists(programs) && !File.Exists(shortcut) && result.CleanupComplete,
                "Uninstall does not delete shared Start Menu Programs for product named .");
        }
        finally
        {
            try { if (File.Exists(shortcut)) File.Delete(shortcut); } catch { }
        }
    }

    private static SetupFile FileEntry(string relative, string component, string work)
    {
        var full = Path.Combine(work, "source", relative.Replace('/', Path.DirectorySeparatorChar));
        return new SetupFile
        {
            Path = relative,
            ComponentId = component,
            Size = new FileInfo(full).Length,
            Sha256 = FileFingerprintService.Compute(full).Sha256
        };
    }

    private static SetupPackage CreatePackage(string work, SetupManifest manifest)
    {
        var packagePath = Path.Combine(work, "package.zip");
        var payload = manifest.Files.Select(file => new PackageSourceFile(file.Path,
            Path.Combine(work, "source", file.Path.Replace('/', Path.DirectorySeparatorChar)))).ToList();
        SetupPackageWriter.Write(packagePath, manifest, payload, []);
        var executable = Path.Combine(work, "package.exe");
        File.WriteAllBytes(executable, [0x4D, 0x5A, 0x90, 0x00, 0x03]);
        SetupPackageWriter.AppendToExecutable(executable, packagePath);
        return SetupPackage.Open(executable);
    }

    private static bool CreateJunction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        if (process is null) return false;
        process.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(link);
    }

    private static void RemoveJunction(string link)
    {
        if (!Directory.Exists(link)) return;
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c rmdir \"{link}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        });
        process?.WaitForExit();
    }

    private sealed class CancelAtRegistryProgress(CancellationTokenSource cancellation) : IProgress<InstallProgress>
    {
        public void Report(InstallProgress value)
        {
            if (value.Message.Contains("Запись настроек реестра", StringComparison.Ordinal))
                cancellation.Cancel();
        }
    }
}
