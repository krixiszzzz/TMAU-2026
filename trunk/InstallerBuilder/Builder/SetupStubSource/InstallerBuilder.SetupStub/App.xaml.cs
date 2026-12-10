using System.IO;
using System.Windows;
using InstallerBuilder.Package;

namespace InstallerBuilder.SetupStub;

public partial class App : Application
{
    private SetupPackage? _package;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var executable = Environment.ProcessPath
                ?? throw new InvalidOperationException("Не удалось определить путь к установщику.");
            _package = SetupPackage.Open(executable);
            if (e.Args.Any(argument => argument.Equals("--verify", StringComparison.OrdinalIgnoreCase)))
            {
                Shutdown(0);
                return;
            }
            var uninstall = Path.GetFileName(executable).Equals("uninstall.exe", StringComparison.OrdinalIgnoreCase) ||
                e.Args.Any(argument =>
                    argument.Equals("/uninstall", StringComparison.OrdinalIgnoreCase) ||
                    argument.Equals("--uninstall", StringComparison.OrdinalIgnoreCase) ||
                    argument.Equals("/u", StringComparison.OrdinalIgnoreCase) ||
                    argument.Equals("-u", StringComparison.OrdinalIgnoreCase));
            Window window = uninstall ? new UninstallWindow(_package) : new SetupWindow(_package);
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось запустить установщик.\n\n" + ex.Message,
                "InstallerBuilder", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _package?.Dispose();
        base.OnExit(e);
    }
}
