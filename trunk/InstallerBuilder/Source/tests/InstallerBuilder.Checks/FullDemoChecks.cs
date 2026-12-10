using System.Diagnostics;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InstallerBuilder.App.Services;
using InstallerBuilder.App.ViewModels;
using InstallerBuilder.Package;
using InstallerBuilder.SetupStub.Services;

namespace InstallerBuilder.Checks;

internal static class FullDemoChecks
{
    public static async Task RunAsync(string folder, Action<bool, string> check)
    {
        var permitted = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        var root = Path.GetFullPath(Path.Combine(folder, "full-demo Проверка с пробелами"));
        if (!root.StartsWith(permitted, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid test directory.");
        try { await RunCoreAsync(root, check); }
        finally
        {
            if (root.StartsWith(permitted, StringComparison.OrdinalIgnoreCase) && Directory.Exists(root)) Directory.Delete(root, true);
        }
        check(!Directory.Exists(root), "Full demo: relocated package and all install fixtures are cleaned up");
    }

    private static async Task RunCoreAsync(string root, Action<bool, string> check)
    {
        var bundled = DemoProjectService.DefaultFullDemoDirectory;
        check(File.Exists(Path.Combine(bundled, "native", "DemoCom.cpp")) &&
              File.Exists(Path.Combine(bundled, "Build-NativeDemo.ps1")), "Full demo: native sources and rebuild script ship beside the payload");
        foreach (var file in Directory.GetFiles(bundled, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(root, Path.GetRelativePath(bundled, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
        var factory = new DemoProjectService();
        var demo = factory.CreateFull(root);
        check(demo.Metadata.Name == "InstallerBuilder Full Demo" && demo.Components.Count == 3 &&
              demo.Components.Select(c => c.Id).SequenceEqual(new[] { "demo-core", "demo-docs", "demo-saves" }) &&
              demo.Components[0].Required && !demo.Components[1].Required && !demo.Components[2].Required && demo.Components.All(c => c.SelectedByDefault),
            "Full demo: required Program and optional Docs/Saves are preconfigured and selected");
        check(demo.SourceDirectory == Path.Combine(root, "payload") && demo.Appearance.BannerPath == Path.Combine(root, "branding", "banner.png") &&
              demo.Appearance.HeaderImagePath == Path.Combine(root, "branding", "logo.png") && demo.Installation.IconPath == Path.Combine(root, "branding", "setup.ico"),
            "Full demo: moving the example resolves all asset paths at its new location");
        var validation = new ProjectValidationService().Validate(demo);
        check(validation.ErrorCount == 0 && validation.WarningCount == 1 && validation.Issues.Single(i => i.Severity == IssueSeverity.Warning).Code == "SYSTEM_ACTIONS",
            "Full demo: preflight accepts the complete example and reports only the expected system-actions warning");
        var inventory = new PackageInventoryService().Scan(demo);
        check(inventory.Files.Count == 12 && inventory.UnassignedCount == 0,
            "Full demo: all twelve mixed-content payload files are assigned exactly once");
        var plan = SetupPackagePlanner.Create(demo);
        check(new[] { ".exe", ".dll", ".ttf", ".json", ".png", ".cmd", ".txt", ".ibdemo" }
                .All(extension => plan.Manifest.Files.Any(f => Path.GetExtension(f.Path) == extension)),
            "Full demo: payload covers native executables, libraries, font, configuration and nested pictures");
        check(plan.Manifest.Files.Single(f => f.Path == "Program/Fonts/OFL.txt").ComponentId == "demo-core" &&
              plan.Manifest.Files.Single(f => f.Path.EndsWith(".ttf")).ComponentId == "demo-core",
            "Full demo: font and its redistribution license are in the same required component");
        using (var stream = File.OpenRead(Path.Combine(demo.SourceDirectory, "Program", "DemoApp.exe")))
        using (var pe = new PEReader(stream))
            check(pe.PEHeaders.CoffHeader.Machine == Machine.Amd64 && pe.PEHeaders.CorHeader is null &&
                  pe.PEHeaders.PEHeader?.Subsystem == Subsystem.WindowsGui, "Full demo: main EXE is native Windows x64 without a CLR dependency");
        var manifest = ReadEmbeddedManifest(Path.Combine(demo.SourceDirectory, "Program", "DemoApp.exe"));
        XNamespace compatibility = "urn:schemas-microsoft-com:compatibility.v1";
        XNamespace privileges = "urn:schemas-microsoft-com:asm.v3";
        check(manifest.Descendants(compatibility + "supportedOS").Any(e =>
                string.Equals((string?)e.Attribute("Id"), "{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}", StringComparison.OrdinalIgnoreCase)),
            "Full demo: shipped native EXE declares Windows 10/11 compatibility in its embedded manifest");
        check(manifest.Descendants(privileges + "requestedExecutionLevel").Any(e =>
                (string?)e.Attribute("level") == "asInvoker" && (string?)e.Attribute("uiAccess") == "false"),
            "Full demo: native application runs as its caller without requesting elevation");
        foreach (var (name, machine) in new[] { ("DemoCom64.dll", Machine.Amd64), ("DemoCom32.dll", Machine.I386) })
        {
            using var stream = File.OpenRead(Path.Combine(demo.SourceDirectory, "Program", name));
            using var pe = new PEReader(stream);
            check(pe.PEHeaders.CoffHeader.Machine == machine && pe.PEHeaders.CorHeader is null &&
                  pe.PEHeaders.CoffHeader.Characteristics.HasFlag(Characteristics.Dll) && pe.PEHeaders.PEHeader?.ExportTableDirectory.Size > 0,
                $"Full demo: {name} is a native COM library for the declared architecture");
        }
        var fontPath = Path.Combine(demo.SourceDirectory, "Program", "Fonts", "Abel-Regular.ttf");
        var bundledFontPath = Path.Combine(bundled, "payload", "Program", "Fonts", "Abel-Regular.ttf");
        // DirectWrite can retain the font mapping for this process's lifetime.
        // Parse the bundled resource, whose lifetime matches the test host; the
        // relocated temporary copy is still checked byte-for-byte by SHA-256.
        var font = new GlyphTypeface(new Uri(bundledFontPath));
        var relocatedFontHash = FileFingerprintService.Compute(fontPath).Sha256;
        check(font.FamilyNames.Values.Contains("Abel") && font.CharacterToGlyphMap.ContainsKey('A') &&
              relocatedFontHash.Equals("8809DCAD25318225052F88333E208C5AAD4ADCB7B2C934C135735EC19AA410B4", StringComparison.OrdinalIgnoreCase) &&
              FileFingerprintService.Compute(bundledFontPath).Sha256 == relocatedFontHash,
            "Full demo: pinned unmodified Abel font is readable without installing it into Windows");
        check(File.ReadAllText(Path.Combine(demo.SourceDirectory, "Program", "Fonts", "OFL.txt")).Contains("SIL OPEN FONT LICENSE Version 1.1") &&
              File.ReadAllText(Path.Combine(demo.SourceDirectory, "Program", "Fonts", "SOURCE.txt")).Contains("https://github.com/google/fonts/tree/"),
            "Full demo: copyright license and upstream revision accompany the font");
        foreach (var (path, width, height) in new[] { (demo.Appearance.BannerPath, 480, 360), (demo.Appearance.HeaderImagePath, 128, 128) })
        {
            using var stream = File.OpenRead(path);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            check(frame.PixelWidth == width && frame.PixelHeight == height, "Full demo: branding image decodes at its intended size");
        }
        SetupIconValidator.Validate(demo.Installation.IconPath);
        check(plan.Branding.Count == 3 && plan.Manifest.Appearance.BannerFile == "banner.png" && plan.Manifest.Appearance.LogoFile == "logo.png",
            "Full demo: icon, welcome banner and header logo are embedded as branding rather than install payload");
        var imported = RegistryImportService.Load(Path.Combine(root, "demo-settings.reg"));
        var conflicts = RegistryImportService.Load(Path.Combine(root, "conflict-values.reg"));
        check(imported.Count == 4 && imported.All(entry => demo.Registry.Any(r => r.ComponentId == "demo-core" &&
              r.Hive == entry.Setting.Hive && r.Key == entry.Setting.Key && r.Name == entry.Setting.Name && r.Kind == entry.Setting.Kind &&
              r.Value.Replace(" ", "").Equals(entry.Setting.Value.Replace(" ", ""), StringComparison.OrdinalIgnoreCase))) &&
              conflicts.Count == 4 && conflicts.All(entry => demo.Registry.Any(r => r.Name == entry.Setting.Name && r.Value != entry.Setting.Value)),
            "Full demo: supplied REG agrees with the ready session and the conflict fixture provides distinct prior values");
        check(plan.Manifest.Registry.Count == 6 && plan.Manifest.Registry.All(r => r.Hive == "HKCU") &&
              plan.Manifest.Registry.Single(r => r.Name == "DocsInstalled").ComponentId == "demo-docs" &&
              plan.Manifest.Registry.Single(r => r.Name == "SavesDirectory").ComponentId == "demo-saves",
            "Full demo: registry examples are scoped to the demo and their chosen components");
        check(plan.Manifest.Environment.Count == 2 && plan.Manifest.Environment.All(e => e.Scope == "User" && e.ComponentId == "demo-core") &&
              plan.Manifest.Environment.Single(e => e.AppendToPath).Value == @"%InstallDir%\Program" &&
              plan.Manifest.Libraries.Count == 2 && plan.Manifest.Associations.Single().ComponentId == "demo-docs",
            "Full demo: user environment, both DLL registrations and optional document association reach the package");
        var files = new ProjectFileService();
        var session = Path.Combine(root, "saved-demo.installer.json");
        demo.Appearance.Theme = "Dark"; files.Save(session, demo);
        var restored = files.Load(session);
        check(files.Serialize(restored) == files.Serialize(demo) && restored.Appearance.Theme == "Dark",
            "Full demo: complex session round-trips components, paths, branding and every system action");
        var dialogs = new FakeDialogs { Choice = UnsavedChoice.Discard };
        var vm = new MainViewModel(dialogs);
        vm.OpenDemoCommand.Execute(null);
        check(vm.Project.Name == "InstallerBuilder Full Demo" && vm.IsDirty && vm.SelectedSection.IsComponents,
            "Full demo: the actual default menu action opens the complete preconfigured example");
        restored.Components.Clear();
        check(factory.CreateFull(root).Components.Count == 3, "Full demo: each opening returns an independent editable session");
        var missing = Path.Combine(root, "branding", "logo.png");
        File.Move(missing, missing + ".held");
        try
        {
            var rejected = false;
            try { factory.CreateFull(root); } catch (FileNotFoundException ex) { rejected = ex.Message.Contains("logo.png"); }
            check(rejected, "Full demo: incomplete distribution names the missing required asset");
        }
        finally { File.Move(missing + ".held", missing); }
        await RunSelfTestAsync(Path.Combine(demo.SourceDirectory, "Program", "DemoApp.exe"));
        check(true, "Full demo: native app loads its own DLL and creates/releases a COM object without registration");
        var zip = Path.Combine(root, "payload.zip");
        SetupPackageWriter.Write(zip, plan.Manifest, plan.Payload, plan.Branding);
        var executable = Path.Combine(root, "package-fixture.exe"); File.WriteAllBytes(executable, [0x4d, 0x5a, 0, 0]);
        SetupPackageWriter.AppendToExecutable(executable, zip);
        using var package = SetupPackage.Open(executable, verifyHash: true);
        check(package.Manifest.Files.Count == 12 && package.ReadBranding("banner.png")!.SequenceEqual(File.ReadAllBytes(demo.Appearance.BannerPath)) &&
              package.ReadBranding("logo.png")!.SequenceEqual(File.ReadAllBytes(demo.Appearance.HeaderImagePath)),
            "Full demo: packaged branding and the mixed payload survive ZIP and executable trailer verification");
        foreach (var includeDocs in new[] { false, true })
        {
            var target = Path.Combine(root, includeDocs ? "installed-all" : "installed-no-docs");
            var selected = includeDocs ? new[] { "demo-core", "demo-docs", "demo-saves" } : new[] { "demo-core", "demo-saves" };
            var result = await SetupHost.InstallForTestsAsync(package, target, selected, new SilentProgress(), null,
                new SetupInstallOptions(ApplySystemIntegration: false, CreateShortcuts: false, CopyUninstaller: false), default);
            var expected = plan.Manifest.Files.Where(f => selected.Contains(f.ComponentId)).ToList();
            check(result.InstalledFiles == expected.Count && Directory.Exists(Path.Combine(target, "Docs")) == includeDocs &&
                  Directory.Exists(Path.Combine(target, "Saves")), $"Full demo: selected extraction {(includeDocs ? "includes" : "excludes")} Docs and retains Saves");
            check(expected.All(f => FileFingerprintService.Compute(Path.Combine(target, f.Path)).Sha256 == f.Sha256) &&
                  Directory.GetFiles(target, "*", SearchOption.AllDirectories).Length == expected.Count + 1,
                "Full demo: every installed file matches SHA-256 and the only extra file is the installation journal");
            var record = InstallRecordFile.Load(target);
            check(record.Libraries.Count == 0 && record.Registry.Count == 0 && record.Shortcuts.Count == 0,
                "Full demo: file-only test mode creates no COM, registry, environment or shortcut actions");
            await RunSelfTestAsync(Path.Combine(target, "Program", "DemoApp.exe"));
            check(true, "Full demo: extracted native EXE and DLL work from the installed Unicode path");
            var removed = await SetupHost.UninstallAsync(target, new SilentProgress(), default);
            check(removed.CleanupComplete && removed.Warnings.Count == 0 && removed.RemovedFiles == expected.Count &&
                  !File.Exists(InstallRecordFile.PathFor(target)) && !File.Exists(Path.Combine(target, "Program", "DemoApp.exe")),
                "Full demo: file-only uninstall removes the selected payload and journal");
        }
    }

    private static XDocument ReadEmbeddedManifest(string executable)
    {
        // Map the PE only as a resource: never execute DllMain or register COM.
        var module = LoadLibraryExW(executable, IntPtr.Zero, 0x22);
        if (module == IntPtr.Zero) throw new InvalidDataException("Cannot map demo EXE resources.");
        try
        {
            var resource = FindResourceW(module, (IntPtr)1, (IntPtr)24); // RT_MANIFEST, executable ID 1
            if (resource == IntPtr.Zero) throw new InvalidDataException("Demo EXE has no embedded application manifest.");
            var size = SizeofResource(module, resource);
            var data = LockResource(LoadResource(module, resource));
            if (size == 0 || size > 65536 || data == IntPtr.Zero) throw new InvalidDataException("Invalid demo application manifest.");
            var bytes = new byte[checked((int)size)];
            Marshal.Copy(data, bytes, 0, bytes.Length);
            using var stream = new MemoryStream(bytes);
            return XDocument.Load(stream);
        }
        finally { FreeLibrary(module); }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr FindResourceW(IntPtr module, IntPtr name, IntPtr type);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint SizeofResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LockResource(IntPtr resource);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr module);

    private static async Task RunSelfTestAsync(string executable)
    {
        using var process = Process.Start(new ProcessStartInfo(executable)
        {
            ArgumentList = { "--self-test" }, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
        }) ?? throw new InvalidOperationException("Failed to launch the owned native demo.");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode != 0) throw new InvalidDataException($"Native demo self-test failed: {process.ExitCode}");
        }
        finally
        {
            if (!process.HasExited) { process.Kill(true); process.WaitForExit(5000); }
        }
    }

    private sealed class SilentProgress : IProgress<InstallProgress> { public void Report(InstallProgress value) { } }
}
