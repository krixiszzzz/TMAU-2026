using System.IO;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;
using InstallerBuilder.App.ViewModels;

internal static class RecentProjectsChecks
{
    public static async Task RunAsync(string testRoot, Action<bool, string> check)
    {
        var folder = Path.Combine(testRoot, "recent-project-checks");
        Directory.CreateDirectory(folder);
        var historyPath = Path.Combine(folder, "state", "recent.json");
        var store = new RecentProjectsService(historyPath);
        var files = new ProjectFileService();
        var first = Path.Combine(folder, "проект_один.installer.json");
        var second = Path.Combine(folder, "second.installer.json");
        files.Save(first, new ProjectDocument { Metadata = new() { Name = "Первый проект" } });
        files.Save(second, new ProjectDocument { Metadata = new() { Name = "Второй проект" } });
        try
        {
            check(store.Load().Count == 0 && !Directory.Exists(Path.GetDirectoryName(historyPath)),
                "Missing recent history leaves a new session empty without creating state files");
            store.Save([first, first.ToUpperInvariant(), @"relative\project.json", second]);
            check(store.Load().SequenceEqual([first, second]), "Recent history normalizes duplicates and ignores relative paths");
            var many = Enumerable.Range(0, 15).Select(i => Path.Combine(folder, $"project-{i}.json")).ToArray();
            store.Save(many);
            check(store.Load().Count == 10 && store.Load()[9] == many[9], "Recent history retains at most ten paths in order");
            store.Save([first, second]);
            var originalHistory = File.ReadAllText(historyPath);
            using (var locked = new FileStream(historyPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var failed = false;
                try { store.Save([second]); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
                check(failed, "Locked recent history reports a write failure");
            }
            check(File.ReadAllText(historyPath) == originalHistory && Directory.GetFiles(Path.GetDirectoryName(historyPath)!, "*.tmp").Length == 0,
                "Failed recent history write preserves previous contents and cleans temporary files");
            File.WriteAllText(historyPath, "{");
            var malformed = new MainViewModel(new FakeDialogs(), recentStore: store);
            check(!malformed.HasRecentProjects && malformed.HistoryNotice.Length > 0 && !malformed.IsDirty,
                "Corrupt history does not prevent starting a clean project");
            store.Save([first, second]);
            var dialogs = new FakeDialogs();
            var vm = new MainViewModel(dialogs, recentStore: store);
            check(vm.RecentProjects.Count == 2 && !vm.IsDirty && vm.CurrentPath is null && vm.Project.Name == "Новый проект",
                "Startup loads recent menu without automatically opening a project");
            check(vm.RecentProjects[0].Label.Contains("__") && vm.RecentProjects[0].Path == first,
                "Recent menu escapes underscore mnemonics and preserves full path for tooltip");
            vm.RecentProjects[1].OpenCommand.Execute(null);
            check(vm.Project.Name == "Второй проект" && vm.CurrentPath == second && !vm.IsDirty && vm.RecentProjects[0].Path == second,
                "Recent menu opens the selected project and moves it to the front");
            check(store.Load().SequenceEqual([second, first]), "Successful recent open persists newest-first history");
            vm.Project.Name = "Несохранённая работа";
            dialogs.Choice = UnsavedChoice.Cancel;
            vm.RecentProjects[1].OpenCommand.Execute(null);
            check(vm.Project.Name == "Несохранённая работа" && vm.IsDirty && vm.RecentProjects[0].Path == second,
                "Cancelled recent open preserves unsaved work and history order");
            dialogs.Choice = UnsavedChoice.Save;
            vm.RecentProjects[1].OpenCommand.Execute(null);
            check(vm.Project.Name == "Первый проект" && files.Load(second).Metadata.Name == "Несохранённая работа" && vm.RecentProjects[0].Path == first,
                "Recent open honors save-before-switch and restores target project");
            var beforeFailedSave = store.Load().ToArray();
            dialogs.Save = null;
            vm.SaveAsCommand.Execute(null);
            dialogs.Save = Path.Combine(folder, "missing", "failed.installer.json");
            vm.SaveAsCommand.Execute(null);
            check(store.Load().SequenceEqual(beforeFailedSave) && vm.CurrentPath == first,
                "Cancelled and failed Save As do not add recent paths");
            var savedAs = Path.Combine(folder, "copy.installer.json");
            dialogs.Save = savedAs;
            check(vm.SaveProject(true) && vm.RecentProjects[0].Path == savedAs && !vm.IsDirty,
                "Successful Save As adds destination to recent history without dirtying session");
            vm.SaveProject();
            check(vm.RecentProjects.Count(item => item.Path == savedAs) == 1, "Repeated save keeps only one recent entry");
            var restarted = new MainViewModel(dialogs, recentStore: new RecentProjectsService(historyPath));
            check(restarted.RecentProjects[0].Path == savedAs, "A new application session restores recent projects from disk");
            vm.ClearRecentProjectsCommand.Execute(null);
            check(!vm.HasRecentProjects && store.Load().Count == 0 && File.Exists(first) && File.Exists(second) && File.Exists(savedAs) && !vm.IsDirty,
                "Clearing recent history preserves projects and clean session state");
            var missing = Path.Combine(folder, "unplugged.installer.json");
            store.Save([missing]);
            var unavailable = new MainViewModel(dialogs, recentStore: store);
            unavailable.Project.Name = "Сохранить эту работу";
            var errors = dialogs.Errors;
            unavailable.RecentProjects[0].OpenCommand.Execute(null);
            check(dialogs.Errors == errors + 1 && unavailable.IsDirty && unavailable.Project.Name == "Сохранить эту работу" && unavailable.HasRecentProjects,
                "Unavailable recent path shows error and preserves work and history entry");
            var brokenStore = new UnwritableHistory();
            var nonblocking = new MainViewModel(dialogs, recentStore: brokenStore);
            dialogs.Save = Path.Combine(folder, "history-unavailable.installer.json");
            check(nonblocking.SaveProject() && !nonblocking.IsDirty && File.Exists(dialogs.Save) && nonblocking.HistoryNotice.Length > 0,
                "History storage failure does not turn successful project save into failure");
            nonblocking.ClearRecentProjectsCommand.Execute(null);
            check(nonblocking.HasRecentProjects && nonblocking.HistoryNotice.Length > 0,
                "Failed history clearing preserves the visible list");

            store.Save([first]);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var waitingEngine = new TestBuildEngine(async (request, _, token) =>
            {
                entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); return new(request.OutputFile);
            });
            var busy = new MainViewModel(dialogs, engine: waitingEngine, recentStore: store);
            busy.Document.SourceDirectory = folder;
            busy.Document.Components.Add(new() { Id = "all", Name = "Пакет", Required = true, RelativePaths = [Path.GetFileName(first)] });
            dialogs.InstallerOutput = Path.Combine(testRoot, "recent-test-output.exe");
            var running = busy.Build.BuildAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            check(!busy.RecentProjects[0].OpenCommand.CanExecute(null) && !busy.ClearRecentProjectsCommand.CanExecute(null) && !busy.OpenDemoCommand.CanExecute(null),
                "Build operation disables recent open and history clearing");
            busy.Build.Cancel(); await running;
            check(busy.RecentProjects[0].OpenCommand.CanExecute(null), "Recent menu becomes available after operation cancellation");
        }
        finally
        {
            // Только известный подкаталог уникального каталога проверок.
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class UnwritableHistory : IRecentProjectsStore
    {
        public IReadOnlyList<string> Load() => [];
        public void Save(IReadOnlyList<string> paths) => throw new IOException("History is read-only");
    }
}
