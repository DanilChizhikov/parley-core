using System.Diagnostics;
using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed class ConsoleRunningProcess(Process process) : IRunningProcess
{
    private int _disposed;

    public Stream StandardInput { get; } = process.StandardInput.BaseStream;

    public Stream StandardOutput { get; } = process.StandardOutput.BaseStream;

    public Stream StandardError { get; } = process.StandardError.BaseStream;

    public async ValueTask<int> WaitForExitAsync(CancellationToken cancellationToken)
    {
        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode;
    }

    public async ValueTask TerminateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
        }
        catch (System.ComponentModel.Win32Exception) when (process.HasExited)
        {
        }

        await process.WaitForExitAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await TerminateAsync(CancellationToken.None);
        }
        finally
        {
            using (process)
            using (StandardError)
            using (StandardOutput)
            using (StandardInput)
            {
            }
        }
    }
}
