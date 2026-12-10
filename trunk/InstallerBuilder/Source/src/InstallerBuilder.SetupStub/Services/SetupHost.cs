using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using InstallerBuilder.Package;

namespace InstallerBuilder.SetupStub.Services;

public sealed record InstallProgress(double Percent, string Message);
public sealed record InstallResult(string ProductCode, string InstallDirectory, string? MainExecutable,
    int InstalledFiles, long TotalBytes);
public sealed record UninstallResult(int RemovedFiles, int RemovedShortcuts, IReadOnlyList<string> Warnings,
    bool CleanupComplete);

internal sealed record SetupInstallOptions(
    bool ApplySystemIntegration = true,
    bool CreateShortcuts = true,
    bool CopyUninstaller = true,
    bool WriteRecord = true,
    LibraryRegistrar? LibraryRegistrar = null);

public static class SetupHost
{
    public static Task<InstallResult> InstallAsync(SetupPackage package, string targetDirectory,
        IReadOnlyCollection<string> selectedComponents, IProgress<InstallProgress> progress,
        Func<RegistryConflict, ConflictChoice>? conflict, CancellationToken cancellationToken)
        => RunStaAsync(() => InstallCore(package, targetDirectory, selectedComponents, progress, conflict,
            new SetupInstallOptions(), cancellationToken));

    internal static Task<InstallResult> InstallForTestsAsync(SetupPackage package, string targetDirectory,
        IReadOnlyCollection<string> selectedComponents, IProgress<InstallProgress> progress,
        Func<RegistryConflict, ConflictChoice>? conflict, SetupInstallOptions options, CancellationToken cancellationToken)
        => RunStaAsync(() => InstallCore(package, targetDirectory, selectedComponents, progress, conflict,
            options, cancellationToken));

    public static Task<UninstallResult> UninstallAsync(string installDirectory, IProgress<InstallProgress> progress,
        CancellationToken cancellationToken)
        => RunStaAsync(() => UninstallCore(installDirectory, progress, RunRegsvr32, cancellationToken));

    internal static Task<UninstallResult> UninstallForTestsAsync(string installDirectory, IProgress<InstallProgress> progress,
        LibraryRegistrar registrar, CancellationToken cancellationToken)
        => RunStaAsync(() => UninstallCore(installDirectory, progress, registrar, cancellationToken));

    private static InstallResult InstallCore(SetupPackage package, string targetDirectory,
        IReadOnlyCollection<string> selectedComponents, IProgress<InstallProgress> progress,
        Func<RegistryConflict, ConflictChoice>? conflict, SetupInstallOptions options,
        CancellationToken cancellationToken)
    {
        var target = ValidateTarget(targetDirectory);
        PackagePath.EnsureNoReparsePoints(target, target);
        var previous = InstallRecordFile.LoadOptional(target);
        if (previous is not null &&
            !previous.ProductCode.Equals(package.Manifest.ProductCode, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("В папке уже установлен другой продукт. Выберите другую папку установки.");
        if (previous is not null &&
            !previous.InstallDirectory.Equals(target, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Прежний журнал установки относится к другой папке.");
        var selected = new HashSet<string>(selectedComponents, StringComparer.OrdinalIgnoreCase);
        foreach (var component in package.Manifest.Components.Where(component => component.Required))
            selected.Add(component.Id);
        var session = new InstallSession(target, conflict, options.LibraryRegistrar, previous);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            session.EnsureDirectory(target);
            var files = package.Manifest.Files.Where(file => selected.Contains(file.ComponentId))
                .OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToList();
            var installed = new List<InstalledFileRecord>(files.Count);
            long total = files.Sum(file => file.Size);
            long done = 0;
            progress.Report(new(2, $"Установка {package.Manifest.Name}…"));
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = PackagePath.CombineUnderRoot(target, file.Path);
                session.EnsureDirectory(Path.GetDirectoryName(destination)!);
                session.BackupFile(destination);
                PackagePath.EnsureNoReparsePoints(target, destination);
                using (var source = package.OpenPayload(file))
                using (var stream = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    var buffer = new byte[81920];
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var read = source.Read(buffer, 0, buffer.Length);
                        if (read == 0) break;
                        hash.AppendData(buffer, 0, read);
                        stream.Write(buffer, 0, read);
                    }
                    var actual = Convert.ToHexString(hash.GetHashAndReset());
                    if (!actual.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Файл повреждён при извлечении: {file.Path}");
                }
                installed.Add(new InstalledFileRecord
                {
                    RelativePath = file.Path, ComponentId = file.ComponentId, Size = file.Size, Sha256 = file.Sha256
                });
                done += file.Size;
                progress.Report(new(2 + 68.0 * done / Math.Max(1, total),
                    $"Файлы: {installed.Count} из {files.Count}"));
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress.Report(new(70, "Регистрация DLL/OCX…"));
            if (options.ApplySystemIntegration)
                ApplyLibraries(package.Manifest, installed, target, session, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            progress.Report(new(72, "Запись настроек реестра…"));
            if (options.ApplySystemIntegration)
                ApplyRegistry(session.Writer, package.Manifest, selected, target, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            progress.Report(new(78, "Переменные окружения…"));
            if (options.ApplySystemIntegration)
                ApplyEnvironment(session.Writer, package.Manifest, selected, target, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            progress.Report(new(82, "Ассоциации файлов…"));
            if (options.ApplySystemIntegration)
                ApplyAssociations(session.Writer, package.Manifest, selected, target, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            var main = FindMain(package.Manifest, installed, target);
            progress.Report(new(86, "Ярлыки…"));
            if (options.CreateShortcuts)
                ApplyShortcuts(session, package.Manifest, main, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            progress.Report(new(91, "Запись в «Программы и компоненты»…"));
            var uninstaller = Path.Combine(target, "uninstall.exe");
            if (options.ApplySystemIntegration)
                ApplyAppsEntry(session.Writer, package.Manifest, target, uninstaller, total, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (options.CopyUninstaller)
            {
                session.BackupFile(uninstaller);
                var process = Environment.ProcessPath
                    ?? throw new InvalidOperationException("Не удалось определить путь к установщику.");
                if (!Path.GetFullPath(process).Equals(Path.GetFullPath(uninstaller), StringComparison.OrdinalIgnoreCase))
                    File.Copy(process, uninstaller, true);
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (options.WriteRecord)
            {
                var current = new InstallRecord
                {
                    ProductCode = package.Manifest.ProductCode,
                    Name = package.Manifest.Name,
                    Version = package.Manifest.Version,
                    Publisher = package.Manifest.Publisher,
                    InstallDirectory = target,
                    MainFile = main is null ? "" : package.Manifest.MainFile,
                    InstallDate = DateTime.Now.ToString("yyyyMMdd"),
                    UninstallerPath = uninstaller,
                    TotalBytes = total,
                    Files = installed,
                    Shortcuts = session.Shortcuts.ToList(),
                    Libraries = session.RegisteredLibraries.ToList(),
                    Registry = session.Writer.Backups.ToList(),
                    CreatedKeys = session.Writer.CreatedKeys.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    CreatedDirectories = session.CreatedDirectories.ToList()
                };
                var record = InstallRecordMerger.Merge(previous, current);
                cancellationToken.ThrowIfCancellationRequested();
                session.PrepareRecord(InstallRecordFile.PathFor(target));
                InstallRecordFile.Save(target, record);
            }

            cancellationToken.ThrowIfCancellationRequested();
            session.Commit();
            progress.Report(new(100, "Установка завершена."));
            return new InstallResult(package.Manifest.ProductCode, target, main, installed.Count, total);
        }
        catch (Exception ex)
        {
            // A DLL may still be writing settings or holding a file open. Do not
            // race that process by restoring files or registry values underneath it.
            var rollbackErrors = ex is LibraryProcessStillRunningException
                ? new List<string> { ex.Message }
                : session.Rollback();
            if (rollbackErrors.Count > 0)
            {
                var message = ex.Message + Environment.NewLine + Environment.NewLine +
                    "Откат выполнен не полностью:" + Environment.NewLine + string.Join(Environment.NewLine, rollbackErrors.Take(8));
                throw new InvalidOperationException(message, ex);
            }
            throw;
        }
    }

    private static UninstallResult UninstallCore(string installDirectory, IProgress<InstallProgress> progress,
        LibraryRegistrar registrar, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(installDirectory);
        PackagePath.EnsureNoReparsePoints(root, root);
        var record = InstallRecordFile.Load(root);
        if (!record.InstallDirectory.Equals(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Журнал установки относится к другой папке.");
        var warnings = new List<string>();
        var removedFiles = 0;
        var removedShortcuts = 0;
        progress.Report(new(0, "Отмена регистрации DLL/OCX…"));
        foreach (var library in record.Libraries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var path = PackagePath.CombineUnderRoot(root, library);
                PackagePath.EnsureNoReparsePoints(root, path);
                if (!File.Exists(path) || !registrar(path, true, cancellationToken, () => { }))
                    warnings.Add($"regsvr32 /u: {library}");
            }
            catch (LibraryProcessStillRunningException ex)
            {
                warnings.Add($"{library}: {ex.Message}");
                return new UninstallResult(0, 0, warnings, false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                           or InvalidDataException or TimeoutException)
            {
                warnings.Add($"{library}: {ex.Message}");
            }
        }
        // Keep the payload and journal available for a retry if COM cleanup failed.
        cancellationToken.ThrowIfCancellationRequested();
        if (warnings.Count > 0) return new UninstallResult(0, 0, warnings, false);
        progress.Report(new(10, "Удаление файлов…"));
        foreach (var file in record.Files.OrderByDescending(file => file.RelativePath.Length))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var path = PackagePath.CombineUnderRoot(root, file.RelativePath);
                PackagePath.EnsureNoReparsePoints(root, path);
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                    removedFiles++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                           or InvalidDataException)
            {
                warnings.Add($"{file.RelativePath}: {ex.Message}");
            }
        }
        progress.Report(new(45, "Удаление ярлыков…"));
        // Очищаем только конкретную папку продукта внутри «Пуск\Программы».
        // Нельзя ориентироваться только на имя: продукт может называться
        // Desktop или Quick Launch, и тогда нельзя удалять общую папку ярлыков.
        var startMenuProductFolder = StartMenuProductFolder(record.Name);
        foreach (var shortcut in record.Shortcuts)
        {
            try
            {
                var guardRoot = Path.GetDirectoryName(shortcut) ?? shortcut;
                PackagePath.EnsureNoReparsePoints(guardRoot, shortcut);
                var before = File.Exists(shortcut);
                ShortcutService.Delete(shortcut);
                if (before && !File.Exists(shortcut)) removedShortcuts++;

                // Пустая папка продукта в «Пуске» могла существовать до установки
                // и поэтому не попасть в CreatedDirectories. Удаляем её отдельно.
                var parent = Path.GetDirectoryName(shortcut);
                if (parent is not null &&
                    Path.GetFullPath(parent).Equals(startMenuProductFolder, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        PackagePath.EnsureNoReparsePoints(Path.GetDirectoryName(parent) ?? parent, parent);
                        if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                            Directory.Delete(parent);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                                   or InvalidDataException)
                    {
                        // Пустая папка ярлыка не критична для удаления продукта.
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                           or InvalidDataException)
            {
                warnings.Add($"{shortcut}: {ex.Message}");
            }
        }
        progress.Report(new(60, "Восстановление прежних настроек…"));
        var writer = new RegistryWriter(null);
        writer.Backups.AddRange(record.Registry);
        writer.CreatedKeys.AddRange(record.CreatedKeys);
        writer.RestoreAll(warnings);
        progress.Report(new(80, "Очистка каталогов…"));
        foreach (var directory in record.CreatedDirectories.OrderByDescending(path => path.Length))
        {
            try
            {
                PackagePath.EnsureNoReparsePoints(root, directory);
                if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                           or InvalidDataException)
            {
                // Непустой, занятый или небезопасный каталог оставляем.
            }
        }
        var recordRemoved = false;
        try
        {
            var recordPath = InstallRecordFile.PathFor(root);
            PackagePath.EnsureNoReparsePoints(root, recordPath);
            if (warnings.Count == 0 && File.Exists(recordPath)) File.Delete(recordPath);
            recordRemoved = !File.Exists(recordPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add("Журнал установки: " + ex.Message);
        }
        progress.Report(new(100, "Удаление завершено."));
        return new UninstallResult(removedFiles, removedShortcuts, warnings, recordRemoved);
    }

    private static void ApplyLibraries(SetupManifest manifest, IReadOnlyList<InstalledFileRecord> installed,
        string target, InstallSession session, CancellationToken cancellationToken)
    {
        foreach (var library in manifest.Libraries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = PackagePath.NormalizeRelative(library);
            if (!installed.Any(file => file.RelativePath.Equals(relative, StringComparison.OrdinalIgnoreCase))) continue;
            var path = PackagePath.CombineUnderRoot(target, relative);
            PackagePath.EnsureNoReparsePoints(target, path);
            var extension = Path.GetExtension(path);
            if (!extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(".ocx", StringComparison.OrdinalIgnoreCase)) continue;
            if (!session.RegisterLibrary(path, relative, cancellationToken))
                throw new InvalidOperationException($"Не удалось зарегистрировать библиотеку: {relative}");
            session.RegisteredLibraries.Add(relative);
        }
    }

    private static bool RunRegsvr32(string path, bool unregister, CancellationToken cancellationToken, Action started)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 32-битные DLL/OCX регистрируются через SysWOW64, иначе regsvr32 вернёт ошибку.
        var executable = Is32BitImage(path)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64", "regsvr32.exe")
            : Path.Combine(Environment.SystemDirectory, "regsvr32.exe");
        if (!File.Exists(executable)) return false;
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (unregister) start.ArgumentList.Add("/u");
            start.ArgumentList.Add("/s");
            start.ArgumentList.Add(path);
            return LibraryProcess.Run(start, LibraryProcess.RegistrationTimeout, cancellationToken, started,
                $"{(unregister ? "Отмена регистрации" : "Регистрация")} {path}");
        }
        catch (Exception ex) when (ex is not LibraryProcessStillRunningException &&
                                  ex is System.ComponentModel.Win32Exception or IOException
                                      or InvalidOperationException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool Is32BitImage(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(stream);
            if (stream.Length < 0x40 || reader.ReadUInt16() != 0x5A4D) return false;
            stream.Seek(0x3C, SeekOrigin.Begin);
            var peOffset = reader.ReadInt32();
            if (peOffset <= 0 || peOffset > stream.Length - 6) return false;
            stream.Seek(peOffset, SeekOrigin.Begin);
            if (reader.ReadUInt32() != 0x00004550) return false;
            return reader.ReadUInt16() == 0x014C;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static void ApplyRegistry(RegistryWriter writer, SetupManifest manifest, HashSet<string> selected,
        string target, CancellationToken cancellationToken)
    {
        foreach (var entry in manifest.Registry.Where(entry => entry.ComponentId is null || selected.Contains(entry.ComponentId)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            writer.Set(entry.Hive, entry.Key, entry.Name, entry.Kind, ReplaceInstallDir(entry.Value, target), ask: true);
        }
    }

    private static void ApplyEnvironment(RegistryWriter writer, SetupManifest manifest, HashSet<string> selected,
        string target, CancellationToken cancellationToken)
    {
        var changed = false;
        foreach (var entry in manifest.Environment.Where(entry => entry.ComponentId is null || selected.Contains(entry.ComponentId)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var machine = entry.Scope.Equals("Machine", StringComparison.OrdinalIgnoreCase);
            var hive = machine ? "HKLM" : "HKCU";
            var key = machine ? @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment" : "Environment";
            var value = ReplaceInstallDir(entry.Value, target);
            if (entry.AppendToPath)
            {
                var existing = ReadString(hive, key, entry.Name);
                var parts = existing.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                if (!parts.Any(part => part.Equals(value, StringComparison.OrdinalIgnoreCase))) parts.Add(value);
                value = string.Join(';', parts);
            }
            writer.SetValue(hive, key, entry.Name, "EXPAND_SZ", value, ask: false);
            changed = true;
        }
        if (changed) BroadcastEnvironmentChange();
    }

    private static void ApplyAssociations(RegistryWriter writer, SetupManifest manifest, HashSet<string> selected,
        string target, CancellationToken cancellationToken)
    {
        foreach (var entry in manifest.Associations.Where(entry => entry.ComponentId is null || selected.Contains(entry.ComponentId)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var extension = entry.Extension.StartsWith('.') ? entry.Extension : "." + entry.Extension;
            var executable = PackagePath.CombineUnderRoot(target, entry.ExecutableRelativePath);
            if (!File.Exists(executable)) continue;
            var suffix = new string(extension.TrimStart('.').Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
            var progId = $"InstallerBuilder.{manifest.ProductCode}.{suffix}";
            var description = string.IsNullOrWhiteSpace(entry.Description) ? manifest.Name : entry.Description;
            writer.SetValue("HKLM", $@"Software\Classes\{extension}", "", "SZ", progId, ask: false);
            writer.SetValue("HKLM", $@"Software\Classes\{progId}", "", "SZ", description, ask: false);
            writer.SetValue("HKLM", $@"Software\Classes\{progId}\DefaultIcon", "", "SZ", $"\"{executable}\",0", ask: false);
            writer.SetValue("HKLM", $@"Software\Classes\{progId}\shell\open\command", "", "SZ",
                $"\"{executable}\" \"%1\"", ask: false);
        }
    }

    private static void ApplyAppsEntry(RegistryWriter writer, SetupManifest manifest, string target, string uninstaller,
        long total, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{manifest.ProductCode}";
        writer.SetValue("HKLM", key, "DisplayName", "SZ", manifest.Name, ask: false);
        writer.SetValue("HKLM", key, "DisplayVersion", "SZ", manifest.Version, ask: false);
        writer.SetValue("HKLM", key, "Publisher", "SZ", manifest.Publisher, ask: false);
        writer.SetValue("HKLM", key, "InstallLocation", "SZ", target, ask: false);
        writer.SetValue("HKLM", key, "DisplayIcon", "SZ", uninstaller, ask: false);
        writer.SetValue("HKLM", key, "UninstallString", "SZ", $"\"{uninstaller}\" /uninstall", ask: false);
        writer.SetValue("HKLM", key, "EstimatedSize", "DWORD", (uint)Math.Max(1, total / 1024), ask: false);
        writer.SetValue("HKLM", key, "InstallDate", "SZ", DateTime.Now.ToString("yyyyMMdd"), ask: false);
        writer.SetValue("HKLM", key, "NoModify", "DWORD", 1u, ask: false);
        writer.SetValue("HKLM", key, "NoRepair", "DWORD", 1u, ask: false);
        if (!string.IsNullOrWhiteSpace(manifest.Website))
            writer.SetValue("HKLM", key, "URLInfoAbout", "SZ", manifest.Website, ask: false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static void ApplyShortcuts(InstallSession session, SetupManifest manifest, string? main,
        CancellationToken cancellationToken)
    {
        if (main is null) return;
        var working = Path.GetDirectoryName(main)!;
        if (manifest.DesktopShortcut)
        {
            cancellationToken.ThrowIfCancellationRequested();
            session.CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                SafeName(manifest.Name) + ".lnk"), main, working, manifest.Name);
        }
        if (manifest.StartMenuShortcut)
        {
            cancellationToken.ThrowIfCancellationRequested();
            session.CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                "Programs", SafeName(manifest.Name), SafeName(manifest.Name) + ".lnk"), main, working, manifest.Name);
        }
        if (manifest.QuickLaunchShortcut)
        {
            cancellationToken.ThrowIfCancellationRequested();
            session.CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft", "Internet Explorer", "Quick Launch", SafeName(manifest.Name) + ".lnk"), main, working, manifest.Name);
        }
    }

    private static string? FindMain(SetupManifest manifest, IReadOnlyList<InstalledFileRecord> installed, string target)
    {
        if (string.IsNullOrWhiteSpace(manifest.MainFile)) return null;
        var match = installed.FirstOrDefault(file =>
            file.RelativePath.Equals(manifest.MainFile, StringComparison.OrdinalIgnoreCase));
        return match is null ? null : PackagePath.CombineUnderRoot(target, match.RelativePath);
    }

    internal static string ValidateTarget(string targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory)) throw new InvalidDataException("Укажите папку установки.");
        var expanded = Environment.ExpandEnvironmentVariables(targetDirectory.Trim());
        if (expanded.Contains('%')) throw new InvalidDataException("В пути осталась неизвестная переменная окружения.");
        if (!Path.IsPathFullyQualified(expanded)) throw new InvalidDataException("Укажите полный путь установки.");
        var target = Path.GetFullPath(expanded).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (target.Length == 0) throw new InvalidDataException("Недопустимый путь установки.");
        if (Path.GetPathRoot(target)!.TrimEnd(Path.DirectorySeparatorChar)
            .Equals(target, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Нельзя установить программу в корень диска.");
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd(Path.DirectorySeparatorChar);
        if (target.Equals(windows, StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(windows + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Нельзя установить программу в папку Windows.");
        return target;
    }

    private static string ReadString(string hive, string key, string name)
    {
        using var baseKey = RegistryWriter.OpenBase(hive);
        using var subKey = baseKey.OpenSubKey(key, false);
        return subKey?.GetValue(name, "", Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
    }

    private static string ReplaceInstallDir(string value, string target) =>
        value.Replace("%InstallDir%", target, StringComparison.OrdinalIgnoreCase);

    internal static string SafeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Application";
        var invalid = Path.GetInvalidFileNameChars();
        var text = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        // "." и ".." нельзя использовать как имя отдельной папки продукта:
        // Path.Combine схлопнул бы её до общей папки «Пуск\Программы».
        text = text.TrimEnd('.', ' ');
        if (text.Length == 0 || text is "." or "..") return "Application";
        var stem = text.Split('.')[0];
        if (ReservedNames.Contains(stem)) return "Application";
        return text;
    }

    internal static string StartMenuProductFolder(string productName)
    {
        var programs = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"));
        var folder = Path.GetFullPath(Path.Combine(programs, SafeName(productName)));
        var relative = Path.GetRelativePath(programs, folder);
        if (relative == "." || relative.StartsWith(".." + Path.DirectorySeparatorChar) ||
            Path.IsPathRooted(relative))
            throw new InvalidDataException("Папка продукта должна быть отдельной папкой внутри «Пуск\\Программы».");
        return folder;
    }

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static void BroadcastEnvironmentChange()
    {
        try
        {
            SendMessageTimeout(new IntPtr(0xffff), 0x001A, IntPtr.Zero, "Environment", 0x0002, 3000, out _);
        }
        catch
        {
            // Новые процессы всё равно прочитают реестр при следующем входе.
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint message, IntPtr wParam, string lParam,
        uint flags, uint timeout, out IntPtr result);

    private static Task<T> RunStaAsync<T>(Func<T> action)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.TrySetResult(action()); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private sealed class InstallSession
    {
        private readonly string _target;
        private readonly List<(string Path, string? Backup)> _files = [];
        private readonly List<(string Path, string? Backup)> _shortcutBackups = [];
        private string? _recordPath;
        private string? _recordBackup;
        private bool _committed;
        private readonly LibraryRegistrar _libraryRegistrar;
        private readonly List<string> _previousLibraries;
        private readonly HashSet<string> _attemptedLibraries = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _startedLibraries = [];

        public InstallSession(string target, Func<RegistryConflict, ConflictChoice>? conflict,
            LibraryRegistrar? libraryRegistrar, InstallRecord? previous)
        {
            _target = target;
            _libraryRegistrar = libraryRegistrar ?? RunRegsvr32;
            _previousLibraries = previous?.Libraries?.Where(path => path is not null)
                .Select(path => path.Replace('\\', '/')).ToList() ?? [];
            Writer = new RegistryWriter(conflict);
        }

        public bool RegisterLibrary(string path, string relative, CancellationToken cancellationToken)
        {
            // Учитываем и неудачную попытку: при обновлении она тоже могла
            // изменить прежнюю COM-регистрацию, которую нужно восстановить.
            return _libraryRegistrar(path, false, cancellationToken, () =>
            {
                _attemptedLibraries.Add(relative);
                _startedLibraries.Add(relative);
            });
        }

        public RegistryWriter Writer { get; }
        public List<string> Shortcuts { get; } = [];
        public List<string> RegisteredLibraries { get; } = [];
        public List<string> CreatedDirectories { get; } = [];

        public void EnsureDirectory(string directory, string? guardRoot = null)
        {
            var root = guardRoot ?? _target;
            var full = Path.GetFullPath(directory);
            PackagePath.EnsureNoReparsePoints(root, full);
            var missing = new Stack<string>();
            for (var current = full; !Directory.Exists(current); current = Path.GetDirectoryName(current)!)
            {
                if (current is null) throw new InvalidDataException("Не удалось создать папку установки.");
                missing.Push(current);
            }
            while (missing.TryPop(out var path))
            {
                PackagePath.EnsureNoReparsePoints(root, path);
                Directory.CreateDirectory(path);
                PackagePath.EnsureNoReparsePoints(root, path);
                if (!CreatedDirectories.Contains(path, StringComparer.OrdinalIgnoreCase))
                    CreatedDirectories.Add(path);
            }
        }

        public void BackupFile(string path)
        {
            PackagePath.EnsureNoReparsePoints(_target, path);
            if (!File.Exists(path))
            {
                _files.Add((path, null));
                return;
            }
            var backup = path + ".ib-backup-" + Guid.NewGuid().ToString("N");
            File.Move(path, backup);
            _files.Add((path, backup));
        }

        public void CreateShortcut(string path, string targetPath, string workingDirectory, string description)
        {
            var parent = Path.GetDirectoryName(path)
                ?? throw new InvalidDataException("Не удалось определить папку ярлыка.");
            var guardRoot = parent;
            EnsureDirectory(parent, guardRoot);
            PackagePath.EnsureNoReparsePoints(guardRoot, path);
            var backup = File.Exists(path) ? path + ".ib-backup-" + Guid.NewGuid().ToString("N") : null;
            if (backup is not null) File.Move(path, backup);
            _shortcutBackups.Add((path, backup));
            ShortcutService.Create(path, targetPath, workingDirectory, description);
            Shortcuts.Add(path);
        }

        // Старый журнал убирается до записи нового, чтобы успешная установка
        // заменила его, а неудачная — вернула прежнее состояние.
        public void PrepareRecord(string path)
        {
            PackagePath.EnsureNoReparsePoints(_target, path);
            if (File.Exists(path))
            {
                _recordBackup = path + ".ib-backup-" + Guid.NewGuid().ToString("N");
                File.Move(path, _recordBackup);
            }
            _recordPath = path;
        }

        public void Commit()
        {
            _committed = true;
            foreach (var (_, backup) in _files.Concat(_shortcutBackups))
                if (backup is not null) TryDelete(backup);
            if (_recordBackup is not null) TryDelete(_recordBackup);
        }

        public List<string> Rollback()
        {
            var errors = new List<string>();
            if (_committed) return errors;
            // Эти действия выполнялись после регистрации DLL. Сначала снимаем
            // их, чтобы поздний RestoreAll не затёр восстановленную старую COM-регистрацию.
            Writer.RestoreAll(errors);
            // DllUnregisterServer должен выполняться из новой версии DLL,
            // пока файл ещё не удалён и не заменён старой резервной копией.
            var preservedLibraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var library in _startedLibraries.AsEnumerable().Reverse().Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var path = PackagePath.CombineUnderRoot(_target, library);
                try
                {
                    PackagePath.EnsureNoReparsePoints(_target, path);
                    if (!File.Exists(path) || !_libraryRegistrar(path, true, CancellationToken.None, () => { }))
                        throw new IOException("regsvr32 /u не выполнен.");
                }
                catch (LibraryProcessStillRunningException ex)
                {
                    errors.Add(ex.Message);
                    return errors;
                }
                catch (Exception ex)
                {
                    preservedLibraries.Add(path);
                    var backup = _files.FirstOrDefault(file => file.Path.Equals(path, StringComparison.OrdinalIgnoreCase)).Backup;
                    errors.Add($"Отмена регистрации библиотеки {library}: {ex.Message} Файл сохранён: {path}" +
                        (backup is null ? "" : $"; прежняя версия: {backup}"));
                }
            }
            var restoredFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, backup) in _files.AsEnumerable().Reverse())
            {
                if (preservedLibraries.Contains(path)) continue;
                try
                {
                    PackagePath.EnsureNoReparsePoints(_target, path);
                    if (backup is null) { if (File.Exists(path)) File.Delete(path); }
                    else
                    {
                        if (File.Exists(path)) File.Delete(path);
                        File.Move(backup, path);
                        restoredFiles.Add(path);
                    }
                }
                catch (Exception ex) { errors.Add($"{path}: {ex.Message}"); }
            }
            foreach (var (path, backup) in _shortcutBackups.AsEnumerable().Reverse())
            {
                try
                {
                    var guardRoot = Path.GetDirectoryName(path) ?? path;
                    PackagePath.EnsureNoReparsePoints(guardRoot, path);
                    if (backup is null) ShortcutService.Delete(path);
                    else { ShortcutService.Delete(path); File.Move(backup, path); }
                }
                catch (Exception ex) { errors.Add($"{path}: {ex.Message}"); }
            }
            // При отмене обновления возвращаем регистрацию старых DLL только
            // после успешного восстановления их файлов и только по старому журналу.
            foreach (var library in _previousLibraries.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!_attemptedLibraries.Contains(library)) continue;
                try
                {
                    var path = PackagePath.CombineUnderRoot(_target, library);
                    if (!restoredFiles.Contains(path)) continue;
                    PackagePath.EnsureNoReparsePoints(_target, path);
                    if (!File.Exists(path) || !_libraryRegistrar(path, false, CancellationToken.None, () => { }))
                        errors.Add($"Восстановление регистрации прежней библиотеки {library}: regsvr32 не выполнен.");
                }
                catch (LibraryProcessStillRunningException ex)
                {
                    errors.Add(ex.Message);
                    return errors;
                }
                catch (Exception ex) { errors.Add($"Восстановление регистрации прежней библиотеки {library}: {ex.Message}"); }
            }
            if (_recordPath is not null)
            {
                try
                {
                    PackagePath.EnsureNoReparsePoints(_target, _recordPath);
                    if (File.Exists(_recordPath)) File.Delete(_recordPath);
                }
                catch (Exception ex) { errors.Add($"{_recordPath}: {ex.Message}"); }
            }
            if (_recordBackup is not null)
            {
                try
                {
                    PackagePath.EnsureNoReparsePoints(_target, _recordBackup);
                    if (File.Exists(_recordBackup)) File.Move(_recordBackup, _recordPath!);
                }
                catch (Exception ex) { errors.Add($"{_recordBackup}: {ex.Message}"); }
            }
            foreach (var directory in CreatedDirectories.OrderByDescending(path => path.Length))
            {
                try
                {
                    PackagePath.EnsureNoReparsePoints(_target, directory);
                    if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                        Directory.Delete(directory);
                }
                catch (Exception ex) { errors.Add($"{directory}: {ex.Message}"); }
            }
            return errors;
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
