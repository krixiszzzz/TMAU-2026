using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;
using InstallerBuilder.Package;

namespace InstallerBuilder.Checks;

// Проверяет настоящий XAML мастера установки без показа окна и без системных изменений.
internal static class SetupStubViewChecks
{
    public static async Task RunAsync(string folder, Action<bool, string> check)
    {
        var permitted = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        var root = Path.GetFullPath(Path.Combine(folder, "stub-view"));
        if (!root.StartsWith(permitted, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid test directory.");
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var errors = new BindingErrors();
            PresentationTraceSources.DataBindingSource.Listeners.Add(errors);
            InstallerBuilder.SetupStub.App? app = null;
            var windows = new List<Window>();
            Exception? failure = null;
            try
            {
                Directory.CreateDirectory(root);
                app = new InstallerBuilder.SetupStub.App();
                app.InitializeComponent();
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                foreach (var (name, license, required) in new[] { ("licensed", true, true), ("no-license", false, true), ("optional-only", false, false), ("dark", false, true) })
                {
                    using var package = CreatePackage(root, name, license, required);
                    var window = new InstallerBuilder.SetupStub.SetupWindow(package); windows.Add(window);
                    CheckNavigation(window, license, required, root, name, check);
                }
                var fullPlan = SetupPackagePlanner.Create(new DemoProjectService().CreateFull(DemoProjectService.DefaultFullDemoDirectory));
                var fullZip = Path.Combine(root, "full-demo.zip");
                SetupPackageWriter.Write(fullZip, fullPlan.Manifest, fullPlan.Payload, fullPlan.Branding);
                var fullExe = Path.Combine(root, "full-demo.exe"); File.WriteAllBytes(fullExe, [0x4d, 0x5a, 0, 0]);
                SetupPackageWriter.AppendToExecutable(fullExe, fullZip);
                using (var package = SetupPackage.Open(fullExe))
                {
                    var window = new InstallerBuilder.SetupStub.SetupWindow(package); windows.Add(window);
                    Layout(window);
                    check(((Image)window.FindName("BannerImage")).Source is BitmapSource { PixelWidth: 480, PixelHeight: 360 } &&
                          ((Image)window.FindName("LogoImage")).Source is BitmapSource { PixelWidth: 128, PixelHeight: 128 } && window.Icon is not null,
                        "Full demo wizard: real package displays its banner, header logo and custom icon");
                    check(((TextBlock)window.FindName("WelcomeText")).Text.Contains("Выберите нужные компоненты") &&
                          ((TextBox)window.FindName("LicenseTextBox")).Text.Contains("Open Font License"),
                        "Full demo wizard: welcome and license come from the saved demo session");
                    check(((StackPanel)window.FindName("ComponentsPanel")).Children.OfType<CheckBox>().Count(c => c.IsChecked == true) == 3,
                        "Full demo wizard: all three demo components start selected");
                    SavePreview(window, "wizard-full-demo-preview.png");
                }
                using (var package = CreatePackage(root, "uninstall-retry", false, true))
                {
                    var window = new InstallerBuilder.SetupStub.UninstallWindow(package); windows.Add(window);
                    window.ShowResult(new(0, 0, ["DLL registration cleanup timed out"], false));
                    var retry = (Button)window.FindName("UninstallButton");
                    check(retry.Visibility == Visibility.Visible && retry.IsEnabled && (string)retry.Content == "Повторить удаление",
                        "Uninstall wizard: incomplete cleanup keeps an enabled retry button");
                    check(((TextBlock)window.FindName("TitleText")).Text == "Удаление не завершено" &&
                          ((TextBlock)window.FindName("StatusText")).Text.Contains("Журнал установки сохранён"),
                        "Uninstall wizard: incomplete cleanup explains the preserved journal");
                    check((string)((Button)window.FindName("CloseButton")).Content == "Закрыть",
                        "Uninstall wizard: user can close after an unsuccessful cleanup");
                    // Never mark this test window as uninstalled: closing it must not schedule self-deletion.
                }
                check(errors.Messages.Count == 0, "Setup wizard XAML has no binding errors during layout");
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                try { foreach (var window in windows) window.Close(); app?.Shutdown(); }
                catch (Exception ex) { failure ??= ex; }
                PresentationTraceSources.DataBindingSource.Listeners.Remove(errors);
                try
                {
                    if (root.StartsWith(permitted, StringComparison.OrdinalIgnoreCase) && Directory.Exists(root)) Directory.Delete(root, true);
                }
                catch (Exception ex) { failure ??= ex; }
            }
            // Only this thread owns cleanup. Completion follows disposal and deletion,
            // so Program's final cleanup cannot race the STA thread or open package.
            if (failure is null) completion.TrySetResult(); else completion.TrySetException(failure);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
        check(!Directory.Exists(root), "Setup wizard test finishes after its package files and owned directory are cleaned up");
    }

    private static SetupPackage CreatePackage(string root, string name, bool license, bool required)
    {
        var work = Path.Combine(root, name); var source = Path.Combine(work, "source");
        foreach (var path in new[] { "Program/app.cmd", "Docs/readme.txt", "Saves/default.json" })
        {
            var full = Path.Combine(source, path); Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "inert navigation test fixture");
        }
        var project = new ProjectDocument { SourceDirectory = source };
        project.Metadata.Name = "Stub View"; project.Metadata.Version = "1.0";
        project.Installation.MainFile = "Program/app.cmd";
        project.Installation.DefaultDirectory = Path.Combine(work, "installed");
        project.Appearance.Theme = name == "dark" ? "Dark" : "Light"; project.Appearance.WelcomeText = "Добро пожаловать";
        project.Appearance.LicenseText = license ? "Лицензия" : "";
        project.Components.Add(new() { Id = "program", Name = "Программа", Required = required, RelativePaths = ["Program"] });
        project.Components.Add(new() { Id = "docs", Name = "Документация", SelectedByDefault = true, RelativePaths = ["Docs"] });
        project.Components.Add(new() { Id = "saves", Name = "Сохранения", SelectedByDefault = false, RelativePaths = ["Saves"] });
        var plan = SetupPackagePlanner.Create(project);
        var zip = Path.Combine(work, "package.zip"); SetupPackageWriter.Write(zip, plan.Manifest, plan.Payload, plan.Branding);
        var executable = Path.Combine(work, "Setup.exe"); File.WriteAllBytes(executable, [0x4D, 0x5A, 0x90, 0, 3]);
        SetupPackageWriter.AppendToExecutable(executable, zip);
        return SetupPackage.Open(executable);
    }

    private static void CheckNavigation(InstallerBuilder.SetupStub.SetupWindow window, bool license, bool required,
        string root, string name, Action<bool, string> check)
    {
        T Find<T>(string id) where T : FrameworkElement => (T)window.FindName(id);
        bool Visible(string id) => Find<FrameworkElement>(id).Visibility == Visibility.Visible;
        var next = Find<Button>("NextButton"); var back = Find<Button>("BackButton");
        var accept = Find<CheckBox>("AcceptLicense"); var directory = Find<TextBox>("DirectoryTextBox");
        void Click(Button button) { button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Layout(window); }
        Layout(window);
        var panel = Find<StackPanel>("ComponentsPanel");
        check(window.Title == "Установка Stub View" && panel.Children.Count == 3 && Visible("WelcomePage"), $"Wizard {name}: opens on welcome with three components");
        check(Find<TextBlock>("PageTitle").Foreground is SolidColorBrush titleBrush &&
              titleBrush.Color == ((SolidColorBrush)Application.Current.Resources["Foreground"]).Color,
            $"Wizard {name}: page title follows the theme foreground");
        check(next.IsEnabled && (string)next.Content == "Далее" && back.Visibility == Visibility.Collapsed, $"Wizard {name}: welcome offers only forward navigation");
        Click(next);
        if (license)
        {
            check(Visible("LicensePage") && !next.IsEnabled && (string)next.Content == "Далее", "Wizard blocks forward navigation until the license is accepted");
            accept.IsChecked = true; Layout(window);
            check(next.IsEnabled, "Wizard enables next immediately after accepting license");
            Click(next);
        }
        check(Visible("DirectoryPage") && (string)next.Content == "Далее", $"Wizard {name}: directory leads to components, not an install action");
        var validDirectory = directory.Text;
        foreach (var bad in new[] { "", "relative\\folder", Path.GetPathRoot(root)!, Environment.GetFolderPath(Environment.SpecialFolder.Windows), "%IB_UNKNOWN_" + Guid.NewGuid().ToString("N") + "%\\app" })
        {
            directory.Text = bad; Layout(window);
            check(!next.IsEnabled && Find<TextBlock>("DirectoryError").Text.Length > 0, $"Wizard {name}: invalid directory disables next and explains the error");
        }
        directory.Text = validDirectory; Layout(window);
        check(next.IsEnabled && Find<TextBlock>("DirectoryError").Text == "" && Find<TextBlock>("DirectoryHint").Text.Contains(validDirectory), $"Wizard {name}: valid directory re-enables next without changing pages");
        if (license) SavePreview(window, "wizard-directory-preview.png");
        Click(next);
        check(Visible("ComponentsPage") && next.IsEnabled && (string)next.Content == "Установить", $"Wizard {name}: install is offered on the component page");
        check(back.Background is SolidColorBrush backBrush && backBrush.Color == ((SolidColorBrush)Application.Current.Resources["SurfaceBackground"]).Color,
            $"Wizard {name}: ordinary buttons use the theme surface color");
        var buttonText = Descendants(next).OfType<TextBlock>().FirstOrDefault(t => t.Text == "Установить");
        check(buttonText?.Foreground is SolidColorBrush textBrush && next.Foreground is SolidColorBrush buttonBrush && textBrush.Color == buttonBrush.Color,
            $"Wizard {name}: primary button text honors its own contrast color (button={next.Foreground}, texts={string.Join(';', Descendants(next).OfType<TextBlock>().Select(t => t.Text + ':' + t.Foreground))})");
        var boxes = panel.Children.Cast<CheckBox>().ToList();
        check(boxes[0].IsEnabled == !required && boxes[0].IsChecked == true && boxes[1].IsChecked == true && boxes[2].IsChecked == false,
            $"Wizard {name}: required and default component choices are reflected in real controls");
        boxes[1].IsChecked = false; boxes[2].IsChecked = true;
        Click(back);
        check(Visible("DirectoryPage") && (string)next.Content == "Далее" && directory.Text == validDirectory, $"Wizard {name}: back restores next caption and keeps the directory");
        Click(next);
        check(Visible("ComponentsPage") && boxes[1].IsChecked == false && boxes[2].IsChecked == true, $"Wizard {name}: component selection survives a round trip");
        if (!required)
        {
            foreach (var box in boxes) box.IsChecked = false;
            Layout(window); check(!next.IsEnabled, "Wizard cannot install an empty optional component selection");
            Click(next); check(Visible("ComponentsPage") && !Visible("ProgressPage"), "Wizard ignores disabled install clicks without starting any system action");
            boxes[1].IsChecked = true; Layout(window); check(next.IsEnabled, "Wizard enables install when an optional component is selected again");
        }
        if (license) SavePreview(window, "wizard-components-preview.png");
        if (name == "dark") SavePreview(window, "wizard-dark-preview.png");
        Click(back); Click(back);
        if (license)
        {
            check(Visible("LicensePage") && accept.IsChecked == true && (string)next.Content == "Далее", "Wizard keeps license acceptance and resets next caption when navigating back");
            accept.IsChecked = false; Layout(window); Click(next);
            check(Visible("LicensePage") && !next.IsEnabled, "Wizard ignores a disabled next event on an unaccepted license");
            Click(back);
        }
        check(Visible("WelcomePage") && (string)next.Content == "Далее", $"Wizard {name}: back returns to welcome with the correct next caption");
        check(!Directory.Exists(validDirectory), $"Wizard {name}: navigating never creates an installation directory");
    }

    private static void Layout(Window window)
    {
        // Arrange the client content directly: a never-shown Window does not
        // create a native presentation source or lay out its content itself.
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(840, 580)); content.Arrange(new Rect(0, 0, 840, 580)); content.UpdateLayout();
    }

    private static void SavePreview(Window window, string filename)
    {
        Layout(window);
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            var bounds = new Rect(0, 0, content.ActualWidth, content.ActualHeight);
            context.DrawRectangle(window.Background, null, bounds);
            context.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, bounds);
        }
        bitmap.Render(drawing);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(AppContext.BaseDirectory, filename)); encoder.Save(output);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private sealed class BindingErrors : TraceListener
    {
        public List<string> Messages { get; } = [];
        public override void Write(string? message) { if (!string.IsNullOrEmpty(message)) Messages.Add(message); }
        public override void WriteLine(string? message) { if (!string.IsNullOrEmpty(message)) Messages.Add(message); }
    }
}
