using System.IO;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;
using InstallerBuilder.App.ViewModels;

internal static class DemoProjectChecks
{
    public static void Run(string testRoot, Action<bool, string> check)
    {
        var source = Path.Combine(testRoot, "demo-fixture");
        foreach (var directory in new[] { "Program", "Docs", "Saves" }) Directory.CreateDirectory(Path.Combine(source, directory));
        File.WriteAllText(Path.Combine(source, "Program", "start.cmd"), "echo demo");
        File.WriteAllText(Path.Combine(source, "Docs", "readme.txt"), "Demo docs");
        File.WriteAllText(Path.Combine(source, "Saves", "default.json"), "{}");
        try
        {
            var factory = new DemoProjectService();
            var demo = factory.Create(source);
            check(demo.Components.Count == 3 && demo.Components[0].Required && !demo.Components[1].Required && !demo.Components[2].SelectedByDefault,
                "Demo project defines required core and two independent optional components");
            check(demo.SourceDirectory == source && demo.Installation.MainFile == @"Program\start.cmd" && demo.Appearance.LicenseText.Length > 0 &&
                demo.Appearance.AccentColor == "#7C3AED", "Demo project resolves current payload location and includes appearance and license");
            var validation = new ProjectValidationService().Validate(demo);
            check(validation.ErrorCount == 0 && validation.WarningCount == 0, "Prepared demo project passes preflight without errors or warnings");
            var inventory = new PackageInventoryService().Scan(demo);
            check(inventory.Files.Count == 3 && inventory.UnassignedCount == 0, "Demo project assigns every supplied sample file");
            demo.Components.Clear();
            check(factory.Create(source).Components.Count == 3, "Each demo project uses independent mutable settings");
            var dialogs = new FakeDialogs { Choice = UnsavedChoice.Cancel };
            var files = new ProjectFileService();
            var vm = new MainViewModel(dialogs, demoFactory: () => factory.Create(source));
            vm.OpenDemoCommand.Execute(null);
            check(vm.Project.Name == "InstallerBuilder Demo" && vm.IsDirty && vm.CurrentPath is null && vm.SelectedSection.IsComponents,
                "Opening demo creates an unsaved session and navigates to components");
            check(!vm.HasRecentProjects, "Unsaved demo does not add a nonexistent project to recent history");
            vm.Project.Name = "Моя работа";
            vm.OpenDemoCommand.Execute(null);
            check(vm.Project.Name == "Моя работа" && vm.IsDirty, "Cancelled demo replacement preserves unsaved work");
            dialogs.Choice = UnsavedChoice.Save;
            dialogs.Save = Path.Combine(testRoot, "before-demo.installer.json");
            vm.OpenDemoCommand.Execute(null);
            check(files.Load(dialogs.Save).Metadata.Name == "Моя работа" && vm.Project.Name == "InstallerBuilder Demo" && vm.IsDirty,
                "Demo replacement saves prior session when requested");
            dialogs.Save = Path.Combine(testRoot, "saved-demo.installer.json");
            check(vm.SaveProject() && !vm.IsDirty && files.Load(dialogs.Save).Components.Count == 3,
                "Demo can be saved as a normal version-one JSON project");
            var failing = new MainViewModel(dialogs, demoFactory: () => factory.Create(Path.Combine(source, "missing")));
            failing.Project.Name = "Не потерять";
            var errors = dialogs.Errors;
            failing.OpenDemoCommand.Execute(null);
            check(dialogs.Errors == errors + 1 && failing.Project.Name == "Не потерять" && failing.IsDirty,
                "Missing bundled demo assets show an error without replacing current work");
        }
        finally
        {
            if (Directory.Exists(source)) Directory.Delete(source, recursive: true);
        }
    }
}
