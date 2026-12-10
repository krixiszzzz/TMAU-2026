using System.IO;
using System.Security.Cryptography;
using InstallerBuilder.App.Services;
using InstallerBuilder.Package;

if (args.Length is not (2 or 3) || args.Length == 3 && args[2] != "--offline")
    throw new ArgumentException("Usage: InstallerBuilder.DemoPack <repository root> <output directory> [--offline]");
var repository = Path.GetFullPath(args[0]);
var output = Path.GetFullPath(args[1]);
var project = new DemoProjectService().CreateFull(Path.Combine(repository, "examples", "full-demo"));
var validation = new ProjectValidationService().Validate(project);
if (validation.HasErrors)
    throw new InvalidDataException(string.Join(Environment.NewLine, validation.Issues.Where(i => i.Severity == IssueSeverity.Error).Select(i => i.Message)));
Directory.CreateDirectory(output);
var session = Path.Combine(output, "full-demo.installer.json");
new ProjectFileService().Save(session, project);
using var cancellation = new CancellationTokenSource();
cancellation.CancelAfter(TimeSpan.FromMinutes(10));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
var cache = Path.Combine(output, args.Length == 3 ? "stub-cache-offline" : "stub-cache");
if (args.Length == 3)
{
    Directory.CreateDirectory(cache);
    // Only this cache subtree uses offline restore. The user's NuGet settings
    // and normal builds retain their configured package sources.
    var localFeed = Path.Combine(output, "nuget-feed");
    var source = Directory.Exists(localFeed)
        ? "<add key=\"demo-local\" value=\"" + System.Security.SecurityElement.Escape(localFeed) + "\" />"
        : "";
    File.WriteAllText(Path.Combine(cache, "NuGet.Config"), "<configuration><packageSources><clear />" + source + "</packageSources><auditSources><clear /></auditSources></configuration>");
}
var stubs = new SetupStubProvider(prebuilt: () => null,
    source: () => Path.Combine(repository, "src", "InstallerBuilder.SetupStub"),
    cacheRoot: cache);
var engine = new SetupInstallerBuildEngine(stubs, elevate: false);
var executable = Path.Combine(output, "Setup.exe");
await engine.BuildAsync(new(project, executable), new ConsoleProgress(), cancellation.Token);
using (var package = SetupPackage.Open(executable, verifyHash: true))
{
    foreach (var file in package.Manifest.Files)
    {
        using var stream = package.OpenPayload(file);
        var hash = Convert.ToHexString(SHA256.HashData(stream));
        if (!hash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Packaged payload checksum mismatch: " + file.Path);
    }
    Console.WriteLine($"Verified {package.Manifest.Files.Count} payload files, {package.Manifest.Components.Count} components, banner, logo and icon.");
}
var fingerprint = FileFingerprintService.Compute(executable);
File.WriteAllText(executable + ".sha256", fingerprint.Sha256 + "  Setup.exe" + Environment.NewLine);
Console.WriteLine("Session: " + session);
Console.WriteLine("Installer: " + executable);
Console.WriteLine("SHA-256: " + fingerprint.Sha256);

sealed class ConsoleProgress : IProgress<InstallerBuildProgress>
{
    public void Report(InstallerBuildProgress value) => Console.WriteLine(value.Message);
}
