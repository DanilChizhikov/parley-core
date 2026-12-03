using System.Diagnostics;
using Parley.Core;
using Parley.Core.Claude;

namespace Parley.ConsoleHost;

internal sealed class ClaudeInteractiveHost : IClaudeInteractiveHost
{
    public async Task<int> RunAsync(ProcessRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(request.FileName)
        {
            UseShellExecute = false,
            WorkingDirectory = request.WorkingDirectory
        };
        for (var i = 0; i < request.Arguments.Count; i++)
        {
            start.ArgumentList.Add(request.Arguments[i]);
        }

        foreach (var entry in request.Environment)
        {
            if (entry.Value is null)
            {
                start.Environment.Remove(entry.Key);
            }
            else
            {
                start.Environment[entry.Key] = entry.Value;
            }
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Claude.");
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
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

            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
    }
}
