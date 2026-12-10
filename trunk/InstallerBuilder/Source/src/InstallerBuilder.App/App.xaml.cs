using System.Windows;
using InstallerBuilder.App.Services;

namespace InstallerBuilder.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length >= 2 && e.Args[0].Equals("--elevated-build", StringComparison.OrdinalIgnoreCase))
        {
            // Копия конструктора, запущенная через UAC, выполняет только сборку.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = RunElevatedBuildAsync(e.Args[1]);
            return;
        }
        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    private async Task RunElevatedBuildAsync(string requestPath)
    {
        var resultPath = requestPath + ".result.json";
        try
        {
            var request = ElevatedBuildProtocol.Read<ElevatedBuildRequest>(requestPath);
            resultPath = string.IsNullOrWhiteSpace(request.ResultFile) ? resultPath : request.ResultFile;
            var engine = new SetupInstallerBuildEngine(elevate: false);
            var result = await engine.BuildAsync(new(request.Project, request.OutputFile),
                new Progress<InstallerBuildProgress>(), CancellationToken.None);
            ElevatedBuildProtocol.Write(resultPath, new ElevatedBuildResult
            {
                Success = true,
                OutputFile = result.OutputFile
            });
            Shutdown(0);
        }
        catch (Exception ex)
        {
            try
            {
                ElevatedBuildProtocol.Write(resultPath, new ElevatedBuildResult
                {
                    Success = false,
                    Error = ex.Message
                });
            }
            catch
            {
                // Если записать результат не удалось, исходный процесс сообщит об ошибке сам.
            }
            Shutdown(1);
        }
    }
}
