using System.Collections.Concurrent;
using System.IO;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;
using InstallerBuilder.Package;

namespace InstallerBuilder.Checks;

public static class SetupEngineChecks
{
    public static async Task RunAsync(string folder, Action<bool, string> check)
    {
        var root = Path.Combine(folder, "setup-engine");
        try
        {
            await RunCoreAsync(root, check);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    private static async Task RunCoreAsync(string root, Action<bool, string> check)
    {
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(Path.Combine(source, "Program"));
        Directory.CreateDirectory(Path.Combine(source, "Docs"));
        Directory.CreateDirectory(Path.Combine(source, "Saves"));
        File.WriteAllText(Path.Combine(source, "Program", "app.cmd"), "echo demo");
        File.WriteAllBytes(Path.Combine(source, "Program", "data.bin"), [0, 1, 2, 255]);
        File.WriteAllText(Path.Combine(source, "Docs", "readme.txt"), "readme");
        File.WriteAllText(Path.Combine(source, "Saves", "default.json"), "{}");
        File.WriteAllText(Path.Combine(source, "unassigned.txt"), "not packaged");

        var logo = Path.Combine(root, "logo.png");
        File.WriteAllBytes(logo, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Wl2nF0AAAAASUVORK5CYII="));
        var validIcon = Path.Combine(root, "valid.ico");
        WriteValidIcon(validIcon);
        var project = new ProjectDocument { SourceDirectory = source };
        project.Metadata.Name = "Проверка движка";
        project.Metadata.Version = "1.2.3";
        project.Metadata.Publisher = "Команда";
        project.Installation.MainFile = "Program/app.cmd";
        project.Appearance.HeaderImagePath = logo;
        project.Components.Add(new() { Id = "program", Name = "Программа", Required = true, RelativePaths = ["Program"] });
        project.Components.Add(new() { Id = "docs", Name = "Документы", SelectedByDefault = true, RelativePaths = ["Docs"] });
        project.Components.Add(new() { Id = "saves", Name = "Сохранения", SelectedByDefault = false, RelativePaths = ["Saves"] });

        var plan = SetupPackagePlanner.Create(project);
        check(plan.Manifest.Files.Count == 4, "Package plan includes only assigned files");
        check(plan.Manifest.Files.Single(file => file.Path == "Program/app.cmd").ComponentId == "program",
            "Package plan maps files to stable component IDs");
        check(plan.Manifest.Files.Single(file => file.Path == "Saves/default.json").ComponentId == "saves",
            "Package plan includes optional component content");
        check(plan.Manifest.TotalBytes == plan.Manifest.Files.Sum(file => file.Size), "Package plan totals file sizes");
        check(plan.Manifest.Appearance.LogoFile == "logo.png" && plan.Branding.Count == 1,
            "Branding is copied into the package");
        check(plan.Manifest.Appearance.IconFile == "" && plan.IconPath is null,
            "Project without icon has no icon override");

        var packagePath = Path.Combine(root, "payload.zip");
        SetupPackageWriter.Write(packagePath, plan.Manifest, plan.Payload, plan.Branding);
        var fakeStub = Path.Combine(root, "stub.exe");
        File.WriteAllBytes(fakeStub, [0x4D, 0x5A, 0x90, 0x00, 0x03]);
        var combined = Path.Combine(root, "combined.exe");
        File.Copy(fakeStub, combined);
        SetupPackageWriter.AppendToExecutable(combined, packagePath);
        check(SetupPackageWriter.HasPackage(combined), "Package footer is present in the executable");
        using (var package = SetupPackage.Open(combined))
        {
            check(package.Manifest.Name == "Проверка движка" && package.Manifest.Files.Count == 4,
                "Package manifest round-trips through the executable");
            using var payload = package.OpenPayload(package.Manifest.Files.Single(file => file.Path == "Program/data.bin"));
            using var memory = new MemoryStream();
            payload.CopyTo(memory);
            check(memory.ToArray().SequenceEqual(new byte[] { 0, 1, 2, 255 }), "Payload bytes survive packaging");
            check(package.ReadBranding("logo.png") is { Length: > 0 }, "Branding bytes survive packaging");
        }

        var corrupt = Path.Combine(root, "corrupt.exe");
        File.Copy(combined, corrupt);
        using (var stream = new FileStream(corrupt, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            stream.Seek(-SetupPackageFormat.FooterSize - 10, SeekOrigin.End);
            stream.WriteByte((byte)(stream.ReadByte() ^ 0xFF));
        }
        check(Throws<InvalidDataException>(() => SetupPackage.Open(corrupt)), "Corrupted package is rejected by SHA-256");
        var noPackage = Path.Combine(root, "no-package.exe");
        File.Copy(fakeStub, noPackage);
        check(Throws<InvalidDataException>(() => SetupPackage.Open(noPackage)), "File without package footer is rejected");
        check(Throws<InvalidDataException>(() => PackagePath.CombineUnderRoot(source, @"..\escape.txt")),
            "Package path traversal is rejected");
        check(Throws<InvalidDataException>(() => PackagePath.NormalizeRelative(@"a/../../b.txt")),
            "Package relative path cannot contain parent segments");

        var stubProvider = new FakeStubProvider(fakeStub);
        var engine = new SetupInstallerBuildEngine(stubProvider);
        check(engine.IsAvailable, "Engine is available with a stub provider");
        var outputDirectory = Path.Combine(root, "out");
        Directory.CreateDirectory(outputDirectory);
        var output = Path.Combine(outputDirectory, "Setup.exe");
        var progress = new CaptureProgress();
        var result = await engine.BuildAsync(new(project, output), progress, CancellationToken.None);
        check(result.OutputFile == output && File.Exists(output) && SetupPackageWriter.HasPackage(output),
            "Engine creates a real package executable");
        check(progress.Values.Last().Percent == 100, "Engine reports final progress");
        using (var built = SetupPackage.Open(output))
            check(built.Manifest.Files.Count == 4 && built.Manifest.MainFile == "Program/app.cmd",
                "Built executable contains the project manifest");
        check(Directory.GetFiles(outputDirectory, "*.tmp").Length == 0, "Engine removes temporary files");

        var withIcon = new ProjectFileServiceAdapter().Snapshot(project);
        withIcon.Installation.IconPath = validIcon;
        var iconPlan = SetupPackagePlanner.Create(withIcon);
        var iconProvider = new FakeStubProvider(fakeStub);
        var iconEngine = new SetupInstallerBuildEngine(iconProvider);
        var iconOutput = Path.Combine(outputDirectory, "SetupIcon.exe");
        var iconResult = await iconEngine.BuildAsync(new(withIcon, iconOutput), new CaptureProgress(), CancellationToken.None);
        check(iconPlan.Manifest.Appearance.IconFile == "app.ico" &&
              iconProvider.LastIconPath == Path.GetFullPath(validIcon) &&
              File.Exists(iconResult.OutputFile), "Valid icon is passed to the self-contained stub build");

        var previous = Path.Combine(outputDirectory, "Preserved.exe");
        File.WriteAllText(previous, "old installer");
        var invalidIcon = Path.Combine(root, "invalid.ico");
        File.WriteAllBytes(invalidIcon, [0, 0, 1, 0, 1, 0]);
        var invalid = new ProjectFileServiceAdapter().Snapshot(project);
        invalid.Installation.IconPath = invalidIcon;
        var failed = false;
        try { await engine.BuildAsync(new(invalid, previous), new CaptureProgress(), CancellationToken.None); }
        catch (InvalidDataException) { failed = true; }
        check(failed && File.ReadAllText(previous) == "old installer",
            "Failed build preserves the previous output file");

        var inside = Path.Combine(source, "inside.exe");
        check(ThrowsAsync<InvalidDataException>(() =>
                engine.BuildAsync(new(project, inside), new CaptureProgress(), CancellationToken.None)),
            "Engine rejects output inside the source directory");

        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            check(ThrowsAsync<OperationCanceledException>(() =>
                    engine.BuildAsync(new(project, Path.Combine(outputDirectory, "cancelled.exe")),
                        new CaptureProgress(), cancelled.Token)),
                "Engine honors cancellation");
        }

        var unavailable = new SetupInstallerBuildEngine(new FakeStubProvider(fakeStub, available: false));
        check(!unavailable.IsAvailable, "Engine reports unavailable without a usable stub");
        check(ThrowsAsync<InvalidOperationException>(() =>
                unavailable.BuildAsync(new(project, Path.Combine(outputDirectory, "unavailable.exe")),
                    new CaptureProgress(), CancellationToken.None)),
            "Unavailable engine cannot report a fake success");
    }

    private static void WriteValidIcon(string path)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)1);
        writer.Write((byte)1);
        writer.Write((byte)1);
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((ushort)1);
        writer.Write((ushort)32);
        writer.Write((uint)48);
        writer.Write((uint)22);
        writer.Write((uint)40);
        writer.Write(1);
        writer.Write(2);
        writer.Write((ushort)1);
        writer.Write((ushort)32);
        writer.Write((uint)0);
        writer.Write((uint)4);
        writer.Write(0);
        writer.Write(0);
        writer.Write((uint)0);
        writer.Write((uint)0);
        writer.Write(new byte[] { 255, 0, 0, 255 });
        writer.Write(new byte[] { 0, 0, 0, 0 });
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    private static bool ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { action().GetAwaiter().GetResult(); return false; }
        catch (T) { return true; }
        catch (AggregateException ex) when (ex.InnerException is T) { return true; }
    }

    private sealed class FakeStubProvider(string stub, bool available = true) : ISetupStubProvider
    {
        public bool IsAvailable => available;
        public string Description => "Тестовый мастер";
        public string? LastIconPath { get; private set; }
        public Task<string> EnsureAsync(string? iconPath, IProgress<InstallerBuildProgress> progress,
            CancellationToken cancellationToken)
        {
            LastIconPath = iconPath;
            return Task.FromResult(stub);
        }
    }

    private sealed class CaptureProgress : IProgress<InstallerBuildProgress>
    {
        public ConcurrentQueue<InstallerBuildProgress> Values { get; } = new();
        public void Report(InstallerBuildProgress value) => Values.Enqueue(value);
    }

    // Снимок только для проверки: повторяет независимую копию, которую делает GUI.
    private sealed class ProjectFileServiceAdapter
    {
        public ProjectDocument Snapshot(ProjectDocument project)
            => new ProjectFileService().CreateSnapshot(project);
    }
}
