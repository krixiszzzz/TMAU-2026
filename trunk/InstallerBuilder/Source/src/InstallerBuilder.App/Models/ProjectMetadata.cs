using InstallerBuilder.App.Infrastructure;
namespace InstallerBuilder.App.Models;
// Полный формат файла проекта появится на этапе сохранения сессий.
public sealed class ProjectMetadata : ObservableObject
{
    private string _name = "Новый проект";
    private string _version = "1.0.0";
    private string _publisher = string.Empty;
    private string _website = string.Empty;
    public string Name { get => _name; set => SetProperty(ref _name, value); }
    public string Version { get => _version; set => SetProperty(ref _version, value); }
    public string Publisher { get => _publisher; set => SetProperty(ref _publisher, value); }
    public string Website { get => _website; set => SetProperty(ref _website, value); }
}
