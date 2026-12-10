using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace InstallerBuilder.SetupStub.Services;

internal delegate bool LibraryRegistrar(string path, bool unregister, CancellationToken cancellationToken, Action started);

internal sealed class LibraryProcessStillRunningException(string message, Exception? inner = null)
    : IOException(message, inner);

internal static class LibraryProcess
{
    internal static readonly TimeSpan RegistrationTimeout = TimeSpan.FromMinutes(2);
    private const int StopTimeoutMilliseconds = 5000;

    internal static bool Run(ProcessStartInfo startInfo, TimeSpan timeout, CancellationToken cancellationToken,
        Action started, string operation)
    {
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start()) return false;
        try
        {
            // An unsuccessful or interrupted DLL call can already have changed COM state.
            started();
            process.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();
            cancellationToken.ThrowIfCancellationRequested();
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            Stop(process, operation);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"{operation}: превышено время ожидания ({timeout.TotalSeconds:0.#} с). Процесс остановлен.");
        }
        catch
        {
            Stop(process, operation);
            throw;
        }
    }

    private static void Stop(Process process, string operation)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            if (process.WaitForExit(StopTimeoutMilliseconds)) return;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or AggregateException or NotSupportedException)
        {
            // The process may have exited between HasExited and Kill. A tree failure
            // still means cleanup is uncertain even if the root process has exited.
            if (ex is not AggregateException && process.HasExited) return;
            throw StillRunning(process, operation, ex);
        }
        throw StillRunning(process, operation);
    }

    private static LibraryProcessStillRunningException StillRunning(Process process, string operation, Exception? inner = null)
        => new($"{operation}: не удалось подтвердить остановку процесса PID {process.Id}. " +
               "Файлы и резервные копии сохранены; завершите процесс перед повторной попыткой.", inner);
}
