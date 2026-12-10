using System.Collections.ObjectModel;
using System.IO;
using InstallerBuilder.App.Infrastructure;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;

namespace InstallerBuilder.App.ViewModels;

public sealed class BuildViewModel : ObservableObject
{
    private readonly Func<ProjectDocument> _snapshot;
    private readonly IProjectDialogs _dialogs;
    private readonly IInstallerBuildEngine _engine;
    private readonly ProjectValidationService _validator = new();
    private readonly List<string> _log = [];
    private CancellationTokenSource? _cancellation;
    private int _revision;
    private int _validatedRevision = -1;
    private long _operation;
    private ProjectValidationReport? _report;

    public BuildViewModel(Func<ProjectDocument> snapshot, IProjectDialogs dialogs, IInstallerBuildEngine? engine = null)
    {
        _snapshot = snapshot;
        _dialogs = dialogs;
        _engine = engine ?? new UnavailableInstallerBuildEngine();
        ValidateCommand = new AsyncRelayCommand(ValidateAsync, () => !IsBusy);
        BuildCommand = new AsyncRelayCommand(BuildAsync, () => CanBuild);
        CancelCommand = new RelayCommand(Cancel, () => IsBusy && _cancellation?.IsCancellationRequested == false);
        ExportLogCommand = new RelayCommand(ExportLog, () => !IsBusy && _log.Count > 0);
        AppendLog(EngineStatus);
    }

    public ObservableCollection<ValidationIssue> Issues { get; } = [];
    public bool IsBusy { get; private set; }
    public bool IsIdle => !IsBusy;
    public bool IsValidationCurrent => _report is not null && _validatedRevision == _revision;
    public bool CanBuild => !IsBusy && _engine.IsAvailable && IsValidationCurrent && !_report!.HasErrors;
    public string EngineStatus => _engine.IsAvailable ? $"Модуль сборки: {_engine.Name}" : "Создание установщика пока недоступно: модуль сборки не подключён.";
    public string ValidationSummary => _report is null ? "Проект ещё не проверен." :
        !IsValidationCurrent ? "Настройки изменились. Проверьте проект повторно." :
        $"Ошибок: {_report.ErrorCount}. Предупреждений: {_report.WarningCount}.";
    public string Status { get; private set; } = "Нажмите «Проверить проект», чтобы увидеть, что ещё нужно заполнить.";
    public string LogText => string.Join(Environment.NewLine, _log);
    public double ProgressPercent { get; private set; }
    public bool IsIndeterminate { get; private set; }
    public AsyncRelayCommand ValidateCommand { get; }
    public AsyncRelayCommand BuildCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand ExportLogCommand { get; }

    public void Invalidate()
    {
        _revision++;
        UpdateState();
    }

    public Task ValidateAsync() => RunAsync(build: false);
    public Task BuildAsync() => RunAsync(build: true);

    public void Cancel()
    {
        if (!IsBusy || _cancellation?.IsCancellationRequested != false) return;
        _cancellation.Cancel();
        Status = "Запрошена отмена. Ожидание завершения операции…";
        AppendLog(Status);
        UpdateState();
    }

    private async Task RunAsync(bool build)
    {
        if (IsBusy) return;
        if (build && !_engine.IsAvailable)
        {
            Status = EngineStatus;
            AppendLog(Status);
            UpdateState();
            return;
        }
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        var token = cancellation.Token;
        var revision = _revision;
        var operation = ++_operation;
        IsBusy = true;
        IsIndeterminate = true;
        ProgressPercent = 0;
        _validatedRevision = -1;
        Status = "Проверка проекта…";
        AppendLog(Status);
        UpdateState();
        try
        {
            // Движок и проверка получают независимую копию, не живые поля формы.
            var snapshot = _snapshot();
            var report = await Task.Run(() => _validator.Validate(snapshot, token), token);
            token.ThrowIfCancellationRequested();
            _report = report;
            Issues.Clear();
            foreach (var issue in report.Issues) Issues.Add(issue);
            if (revision != _revision)
            {
                Status = "Проект изменился во время проверки. Запустите проверку повторно.";
                AppendLog(Status);
                return;
            }
            _validatedRevision = revision;
            foreach (var issue in report.Issues) AppendLog($"{issue.SeverityLabel} [{issue.Code}] {issue.Section}: {issue.Message}");
            Status = report.HasErrors ? "Исправьте ошибки проекта и повторите проверку." : "Проверка завершена. Дополнительные проверки файлов и совместимости выполняет движок сборки.";
            AppendLog(ValidationSummary);
            if (!build || report.HasErrors) return;

            var output = _dialogs.ChooseInstallerOutput();
            if (output is null) { Status = "Сборка отменена: выходной файл не выбран."; AppendLog(Status); return; }
            if (!Path.IsPathFullyQualified(output) || !Path.GetExtension(output).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Для установщика нужен полный путь к файлу .exe.");
            output = Path.GetFullPath(output);
            var relative = Path.GetRelativePath(snapshot.SourceDirectory, output);
            if (relative != ".." && !relative.StartsWith("..\\") && !Path.IsPathRooted(relative))
                throw new InvalidDataException("Сохраните установщик вне исходной папки, чтобы он не попал в собственный пакет.");

            Status = "Сборка установщика…";
            AppendLog(Status);
            var progress = new Progress<InstallerBuildProgress>(update =>
            {
                if (!IsBusy || operation != _operation) return;
                if (update.Percent is double percent && double.IsFinite(percent))
                {
                    ProgressPercent = Math.Clamp(percent, 0, 100);
                    IsIndeterminate = false;
                }
                else IsIndeterminate = true;
                if (!string.IsNullOrWhiteSpace(update.Message)) AppendLog(update.Message);
                UpdateState();
            });
            var result = await _engine.BuildAsync(new(snapshot, output), progress, token);
            token.ThrowIfCancellationRequested();
            if (!Path.GetFullPath(result.OutputFile).Equals(output, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(output) || new FileInfo(output).Length == 0)
                throw new InvalidDataException("Модуль сборки не создал непустой файл по выбранному пути.");
            ProgressPercent = 100;
            Status = $"Установщик создан: {output}";
            AppendLog(Status);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Status = "Операция отменена.";
            AppendLog(Status);
        }
        catch (Exception ex)
        {
            // Ошибки стороннего движка не должны завершать приложение.
            _validatedRevision = -1;
            Status = "Операция завершилась с ошибкой. Подробности в журнале.";
            AppendLog($"Ошибка: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
            IsIndeterminate = false;
            _cancellation = null;
            UpdateState();
        }
    }

    private void ExportLog()
    {
        var path = _dialogs.ChooseLogOutput();
        if (path is null) return;
        try { File.WriteAllText(path, LogText); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            _dialogs.ShowError($"Не удалось сохранить журнал.\n{ex.Message}");
        }
    }

    private void AppendLog(string text)
    {
        _log.Add($"[{DateTime.Now:HH:mm:ss}] {text}");
        OnPropertyChanged(nameof(LogText));
    }

    private void UpdateState()
    {
        OnPropertyChanged(string.Empty);
        ValidateCommand.RaiseCanExecuteChanged();
        BuildCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        ExportLogCommand.RaiseCanExecuteChanged();
    }
}
