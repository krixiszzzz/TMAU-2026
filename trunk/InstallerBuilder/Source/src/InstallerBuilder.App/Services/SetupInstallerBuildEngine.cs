using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using InstallerBuilder.Package;

namespace InstallerBuilder.App.Services;

// Реальный движок: собирает ZIP-пакет из назначенных компонентов и дописывает его
// к self-contained мастеру. Мастер не требует .NET на компьютере получателя.
public sealed class SetupInstallerBuildEngine : IInstallerBuildEngine
{
    private readonly ISetupStubProvider _stubs;
    private readonly bool _elevate;

    public SetupInstallerBuildEngine(ISetupStubProvider? stubs = null, bool? elevate = null)
    {
        _stubs = stubs ?? new SetupStubProvider();
        _elevate = elevate ?? ShouldElevate();
    }

    public string Name => _stubs.Description;
    public bool IsAvailable => _stubs.IsAvailable;

    public async Task<InstallerBuildResult> BuildAsync(InstallerBuildRequest request,
        IProgress<InstallerBuildProgress> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(progress);
        cancellationToken.ThrowIfCancellationRequested();

        if (!IsAvailable)
            throw new InvalidOperationException("Движок сборки недоступен: не найден автономный мастер или .NET SDK для его первой сборки.");
        if (request.Project is null) throw new ArgumentException("Не передан снимок проекта.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.OutputFile) || !Path.IsPathFullyQualified(request.OutputFile) ||
            !Path.GetExtension(request.OutputFile).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Для установщика нужен полный путь к файлу .exe.");

        var output = Path.GetFullPath(request.OutputFile);
        var outputDirectory = Path.GetDirectoryName(output)
            ?? throw new InvalidDataException("Не удалось определить папку выходного файла.");
        if (!Directory.Exists(outputDirectory))
            throw new DirectoryNotFoundException($"Папка для установщика не найдена: {outputDirectory}");
        var sourceDirectory = Path.GetFullPath(request.Project.SourceDirectory);
        if (IsInside(output, sourceDirectory))
            throw new InvalidDataException("Сохраните установщик вне исходной папки, чтобы он не попал в собственный пакет.");

        // Приёмочный тест ТЗ требует UAC при компиляции. Повышаем права только
        // в настоящем приложении и только когда текущий процесс не администратор.
        if (_elevate) return await BuildElevatedAsync(request, output, progress, cancellationToken);

        progress.Report(new(0, "Проверка проекта и назначенных файлов…"));
        var plan = await Task.Run(() =>
        {
            var lastPercent = 0;
            return SetupPackagePlanner.Create(request.Project, cancellationToken, (percent, message) =>
            {
                if (percent < lastPercent) return;
                lastPercent = percent;
                progress.Report(new(percent, message));
            });
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        progress.Report(new(68, "Поиск автономного мастера…"));
        var stub = await _stubs.EnsureAsync(plan.IconPath, progress, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        progress.Report(new(72, "Упаковка файлов…"));

        var stem = Path.GetFileNameWithoutExtension(output);
        var tempExecutable = Path.Combine(outputDirectory, $".{stem}.{Guid.NewGuid():N}.setup.tmp");
        var tempPackage = Path.Combine(outputDirectory, $".{stem}.{Guid.NewGuid():N}.package.tmp");
        try
        {
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Copy(stub, tempExecutable, true);
                progress.Report(new(80, $"Сжатие {plan.Payload.Count} файлов…"));
                SetupPackageWriter.Write(tempPackage, plan.Manifest, plan.Payload, plan.Branding, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                progress.Report(new(94, "Добавление пакета к установщику…"));
                SetupPackageWriter.AppendToExecutable(tempExecutable, tempPackage, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                using var check = SetupPackage.Open(tempExecutable, verifyHash: true, cancellationToken);
                if (check.Manifest.Name != plan.Manifest.Name || check.Manifest.Files.Count != plan.Manifest.Files.Count)
                    throw new InvalidDataException("Собранный пакет не совпадает с планом сборки.");
            }, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempExecutable, output, overwrite: true);
            var info = new FileInfo(output);
            if (!info.Exists || info.Length == 0)
                throw new InvalidDataException("Движок не создал непустой установщик.");
            progress.Report(new(100, $"Установщик создан: {output}"));
            return new InstallerBuildResult(output);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Предыдущий установщик не трогаем: замена выполняется только после успешной сборки.
            throw;
        }
        finally
        {
            try { if (File.Exists(tempExecutable)) File.Delete(tempExecutable); } catch { }
            try { if (File.Exists(tempPackage)) File.Delete(tempPackage); } catch { }
        }
    }

    private async Task<InstallerBuildResult> BuildElevatedAsync(InstallerBuildRequest request, string output,
        IProgress<InstallerBuildProgress> progress, CancellationToken cancellationToken)
    {
        var launcher = GetElevatedLauncher()
            ?? throw new InvalidOperationException("Не удалось определить команду запуска конструктора для повышения прав.");
        var work = Path.Combine(Path.GetTempPath(), "InstallerBuilder", "elevated-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var requestPath = Path.Combine(work, "request.json");
        var resultPath = Path.Combine(work, "result.json");
        try
        {
            ElevatedBuildProtocol.Write(requestPath, new ElevatedBuildRequest
            {
                Project = request.Project,
                OutputFile = output,
                ResultFile = resultPath
            });
            progress.Report(new(null, "Ожидание подтверждения UAC…"));
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = launcher.FileName,
                    Arguments = launcher.Prefix + $"--elevated-build \"{requestPath.Replace("\"", "\\\"")}\"",
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = AppContext.BaseDirectory
                }
            };
            try
            {
                if (!process.Start()) throw new InvalidOperationException("Не удалось запустить сборку с правами администратора.");
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                throw new InvalidOperationException("Сборка отменена: повышение прав не подтверждено.", ex);
            }
            progress.Report(new(null, "Сборка с правами администратора…"));
            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(true); } catch { }
                throw;
            }
            if (!File.Exists(resultPath))
                throw new InvalidOperationException("Процесс с правами администратора завершился без результата.");
            var result = ElevatedBuildProtocol.Read<ElevatedBuildResult>(resultPath);
            if (!result.Success)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Error)
                    ? "Сборка с правами администратора завершилась с ошибкой." : result.Error);
            if (!File.Exists(output) || new FileInfo(output).Length == 0)
                throw new InvalidDataException("Процесс с правами администратора не создал установщик.");
            progress.Report(new(100, $"Установщик создан: {output}"));
            return new InstallerBuildResult(output);
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
        }
    }

    private static bool ShouldElevate()
    {
        if (Environment.GetEnvironmentVariable("INSTALLERBUILDER_NO_ELEVATION") == "1") return false;
        if (GetElevatedLauncher() is null) return false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static (string FileName, string Prefix)? GetElevatedLauncher()
    {
        var process = Environment.ProcessPath;
        if (process is null) return null;
        var name = Path.GetFileName(process);
        if (name.Equals("InstallerBuilder.App.exe", StringComparison.OrdinalIgnoreCase))
            return (process, "");
        if (name.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            var entry = Environment.GetCommandLineArgs()
                .FirstOrDefault(argument => argument.EndsWith("InstallerBuilder.App.dll", StringComparison.OrdinalIgnoreCase));
            if (entry is not null) return (process, $"\"{entry}\" ");
        }
        return null;
    }

    private static bool IsInside(string path, string directory)
    {
        try
        {
            var relative = Path.GetRelativePath(Path.GetFullPath(directory), Path.GetFullPath(path));
            return relative == "." || (!relative.StartsWith(".." + Path.DirectorySeparatorChar) &&
                relative != ".." && !Path.IsPathRooted(relative));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }
}
