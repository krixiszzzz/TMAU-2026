using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using InstallerBuilder.App.Infrastructure;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;

namespace InstallerBuilder.App.ViewModels;

public sealed class AppearanceViewModel : ObservableObject
{
    private readonly ProjectDocument _document;
    private readonly IProjectDialogs _dialogs;
    private readonly Action _changed;
    private readonly Func<bool> _systemIsDark;
    private readonly ImagePreviewService _images = new();
    private AppearanceSettings Settings => _document.Appearance;
    private int _previewPage;
    private bool _dark;

    public AppearanceViewModel(ProjectDocument document, IProjectDialogs dialogs, Action changed, Func<bool>? systemIsDark = null)
    {
        _document = document;
        _dialogs = dialogs;
        _changed = changed;
        _systemIsDark = systemIsDark ?? SystemThemeService.IsDark;
        BrowseBannerCommand = new RelayCommand(() => ChooseImage(true));
        BrowseLogoCommand = new RelayCommand(() => ChooseImage(false));
        ClearBannerCommand = new RelayCommand(() => BannerPath = "");
        ClearLogoCommand = new RelayCommand(() => HeaderImagePath = "");
        ImportLicenseCommand = new RelayCommand(ImportLicense);
        BlueCommand = new RelayCommand(() => AccentColor = "#2563EB");
        GreenCommand = new RelayCommand(() => AccentColor = "#15803D");
        VioletCommand = new RelayCommand(() => AccentColor = "#7C3AED");
        Refresh();
    }

    public string Theme { get => Settings.Theme; set { if (Settings.Theme == value || value is null) return; Settings.Theme = value; _changed(); } }
    public string AccentColor { get => Settings.AccentColor; set { if (Settings.AccentColor == value) return; Settings.AccentColor = value; _changed(); } }
    public string BannerPath { get => Settings.BannerPath; set { if (Settings.BannerPath == value) return; Settings.BannerPath = value; _changed(); } }
    public string HeaderImagePath { get => Settings.HeaderImagePath; set { if (Settings.HeaderImagePath == value) return; Settings.HeaderImagePath = value; _changed(); } }
    public string WelcomeText { get => Settings.WelcomeText; set { if (Settings.WelcomeText == value) return; Settings.WelcomeText = value; _changed(); } }
    public string LicenseText { get => Settings.LicenseText; set { if (Settings.LicenseText == value) return; Settings.LicenseText = value; _changed(); } }
    public int PreviewPage { get => _previewPage; set { if (value < 0 || value > 3 || !SetProperty(ref _previewPage, value)) return; OnPropertyChanged(string.Empty); } }

    public string ThemeError => Theme is "System" or "Light" or "Dark" ? "" : "Выберите системную, светлую или тёмную тему.";
    public string ColorError => Regex.IsMatch(AccentColor ?? "", "^#[0-9a-fA-F]{6}$") ? "" : "Введите цвет в формате #RRGGBB, например #2563EB.";
    public string BannerError { get; private set; } = "";
    public string LogoError { get; private set; } = "";
    public ImageSource? BannerImage { get; private set; }
    public ImageSource? LogoImage { get; private set; }
    public bool ShowBanner => PreviewPage is 0 or 3 && BannerImage is not null;
    public bool ShowLogo => PreviewPage is 1 or 2 && LogoImage is not null;
    public bool ShowLicense => PreviewPage == 2;
    public bool ShowDescription => PreviewPage != 2;
    public string ProductName => string.IsNullOrWhiteSpace(_document.Metadata.Name) ? "Ваш продукт" : _document.Metadata.Name;
    public string PreviewTitle => PreviewPage switch
    {
        1 => "Папка установки",
        2 => "Лицензионное соглашение",
        3 => "Установка завершена",
        _ => $"Установка {ProductName}"
    };
    public string PreviewDescription => PreviewPage switch
    {
        1 => $"Программа будет установлена в папку:\n\n{_document.Installation.DefaultDirectory}\n\nНа этом шаге получатель сможет выбрать другой путь.",
        3 => $"{ProductName} установлен. Нажмите «Готово», чтобы закрыть мастер.",
        _ => string.IsNullOrWhiteSpace(WelcomeText) ? $"Мастер поможет установить {ProductName} на ваш компьютер." : WelcomeText
    };
    public string PreviewLicense => string.IsNullOrWhiteSpace(LicenseText)
        ? "Лицензия не добавлена. В готовом мастере этот шаг будет пропущен." : LicenseText;
    public string NextButtonText => PreviewPage == 3 ? "Готово" : "Далее →";
    public string ResolvedTheme => $"Предпросмотр: {(_dark ? "тёмная" : "светлая")} тема";
    public Brush PreviewBackground => Brush(_dark ? "#182235" : "#FFFFFF");
    public Brush PreviewForeground => Brush(_dark ? "#F3F5F9" : "#17243B");
    public Brush PreviewMuted => Brush(_dark ? "#B5C4DA" : "#526581");
    public Brush PreviewSurface => Brush(_dark ? "#243249" : "#F3F5F9");
    public Brush AccentBrush => Brush(ColorError.Length == 0 ? AccentColor : "#2563EB");
    public Brush AccentForeground
    {
        get
        {
            var color = ((SolidColorBrush)AccentBrush).Color;
            var light = (0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B)) > 0.179;
            return light ? Brushes.Black : Brushes.White;
        }
    }

    public RelayCommand BrowseBannerCommand { get; }
    public RelayCommand BrowseLogoCommand { get; }
    public RelayCommand ClearBannerCommand { get; }
    public RelayCommand ClearLogoCommand { get; }
    public RelayCommand ImportLicenseCommand { get; }
    public RelayCommand BlueCommand { get; }
    public RelayCommand GreenCommand { get; }
    public RelayCommand VioletCommand { get; }

    public void Refresh()
    {
        _dark = Theme == "Dark" || (Theme == "System" && _systemIsDark());
        var banner = _images.Load(BannerPath);
        var logo = _images.Load(HeaderImagePath);
        BannerImage = banner.Image;
        BannerError = banner.Error;
        LogoImage = logo.Image;
        LogoError = logo.Error;
        OnPropertyChanged(string.Empty);
    }

    private void ChooseImage(bool banner)
    {
        var path = _dialogs.ChooseImage(banner ? "Баннер приветствия и завершения" : "Логотип заголовка", banner ? BannerPath : HeaderImagePath);
        if (path is null) return;
        if (banner) BannerPath = path; else HeaderImagePath = path;
    }

    private void ImportLicense()
    {
        var path = _dialogs.ChooseLicenseText();
        if (path is null) return;
        try
        {
            // Читается текст, а не путь: перенос проекта не требует исходного Readme.
            LicenseText = File.ReadAllText(path, new UTF8Encoding(false, true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            _dialogs.ShowError("Не удалось загрузить текст. Проверьте доступ к файлу и сохраните его в UTF-8 (либо UTF-16 с BOM).");
        }
    }

    private static double Linear(byte component)
    {
        var value = component / 255.0;
        return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }
    private static Brush Brush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
