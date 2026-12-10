using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using InstallerBuilder.Package;
using InstallerBuilder.SetupStub.Services;

namespace InstallerBuilder.SetupStub;

public partial class SetupWindow : Window
{
    private enum PageKind { Welcome, License, Directory, Components }

    private readonly SetupPackage _package;
    private readonly List<PageKind> _pages = [];
    private readonly List<(SetupComponent Component, CheckBox Box)> _componentBoxes = [];
    private int _page;
    private bool _installing;
    private CancellationTokenSource? _cancellation;
    private string? _mainExecutable;
    private bool _finished;
    private bool _directoryValid;

    public SetupWindow(SetupPackage package)
    {
        _package = package;
        InitializeComponent();
        StubTheme.Apply(Application.Current.Resources, package.Manifest);
        ApplyManifest();
        BuildPages();
        ShowPage(0);
        DirectoryTextBox.TextChanged += (_, _) =>
        {
            UpdateDirectoryHint();
            UpdateNextButton();
        };
    }

    private void ApplyManifest()
    {
        var manifest = _package.Manifest;
        Title = $"Установка {manifest.Name}";
        SidebarName.Text = manifest.Name;
        SidebarVersion.Text = string.IsNullOrWhiteSpace(manifest.Version) ? "" : "Версия " + manifest.Version;
        SidebarPublisher.Text = manifest.Publisher;
        WelcomeText.Text = string.IsNullOrWhiteSpace(manifest.Appearance.WelcomeText)
            ? $"Мастер поможет установить {manifest.Name} на этот компьютер."
            : manifest.Appearance.WelcomeText;
        var componentCount = manifest.Components.Count;
        PackageSummary.Text = $"Компонентов: {componentCount}. Размер пакета: {FormatSize(manifest.TotalBytes)}.";

        var banner = StubTheme.LoadImage(_package.ReadBranding(manifest.Appearance.BannerFile));
        if (banner is not null) BannerImage.Source = banner;
        else BannerImage.Visibility = Visibility.Collapsed;
        var logo = StubTheme.LoadImage(_package.ReadBranding(manifest.Appearance.LogoFile));
        if (logo is not null) LogoImage.Source = logo;
        else LogoImage.Visibility = Visibility.Collapsed;
        var windowIcon = StubTheme.LoadImage(_package.ReadBranding(manifest.Appearance.IconFile));
        if (windowIcon is not null) Icon = windowIcon;

        LicenseTextBox.Text = manifest.Appearance.LicenseText;
        DirectoryTextBox.Text = string.IsNullOrWhiteSpace(manifest.InstallDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), manifest.Name)
            : manifest.InstallDirectory;
        UpdateDirectoryHint();
    }

    private void BuildPages()
    {
        _pages.Add(PageKind.Welcome);
        if (!string.IsNullOrWhiteSpace(_package.Manifest.Appearance.LicenseText)) _pages.Add(PageKind.License);
        _pages.Add(PageKind.Directory);
        _pages.Add(PageKind.Components);

        foreach (var component in _package.Manifest.Components)
        {
            var size = _package.Manifest.Files.Where(file => file.ComponentId.Equals(component.Id, StringComparison.OrdinalIgnoreCase))
                .Sum(file => file.Size);
            var box = new CheckBox
            {
                IsChecked = component.Required || component.SelectedByDefault,
                IsEnabled = !component.Required,
                Tag = component.Id,
                Content = $"{component.Name}  ({FormatSize(size)})" + (component.Required ? "  — обязательно" : ""),
                Margin = new Thickness(0, 8, 0, 8)
            };
            box.Checked += (_, _) => UpdateNextButton();
            box.Unchecked += (_, _) => UpdateNextButton();
            _componentBoxes.Add((component, box));
            ComponentsPanel.Children.Add(box);
        }
        ComponentsHint.Text = "Отключённые компоненты не будут распакованы на диск.";
    }

    private void ShowPage(int index)
    {
        _page = Math.Clamp(index, 0, _pages.Count - 1);
        WelcomePage.Visibility = Visibility.Collapsed;
        LicensePage.Visibility = Visibility.Collapsed;
        DirectoryPage.Visibility = Visibility.Collapsed;
        ComponentsPage.Visibility = Visibility.Collapsed;
        ProgressPage.Visibility = Visibility.Collapsed;
        FinishPage.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Visible;
        NextButton.Visibility = Visibility.Visible;
        NextButton.Content = _pages[_page] == PageKind.Components ? "Установить" : "Далее";
        IsEnabled = true;
        switch (_pages[_page])
        {
            case PageKind.Welcome:
                WelcomePage.Visibility = Visibility.Visible;
                PageTitle.Text = $"Установка {_package.Manifest.Name}";
                PageSubtitle.Text = "Мастер установки";
                BackButton.Visibility = Visibility.Collapsed;
                break;
            case PageKind.License:
                LicensePage.Visibility = Visibility.Visible;
                PageTitle.Text = "Лицензионное соглашение";
                PageSubtitle.Text = "Прочитайте условия и примите их, чтобы продолжить.";
                break;
            case PageKind.Directory:
                DirectoryPage.Visibility = Visibility.Visible;
                PageTitle.Text = "Папка установки";
                PageSubtitle.Text = "Проверьте путь на компьютере получателя.";
                UpdateDirectoryHint();
                break;
            case PageKind.Components:
                ComponentsPage.Visibility = Visibility.Visible;
                PageTitle.Text = "Компоненты";
                PageSubtitle.Text = "Выберите, что нужно установить.";
                break;
        }
        CloseButton.Content = "Отмена";
        UpdateNextButton();
    }

    private void UpdateNextButton()
    {
        var canContinue = _pages[_page] switch
        {
            PageKind.License => AcceptLicense.IsChecked == true,
            PageKind.Directory => _directoryValid,
            PageKind.Components => _componentBoxes.Any(box => box.Box.IsChecked == true) && !_installing,
            _ => !_installing
        };
        NextButton.IsEnabled = canContinue && !_installing;
        BackButton.IsEnabled = !_installing && _page > 0;
    }

    private void AcceptLicenseChanged(object sender, RoutedEventArgs e) => UpdateNextButton();

    private void UpdateDirectoryHint()
    {
        try
        {
            var target = SetupHost.ValidateTarget(DirectoryTextBox.Text);
            DirectoryHint.Text = $"На этом компьютере: {target}";
            DirectoryError.Text = "";
            _directoryValid = true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or NotSupportedException
                                       or System.Security.SecurityException)
        {
            _directoryValid = false;
            DirectoryHint.Text = "";
            DirectoryError.Text = ex.Message;
        }
    }

    private void BrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Выберите папку установки",
            InitialDirectory = SafeInitialDirectory(DirectoryTextBox.Text)
        };
        if (dialog.ShowDialog(this) == true) DirectoryTextBox.Text = dialog.FolderName;
    }

    private static string SafeInitialDirectory(string value)
    {
        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(value);
            return Directory.Exists(expanded) ? expanded : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        }
        catch
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        }
    }

    private void BackClick(object sender, RoutedEventArgs e)
    {
        if (_installing || _page == 0) return;
        ShowPage(_page - 1);
    }

    private async void NextClick(object sender, RoutedEventArgs e)
    {
        if (_installing || _finished || !NextButton.IsEnabled) return;
        if (_pages[_page] == PageKind.Components)
        {
            await StartInstallAsync();
            return;
        }
        if (_pages[_page] == PageKind.Directory)
        {
            // Повторяем общую проверку: окружение могло измениться после ввода пути.
            UpdateDirectoryHint();
            if (!_directoryValid)
            {
                UpdateNextButton();
                return;
            }
        }
        ShowPage(_page + 1);
    }

    private async Task StartInstallAsync()
    {
        var selected = _componentBoxes.Where(box => box.Box.IsChecked == true)
            .Select(box => (string)box.Box.Tag).ToList();
        if (selected.Count == 0) return;
        _installing = true;
        _cancellation = new CancellationTokenSource();
        ShowProgress();
        StatusText.Text = "";
        var progress = new Progress<InstallProgress>(update =>
        {
            InstallProgressBar.Value = Math.Clamp(update.Percent, 0, 100);
            ProgressText.Text = update.Message;
        });
        try
        {
            var result = await SetupHost.InstallAsync(_package, DirectoryTextBox.Text, selected, progress,
                conflict => Dispatcher.Invoke(() => ConflictWindow.Ask(this, conflict)), _cancellation.Token);
            _mainExecutable = result.MainExecutable;
            _finished = true;
            ShowFinish(result);
        }
        catch (OperationCanceledException)
        {
            _installing = false;
            StatusText.Text = "Установка отменена. Выполнен откат изменений.";
            ShowPage(_pages.Count - 1);
            MessageBox.Show(this, "Установка отменена. Все изменения этой попытки отменены.", "Установка",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _installing = false;
            StatusText.Text = "Ошибка установки.";
            ProgressText.Text = ex.Message;
            MessageBox.Show(this, "Установка не завершена.\n\n" + ex.Message, "Ошибка установки",
                MessageBoxButton.OK, MessageBoxImage.Error);
            CloseButton.Content = "Закрыть";
            NextButton.Visibility = Visibility.Collapsed;
            BackButton.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _installing = false;
            _cancellation?.Dispose();
            _cancellation = null;
            UpdateNextButton();
        }
    }

    private void ShowProgress()
    {
        WelcomePage.Visibility = Visibility.Collapsed;
        LicensePage.Visibility = Visibility.Collapsed;
        DirectoryPage.Visibility = Visibility.Collapsed;
        ComponentsPage.Visibility = Visibility.Collapsed;
        FinishPage.Visibility = Visibility.Collapsed;
        ProgressPage.Visibility = Visibility.Visible;
        PageTitle.Text = "Установка";
        PageSubtitle.Text = "Не закрывайте окно до завершения.";
        InstallProgressBar.Value = 0;
        ProgressText.Text = "Подготовка…";
        BackButton.Visibility = Visibility.Collapsed;
        NextButton.Visibility = Visibility.Collapsed;
        CloseButton.Content = "Отмена";
        CloseButton.IsEnabled = true;
    }

    private void ShowFinish(InstallResult result)
    {
        ProgressPage.Visibility = Visibility.Collapsed;
        FinishPage.Visibility = Visibility.Visible;
        PageTitle.Text = "Готово";
        PageSubtitle.Text = "";
        FinishText.Text = $"{_package.Manifest.Name} установлен в папку:\n{result.InstallDirectory}\n\n" +
                          $"Файлов: {result.InstalledFiles}. Размер: {FormatSize(result.TotalBytes)}.";
        LaunchCheck.IsEnabled = _mainExecutable is not null;
        LaunchCheck.IsChecked = _mainExecutable is not null;
        BackButton.Visibility = Visibility.Collapsed;
        NextButton.Visibility = Visibility.Collapsed;
        CloseButton.Content = "Готово";
        CloseButton.IsEnabled = true;
        StatusText.Text = "Установка завершена.";
    }

    private void CloseClick(object sender, RoutedEventArgs e)
    {
        if (_installing)
        {
            _cancellation?.Cancel();
            StatusText.Text = "Отмена и откат изменений…";
            CloseButton.IsEnabled = false;
            return;
        }
        if (_finished)
        {
            Close();
            return;
        }
        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_installing)
        {
            _cancellation?.Cancel();
            StatusText.Text = "Отмена и откат изменений…";
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_finished && LaunchCheck.IsChecked == true && _mainExecutable is not null)
            LaunchAsUser(_mainExecutable);
        base.OnClosed(e);
    }

    private static void LaunchAsUser(string executable)
    {
        try
        {
            // explorer запускает процесс с обычными правами, без elevated-токена установщика.
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{executable}\"") { UseShellExecute = true });
        }
        catch
        {
            // Запуск после установки не должен мешать завершению мастера.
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
