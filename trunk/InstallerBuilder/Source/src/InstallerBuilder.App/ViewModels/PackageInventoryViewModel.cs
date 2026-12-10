using InstallerBuilder.App.Infrastructure;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;

namespace InstallerBuilder.App.ViewModels;

public sealed class PackageInventoryViewModel : ObservableObject
{
    private readonly Func<ProjectDocument> _snapshot;
    private readonly IPackageInventoryScanner _scanner;
    private readonly IProjectDialogs? _dialogs;
    private readonly IPackageIntegrityVerifier _integrity;
    private ProjectDocument? _scannedProject;
    private DateTimeOffset _scannedAt;
    private CancellationTokenSource? _cancellation;
    private int _revision;
    private bool _onlyUnassigned = true;
    private bool _includeHashes;
    public PackageInventoryReport? Report { get; private set; }
    public bool IsBusy { get; private set; }
    public bool HasReport => Report is not null;
    public string ExportStatus { get; private set; } = "";
    public string ComparisonStatus { get; private set; } = "";
    public IReadOnlyList<PackageScanIssue> ComparisonIssues { get; private set; } = [];
    public bool CanCompareCopy => !IsBusy && _dialogs is not null && Report is { HasCompleteHashes: true, AssignedCount: > 0 };
    public bool IncludeHashes
    {
        get => _includeHashes;
        set { if (SetProperty(ref _includeHashes, value)) Invalidate(); }
    }
    public string Status { get; private set; } = "Нажмите «Проверить состав», чтобы найти файлы без компонента.";
    public string Summary => Report is null ? "" :
        $"Файлов: {Report.Files.Count}. Назначено: {Report.AssignedCount}. Не назначено: {Report.UnassignedCount}. Размер: {Report.TotalBytes:N0} Б.";
    public string Completeness => Report is null ? "" : !Report.IsComplete
        ? "Проверка неполная. Просмотрите сообщения о пропущенных или недоступных путях ниже."
        : Report.UnassignedCount == 0 ? "Все найденные файлы назначены компонентам."
        : "Неназначенные файлы не попадут в установщик. Если они нужны, добавьте их в компонент.";
    public IReadOnlyList<PackageFile> VisibleFiles => Report is null ? [] :
        ShowOnlyUnassigned ? Report.Files.Where(file => !file.IsAssigned).ToList() : Report.Files;
    public IReadOnlyList<PackageScanIssue> Issues => Report?.Issues ?? [];
    public bool ShowOnlyUnassigned
    {
        get => _onlyUnassigned;
        set { if (SetProperty(ref _onlyUnassigned, value)) OnPropertyChanged(nameof(VisibleFiles)); }
    }
    public AsyncRelayCommand ScanCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand ExportReportCommand { get; }
    public AsyncRelayCommand CompareCopyCommand { get; }

    public PackageInventoryViewModel(Func<ProjectDocument> snapshot, IPackageInventoryScanner? scanner = null, IProjectDialogs? dialogs = null,
        IPackageIntegrityVerifier? integrity = null)
    {
        _snapshot = snapshot;
        _scanner = scanner ?? new PackageInventoryService();
        _dialogs = dialogs;
        _integrity = integrity ?? new PackageIntegrityService();
        ScanCommand = new(ScanAsync, () => !IsBusy);
        CancelCommand = new(Cancel, () => IsBusy && _cancellation?.IsCancellationRequested == false);
        ExportReportCommand = new(ExportReport, () => !IsBusy && Report is not null && _scannedProject is not null && _dialogs is not null);
        CompareCopyCommand = new(CompareCopyAsync, () => CanCompareCopy);
    }

    public void Invalidate()
    {
        _revision++;
        _cancellation?.Cancel();
        Report = null;
        _scannedProject = null; ExportStatus = "";
        ComparisonStatus = ""; ComparisonIssues = [];
        Status = "Настройки или дерево обновлены. Проверьте состав повторно.";
        UpdateState();
    }

    public void Cancel()
    {
        if (!IsBusy || _cancellation?.IsCancellationRequested != false) return;
        _cancellation.Cancel();
        Status = "Ожидание отмены проверки…";
        UpdateState();
    }

    public async Task ScanAsync()
    {
        if (IsBusy) return;
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        var revision = _revision;
        var includeHashes = IncludeHashes;
        IsBusy = true; Report = null; _scannedProject = null; ExportStatus = "";
        ComparisonStatus = ""; ComparisonIssues = [];
        Status = includeHashes ? "Чтение файлов и вычисление SHA-256…" : "Проверка состава пакета…"; UpdateState();
        try
        {
            var snapshot = _snapshot();
            var report = await Task.Run(() => includeHashes ? _scanner.ScanWithHashes(snapshot, cancellation.Token)
                : _scanner.Scan(snapshot, cancellation.Token), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (revision != _revision) return;
            Report = report;
            _scannedProject = snapshot;
            _scannedAt = DateTimeOffset.UtcNow;
            Status = report.IsComplete ? "Проверка состава завершена." : "Проверка завершена с замечаниями.";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { Status = revision == _revision ? "Проверка состава отменена." : "Настройки изменились. Проверьте состав повторно."; }
        catch (Exception ex)
        { Status = $"Не удалось проверить состав: {ex.Message}"; }
        finally
        {
            IsBusy = false; _cancellation = null; UpdateState();
        }
    }

    private void UpdateState()
    {
        OnPropertyChanged(string.Empty);
        ScanCommand.RaiseCanExecuteChanged(); CancelCommand.RaiseCanExecuteChanged();
        ExportReportCommand.RaiseCanExecuteChanged();
        CompareCopyCommand.RaiseCanExecuteChanged();
    }

    public async Task CompareCopyAsync()
    {
        if (!CanCompareCopy) return;
        var directory = _dialogs!.ChooseComparisonDirectory();
        if (directory is null || !CanCompareCopy || Report is not { } report) return;
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        var revision = _revision;
        IsBusy = true; ComparisonStatus = ""; ComparisonIssues = [];
        Status = "Сравнение полной копии пакета…"; UpdateState();
        try
        {
            var result = await Task.Run(() => _integrity.Compare(report, directory, cancellation.Token), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (revision != _revision) return;
            ComparisonIssues = result.Issues;
            ComparisonStatus = $"{directory}: проверено {result.CheckedCount}, совпало {result.MatchingCount}, проблем {result.Issues.Count}.";
            Status = result.Passed ? "Копия совпадает с проверенным составом по SHA-256." : "Сравнение завершено. Посмотрите найденные проблемы.";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { Status = revision == _revision ? "Сравнение отменено." : "Настройки изменились. Проверьте состав повторно."; }
        catch (Exception ex) { Status = $"Не удалось сравнить копию: {ex.Message}"; }
        finally { IsBusy = false; _cancellation = null; UpdateState(); }
    }

    private void ExportReport()
    {
        if (Report is not { } report || _scannedProject is not { } project || _dialogs is null || IsBusy) return;
        var revision = _revision;
        var path = _dialogs.ChooseInventoryReportOutput();
        if (path is null || revision != _revision) return;
        try
        {
            new PackageInventoryReportService().Save(path, project, report, _scannedAt);
            ExportStatus = $"Отчёт сохранён: {path}";
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            ExportStatus = "Не удалось сохранить отчёт.";
            _dialogs.ShowError($"Не удалось сохранить отчёт о составе.\n{ex.Message}");
        }
        OnPropertyChanged(nameof(ExportStatus));
    }
}
