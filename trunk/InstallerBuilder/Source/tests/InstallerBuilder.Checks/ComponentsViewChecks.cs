using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;
using InstallerBuilder.App.ViewModels;
using InstallerBuilder.App.Views;

internal static class ComponentsViewChecks
{
    // Настоящий XAML проверяется на STA без показа окна и без ввода в пользовательские приложения.
    public static async Task RunAsync(Action<bool, string> check)
    {
        var model = new ComponentsViewModel(new ProjectDocument(), new FakeDialogs(), () => { });
        await model.Inventory.ScanAsync();
        var report = new PackageInventoryReport([
            new("Program/app.bin", 3, ["Программа"]), new("Docs/readme.txt", 2, ["Документы"]),
            new("extra.bin", 1, [])], []);
        var inventory = new PackageInventoryViewModel(() => new ProjectDocument(), new FixedScanner(report));
        await inventory.ScanAsync();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var errors = new BindingErrors();
            PresentationTraceSources.DataBindingSource.Listeners.Add(errors);
            try
            {
                var view = new ComponentsView { DataContext = model };
                Layout(view, 744, 430);
                var tabs = Descendants(view).OfType<TabControl>().Single();
                check(tabs.Items.Count == 2 && tabs.SelectedIndex == 0, "Actual components XAML opens editor tab with inventory tab available");
                tabs.SelectedIndex = 1;
                Layout(view, 744, 430);
                var grid = Descendants(view).OfType<DataGrid>().Single();
                var exportButton = Descendants(view).OfType<Button>().Single(button => Equals(button.Content, "Сохранить отчёт…"));
                check(exportButton.Command == model.Inventory.ExportReportCommand && exportButton.IsEnabled,
                    "Actual inventory XAML binds and enables report export after scan");
                // Сохраняем настоящий DataContext вкладки: это проверяет путь Inventory в XAML.
                check(grid.DataContext == model.Inventory && grid.IsReadOnly, "Inventory tab binds correct view model and uses a read-only grid");
                grid.SetCurrentValue(FrameworkElement.DataContextProperty, inventory);
                Layout(view, 744, 430);
                check(grid.Items.Count == 1, "Inventory grid renders unassigned filter from actual XAML binding");
                inventory.ShowOnlyUnassigned = false;
                Layout(view, 522, 330);
                check(grid.Items.Count == 3 && grid.ActualWidth > 0 && grid.ActualHeight > 0,
                    "Inventory grid updates filter and retains space at compact window size");
                model.Inventory.Invalidate();
                Layout(view, 522, 330);
                check(!exportButton.IsEnabled, "Actual export button disables when inventory becomes stale");
                var compareButton = Descendants(view).OfType<Button>().Single(button => Equals(button.Content, "Сравнить полную копию…"));
                check(compareButton.Command == model.Inventory.CompareCopyCommand && !compareButton.IsEnabled,
                    "Actual compare button binds verifier and stays disabled without complete hashes");
                var hashOption = Descendants(view).OfType<CheckBox>().Single(box => Equals(box.Content, "Вычислять SHA-256"));
                hashOption.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
                Layout(view, 522, 330);
                check(model.Inventory.IncludeHashes && !model.Inventory.HasReport, "Actual hash checkbox updates inventory options and invalidates baseline");
                check(errors.Messages.Count == 0, "Components and inventory XAML have no binding errors during layout");
                finished.TrySetResult();
            }
            catch (Exception ex) { finished.TrySetException(ex); }
            finally { PresentationTraceSources.DataBindingSource.Listeners.Remove(errors); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static void Layout(FrameworkElement view, double width, double height)
    {
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
        view.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private sealed class FixedScanner(PackageInventoryReport report) : IPackageInventoryScanner
    {
        public PackageInventoryReport Scan(ProjectDocument project, CancellationToken cancellationToken = default) => report;
    }
    private sealed class BindingErrors : TraceListener
    {
        public List<string> Messages { get; } = [];
        public override void Write(string? message) { if (!string.IsNullOrEmpty(message)) Messages.Add(message); }
        public override void WriteLine(string? message) => Write(message);
    }
}
