using System.Diagnostics;
using System.IO;
using System.Windows;
using InstallerBuilder.Package;
using InstallerBuilder.SetupStub.Services;

namespace InstallerBuilder.SetupStub;

public partial class UninstallWindow : Window
{
    private readonly SetupPackage _package;
    private readonly string _installDirectory;
    private InstallRecord? _record;
    private bool _uninstalling;
    private bool _uninstalled;
    private CancellationTokenSource? _cancellation;

    public UninstallWindow(SetupPackage package)
    {
        _package = package;
        _installDirectory = Path.GetDirectoryName(Environment.ProcessPath)
            ?? throw new InvalidOperationException("Не удалось определить папку установки.");
        InitializeComponent();
        StubTheme.Apply(Application.Current.Resources, package.Manifest);
        var windowIcon = StubTheme.LoadImage(package.ReadBranding(package.Manifest.Appearance.IconFile));
        if (windowIcon is not null) Icon = windowIcon;
        LoadRecord();
    }

    private void LoadRecord()
    {
        try
        {
            _record = InstallRecordFile.Load(_installDirectory);
            Title = $"Удаление {_record.Name}";
            TitleText.Text = $"Удаление {_record.Name}";
            SubtitleText.Text = string.IsNullOrWhiteSpace(_record.Version) ? "" : "Версия " + _record.Version;
            DetailsText.Text = $"Папка: {_record.InstallDirectory}\n" +
                               $"Файлов: {_record.Files.Count}\n" +
                               $"Размер: {FormatSize(_record.TotalBytes)}\n\n" +
                               "Будут удалены установленные файлы, ярлыки и созданные настройки. " +
                               "Прежние значения реестра и окружения будут восстановлены.";
            FooterText.Text = "Для удаления нужны права администратора.";
        }
        catch (Exception ex)
        {
            _record = null;
            TitleText.Text = "Удаление невозможно";
            SubtitleText.Text = "Журнал установки не найден или повреждён.";
            DetailsText.Text = ex.Message;
            UninstallButton.IsEnabled = false;
            FooterText.Text = "";
        }
    }

    private async void UninstallClick(object sender, RoutedEventArgs e)
    {
        if (_record is null || _uninstalling) return;
        if (MessageBox.Show(this, $"Удалить {_record.Name} с этого компьютера?", "Удаление",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _uninstalling = true;
        _cancellation = new CancellationTokenSource();
        UninstallButton.IsEnabled = false;
        CloseButton.Content = "Отмена";
        var progress = new Progress<InstallProgress>(update =>
        {
            UninstallProgress.Value = Math.Clamp(update.Percent, 0, 100);
            StatusText.Text = update.Message;
        });
        try
        {
            var result = await SetupHost.UninstallAsync(_installDirectory, progress, _cancellation.Token);
            ShowResult(result);
        }
        catch (OperationCanceledException)
        {
            _uninstalling = false;
            StatusText.Text = "Удаление отменено.";
            UninstallButton.IsEnabled = true;
            CloseButton.Content = "Отмена";
        }
        catch (Exception ex)
        {
            _uninstalling = false;
            StatusText.Text = "Ошибка удаления.";
            MessageBox.Show(this, "Удаление не завершено.\n\n" + ex.Message, "Ошибка удаления",
                MessageBoxButton.OK, MessageBoxImage.Error);
            UninstallButton.IsEnabled = true;
            CloseButton.Content = "Закрыть";
        }
        finally
        {
            _cancellation?.Dispose();
            _cancellation = null;
        }
    }

    internal void ShowResult(UninstallResult result)
    {
        _uninstalled = result.CleanupComplete;
        _uninstalling = false;
        TitleText.Text = result.CleanupComplete ? "Удаление завершено" : "Удаление не завершено";
        SubtitleText.Text = "";
        DetailsText.Text = $"Удалено файлов: {result.RemovedFiles}. Удалено ярлыков: {result.RemovedShortcuts}.";
        StatusText.Text = result.Warnings.Count == 0
            ? "Продукт удалён."
            : "Не удалось завершить все действия:\n" + string.Join("\n", result.Warnings.Take(6)) +
              (result.CleanupComplete ? "" : "\nЖурнал установки сохранён: можно повторить удаление.");
        UninstallButton.Visibility = result.CleanupComplete ? Visibility.Collapsed : Visibility.Visible;
        UninstallButton.Content = "Повторить удаление";
        UninstallButton.IsEnabled = true;
        CloseButton.Content = "Закрыть";
        CloseButton.IsEnabled = true;
    }

    private void CloseClick(object sender, RoutedEventArgs e)
    {
        if (_uninstalling)
        {
            _cancellation?.Cancel();
            StatusText.Text = "Отмена удаления…";
            CloseButton.IsEnabled = false;
            return;
        }
        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_uninstalling)
        {
            _cancellation?.Cancel();
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_uninstalled) ScheduleSelfDelete();
        base.OnClosed(e);
    }

    private void ScheduleSelfDelete()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(path)) return;
            var directory = Path.GetDirectoryName(path)!;
            var command = $"/c ping 127.0.0.1 -n 3 > nul & del /f /q \"{path}\" & rmdir \"{directory}\"";
            Process.Start(new ProcessStartInfo("cmd.exe", command)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch
        {
            // Если удалить себя не удалось, файл uninstall.exe останется до следующей попытки.
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} Б";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} КБ";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} МБ";
        return $"{bytes / (1024.0 * 1024 * 1024):F1} ГБ";
    }
}
