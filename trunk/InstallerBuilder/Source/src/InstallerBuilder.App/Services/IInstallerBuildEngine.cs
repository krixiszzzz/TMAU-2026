using InstallerBuilder.App.Models;

namespace InstallerBuilder.App.Services;

public sealed record InstallerBuildRequest(ProjectDocument Project, string OutputFile);
public sealed record InstallerBuildProgress(double? Percent, string Message);
public sealed record InstallerBuildResult(string OutputFile);

// Движок получает снимок проекта. Он отвечает за упаковку, UAC и очистку временных
// результатов при ошибке/отмене, сохраняя прежний выходной файл до успешной сборки.
public interface IInstallerBuildEngine
{
    string Name { get; }
    bool IsAvailable { get; }
    Task<InstallerBuildResult> BuildAsync(InstallerBuildRequest request,
        IProgress<InstallerBuildProgress> progress, CancellationToken cancellationToken);
}

public sealed class UnavailableInstallerBuildEngine : IInstallerBuildEngine
{
    public string Name => "Модуль сборки не подключён";
    public bool IsAvailable => false;
    public Task<InstallerBuildResult> BuildAsync(InstallerBuildRequest request,
        IProgress<InstallerBuildProgress> progress, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Создание установщика станет доступно после подключения модуля сборки.");
}
