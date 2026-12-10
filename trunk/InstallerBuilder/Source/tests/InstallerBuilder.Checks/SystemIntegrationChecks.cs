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

internal static class SystemIntegrationChecks
{
    public static async Task RunAsync(string folder, Action<bool, string> check)
    {
        var permitted = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        var root = Path.GetFullPath(Path.Combine(folder, "system-editors"));
        if (!root.StartsWith(permitted, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Test path escaped its owned folder.");
        var source = Path.Combine(root, "source");
        Directory.CreateDirectory(Path.Combine(source, "Program"));
        Directory.CreateDirectory(Path.Combine(source, "Extra"));
        foreach (var file in new[] { "Program/app.exe", "Program/control.DLL", "Program/legacy.ocx", "Extra/tool.exe", "unassigned.dll", "Program/readme.txt" })
            File.WriteAllText(Path.Combine(source, file.Replace('/', Path.DirectorySeparatorChar)), "inert test fixture; never executed");
        var document = new ProjectDocument { SourceDirectory = source };
        document.Components.Add(new() { Id = "core", Name = "Программа", Required = true, RelativePaths = ["Program"] });
        document.Components.Add(new() { Id = "extra", Name = "Дополнительно", RelativePaths = ["Extra"] });
        try
        {
            CheckValidation(document, root, check);
            await CheckEditorAsync(document, root, check);
            CheckPackage(document, root, check);
            await CheckViewAsync(document, check);
        }
        finally
        {
            if (root.StartsWith(permitted, StringComparison.OrdinalIgnoreCase) && Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void CheckValidation(ProjectDocument document, string root, Action<bool, string> check)
    {
        var files = new ProjectFileService();
        var project = files.CreateSnapshot(document);
        project.RegisteredLibraries.Add("Program/control.DLL"); project.RegisteredLibraries.Add("Program/legacy.ocx");
        var association = new FileAssociationSettings { Extension = ".demo", ExecutableRelativePath = "Program/app.exe", ComponentId = "CORE" };
        project.FileAssociations.Add(association);
        check(SystemIntegrationValidation.Validate(project).Count == 0, "Integration accepts assigned DLL/OCX and EXE with stable case insensitive IDs");
        foreach (var path in new[] { "", "..\\escape.dll", @"C:\outside.dll", "Program/readme.txt", "unassigned.dll", "Program/missing.dll", "Program", "Program/CON.dll", "Program/control.DLL:stream" })
        {
            project.RegisteredLibraries[0] = path;
            check(SystemIntegrationValidation.Validate(project).Any(i => i.Code == "LIBRARY_FILE"), "Registration rejects missing, unassigned, malformed or unsupported library: " + path);
        }
        project.RegisteredLibraries[0] = Path.Combine(project.SourceDirectory, "Program", "control.DLL");
        check(!SystemIntegrationValidation.Validate(project).Any(i => i.Code.StartsWith("LIBRARY_")), "Registration retains support for legacy absolute paths inside the source");
        project.RegisteredLibraries.Add("Program/CONTROL.dll");
        check(SystemIntegrationValidation.Validate(project).Any(i => i.Code == "LIBRARY_DUPLICATE"), "Registration rejects canonical duplicates across absolute and relative paths");
        project.RegisteredLibraries.RemoveAt(2); project.RegisteredLibraries[0] = "Program/control.DLL";
        foreach (var extension in new[] { "", ".", "demo", ".a.b", ".a b", ".a\\b", ".a/b", ".a\0b", ".a;cmd", ".a\nb" })
        {
            association.Extension = extension;
            check(SystemIntegrationValidation.Validate(project).Any(i => i.Code == "ASSOCIATION_EXTENSION"), "Association rejects malformed extension");
        }
        association.Extension = ".данные";
        check(SystemIntegrationValidation.Validate(project).Count == 0, "Association accepts a Unicode extension and explicit empty description");
        association.Extension = ".demo";
        project.FileAssociations.Add(new() { Extension = ".DEMO", ExecutableRelativePath = "Extra/tool.exe", ComponentId = "extra" });
        check(SystemIntegrationValidation.Validate(project).Any(i => i.Code == "ASSOCIATION_DUPLICATE"), "Association rejects duplicate extensions even in different components");
        association.Extension = ".a-b"; project.FileAssociations[1].Extension = ".a_b";
        check(SystemIntegrationValidation.Validate(project).Any(i => i.Code == "ASSOCIATION_CONFLICT"), "Association rejects extensions that would overwrite the same engine ProgID");
        project.FileAssociations.RemoveAt(1); association.Extension = ".demo";
        foreach (var path in new[] { "", "../outside.exe", "Program/readme.txt", "Extra/missing.exe", Path.Combine(project.SourceDirectory, "Program", "app.exe"), "Program/../Program/app.exe" })
        {
            association.ExecutableRelativePath = path;
            check(SystemIntegrationValidation.Validate(project).Any(i => i.Code == "ASSOCIATION_FILE"), "Association requires an assigned EXE at a package relative path");
        }
        association.ExecutableRelativePath = "Program/app.exe"; association.ComponentId = "missing";
        check(SystemIntegrationValidation.Validate(project).Any(i => i.Code == "ACTION_COMPONENT"), "Association diagnoses a dangling loaded component reference");
        association.ComponentId = "core"; association.ExecutableRelativePath = "Extra/tool.exe";
        check(SystemIntegrationValidation.Validate(project).Any(i => i.Code == "ASSOCIATION_COMPONENT"), "Association rejects binding to a component that does not guarantee its optional EXE");
        association.ComponentId = "extra";
        check(SystemIntegrationValidation.Validate(project).Count == 0, "Association accepts its optional EXE component");
        association.ComponentId = null;
        check(SystemIntegrationValidation.Validate(project).Count == 0, "Association supports a global action guarded by EXE presence");
        association.ExecutableRelativePath = "Program/app.exe"; association.ComponentId = "extra";
        check(SystemIntegrationValidation.Validate(project).Count == 0, "Association may be conditional on another component when its EXE is required");
        association.Description = "bad\0description";
        check(SystemIntegrationValidation.Validate(project).Any(i => i.Code == "ASSOCIATION_DESCRIPTION"), "Association rejects NUL instead of silently truncating the description");
        association.Description = null!; association.Extension = null!; association.ExecutableRelativePath = null!;
        check(SystemIntegrationValidation.Validate(project).Select(i => i.Code).ToHashSet().IsSupersetOf(new[] { "ASSOCIATION_DESCRIPTION", "ASSOCIATION_EXTENSION", "ASSOCIATION_FILE" }),
            "Integration diagnoses nullable loaded fields without a crash");
        project.Components.Add(new() { Id = "other", Name = "Другое", RelativePaths = ["Program/control.DLL"] });
        check(SystemIntegrationValidation.Validate(project).Any(i => i.Code == "LIBRARY_FILE"), "Registration refuses a library assigned to ambiguous components");
        var cancelled = false;
        try { SystemIntegrationValidation.Validate(new(), new CancellationToken(true)); } catch (OperationCanceledException) { cancelled = true; }
        check(cancelled, "Integration validation honors cancellation even with no actions");
        check(new ProjectValidationService().Validate(project).Issues.Any(i => i.Code == "ASSOCIATION_FILE" && i.Section == "Интеграция"),
            "Project preflight uses the same integration validation as the editor");

        var link = Path.Combine(project.SourceDirectory, "Linked");
        var external = Path.Combine(root, "outside"); Directory.CreateDirectory(external);
        File.WriteAllText(Path.Combine(external, "linked.dll"), "leave unchanged");
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{external}\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
        process!.WaitForExit();
        if (process.ExitCode != 0) throw new Exception("Cannot create owned junction fixture.");
        try
        {
            var linked = files.CreateSnapshot(document);
            linked.RegisteredLibraries.Add("Linked/linked.dll"); linked.Components.Add(new() { Id = "link", Name = "Link", RelativePaths = ["Linked"] });
            check(SystemIntegrationValidation.Validate(linked).Any(i => i.Code == "LIBRARY_FILE") && File.ReadAllText(Path.Combine(external, "linked.dll")) == "leave unchanged",
                "Registration rejects a junction file without loading or modifying the external library");
        }
        finally { Directory.Delete(link); }
    }

    private static async Task CheckEditorAsync(ProjectDocument template, string root, Action<bool, string> check)
    {
        var files = new ProjectFileService(); var document = files.CreateSnapshot(template);
        var dialogs = new FakeDialogs { Save = Path.Combine(root, "session.json"), Choice = UnsavedChoice.Discard };
        var vm = new MainViewModel(dialogs);
        check(vm.Sections.Single(s => s.IsIntegration).IsPlaceholder == false && vm.Integration.Libraries.Count == 0 && !vm.Integration.RemoveLibraryCommand.CanExecute(null),
            "Integration navigation exposes empty editors without phantom actions");
        files.Save(dialogs.Save, document); dialogs.Open = dialogs.Save; vm.OpenCommand.Execute(null);
        var editor = vm.Integration;
        editor.AddLibraryCommand.Execute(null); var library = editor.SelectedLibrary!;
        library.Path = "Program/control.DLL";
        check(vm.IsDirty && vm.Document.RegisteredLibraries.SequenceEqual(new[] { "Program/control.DLL" }) && editor.LibraryValidationMessage == "" && library.ComponentLabel == "Программа",
            "Library editing updates JSON model, dirty state and the owning component label");
        editor.AddLibraryCommand.Execute(null); editor.SelectedLibrary!.Path = "Program/legacy.ocx";
        editor.RemoveLibraryCommand.Execute(null);
        check(editor.SelectedLibrary == library && vm.Document.RegisteredLibraries.Count == 1, "Library removal preserves another entry and selection");
        var before = files.Serialize(vm.Document); dialogs.LibraryFile = Path.Combine(root, "outside", "linked.dll");
        editor.BrowseLibraryCommand.Execute(null);
        check(dialogs.Errors == 1 && files.Serialize(vm.Document) == before, "Rejected library browse leaves the current session unchanged");
        dialogs.LibraryFile = null; editor.BrowseLibraryCommand.Execute(null);
        check(files.Serialize(vm.Document) == before, "Cancelled library browse preserves the selected path");
        dialogs.LibraryFile = Path.Combine(document.SourceDirectory, "Program", "legacy.ocx"); editor.BrowseLibraryCommand.Execute(null);
        check(library.Path == "Program/legacy.ocx", "Library browse saves a relative path to an assigned source file");
        editor.AddAssociationCommand.Execute(null); var association = editor.SelectedAssociation!;
        dialogs.AssociationExecutable = Path.Combine(document.SourceDirectory, "Extra", "tool.exe"); editor.BrowseExecutableCommand.Execute(null);
        association.Extension = ".demo"; association.Description = "Документ проекта";
        editor.SelectedComponent = editor.ComponentChoices.Single(c => c.Id == "extra");
        check(association.ExecutableRelativePath == "Extra/tool.exe" && association.ComponentId == "extra" && editor.AssociationValidationMessage == "",
            "Association editor configures EXE, description and stable component binding");
        editor.AddAssociationCommand.Execute(null); var secondName = editor.SelectedAssociation!.Extension;
        editor.AddAssociationCommand.Execute(null);
        check(editor.SelectedAssociation!.Extension != secondName, "New associations get distinct default extensions");
        editor.RemoveAssociationCommand.Execute(null); editor.RemoveAssociationCommand.Execute(null);
        check(editor.SelectedAssociation == association, "Removing another association preserves the original action");
        before = files.Serialize(vm.Document); dialogs.AssociationExecutable = Path.Combine(document.SourceDirectory, "Program", "control.DLL");
        editor.BrowseExecutableCommand.Execute(null);
        check(files.Serialize(vm.Document) == before && dialogs.Errors == 2, "Association browse rejects a non EXE without mutating the model");
        vm.SaveProject(); check(!vm.IsDirty, "Integration settings save as part of the existing JSON session");
        association.Description = "Изменено"; check(vm.IsDirty, "Association changes invalidate a saved project");
        association.Description = "Документ проекта"; check(!vm.IsDirty, "Reverting association edits restores clean state");
        var extra = vm.Components.Components.Single(c => c.Id == "extra"); extra.Name = "Переименованный";
        check(editor.SelectedComponent?.Label == "Переименованный" && association.ComponentId == "extra", "Association binding survives component rename");
        vm.Components.SelectedComponent = extra; vm.Components.RemoveComponentCommand.Execute(null);
        check(vm.Document.Components.Count == 2, "Association binding protects its component from deletion");
        await vm.Build.ValidateAsync(); check(vm.Build.IsValidationCurrent, "Valid integration project participates in the normal build preflight");
        association.Description = "Новое"; check(!vm.Build.IsValidationCurrent, "Association editing invalidates previous build validation");
        vm.SaveProject(); var snapshot = files.Serialize(vm.Document);
        vm.NewCommand.Execute(null);
        check(vm.Integration.Libraries.Count == 0 && vm.Integration.Associations.Count == 0, "New project resets both integration editors");
        vm.OpenCommand.Execute(null);
        check(files.Serialize(vm.Document) == snapshot && !vm.IsDirty && vm.Document.SchemaVersion == 1 && vm.Integration.Libraries.Count == 1 && vm.Integration.Associations.Count == 1,
            "DLL/OCX and associations round trip through JSON v1 without losing bindings");

        var canEdit = true;
        editor = new SystemIntegrationViewModel(vm.Document, dialogs, () => { }, () => canEdit);
        canEdit = false; before = files.Serialize(vm.Document);
        editor.AddLibraryCommand.Execute(null); editor.RemoveLibraryCommand.Execute(null); editor.BrowseLibraryCommand.Execute(null);
        editor.AddAssociationCommand.Execute(null); editor.RemoveAssociationCommand.Execute(null); editor.BrowseExecutableCommand.Execute(null);
        editor.SelectedLibrary!.Path = "bad"; editor.SelectedAssociation!.Extension = ".changed";
        editor.SelectedComponent = editor.ComponentChoices.Single(c => c.Id is null);
        check(files.Serialize(vm.Document) == before, "Busy integration editor rejects commands and direct field mutations");
        canEdit = true; editor.RefreshAvailability();
        editor.SelectedComponent = editor.ComponentChoices.Single(c => c.Id is null);
        check(editor.SelectedAssociation!.ComponentId is null, "Association binding can explicitly be cleared");

        var unknown = files.CreateSnapshot(template);
        unknown.RegisteredLibraries.Add("missing.dll"); unknown.FileAssociations.Add(new() { Extension = "bad", ComponentId = "future", ExecutableRelativePath = null!, Description = null! });
        before = files.Serialize(unknown);
        editor = new SystemIntegrationViewModel(unknown, dialogs, () => { });
        check(files.Serialize(unknown) == before && editor.SelectedComponent?.Id == "future" && editor.AssociationValidationMessage.Length > 0,
            "Loading invalid integration settings diagnoses them without silently fixing JSON");
    }

    private static void CheckPackage(ProjectDocument template, string root, Action<bool, string> check)
    {
        var document = new ProjectFileService().CreateSnapshot(template);
        document.RegisteredLibraries.Add(Path.Combine(document.SourceDirectory, "Program", "control.DLL"));
        document.FileAssociations.Add(new() { Extension = ".demo", Description = "Документ", ExecutableRelativePath = "Extra/tool.exe", ComponentId = "extra" });
        var plan = SetupPackagePlanner.Create(document);
        check(plan.Manifest.Libraries.SequenceEqual(new[] { "Program/control.DLL" }) && plan.Manifest.Associations[0] is { Extension: ".demo", Description: "Документ", ComponentId: "extra" },
            "Package planner forwards normalized libraries and complete association settings");
        var zip = Path.Combine(root, "package.zip"); SetupPackageWriter.Write(zip, plan.Manifest, plan.Payload, plan.Branding);
        var exe = Path.Combine(root, "package.exe"); File.WriteAllBytes(exe, [0x4d, 0x5a, 0, 0]); SetupPackageWriter.AppendToExecutable(exe, zip);
        using (var package = SetupPackage.Open(exe))
            check(package.Manifest.Libraries.Count == 1 && package.Manifest.Associations.Single().ExecutableRelativePath == "Extra/tool.exe" &&
                  package.Manifest.Files.Single(f => f.Path == "Extra/tool.exe").ComponentId == "extra",
                "Real package preserves integration actions and the component owning their files");
        File.Delete(Path.Combine(document.SourceDirectory, "Program", "control.DLL"));
        var rejected = false;
        try { SetupPackagePlanner.Create(document); } catch (InvalidDataException) { rejected = true; }
        check(rejected, "Package planner rechecks removed library files before creating the installer");
        File.WriteAllText(Path.Combine(document.SourceDirectory, "Program", "control.DLL"), "inert fixture restored");
    }

    private static async Task CheckViewAsync(ProjectDocument template, Action<bool, string> check)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var errors = new BindingErrors(); PresentationTraceSources.DataBindingSource.Listeners.Add(errors);
            Exception? failure = null;
            try
            {
                var document = new ProjectFileService().CreateSnapshot(template);
                var serializer = new ProjectFileService();
                document.RegisteredLibraries.Add("missing.dll");
                document.FileAssociations.Add(new() { Extension = "bad", Description = null!, ExecutableRelativePath = null!, ComponentId = "future" });
                var original = serializer.Serialize(document);
                var model = new SystemIntegrationViewModel(document, new FakeDialogs(), () => { });
                var view = new SystemIntegrationView { DataContext = model, Background = Brushes.White };
                Layout(view);
                ((TabControl)view.FindName("IntegrationTabs")).SelectedIndex = 1; Layout(view);
                check(serializer.Serialize(document) == original && ((ComboBox)view.FindName("AssociationComponent")).SelectedItem is IntegrationComponentChoice { Id: "future" },
                    "Actual integration XAML preserves invalid loaded fields and the visible unknown component binding");
                document = serializer.CreateSnapshot(template);
                model = new SystemIntegrationViewModel(document, new FakeDialogs(), () => { }); view.DataContext = model;
                ((TabControl)view.FindName("IntegrationTabs")).SelectedIndex = 0; Layout(view);
                var add = (Button)view.FindName("AddLibrary");
                check(add.Command == model.AddLibraryCommand && add.IsEnabled, "Actual integration XAML binds the add library command");
                add.Command.Execute(null); Layout(view);
                var libraryPath = (TextBox)view.FindName("LibraryPath"); libraryPath.SetCurrentValue(TextBox.TextProperty, "Program/control.DLL"); Layout(view);
                check(document.RegisteredLibraries.SequenceEqual(new[] { "Program/control.DLL" }), "Actual library path textbox edits the shared project");
                var libraryGrid = (DataGrid)view.FindName("IntegrationLibraries");
                check(libraryGrid.IsReadOnly && libraryGrid.Items.Count == 1 && libraryGrid.ActualHeight >= 85 && libraryGrid.Columns[0].ActualWidth >= 180,
                    "Integration library list remains usable at compact size");
                SavePreview(view, "integration-libraries-preview.png");
                ((TabControl)view.FindName("IntegrationTabs")).SelectedIndex = 1; Layout(view);
                var addAssociation = (Button)view.FindName("AddAssociation"); addAssociation.Command.Execute(null); Layout(view);
                ((TextBox)view.FindName("AssociationExtension")).SetCurrentValue(TextBox.TextProperty, ".demo");
                ((TextBox)view.FindName("AssociationDescription")).SetCurrentValue(TextBox.TextProperty, "Документ");
                ((TextBox)view.FindName("AssociationExecutable")).SetCurrentValue(TextBox.TextProperty, "Extra/tool.exe");
                var combo = (ComboBox)view.FindName("AssociationComponent");
                combo.SetCurrentValue(ComboBox.SelectedItemProperty, model.ComponentChoices.Single(c => c.Id == "extra")); Layout(view);
                check(document.FileAssociations.Single() is { Extension: ".demo", Description: "Документ", ExecutableRelativePath: "Extra/tool.exe", ComponentId: "extra" },
                    "Actual association fields and component selector edit the shared JSON model");
                document.Components[1].Name = "Переименованный"; model.Refresh(); Layout(view);
                document.Components.Add(new() { Id = "another", Name = "Ещё один" }); model.Refresh(); Layout(view);
                check(combo.SelectedItem is IntegrationComponentChoice { Id: "extra", Label: "Переименованный" } && document.FileAssociations[0].ComponentId == "extra",
                    "Actual association ComboBox preserves its visible selection after rename and add");
                SavePreview(view, "integration-associations-preview.png");
                check(errors.Messages.Count == 0, "Both integration tabs have no XAML binding errors");
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                PresentationTraceSources.DataBindingSource.Listeners.Remove(errors);
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
            // Signal only after the STA cleanup, avoiding the existing stub view race.
            if (failure is null) finished.SetResult(); else finished.SetException(failure);
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
    private static void Layout(SystemIntegrationView view, double width = 522, double height = 330)
    {
        view.Measure(new Size(width, height)); view.Arrange(new Rect(0, 0, width, height)); view.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }
    private static void SavePreview(SystemIntegrationView view, string name)
    {
        Layout(view, 900, 700);
        var bitmap = new RenderTargetBitmap(900, 700, 96, 96, PixelFormats.Pbgra32); bitmap.Render(view);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var output = File.Create(Path.Combine(AppContext.BaseDirectory, name))) encoder.Save(output);
        Layout(view);
    }
    private sealed class BindingErrors : TraceListener
    {
        public List<string> Messages { get; } = [];
        public override void Write(string? message) { if (!string.IsNullOrEmpty(message)) Messages.Add(message); }
        public override void WriteLine(string? message) => Write(message);
    }
}
