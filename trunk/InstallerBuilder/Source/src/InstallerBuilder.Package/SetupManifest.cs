namespace InstallerBuilder.Package;

// Формат пакета, который движок добавляет к автономному Setup.exe.
// Это внутренний контракт движка и мастера; JSON-проект конструктора он не меняет.
public sealed class SetupManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string ProductCode { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string Website { get; set; } = "";
    public string InstallDirectory { get; set; } = "";
    public string MainFile { get; set; } = "";
    public bool DesktopShortcut { get; set; }
    public bool StartMenuShortcut { get; set; }
    public bool QuickLaunchShortcut { get; set; }
    public SetupAppearance Appearance { get; set; } = new();
    public List<SetupComponent> Components { get; set; } = [];
    public List<SetupFile> Files { get; set; } = [];
    public List<SetupRegistryEntry> Registry { get; set; } = [];
    public List<SetupEnvironmentEntry> Environment { get; set; } = [];
    public List<SetupAssociation> Associations { get; set; } = [];
    public List<string> Libraries { get; set; } = [];
    public long TotalBytes { get; set; }
}

public sealed class SetupAppearance
{
    public string Theme { get; set; } = "System";
    public string AccentColor { get; set; } = "#2563EB";
    public string WelcomeText { get; set; } = "";
    public string LicenseText { get; set; } = "";
    public string BannerFile { get; set; } = "";
    public string LogoFile { get; set; } = "";
    public string IconFile { get; set; } = "";
}

public sealed class SetupComponent
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Required { get; set; }
    public bool SelectedByDefault { get; set; } = true;
}

public sealed class SetupFile
{
    public string Path { get; set; } = "";
    public string ComponentId { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
}

public sealed class SetupRegistryEntry
{
    public string Hive { get; set; } = "HKCU";
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "SZ";
    public string Value { get; set; } = "";
    public string? ComponentId { get; set; }
}

public sealed class SetupEnvironmentEntry
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public string Scope { get; set; } = "User";
    public bool AppendToPath { get; set; }
    public string? ComponentId { get; set; }
}

public sealed class SetupAssociation
{
    public string Extension { get; set; } = "";
    public string Description { get; set; } = "";
    public string ExecutableRelativePath { get; set; } = "";
    public string? ComponentId { get; set; }
}
