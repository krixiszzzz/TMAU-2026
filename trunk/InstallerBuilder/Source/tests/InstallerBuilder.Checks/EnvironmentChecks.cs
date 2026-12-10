using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;
using InstallerBuilder.App.ViewModels;
using InstallerBuilder.App.Views;
using InstallerBuilder.Package;

internal static class EnvironmentChecks
{
    public static async Task RunAsync(string folder, Action<bool, string> check)
    {
        var processPath = System.Environment.GetEnvironmentVariable("PATH");
        var document = new ProjectDocument();
        document.Components.Add(new() { Id = "core", Name = "Программа" });
        var setting = new EnvironmentSetting { Name = "DEMO_HOME", Value = "%InstallDir%", ComponentId = "CORE" };
        document.Environment.Add(setting);
        check(EnvironmentSettingsValidation.Validate(document).Count == 0, "Environment accepts install directory placeholder and case insensitive component references");
        setting.Scope = "Machine";
        check(EnvironmentSettingsValidation.Validate(document).Count == 0, "Environment accepts system scope without modifying this computer");
        setting.Value = "";
        check(EnvironmentSettingsValidation.Validate(document).Count == 0, "Environment preserves explicit empty variable values");
        foreach (var name in new[] { "", " ", "BAD=NAME", "BAD\0NAME", "BAD\nNAME", " NAME", "NAME " })
        {
            setting.Name = name;
            check(EnvironmentSettingsValidation.Validate(document).Any(i => i.Code == "ENV_NAME"), "Environment rejects invalid name: " + name.Replace('\0', '?').Replace('\n', '?'));
        }
        setting.Name = "DEMO_HOME"; setting.Scope = "Unknown";
        check(EnvironmentSettingsValidation.Validate(document).Any(i => i.Code == "ENV_SCOPE"), "Environment reports unsupported loaded scope");
        setting.Scope = "User"; setting.Value = "bad\0value";
        check(EnvironmentSettingsValidation.Validate(document).Any(i => i.Code == "ENV_VALUE"), "Environment rejects embedded NUL rather than truncating values");
        setting.Value = new string('a', 32767);
        check(EnvironmentSettingsValidation.Validate(document).Any(i => i.Code == "ENV_VALUE"), "Environment rejects values beyond its configured size limit");
        setting.Value = "%InstallDir%"; setting.ComponentId = "missing";
        check(EnvironmentSettingsValidation.Validate(document).Any(i => i.Code == "ACTION_COMPONENT"), "Environment diagnoses dangling component references");
        setting.ComponentId = null;
        document.Environment.Add(new() { Name = "demo_home", Scope = "User", Value = "other", ComponentId = "core" });
        check(EnvironmentSettingsValidation.Validate(document).Any(i => i.Code == "ENV_DUPLICATE"), "Environment rejects duplicate assignments across components ignoring case");
        document.Environment[1].Scope = "Machine";
        check(EnvironmentSettingsValidation.Validate(document).Count == 0, "Environment keeps user and system targets distinct");
        document.Environment.RemoveAt(1);
        setting.Name = "Path";
        check(EnvironmentSettingsValidation.Validate(document).Any(i => i.Code == "ENV_PATH_MODE"), "Environment prevents replacing PATH with a normal variable assignment");
        setting.AppendToPath = true;
        foreach (var value in new[] { @"%InstallDir%\bin", @"C:\Future Program\bin", @"\\server\share\bin", "%LocalAppData%" })
        {
            setting.Value = value;
            check(EnvironmentSettingsValidation.Validate(document).Count == 0, "PATH accepts future or variable based directory: " + value);
        }
        foreach (var value in new[] { "", " ", @"relative\bin", "C:bin", @"C:\one;C:\two", "\"C:\\bin\"", "C:\\bin\nother", @"C:\wild*", "%BAD", @"%A=B%\bin" })
        {
            setting.Value = value;
            check(EnvironmentSettingsValidation.Validate(document).Any(i => i.Code == "ENV_PATH"), "PATH rejects malformed or multiple directory entries");
        }
        setting.Value = @"%InstallDir%\bin";
        document.Environment.Add(new() { Name = "PATH", Value = @"%INSTALLDIR%\BIN\", AppendToPath = true, ComponentId = "core" });
        check(EnvironmentSettingsValidation.Validate(document).Any(i => i.Code == "ENV_DUPLICATE"), "PATH rejects equivalent repeated entries across components");
        document.Environment[1].Value = @"%InstallDir%\tools";
        check(EnvironmentSettingsValidation.Validate(document).Count == 0, "PATH supports several distinct directories in the same scope");
        setting.Name = "Other";
        check(EnvironmentSettingsValidation.Validate(document).Any(i => i.Code == "ENV_PATH_NAME"), "PATH append mode rejects another variable name");
        setting.Name = null!; setting.Value = null!; setting.Scope = null!;
        check(EnvironmentSettingsValidation.Validate(document).Select(i => i.Code).ToHashSet().IsSupersetOf(new[] { "ENV_NAME", "ENV_VALUE", "ENV_SCOPE", "ENV_PATH" }),
            "Environment reports malformed nullable fields without crashing");
        var cancelled = false;
        try { EnvironmentSettingsValidation.Validate(new ProjectDocument(), new CancellationToken(true)); }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled, "Environment validation honors cancellation for empty projects");
        check(new ProjectValidationService().Validate(document).Issues.Any(i => i.Code == "ENV_SCOPE" && i.Section == "Окружение"),
            "Build preflight includes environment editor diagnostics");

        var work = Path.GetFullPath(Path.Combine(folder, "environment-editor"));
        var permitted = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
        if (!work.StartsWith(permitted, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid owned test path.");
        Directory.CreateDirectory(work);
        try
        {
            var dialogs = new FakeDialogs { Save = Path.Combine(work, "session.json") };
            var vm = new MainViewModel(dialogs);
            check(!vm.Sections.Single(s => s.IsEnvironment).IsPlaceholder && vm.Environment.Entries.Count == 0 && !vm.Environment.RemoveCommand.CanExecute(null),
                "Environment navigation opens an implemented editor with no phantom entries");
            vm.Environment.AddVariableCommand.Execute(null);
            var entry = vm.Environment.SelectedEntry!;
            entry.Name = "DEMO_HOME"; entry.Value = "%InstallDir%";
            check(vm.Document.Environment.Count == 1 && vm.IsDirty && vm.Environment.ValidationMessage == "", "Environment editor changes shared model and dirty state");
            vm.Environment.AddVariableCommand.Execute(null);
            var autoName = vm.Environment.SelectedEntry!.Name;
            vm.Environment.AddVariableCommand.Execute(null);
            check(vm.Environment.SelectedEntry!.Name != autoName && vm.Environment.ValidationMessage == "", "Environment new variables receive distinct default names");
            vm.Environment.RemoveCommand.Execute(null); vm.Environment.RemoveCommand.Execute(null);
            check(vm.Document.Environment.Count == 1 && vm.Environment.SelectedEntry == entry, "Environment removal preserves other configured entries");
            vm.Components.AddComponentCommand.Execute(null);
            var component = vm.Components.SelectedComponent!;
            component.Name = "Основной";
            vm.Environment.SelectedComponent = vm.Environment.ComponentChoices.Single(c => c.Id == component.Id);
            vm.Environment.SelectedScope = vm.Environment.Scopes.Single(s => s.Id == "Machine");
            vm.SaveProject();
            check(!vm.IsDirty && entry.ComponentId == component.Id && entry.Scope == "Machine", "Environment persists system scope and stable component binding");
            entry.Value = "modified";
            check(vm.IsDirty, "Environment editing invalidates a saved session");
            entry.Value = "%InstallDir%";
            check(!vm.IsDirty, "Environment reverting a value restores clean state");
            component.Name = "Программа";
            check(vm.Environment.SelectedComponent?.Label == "Программа" && entry.ComponentId == component.Id, "Environment follows component rename without losing binding");
            vm.Components.RemoveComponentCommand.Execute(null);
            check(vm.Document.Components.Count == 1, "Environment binding protects its component from deletion");
            vm.Environment.AddPathCommand.Execute(null);
            check(vm.Environment.SelectedEntry is { Name: "PATH", AppendToPath: true, CanEditName: false } && vm.Environment.ValidationMessage == "",
                "Environment PATH action preserves existing PATH and exposes a dedicated mode");
            vm.SaveProject();
            var files = new ProjectFileService();
            var snapshot = files.Serialize(vm.Document);
            vm.NewCommand.Execute(null);
            check(vm.Environment.Entries.Count == 0 && vm.Environment.SelectedEntry is null, "New project resets environment editor state");
            dialogs.Open = dialogs.Save; vm.OpenCommand.Execute(null);
            check(!vm.IsDirty && files.Serialize(vm.Document) == snapshot && vm.Environment.Entries.Count == 2 && vm.Environment.Entries[0].ComponentId == component.Id,
                "Environment and PATH round trip through JSON version one without losing selection flags");
            vm.Environment.SelectedEntry = vm.Environment.Entries[0];
            var before = files.Serialize(vm.Document);
            vm.Environment.SelectedEntry = vm.Environment.Entries[1];
            check(files.Serialize(vm.Document) == before, "Environment row selection does not modify configuration");
            vm.Environment.SelectedEntry = vm.Environment.Entries[0];
            vm.Environment.SelectedComponent = vm.Environment.ComponentChoices.Single(c => c.Id is null);
            vm.Components.RemoveComponentCommand.Execute(null);
            check(vm.Document.Components.Count == 0, "Clearing an environment binding allows component removal");
            vm.Environment.RemoveCommand.Execute(null); vm.Environment.RemoveCommand.Execute(null);
            check(vm.Document.Environment.Count == 0 && !vm.Environment.RemoveCommand.CanExecute(null), "Environment can remove its final action without touching the system");
            await CheckViewAsync(check);
            CheckPackage(work, check);
        }
        finally
        {
            if (work.StartsWith(permitted, StringComparison.OrdinalIgnoreCase)) Directory.Delete(work, true);
        }
        check(System.Environment.GetEnvironmentVariable("PATH") == processPath, "Environment editor and package checks leave the process PATH unchanged");
    }

    private static void CheckPackage(string work, Action<bool, string> check)
    {
        var source = Path.Combine(work, "source"); Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "app.txt"), "demo");
        var document = new ProjectDocument { SourceDirectory = source };
        document.Components.Add(new() { Id = "core", Name = "Программа", Required = true, RelativePaths = ["app.txt"] });
        document.Environment.Add(new() { Name = "DEMO_HOME", Value = "%InstallDir%", Scope = "Machine", ComponentId = "core" });
        document.Environment.Add(new() { Name = "PATH", Value = @"%InstallDir%\bin", AppendToPath = true });
        var plan = SetupPackagePlanner.Create(document);
        check(plan.Manifest.Environment.Count == 2 && plan.Manifest.Environment[0] is { Name: "DEMO_HOME", Scope: "Machine", ComponentId: "core", Value: "%InstallDir%" },
            "Package planner forwards environment scope, component and unexpanded value");
        var zip = Path.Combine(work, "environment.zip");
        SetupPackageWriter.Write(zip, plan.Manifest, plan.Payload, plan.Branding);
        var exe = Path.Combine(work, "package.exe"); File.WriteAllBytes(exe, [0x4d, 0x5a, 0, 0]);
        SetupPackageWriter.AppendToExecutable(exe, zip);
        using (var package = SetupPackage.Open(exe))
            check(package.Manifest.Environment[1] is { Name: "PATH", AppendToPath: true, Scope: "User", ComponentId: null },
                "Built package preserves PATH append mode and user scope");
        document.Environment.Add(new() { Name = "demo_home", Scope = "Machine", Value = "conflict" });
        var rejected = false;
        try { SetupPackagePlanner.Create(document); } catch (InvalidDataException) { rejected = true; }
        check(rejected, "Package planner blocks conflicting environment actions before packaging");
    }

    private static async Task CheckViewAsync(Action<bool, string> check)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var errors = new BindingErrors(); PresentationTraceSources.DataBindingSource.Listeners.Add(errors);
            try
            {
                var document = new ProjectDocument();
                document.Components.Add(new() { Id = "core", Name = "Программа" });
                document.Environment.Add(new() { Name = "OTHER", Value = "raw", Scope = "FUTURE", AppendToPath = true, ComponentId = "missing" });
                var files = new ProjectFileService(); var original = files.Serialize(document);
                var model = new EnvironmentViewModel(document, () => { });
                var view = new EnvironmentView { DataContext = model };
                Layout(view);
                check(files.Serialize(document) == original && model.SelectedScope?.Id == "FUTURE" && model.SelectedComponent?.Id == "missing",
                    "Actual environment XAML preserves unsupported loaded scope, name and dangling binding");
                document = new ProjectDocument(); document.Components.Add(new() { Id = "core", Name = "Программа" });
                model = new EnvironmentViewModel(document, () => { }); view.DataContext = model; Layout(view);
                var add = (Button)view.FindName("AddEnvironmentVariable");
                check(add.Command == model.AddVariableCommand && add.IsEnabled && add.ActualWidth > 0, "Actual environment XAML exposes a bound add variable command");
                add.Command.Execute(null); Layout(view);
                var name = (TextBox)view.FindName("EnvironmentName"); var value = (TextBox)view.FindName("EnvironmentValue");
                name.SetCurrentValue(TextBox.TextProperty, "DEMO_HOME"); value.SetCurrentValue(TextBox.TextProperty, "%InstallDir%"); Layout(view);
                check(model.SelectedEntry is { Name: "DEMO_HOME", Value: "%InstallDir%" }, "Actual environment text fields update the shared model");
                var scope = (ComboBox)view.FindName("EnvironmentScope"); var component = (ComboBox)view.FindName("EnvironmentComponent");
                scope.SetCurrentValue(ComboBox.SelectedItemProperty, model.Scopes.Single(s => s.Id == "Machine"));
                component.SetCurrentValue(ComboBox.SelectedItemProperty, model.ComponentChoices.Single(c => c.Id == "core")); Layout(view);
                check(model.SelectedEntry is { Scope: "Machine", ComponentId: "core" }, "Actual environment scope and component controls use stable IDs");
                document.Components[0].Name = "Переименованный"; model.Refresh(); Layout(view);
                check(model.SelectedEntry!.ComponentId == "core" && model.SelectedComponent?.Label == "Переименованный" &&
                      component.SelectedItem is EnvironmentComponentChoice { Id: "core", Label: "Переименованный" },
                    "Environment choices refresh without clearing the actual component selector");
                var append = (CheckBox)view.FindName("EnvironmentAppend"); append.SetCurrentValue(CheckBox.IsCheckedProperty, true); Layout(view);
                check(model.SelectedEntry is { Name: "PATH", AppendToPath: true } && !name.IsEnabled, "Actual environment PATH checkbox selects PATH and protects its name");
                document.Components.Add(new() { Id = "extra", Name = "Дополнительный" }); model.Refresh(); Layout(view);
                check(component.SelectedItem is EnvironmentComponentChoice { Id: "core" } && model.SelectedEntry!.ComponentId == "core",
                    "Adding another component preserves the visible environment binding");
                var grid = (DataGrid)view.FindName("EnvironmentEntries");
                check(grid.Items.Count == 1 && grid.IsReadOnly && grid.ActualHeight >= 85, "Environment grid stays usable at compact window size");
                check(errors.Messages.Count == 0, "Environment XAML has no binding errors");
                view.Background = Brushes.White; Layout(view, 900, 700);
                var bitmap = new RenderTargetBitmap(900, 700, 96, 96, PixelFormats.Pbgra32); bitmap.Render(view);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var output = File.Create(Path.Combine(AppContext.BaseDirectory, "environment-editor-preview.png"))) encoder.Save(output);
                finished.SetResult();
            }
            catch (Exception ex) { finished.SetException(ex); }
            finally { PresentationTraceSources.DataBindingSource.Listeners.Remove(errors); Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); await finished.Task;
    }
    private static void Layout(EnvironmentView view, double width = 522, double height = 330)
    {
        view.Measure(new Size(width, height)); view.Arrange(new Rect(0, 0, width, height)); view.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
    }
    private sealed class BindingErrors : TraceListener
    {
        public List<string> Messages { get; } = [];
        public override void Write(string? message) { if (!string.IsNullOrEmpty(message)) Messages.Add(message); }
        public override void WriteLine(string? message) => Write(message);
    }
}
