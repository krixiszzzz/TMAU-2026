using System.IO;
using InstallerBuilder.App.Models;

namespace InstallerBuilder.App.Services;

public sealed class DemoProjectService
{
    public static string DefaultPayloadDirectory => Path.Combine(AppContext.BaseDirectory, "DemoAssets", "Payload");
    public static string DefaultFullDemoDirectory => Path.Combine(AppContext.BaseDirectory, "DemoAssets", "FullDemo");

    public ProjectDocument CreateFull(string demoDirectory)
    {
        var root = Path.GetFullPath(demoDirectory);
        foreach (var relative in new[]
        {
            "session.template.json", "demo-settings.reg", "conflict-values.reg", "branding/banner.png", "branding/logo.png", "branding/setup.ico",
            "payload/Program/DemoApp.exe", "payload/Program/DemoCom64.dll", "payload/Program/DemoCom32.dll",
            "payload/Program/config.json", "payload/Program/start.cmd", "payload/Program/Fonts/Abel-Regular.ttf", "payload/Program/Fonts/OFL.txt", "payload/Program/Fonts/SOURCE.txt",
            "payload/Program/Assets/Pictures/demo-mark.png", "payload/Docs/readme.txt", "payload/Docs/sample.ibdemo", "payload/Saves/default.json"
        })
            if (!File.Exists(Path.Combine(root, relative)))
                throw new FileNotFoundException($"Не найден файл демонстрационного проекта: {relative}");
        // The bundled template is portable. Sessions created from it store the
        // current absolute paths, just like projects configured through the UI.
        var project = new ProjectFileService().Load(Path.Combine(root, "session.template.json"));
        project.SourceDirectory = Path.Combine(root, "payload");
        project.Appearance.BannerPath = Path.Combine(root, "branding", "banner.png");
        project.Appearance.HeaderImagePath = Path.Combine(root, "branding", "logo.png");
        project.Installation.IconPath = Path.Combine(root, "branding", "setup.ico");
        return project;
    }

    public ProjectDocument Create(string sourceDirectory)
    {
        var source = Path.GetFullPath(sourceDirectory);
        foreach (var relative in new[] { @"Program\start.cmd", @"Docs\readme.txt", @"Saves\default.json" })
            if (!File.Exists(Path.Combine(source, relative)))
                throw new FileNotFoundException($"Не найден файл демонстрационного проекта: {relative}");
        return new()
        {
            SourceDirectory = source,
            Metadata = new() { Name = "InstallerBuilder Demo", Version = "1.0.0", Publisher = "Учебная команда" },
            Components =
            [
                new() { Id = "demo-core", Name = "Программа", Required = true, RelativePaths = ["Program"] },
                new() { Id = "demo-docs", Name = "Документация", RelativePaths = ["Docs"] },
                new() { Id = "demo-saves", Name = "Сохранения", SelectedByDefault = false, RelativePaths = ["Saves"] }
            ],
            Installation = new() { DefaultDirectory = @"%LocalAppData%\InstallerBuilderDemo", MainFile = @"Program\start.cmd" },
            Appearance = new()
            {
                Theme = "Light", AccentColor = "#7C3AED",
                WelcomeText = "Добро пожаловать в демонстрационный проект! Выберите компоненты и папку установки.",
                LicenseText = "Демонстрационные материалы учебного проекта InstallerBuilder.\nРазрешены использование и изменение для учебных целей."
            }
        };
    }
}
