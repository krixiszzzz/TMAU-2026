using System.IO;
using System.Text.Json;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;
using InstallerBuilder.App.ViewModels;
using InstallerBuilder.Checks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

if (args.Length > 0 && args[0] == "--library-process-probe")
{
    await LibraryProcessChecks.RunProbeAsync(args);
    return;
}

var folder = Path.Combine(Path.GetTempPath(), "InstallerBuilderChecks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(folder);
Exception? testFailure = null;
try
{
    if (args is ["--library-process-checks"])
    {
        await LibraryProcessChecks.RunAsync(folder, Check);
        Console.WriteLine("All library process checks passed.");
        return;
    }
    var files = new ProjectFileService();
    var path = Path.Combine(folder, "sample.installer.json");
    var project = new ProjectDocument();
    project.Metadata.Name = "Проверка сессии";
    project.Metadata.Publisher = "Команда";
    project.SourceDirectory = @"C:\Demo";
    project.Components.Add(new() { Id = "core", Name = "Программа", Required = true, RelativePaths = ["app.exe"] });
    project.Components.Add(new() { Id = "docs", Name = "Документы", RelativePaths = ["Docs"] });
    project.Components.Add(new() { Id = "extra", Name = "Материалы", RelativePaths = ["Assets"] });
    project.Appearance.AccentColor = "#123456";
    project.Appearance.BannerPath = @"C:\Demo\banner.png";
    project.Appearance.LicenseText = "Лицензия\nВторая строка";
    project.Registry.Add(new() { Key = @"Software\Demo", Value = "value", ComponentId = "core" });
    project.Environment.Add(new() { Name = "DEMO_HOME", Value = "%InstallDir%" });
    project.RegisteredLibraries.Add("library.dll");
    project.FileAssociations.Add(new() { Extension = ".demo", ExecutableRelativePath = "app.exe" });
    files.Save(path, project);
    Check(files.Serialize(files.Load(path)) == files.Serialize(project), "All sections round-trip");
    var original = File.ReadAllText(path);
    foreach (var invalid in new[] { "{", "{}", original.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 99"),
        original.Replace("\"schemaVersion\": 1", "\"schemaVersion\": \"1\""),
        original.Replace("\"components\": [", "\"components\": [null,"),
        original.Replace("\"metadata\": {", "\"metadata\": null, \"invalid\": {") })
    {
        var badPath = Path.Combine(folder, "bad.json");
        File.WriteAllText(badPath, invalid);
        var rejected = false;
        try { files.Load(badPath); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { rejected = true; }
        Check(rejected, "Invalid project rejected");
    }
    // Заблокированный файл: прежнее содержимое должно сохраниться.
    using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        var rejected = false;
        try { files.Save(path, new ProjectDocument()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { rejected = true; }
        Check(rejected, "Locked destination rejected");
    }
    Check(File.ReadAllText(path) == original, "Failed save preserves original");
    Check(Directory.GetFiles(folder, "*.tmp").Length == 0, "Temporary files cleaned");

    var dialogs = new FakeDialogs();
    var vm = new MainViewModel(dialogs);
    Check(!vm.IsDirty, "New session clean");
    vm.Project.Name = "Изменён";
    Check(vm.IsDirty && vm.WindowTitle.StartsWith("*"), "Metadata marks dirty");
    dialogs.Choice = UnsavedChoice.Cancel;
    vm.NewCommand.Execute(null);
    Check(vm.Project.Name == "Изменён" && !vm.ConfirmDiscardChanges(), "Cancel preserves work and blocks close");
    dialogs.Choice = UnsavedChoice.Save;
    Check(!vm.ConfirmDiscardChanges(), "Cancelled Save As blocks discard");
    dialogs.Save = Path.Combine(folder, "session.installer.json");
    Check(vm.SaveProject() && !vm.IsDirty, "Save clears dirty flag");
    vm.Project.Name = "Новый проект";
    dialogs.Choice = UnsavedChoice.Discard;
    dialogs.Open = dialogs.Save;
    vm.OpenCommand.Execute(null);
    Check(vm.Project.Name == "Изменён" && !vm.IsDirty, "Open restores saved values");
    vm.Project.Name = "Сохранение перед открытием того же файла";
    dialogs.Choice = UnsavedChoice.Save;
    vm.OpenCommand.Execute(null);
    Check(vm.Project.Name == "Сохранение перед открытием того же файла" && !vm.IsDirty,
        "Opening same file after saving uses fresh contents");
    dialogs.Choice = UnsavedChoice.Discard;
    vm.Document.Components.Add(new() { Id = "extra" });
    Check(vm.IsDirty, "Nested changes detected before destructive actions");
    dialogs.Open = Path.Combine(folder, "missing.json");
    vm.OpenCommand.Execute(null);
    Check(dialogs.Errors == 1 && vm.IsDirty && vm.Document.Components.Count == 1, "Failed open preserves session");
    dialogs.Save = Path.Combine(folder, "missing", "file.json");
    var oldPath = vm.CurrentPath;
    Check(!vm.SaveProject(true) && vm.IsDirty && vm.CurrentPath == oldPath, "Failed Save As preserves path and changes");
    dialogs.Save = null;
    Check(!vm.SaveProject(true) && vm.CurrentPath == oldPath, "Cancelled Save As preserves path");
    vm.NewCommand.Execute(null);
    Check(!vm.IsDirty && vm.CurrentPath is null && vm.Document.Components.Count == 0, "New resets full project");

    Check(!vm.Installation.Validation.HasErrors, "Default installation needs no main file or icon");
    vm.Installation.DefaultDirectory = @"%ProgramFiles%\TeamDemo";
    Check(vm.IsDirty && vm.Installation.Validation.DirectoryError == "" &&
        vm.Installation.Validation.DirectoryPreview.Contains(Environment.GetEnvironmentVariable("ProgramFiles")!),
        "Environment path preserved with local preview");
    foreach (var invalidPath in new[] { "", "relative\\folder", @"C:\Invalid*Name", "%INSTALLER_BUILDER_UNKNOWN_TEST_VARIABLE%\\Demo", "%ProgramFiles\\Demo" })
    {
        vm.Installation.DefaultDirectory = invalidPath;
        Check(vm.Installation.Validation.DirectoryError != "", "Invalid installation path reported");
    }
    vm.Installation.DefaultDirectory = @"%LocalAppData%\TeamDemo";
    vm.Installation.DesktopShortcut = true;
    Check(vm.Installation.Validation.MainFileError != "", "Shortcut requires main file");
    vm.Installation.DesktopShortcut = false;
    Check(vm.Installation.Validation.MainFileError == "", "Content-only project allowed");

    var mainFile = Path.Combine(folder, "demo.cmd");
    File.WriteAllText(mainFile, "echo demo");
    var iconFile = Path.Combine(folder, "demo.ico");
    File.WriteAllBytes(iconFile, [0, 0, 1, 0, 1, 0]);
    dialogs.Source = folder;
    dialogs.MainFile = null;
    vm.Installation.BrowseMainFileCommand.Execute(null);
    Check(vm.Document.SourceDirectory == "" && vm.Document.Installation.MainFile == "", "Cancelled file picker does not change source");
    dialogs.MainFile = mainFile;
    vm.Installation.BrowseMainFileCommand.Execute(null);
    Check(vm.Document.SourceDirectory == folder && vm.Document.Installation.MainFile == "demo.cmd" &&
        vm.Installation.Validation.MainFileError == "", "Picker stores main file relative to source");
    vm.Installation.MainFile = @"..\outside.exe";
    Check(vm.Installation.Validation.MainFileError != "", "Parent traversal rejected");
    vm.Installation.MainFile = mainFile;
    Check(vm.Installation.Validation.MainFileError != "", "Absolute main file rejected");
    vm.Installation.MainFile = "missing.exe";
    Check(vm.Installation.Validation.MainFileError != "", "Missing main file reported");
    Check(!InstallationValidation.TryResolveMainFile(folder, @"..\" + Path.GetFileName(folder) + "-sibling\\demo.exe", out _),
        "Sibling sharing source name prefix is outside source");
    vm.Installation.MainFile = "demo.cmd";
    var errorsBefore = dialogs.Errors;
    dialogs.MainFile = Path.Combine(Path.GetDirectoryName(folder)!, "outside.exe");
    vm.Installation.BrowseMainFileCommand.Execute(null);
    Check(dialogs.Errors == errorsBefore + 1 && vm.Installation.MainFile == "demo.cmd", "Outside selection preserves existing file");
    vm.Installation.IconPath = mainFile;
    Check(vm.Installation.Validation.IconError != "", "Non-ICO extension reported");
    vm.Installation.IconPath = Path.Combine(folder, "missing.ico");
    Check(vm.Installation.Validation.IconError != "", "Missing icon reported");
    dialogs.Icon = iconFile;
    vm.Installation.BrowseIconCommand.Execute(null);
    Check(vm.Installation.IconPath == iconFile && vm.Installation.Validation.IconError == "", "Icon picker sets ICO path");
    dialogs.Icon = null;
    vm.Installation.BrowseIconCommand.Execute(null);
    Check(vm.Installation.IconPath == iconFile, "Cancelled icon selection preserves path");

    vm.Installation.DesktopShortcut = true;
    vm.Installation.StartMenuShortcut = true;
    vm.Installation.QuickLaunchShortcut = true;
    Check(!vm.Installation.Validation.HasErrors, "Complete installation settings valid");
    dialogs.Save = Path.Combine(folder, "installation.installer.json");
    Check(vm.SaveProject() && !vm.IsDirty, "Installation changes saved");
    var savedInstallation = files.Load(dialogs.Save);
    Check(savedInstallation.Installation.DefaultDirectory == @"%LocalAppData%\TeamDemo" &&
        savedInstallation.Installation.MainFile == "demo.cmd" && savedInstallation.Installation.IconPath == iconFile &&
        savedInstallation.Installation.DesktopShortcut && savedInstallation.Installation.StartMenuShortcut &&
        savedInstallation.Installation.QuickLaunchShortcut, "All installation settings restored from JSON");
    vm.Installation.QuickLaunchShortcut = false;
    Check(vm.IsDirty, "Checkbox change marks dirty");
    vm.Installation.QuickLaunchShortcut = true;
    Check(!vm.IsDirty, "Reverting checkbox restores clean state");
    vm.NewCommand.Execute(null);
    Check(vm.Installation.MainFile == "" && vm.Installation.IconPath == "" && !vm.Installation.DesktopShortcut,
        "New project resets installation editor");
    dialogs.Open = dialogs.Save;
    vm.OpenCommand.Execute(null);
    Check(vm.Installation.MainFile == "demo.cmd" && vm.Installation.QuickLaunchShortcut &&
        !vm.Installation.Validation.HasErrors && !vm.IsDirty, "Open refreshes installation editor and validation");

    var imagePath = Path.Combine(folder, "banner.png");
    var encoder = new PngBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32,
        null, new byte[] { 0, 100, 255, 255, 0, 100, 255, 255, 0, 100, 255, 255, 0, 100, 255, 255 }, 8)));
    using (var output = File.Create(imagePath)) encoder.Save(output);
    var corruptImage = Path.Combine(folder, "corrupt.png");
    File.WriteAllText(corruptImage, "This is not an image");
    var imageLoader = new ImagePreviewService();
    Check(imageLoader.Load("").Error == "", "Optional images allowed");
    Check(imageLoader.Load(imagePath).Image is not null, "PNG decoded for preview");
    using (var exclusive = new FileStream(imagePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        Check(exclusive.Length > 0, "Preview releases image file handle");
    Check(imageLoader.Load(corruptImage).Error != "", "Corrupt image reported without crash");
    Check(imageLoader.Load(Path.Combine(folder, "missing.png")).Error != "", "Missing preview image reported");
    Check(imageLoader.Load(mainFile).Error != "", "Unsupported preview format reported");

    vm.Appearance.Theme = "Dark";
    Check(vm.IsDirty && ((SolidColorBrush)vm.Appearance.PreviewBackground).Color.R < 100, "Dark theme updates preview and marks dirty");
    vm.Appearance.Theme = "Light";
    Check(((SolidColorBrush)vm.Appearance.PreviewBackground).Color == Colors.White, "Light theme updates preview");
    vm.Appearance.AccentColor = "#FFFFFF";
    Check(vm.Appearance.ColorError == "" && vm.Appearance.AccentForeground == Brushes.Black, "Light accent uses dark label");
    vm.Appearance.AccentColor = "#000000";
    Check(vm.Appearance.AccentForeground == Brushes.White, "Dark accent uses light label");
    vm.Appearance.AccentColor = "bad color";
    Check(vm.Appearance.ColorError != "" && vm.Appearance.AccentBrush is SolidColorBrush, "Invalid color uses safe preview fallback");
    vm.Appearance.GreenCommand.Execute(null);
    Check(vm.Document.Appearance.AccentColor == "#15803D", "Preset writes model color");
    vm.Appearance.WelcomeText = "Добро пожаловать!\nВторая строка.";
    Check(vm.Appearance.PreviewDescription == vm.Appearance.WelcomeText, "Welcome text updates preview");
    vm.Project.Name = "Живой предпросмотр";
    Check(vm.Appearance.PreviewTitle.Contains("Живой предпросмотр"), "Product metadata updates preview");
    dialogs.Image = imagePath;
    vm.Appearance.BrowseBannerCommand.Execute(null);
    vm.Appearance.BrowseLogoCommand.Execute(null);
    Check(vm.Appearance.BannerImage is not null && vm.Appearance.ShowBanner, "Banner picker updates welcome preview");
    vm.Appearance.PreviewPage = 1;
    Check(vm.Appearance.ShowLogo && !vm.Appearance.ShowBanner, "Intermediate page uses header logo");
    dialogs.Image = null;
    vm.Appearance.BrowseBannerCommand.Execute(null);
    Check(vm.Appearance.BannerPath == imagePath, "Cancelled image selection preserves path");
    vm.Appearance.ClearLogoCommand.Execute(null);
    Check(vm.Appearance.LogoImage is null && vm.Appearance.HeaderImagePath == "", "Clear removes optional logo");
    vm.Appearance.HeaderImagePath = imagePath;
    vm.Appearance.PreviewPage = 2;
    Check(vm.Appearance.ShowLicense && vm.Appearance.PreviewLicense.Contains("пропущен"), "Empty license preview explains skipped step");
    var textPath = Path.Combine(folder, "license.txt");
    File.WriteAllText(textPath, "Лицензия\nРусский текст", new System.Text.UTF8Encoding(true));
    dialogs.License = textPath;
    vm.Appearance.ImportLicenseCommand.Execute(null);
    Check(vm.Appearance.LicenseText == "Лицензия\nРусский текст" && vm.Appearance.PreviewLicense == vm.Appearance.LicenseText,
        "UTF8 BOM license imported as text");
    var oldLicense = vm.Appearance.LicenseText;
    var oldErrors = dialogs.Errors;
    dialogs.License = Path.Combine(folder, "missing.txt");
    vm.Appearance.ImportLicenseCommand.Execute(null);
    Check(vm.Appearance.LicenseText == oldLicense && dialogs.Errors == oldErrors + 1, "Failed text import preserves license");
    File.WriteAllBytes(textPath, [0xFF, 0xFF, 0xFF]);
    dialogs.License = textPath;
    vm.Appearance.ImportLicenseCommand.Execute(null);
    Check(vm.Appearance.LicenseText == oldLicense && dialogs.Errors == oldErrors + 2, "Invalid text encoding reported without data loss");
    dialogs.License = null;
    vm.Appearance.ImportLicenseCommand.Execute(null);
    Check(vm.Appearance.LicenseText == oldLicense, "Cancelled text import preserves license");

    dialogs.Save = Path.Combine(folder, "appearance.installer.json");
    Check(vm.SaveProject(true) && !vm.IsDirty, "Appearance session saved");
    vm.Appearance.PreviewPage = 3;
    Check(!vm.IsDirty && vm.Appearance.NextButtonText == "Готово", "Preview page selection does not modify project");
    vm.Appearance.ClearBannerCommand.Execute(null);
    Check(vm.IsDirty && vm.Appearance.BannerImage is null, "Clearing banner marks dirty");
    dialogs.Open = dialogs.Save;
    vm.OpenCommand.Execute(null);
    Check(vm.Appearance.Theme == "Light" && vm.Appearance.AccentColor == "#15803D" &&
        vm.Appearance.WelcomeText.Contains("Вторая строка") && vm.Appearance.LicenseText == oldLicense &&
        vm.Appearance.BannerImage is not null && vm.Appearance.LogoImage is not null && !vm.IsDirty,
        "Open restores all appearance settings and decoded images");
    vm.NewCommand.Execute(null);
    Check(vm.Appearance.Theme == "System" && vm.Appearance.BannerPath == "" && vm.Appearance.LicenseText == "" &&
        vm.Appearance.BannerImage is null, "New resets appearance editor");

    var systemDark = true;
    AppearanceViewModel? themed = null;
    themed = new AppearanceViewModel(new ProjectDocument(), dialogs, () => themed!.Refresh(), () => systemDark);
    Check(((SolidColorBrush)themed.PreviewBackground).Color.R < 100, "System theme resolves to dark when requested");
    systemDark = false;
    themed.Refresh();
    Check(((SolidColorBrush)themed.PreviewBackground).Color == Colors.White, "System theme refresh follows light setting");
    themed.Theme = "Unknown";
    Check(themed.ThemeError != "" && themed.PreviewBackground is not null, "Unknown theme remains editable with fallback");

    var payload = Path.Combine(folder, "payload");
    Directory.CreateDirectory(payload);
    File.WriteAllText(Path.Combine(payload, "app.cmd"), "echo demo");
    var validBuild = new ProjectDocument { SourceDirectory = payload };
    validBuild.Installation.MainFile = "app.cmd";
    validBuild.Components.Add(new() { Id = "core", Name = "Программа", Required = true, RelativePaths = ["app.cmd"] });
    var validator = new ProjectValidationService();
    Check(!validator.Validate(validBuild).HasErrors, "Minimal complete project passes preflight");
    var emptyReport = validator.Validate(new ProjectDocument());
    Check(emptyReport.Issues.Any(i => i.Code == "SOURCE") && emptyReport.Issues.Any(i => i.Code == "COMPONENTS"),
        "Preflight explains missing source and components");
    var invalidBuild = files.CreateSnapshot(validBuild);
    invalidBuild.Metadata.Name = "";
    invalidBuild.Metadata.Website = "ftp://example.test";
    invalidBuild.Components[0].RelativePaths = [@"..\escape.exe"];
    invalidBuild.Registry.Add(new() { Hive = "BAD", Key = "", ComponentId = "unknown" });
    var invalidReport = validator.Validate(invalidBuild);
    Check(new[] { "NAME", "WEBSITE", "COMPONENT_PATH", "MAIN_NOT_PACKAGED", "REGISTRY", "ACTION_COMPONENT" }
        .All(code => invalidReport.Issues.Any(i => i.Code == code)), "Preflight catches metadata, traversal and action references");
    invalidBuild = files.CreateSnapshot(validBuild);
    invalidBuild.Components.Add(new() { Id = "core", Name = "Дубликат", RelativePaths = ["app.cmd"] });
    Check(validator.Validate(invalidBuild).Issues.Any(i => i.Code == "COMPONENT_ID"), "Duplicate component IDs rejected");
    invalidBuild = files.CreateSnapshot(validBuild);
    invalidBuild.Components[0].Required = false;
    invalidBuild.Installation.DesktopShortcut = true;
    var optionalReport = validator.Validate(invalidBuild);
    Check(!optionalReport.HasErrors && optionalReport.Issues.Any(i => i.Code == "MAIN_OPTIONAL"), "Optional shortcut owner produces warning");
    invalidBuild.Components[0].RelativePaths = ["."];
    Check(!validator.Validate(invalidBuild).HasErrors, "Component can include source root using dot");
    using (var cancelled = new CancellationTokenSource())
    {
        cancelled.Cancel();
        var stopped = false;
        try { validator.Validate(validBuild, cancelled.Token); } catch (OperationCanceledException) { stopped = true; }
        Check(stopped, "Preflight honors cancellation");
    }

    var buildVm = new BuildViewModel(() => files.CreateSnapshot(validBuild), dialogs);
    await buildVm.ValidateAsync();
    Check(buildVm.IsValidationCurrent && buildVm.Issues.Count == 0 && !buildVm.CanBuild, "Valid report does not enable absent engine");
    await buildVm.BuildAsync();
    Check(buildVm.Status.Contains("не подключён") && !buildVm.LogText.Contains("Установщик создан"), "Unavailable engine cannot report fake success");
    buildVm.Invalidate();
    Check(!buildVm.IsValidationCurrent && buildVm.ValidationSummary.Contains("повторно"), "Editing invalidates preflight report");
    dialogs.LogOutput = Path.Combine(folder, "build.log");
    buildVm.ExportLogCommand.Execute(null);
    Check(File.ReadAllText(dialogs.LogOutput) == buildVm.LogText, "Log exported as displayed");

    var engine = new TestBuildEngine(async (request, progress, token) =>
    {
        request.Project.Metadata.Name = "Изменено движком в снимке";
        progress.Report(new(50, "Тестовое сообщение движка"));
        await File.WriteAllTextAsync(request.OutputFile, "Test fixture, not an installer", token);
        return new(request.OutputFile);
    });
    dialogs.InstallerOutput = Path.Combine(folder, "test-output.exe");
    var connected = new BuildViewModel(() => files.CreateSnapshot(validBuild), dialogs, engine);
    await connected.ValidateAsync();
    Check(connected.CanBuild, "Connected engine enabled after successful preflight");
    await connected.BuildAsync();
    Check(engine.Calls == 1 && connected.Status.StartsWith("Установщик создан") && connected.ProgressPercent == 100,
        "Engine result requires actual output file");
    Check(validBuild.Metadata.Name == "Новый проект", "Engine receives detached project snapshot");
    dialogs.InstallerOutput = Path.Combine(payload, "inside-source.exe");
    await connected.BuildAsync();
    Check(engine.Calls == 1 && connected.LogText.Contains("вне исходной папки"), "Build output inside source rejected");
    dialogs.InstallerOutput = null;
    await connected.BuildAsync();
    Check(engine.Calls == 1 && connected.Status.Contains("не выбран"), "Cancelled output selection does not invoke engine");
    dialogs.InstallerOutput = Path.Combine(folder, "nonexistent-output.exe");
    var missingOutput = new BuildViewModel(() => files.CreateSnapshot(validBuild), dialogs,
        new TestBuildEngine((request, _, _) => Task.FromResult(new InstallerBuildResult(request.OutputFile))));
    await missingOutput.BuildAsync();
    Check(missingOutput.Status.Contains("ошибкой") && !missingOutput.IsBusy && !missingOutput.CanBuild,
        "Missing engine output fails without success status");
    var failing = new BuildViewModel(() => files.CreateSnapshot(validBuild), dialogs,
        new TestBuildEngine((_, _, _) => throw new InvalidOperationException("Engine test failure")));
    await failing.BuildAsync();
    Check(failing.LogText.Contains("Engine test failure") && !failing.IsBusy, "Engine exception logged and controls released");
    var blocked = new BuildViewModel(() => new ProjectDocument(), dialogs, engine);
    await blocked.BuildAsync();
    Check(engine.Calls == 1 && blocked.Issues.Count > 0, "Preflight errors block engine invocation");

    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var waitingEngine = new TestBuildEngine(async (request, _, token) =>
    {
        entered.TrySetResult();
        await Task.Delay(Timeout.Infinite, token);
        return new(request.OutputFile);
    });
    var busyMain = new MainViewModel(dialogs, engine: waitingEngine);
    busyMain.Document.SourceDirectory = payload;
    busyMain.Document.Components = files.CreateSnapshot(validBuild).Components;
    busyMain.NotifyDocumentChanged();
    var running = busyMain.Build.BuildAsync();
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check(!busyMain.CanEdit && !busyMain.NewCommand.CanExecute(null) && !busyMain.SaveProject(), "Active operation locks editing and file commands");
    Check(!busyMain.Registry.ImportCommand.CanExecute(null), "Active build blocks registry file import");
    Check(!busyMain.Environment.AddVariableCommand.CanExecute(null) && !busyMain.Environment.AddPathCommand.CanExecute(null),
        "Active build blocks environment editor commands");
    Check(!busyMain.Integration.AddLibraryCommand.CanExecute(null) && !busyMain.Integration.AddAssociationCommand.CanExecute(null),
        "Active build blocks integration editor commands");
    Check(!busyMain.ConfirmDiscardChanges(), "Close during operation requests cancellation and keeps window open");
    await running;
    Check(busyMain.CanEdit && busyMain.Build.Status.Contains("отменена") && !busyMain.Build.IsIndeterminate,
        "Cancellation releases editing and progress");
    await busyMain.Build.ValidateAsync();
    dialogs.Save = Path.Combine(folder, "checked-project.installer.json");
    Check(busyMain.SaveProject() && busyMain.Build.IsValidationCurrent, "Saving unchanged configuration preserves validation");
    File.Delete(Path.Combine(payload, "app.cmd"));
    await connected.BuildAsync();
    Check(engine.Calls == 1 && connected.Issues.Any(i => i.Code == "COMPONENT_MISSING"), "Build rechecks external file changes");
    await ComponentsChecks.RunAsync(folder, Check);
    await PackageInventoryChecks.RunAsync(folder, Check);
    await ComponentsViewChecks.RunAsync(Check);
    await RecentProjectsChecks.RunAsync(folder, Check);
    await InventoryReportChecks.RunAsync(folder, Check);
    DemoProjectChecks.Run(folder, Check);
    await FullDemoChecks.RunAsync(folder, Check);
    await IntegrityChecks.RunAsync(folder, Check);
    await RegistryChecks.RunAsync(folder, Check);
    await RegistryImportChecks.RunAsync(folder, Check);
    await EnvironmentChecks.RunAsync(folder, Check);
    await SystemIntegrationChecks.RunAsync(folder, Check);
    await SetupEngineChecks.RunAsync(folder, Check);
    await SetupHostRegressionChecks.RunAsync(folder, Check);
    await LibraryRollbackChecks.RunAsync(folder, Check);
    await RegistryCleanupChecks.RunAsync(folder, Check);
    await LibraryProcessChecks.RunAsync(folder, Check);
    await SetupStubViewChecks.RunAsync(folder, Check);
    Console.WriteLine("All checks passed.");
}
catch (Exception ex)
{
    testFailure = ex;
    throw;
}
finally
{
    try
    {
        // Удаляются только известные тестовые файлы в созданном уникальном каталоге.
        foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
        var payloadDirectory = Path.Combine(folder, "payload");
        if (Directory.Exists(payloadDirectory))
        {
            foreach (var file in Directory.GetFiles(payloadDirectory)) File.Delete(file);
            Directory.Delete(payloadDirectory);
        }
        Directory.Delete(folder);
    }
    catch (Exception cleanupFailure) when (testFailure is not null)
    {
        // Keep the original assertion or fixture exception visible in CI.
        Console.Error.WriteLine("Cleanup after test failure also failed: " + cleanupFailure);
    }
}

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAIL: " + name);
    Console.WriteLine("PASS: " + name);
}

sealed class FakeDialogs : IProjectDialogs
{
    public string? Open { get; set; }
    public string? Save { get; set; }
    public string? Source { get; set; }
    public string? MainFile { get; set; }
    public string? LibraryFile { get; set; }
    public string? AssociationExecutable { get; set; }
    public string? Icon { get; set; }
    public string? Image { get; set; }
    public string? License { get; set; }
    public string? RegistryFile { get; set; }
    public string? InstallerOutput { get; set; }
    public string? LogOutput { get; set; }
    public string? InventoryOutput { get; set; }
    public string? ComparisonDirectory { get; set; }
    public UnsavedChoice Choice { get; set; }
    public int Errors { get; private set; }
    public string? OpenPath() => Open;
    public string? SavePath(string? currentPath) => Save;
    public string? ChooseSourceDirectory(string currentPath) => Source;
    public string? ChooseMainFile(string sourceDirectory) => MainFile;
    public string? ChooseLibraryFile(string sourceDirectory) => LibraryFile;
    public string? ChooseAssociationExecutable(string sourceDirectory) => AssociationExecutable;
    public string? ChooseIcon(string currentPath) => Icon;
    public string? ChooseImage(string title, string currentPath) => Image;
    public string? ChooseLicenseText() => License;
    public string? ChooseRegistryFile() => RegistryFile;
    public string? ChooseInstallerOutput() => InstallerOutput;
    public string? ChooseLogOutput() => LogOutput;
    public string? ChooseInventoryReportOutput() => InventoryOutput;
    public string? ChooseComparisonDirectory() => ComparisonDirectory;
    public UnsavedChoice ConfirmUnsaved() => Choice;
    public void ShowError(string message) => Errors++;
}

// Тестовый движок существует только в проверках и не поставляется с приложением.
sealed class TestBuildEngine(Func<InstallerBuildRequest, IProgress<InstallerBuildProgress>, CancellationToken, Task<InstallerBuildResult>> build) : IInstallerBuildEngine
{
    public string Name => "Тестовый движок";
    public bool IsAvailable => true;
    public int Calls { get; private set; }
    public Task<InstallerBuildResult> BuildAsync(InstallerBuildRequest request, IProgress<InstallerBuildProgress> progress, CancellationToken cancellationToken)
    {
        Calls++;
        return build(request, progress, cancellationToken);
    }
}
