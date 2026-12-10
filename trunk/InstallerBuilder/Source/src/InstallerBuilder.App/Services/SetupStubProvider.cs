using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace InstallerBuilder.App.Services;

public interface ISetupStubProvider
{
    bool IsAvailable { get; }
    string Description { get; }
    Task<string> EnsureAsync(string? iconPath, IProgress<InstallerBuildProgress> progress,
        CancellationToken cancellationToken);
}

// Находит готовый мастер или собирает его из исходников один раз и кэширует.
// Сам установщик публикуется self-contained: .NET на компьютере получателя не нужен.
public sealed class SetupStubProvider : ISetupStubProvider
{
    private static readonly SemaphoreSlim PublishLock = new(1, 1);
    private readonly Func<string?> _dotnet;
    private readonly Func<string?> _prebuilt;
    private readonly Func<string?> _source;
    private readonly string _cacheRoot;

    public SetupStubProvider(Func<string?>? dotnet = null, Func<string?>? prebuilt = null, Func<string?>? source = null,
        string? cacheRoot = null)
    {
        _dotnet = dotnet ?? FindDotnet;
        _prebuilt = prebuilt ?? FindPrebuilt;
        _source = source ?? FindSource;
        _cacheRoot = cacheRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InstallerBuilder", "setup-stub");
    }

    public string Description => "Автономный мастер InstallerBuilder (self-contained, без .NET на машине получателя)";
    public bool IsAvailable => ResolvePrebuilt() is not null ||
        (ResolveSource() is not null && (ResolveDotnet() is not null || HasCachedStub()));

    private bool HasCachedStub()
    {
        try
        {
            return Directory.Exists(_cacheRoot) &&
                   Directory.EnumerateDirectories(_cacheRoot)
                       .Where(directory => !Path.GetFileName(directory).StartsWith(".work-", StringComparison.Ordinal))
                       .Select(directory => Path.Combine(directory, "InstallerBuilder.SetupStub.exe"))
                       .Any(IsExecutable);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public async Task<string> EnsureAsync(string? iconPath, IProgress<InstallerBuildProgress> progress,
        CancellationToken cancellationToken)
    {
        // Готовый мастер используется только без пользовательской иконки:
        // иконка встраивается при публикации и не ломает single-file bundle.
        var prebuilt = iconPath is null ? ResolvePrebuilt() : null;
        if (prebuilt is not null) return prebuilt;
        if (iconPath is not null) SetupIconValidator.Validate(iconPath);
        var source = ResolveSource()
            ?? throw new InvalidOperationException("Исходники мастера установки не найдены рядом с конструктором.");
        var key = ComputeSourceKey(source, iconPath);
        var finalDirectory = Path.Combine(_cacheRoot, key);
        var finalExe = Path.Combine(finalDirectory, "InstallerBuilder.SetupStub.exe");
        if (IsExecutable(finalExe)) return finalExe;
        var dotnet = ResolveDotnet()
            ?? throw new InvalidOperationException("Для первой сборки мастера нужен .NET SDK 10. Установите SDK или задайте INSTALLERBUILDER_DOTNET.");
        progress.Report(new(null, "Подготовка автономного мастера установки…"));

        await PublishLock.WaitAsync(cancellationToken);
        try
        {
            if (IsExecutable(finalExe)) return finalExe;
            Directory.CreateDirectory(_cacheRoot);
            var workRoot = Path.Combine(_cacheRoot, $".work-{Guid.NewGuid():N}");
            var workDirectory = Path.Combine(workRoot, "src");
            try
            {
                CopyDirectory(source, Path.Combine(workDirectory, Path.GetFileName(source)));
                var package = Path.Combine(Path.GetDirectoryName(source)!, "InstallerBuilder.Package");
                if (!Directory.Exists(package))
                    throw new DirectoryNotFoundException($"Не найден общий проект пакета: {package}");
                CopyDirectory(package, Path.Combine(workDirectory, "InstallerBuilder.Package"));
                var project = Path.Combine(workDirectory, Path.GetFileName(source), "InstallerBuilder.SetupStub.csproj");
                var publishDirectory = Path.Combine(workRoot, "publish");
                string? workIcon = null;
                if (iconPath is not null)
                {
                    workIcon = Path.Combine(workRoot, "setup.ico");
                    File.Copy(iconPath, workIcon, true);
                }
                progress.Report(new(null, "Публикация мастера (первый запуск может занять до минуты)…"));
                await RunPublishAsync(dotnet, project, publishDirectory, workIcon, progress, cancellationToken);
                var built = Path.Combine(publishDirectory, "InstallerBuilder.SetupStub.exe");
                if (!IsExecutable(built))
                    throw new InvalidDataException("Публикация мастера не создала непустой SetupStub.exe.");
                Directory.CreateDirectory(finalDirectory);
                var tempFinal = finalExe + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.Copy(built, tempFinal, true);
                File.Move(tempFinal, finalExe, true);
                return finalExe;
            }
            finally
            {
                try { if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true); } catch { /* кэш можно удалить позже */ }
            }
        }
        finally
        {
            PublishLock.Release();
        }
    }

    private static async Task RunPublishAsync(string dotnet, string project, string output, string? iconPath,
        IProgress<InstallerBuildProgress> progress, CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = dotnet,
                WorkingDirectory = Path.GetDirectoryName(project)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        foreach (var argument in new[]
                 {
                     "publish", project, "--configuration", "Release", "--runtime", "win-x64",
                     "--self-contained", "true", "-p:PublishSingleFile=true",
                     "-p:EnableCompressionInSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true",
                     "-p:DebugType=None", "-p:DebugSymbols=false", "-p:GenerateDocumentationFile=false",
                     "--output", output, "--nologo"
                 })
            process.StartInfo.ArgumentList.Add(argument);
        if (iconPath is not null)
        {
            process.StartInfo.ArgumentList.Add("-p:ApplicationIcon=" + iconPath);
        }
        process.StartInfo.Environment["DOTNET_NOLOGO"] = "1";
        process.StartInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        if (!process.Start()) throw new InvalidOperationException("Не удалось запустить dotnet publish.");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(true); } catch { }
            throw;
        }
        var outputText = await stdout;
        var errorText = await stderr;
        progress.Report(new(null, "Мастер собран."));
        if (process.ExitCode != 0)
        {
            var details = (errorText + Environment.NewLine + outputText).Trim();
            if (details.Length > 2400) details = details[^2400..];
            throw new InvalidOperationException("dotnet publish завершился с ошибкой:" + Environment.NewLine + details);
        }
    }

    private string? ResolvePrebuilt() => ValidateExecutable(_prebuilt());
    private string? ResolveSource() => ValidateSource(_source());
    private string? ResolveDotnet() => ValidateFile(_dotnet());

    private static string? ValidateExecutable(string? path) => IsExecutable(path) ? path : null;
    private static string? ValidateFile(string? path) => path is not null && File.Exists(path) ? path : null;

    private static bool IsExecutable(string? path)
    {
        try
        {
            if (path is null || !File.Exists(path)) return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            // Self-contained single-file мастер заметно больше apphost без runtime;
            // это защищает от случайно подготовленного framework-dependent stub.
            if (stream.Length < 1_000_000) return false;
            return stream.ReadByte() == 'M' && stream.ReadByte() == 'Z';
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string? ValidateSource(string? path)
    {
        if (path is null) return null;
        var project = Path.Combine(path, "InstallerBuilder.SetupStub.csproj");
        var package = Path.Combine(Path.GetDirectoryName(path) ?? "", "InstallerBuilder.Package", "InstallerBuilder.Package.csproj");
        return File.Exists(project) && File.Exists(package) ? Path.GetFullPath(path) : null;
    }

    private static string? FindPrebuilt()
    {
        var candidates = new[]
        {
            Environment.GetEnvironmentVariable("INSTALLERBUILDER_SETUP_STUB"),
            Path.Combine(AppContext.BaseDirectory, "SetupStub", "InstallerBuilder.SetupStub.exe"),
            Path.Combine(AppContext.BaseDirectory, "InstallerBuilder.SetupStub.exe")
        };
        return candidates.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path));
    }

    private static string? FindSource()
    {
        var explicitPath = Environment.GetEnvironmentVariable("INSTALLERBUILDER_SETUP_SOURCE");
        if (!string.IsNullOrWhiteSpace(explicitPath) && ValidateSource(explicitPath) is not null) return explicitPath;
        var bundled = Path.Combine(AppContext.BaseDirectory, "SetupStubSource", "InstallerBuilder.SetupStub");
        if (ValidateSource(bundled) is not null) return bundled;
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "src", "InstallerBuilder.SetupStub");
            if (ValidateSource(candidate) is not null) return candidate;
        }
        return null;
    }

    private static string? FindDotnet()
    {
        var candidates = new List<string?>();
        candidates.Add(Environment.GetEnvironmentVariable("INSTALLERBUILDER_DOTNET"));
        candidates.Add(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"));
        if (Environment.ProcessPath is { } process &&
            Path.GetFileName(process).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            candidates.Add(process);
        foreach (var root in new[]
                 {
                     Environment.GetEnvironmentVariable("DOTNET_ROOT"),
                     Environment.GetEnvironmentVariable("DOTNET_ROOT(x86)"),
                     @"C:\Program Files\dotnet",
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "dotnet"),
                     // Необязательная локальная установка dotnet-install без прав администратора.
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "dotnet10")
                 })
            if (!string.IsNullOrWhiteSpace(root)) candidates.Add(Path.Combine(root, "dotnet.exe"));
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { candidates.Add(Path.Combine(directory.Trim(), "dotnet.exe")); }
            catch (ArgumentException) { }
        }
        // Нужен именно SDK 10, а не только runtime: иначе publish мастера не запустится.
        return candidates.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path) && HasSdk(path));
    }

    private static bool HasSdk(string dotnet)
    {
        try
        {
            var root = Path.GetDirectoryName(dotnet);
            var sdk = root is null ? null : Path.Combine(root, "sdk");
            return sdk is not null && Directory.Exists(sdk) &&
                   Directory.EnumerateDirectories(sdk).Any(directory =>
                       Version.TryParse(Path.GetFileName(directory), out var version) && version.Major >= 10);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static string ComputeSourceKey(string source, string? iconPath)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes("setup-stub-v1\0"));
        var directories = new[]
        {
            new DirectoryInfo(source),
            new DirectoryInfo(Path.Combine(Path.GetDirectoryName(source)!, "InstallerBuilder.Package"))
        };
        foreach (var directory in directories)
        {
            foreach (var file in EnumerateSourceFiles(directory).OrderBy(file => file.FullName, StringComparer.OrdinalIgnoreCase))
            {
                var relative = Path.GetRelativePath(directory.FullName, file.FullName);
                hash.AppendData(Encoding.UTF8.GetBytes(directory.Name + "/" + relative + "\0"));
                using var stream = file.OpenRead();
                var buffer = new byte[1 << 16];
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) hash.AppendData(buffer, 0, read);
            }
        }
        if (iconPath is not null)
        {
            hash.AppendData(File.ReadAllBytes(iconPath));
        }
        return Convert.ToHexString(hash.GetHashAndReset())[..24].ToLowerInvariant();
    }

    private static IEnumerable<FileInfo> EnumerateSourceFiles(DirectoryInfo directory)
    {
        if (!directory.Exists) yield break;
        foreach (var file in directory.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(directory.FullName, file.FullName);
            if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(part => part is "bin" or "obj" or ".vs")) continue;
            yield return file;
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in EnumerateSourceFiles(new DirectoryInfo(source)))
        {
            var relative = Path.GetRelativePath(source, file.FullName);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            file.CopyTo(target, true);
        }
    }
}
