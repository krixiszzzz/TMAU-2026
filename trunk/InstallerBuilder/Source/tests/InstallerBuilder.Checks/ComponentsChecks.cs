using System.IO;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;
using InstallerBuilder.App.ViewModels;

internal static class ComponentsChecks
{
    public static async Task RunAsync(string testRoot, Action<bool, string> check)
    {
        var source = Path.Combine(testRoot, "component-source");
        var docs = Path.Combine(source, "Docs");
        Directory.CreateDirectory(docs);
        File.WriteAllText(Path.Combine(source, "app.cmd"), "echo test");
        File.WriteAllText(Path.Combine(source, "unknown.custom"), "any extension");
        File.WriteAllText(Path.Combine(docs, "readme.txt"), "documentation");
        try
        {
            var reader = new SourceTreeService();
            var listing = reader.ReadDirectory(source, ".");
            check(listing.Error == "" && listing.Entries.Count == 3 && listing.Entries[0].IsDirectory &&
                listing.Entries.Any(e => e.Name == "unknown.custom"), "Source tree accepts all file extensions and sorts folders first");
            check(reader.ReadDirectory(source, "Docs").Entries.Single().RelativePath == @"Docs\readme.txt",
                "Nested tree entries use source-relative paths");
            check(reader.ReadDirectory(source, "..").Error.Length > 0 && reader.ReadDirectory(source, "missing").Error.Length > 0,
                "Source tree reports invalid and missing folders without throwing");
            check(!ComponentPaths.Overlaps(docs, Path.Combine(source, "Docs-old")) &&
                ComponentPaths.Overlaps(docs, Path.Combine(docs, "readme.txt")), "Component overlap respects directory boundaries");

            var dialogs = new FakeDialogs();
            var files = new ProjectFileService();
            var vm = new MainViewModel(dialogs);
            vm.Components.BrowseSourceCommand.Execute(null);
            check(vm.Document.SourceDirectory == "" && !vm.IsDirty, "Cancelled component folder selection preserves session");
            vm.Components.SourceDirectory = source;
            check(vm.Installation.SourceDirectory == source && vm.IsDirty, "Component source updates installation form and dirty state");
            await vm.Components.RefreshTreeAsync();
            var root = vm.Components.Roots.Single();
            check(root.Children.Count == 3 && root.IsExpanded, "Component source root loads one directory level");
            var docsNode = root.Children.Single(n => n.Entry.RelativePath == "Docs");
            await docsNode.LoadAsync();
            check(docsNode.Children.Single().Entry.RelativePath == @"Docs\readme.txt", "Expanding a folder loads its nested entries");
            vm.Components.AddComponentCommand.Execute(null);
            var core = vm.Components.SelectedComponent!;
            core.Name = "Основная программа";
            core.SelectedByDefault = false;
            core.Required = true;
            core.SelectedByDefault = false;
            check(core.Required && core.SelectedByDefault && core.Settings.SelectedByDefault && !core.CanChooseDefault,
                "Required component remains selected by default");
            vm.Components.SelectedNode = root.Children.Single(n => n.Entry.RelativePath == "app.cmd");
            vm.Components.AssignCommand.Execute(null);
            check(core.Paths.SequenceEqual(["app.cmd"]) && core.Settings.RelativePaths.SequenceEqual(["app.cmd"]),
                "File assignment updates editor and JSON model");
            vm.Components.AssignCommand.Execute(null);
            check(core.Paths.Count == 1 && vm.Components.Message.Contains("Пересечение"), "Duplicate assignment is rejected");

            vm.Components.AddComponentCommand.Execute(null);
            var optional = vm.Components.SelectedComponent!;
            optional.Name = "Документация";
            optional.SelectedByDefault = false;
            vm.Components.SelectedNode = docsNode;
            vm.Components.AssignCommand.Execute(null);
            check(optional.Paths.SequenceEqual(["Docs"]) && !optional.Required && !optional.SelectedByDefault && optional.Id != core.Id,
                "Optional folder component has independent defaults and stable unique ID");
            vm.Components.SelectedComponent = core;
            vm.Components.SelectedNode = docsNode.Children.Single();
            vm.Components.AssignCommand.Execute(null);
            check(core.Paths.Count == 1 && vm.Components.Message.Contains("Документация"), "Nested path cannot leak into another component");
            vm.Components.SelectedNode = root;
            vm.Components.AssignCommand.Execute(null);
            check(core.Paths.Count == 1 && vm.Components.Message.Contains("Пересечение"), "Assigning root cannot swallow existing optional folders");

            var overlapping = files.CreateSnapshot(vm.Document);
            overlapping.Components[0].RelativePaths = ["."];
            check(new ProjectValidationService().Validate(overlapping).Issues.Any(i => i.Code == "COMPONENT_OVERLAP" && i.Severity == IssueSeverity.Error),
                "Imported overlapping folder assignments block preflight");
            overlapping = files.CreateSnapshot(vm.Document);
            overlapping.Components[1].RelativePaths = [@".\APP.CMD"];
            check(new ProjectValidationService().Validate(overlapping).Issues.Any(i => i.Code == "COMPONENT_OVERLAP"),
                "Preflight detects equivalent paths with case and dot segments");
            check(!new ProjectValidationService().Validate(vm.Document).HasErrors,
                "Separate required core and optional Docs pass preflight");

            var session = Path.Combine(testRoot, "components.installer.json");
            dialogs.Save = session;
            vm.SaveProject();
            var snapshot = files.Serialize(vm.Document);
            vm.Components.SelectedComponent = optional;
            await vm.Components.RefreshTreeAsync();
            check(!vm.IsDirty && files.Serialize(vm.Document) == snapshot, "Tree refresh and component selection do not modify saved project");
            vm.Components.SelectedPath = "Docs";
            vm.Components.RemovePathCommand.Execute(null);
            check(optional.Paths.Count == 0 && vm.IsDirty && File.Exists(Path.Combine(docs, "readme.txt")),
                "Removing assignment preserves source content and marks dirty");
            dialogs.Open = session; dialogs.Choice = UnsavedChoice.Discard;
            vm.OpenCommand.Execute(null);
            check(!vm.IsDirty && vm.Components.Components.Count == 2 && vm.Components.Components[1].Paths.SequenceEqual(["Docs"]) &&
                !vm.Components.Components[1].SelectedByDefault && vm.Components.Components[0].Id == core.Id,
                "Opening session restores component editor, defaults, paths and IDs");
            optional = vm.Components.Components[1];
            vm.Components.SelectedComponent = optional;
            vm.Document.Registry.Add(new() { Key = @"Software\Demo", ComponentId = optional.Id.ToUpperInvariant() });
            vm.Components.RemoveComponentCommand.Execute(null);
            check(vm.Components.Components.Count == 2 && vm.Components.Message.Contains("системными"),
                "Component deletion preserves referenced system actions");
            vm.Document.Registry.Clear();
            vm.Components.RemoveComponentCommand.Execute(null);
            check(vm.Components.Components.Count == 1 && Directory.Exists(docs), "Deleting component removes configuration only");
            vm.Components.RemoveComponentCommand.Execute(null);
            check(!vm.Components.HasSelectedComponent && !vm.Components.AssignCommand.CanExecute(null),
                "Deleting final component clears selection and disables assignment");
            vm.Components.AddComponentCommand.Execute(null);
            await vm.Components.RefreshTreeAsync();
            vm.Components.SelectedNode = vm.Components.Roots.Single().Children.Single(n => n.Entry.RelativePath == "unknown.custom");
            File.Delete(Path.Combine(source, "unknown.custom"));
            vm.Components.AssignCommand.Execute(null);
            check(vm.Components.SelectedComponent!.Paths.Count == 0 && vm.Components.Message.Contains("не доступны"),
                "File removed after scan cannot be assigned");

            var pending = vm.Components.RefreshTreeAsync();
            vm.Installation.SourceDirectory = docs;
            await pending;
            check(vm.Components.Roots.Count == 0 && vm.Components.SelectedNode is null && vm.Components.SourceDirectory == docs,
                "Source change discards stale tree results and selection");
            await vm.Components.EnsureTreeAsync();
            check(vm.Components.Roots.Single().Children.Single().Entry.RelativePath == "readme.txt",
                "Tree reload uses source changed from installation form");
            vm.NewCommand.Execute(null);
            check(vm.Components.Components.Count == 0 && vm.Components.Roots.Count == 0 && !vm.IsDirty,
                "New project resets component editor and source tree");
        }
        finally
        {
            // Удаляется только созданный этой проверкой подкаталог testRoot.
            if (Directory.Exists(source)) Directory.Delete(source, recursive: true);
        }
    }
}
