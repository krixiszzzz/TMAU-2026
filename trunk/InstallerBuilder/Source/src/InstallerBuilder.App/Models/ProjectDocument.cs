using System.Text.Json;
using System.Text.Json.Serialization;

namespace InstallerBuilder.App.Models;

// Общий формат сессии. Поля будущих разделов сохраняются, даже пока у них нет редактора.
public sealed class ProjectDocument
{
    public int SchemaVersion { get; set; } = 1;
    public ProjectMetadata Metadata { get; set; } = new();
    public string SourceDirectory { get; set; } = "";
    public List<ComponentSettings> Components { get; set; } = [];
    public AppearanceSettings Appearance { get; set; } = new();
    public InstallationSettings Installation { get; set; } = new();
    public List<RegistrySetting> Registry { get; set; } = [];
    public List<EnvironmentSetting> Environment { get; set; } = [];
    public List<string> RegisteredLibraries { get; set; } = [];
    public List<FileAssociationSettings> FileAssociations { get; set; } = [];
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalData { get; set; }
}

public sealed class ComponentSettings
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public bool Required { get; set; }
    public bool SelectedByDefault { get; set; } = true;
    public List<string> RelativePaths { get; set; } = [];
}

public sealed class AppearanceSettings
{
    public string Theme { get; set; } = "System";
    public string AccentColor { get; set; } = "#2563EB";
    public string BannerPath { get; set; } = "";
    public string HeaderImagePath { get; set; } = "";
    public string WelcomeText { get; set; } = "";
    public string LicenseText { get; set; } = "";
}

public sealed class InstallationSettings
{
    public string DefaultDirectory { get; set; } = @"%ProgramFiles%\MyProduct";
    public string MainFile { get; set; } = "";
    public string IconPath { get; set; } = "";
    public bool DesktopShortcut { get; set; }
    public bool StartMenuShortcut { get; set; }
    public bool QuickLaunchShortcut { get; set; }
}

public sealed class RegistrySetting
{
    public string Hive { get; set; } = "HKCU";
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "SZ";
    public string Value { get; set; } = "";
    public string? ComponentId { get; set; }
}

public sealed class EnvironmentSetting
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public string Scope { get; set; } = "User";
    public bool AppendToPath { get; set; }
    public string? ComponentId { get; set; }
}

public sealed class FileAssociationSettings
{
    public string Extension { get; set; } = "";
    public string Description { get; set; } = "";
    public string ExecutableRelativePath { get; set; } = "";
    public string? ComponentId { get; set; }
}
