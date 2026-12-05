using System.Text;
using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed class LinuxSecretToolStore(IProcessRunner runner, string? executable) : ISecretStore
{
    private static readonly Encoding Utf8WithoutPreamble = new UTF8Encoding(false);

    public async ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken)
    {
        var command = new[] { "lookup", "--", "service", OsSecretStore.Service, "account", key };
        var result = await RunAsync(command, null, cancellationToken);
        if (result.ExitCode == 0)
        {
            return result.Output;
        }

        EnsureMissing(result);
        return null;
    }

    public async ValueTask SetAsync(string key, string value, CancellationToken cancellationToken)
    {
        var command = new[] { "store", "--label=Parley", "--", "service", OsSecretStore.Service, "account", key };
        var result = await RunAsync(command, value, cancellationToken);
        if (result.ExitCode != 0 || result.Error.Length != 0)
        {
            throw new InvalidOperationException("The OS secret store could not save the credential.");
        }
    }

    public async ValueTask DeleteAsync(string key, CancellationToken cancellationToken)
    {
        var command = new[] { "clear", "--", "service", OsSecretStore.Service, "account", key };
        var result = await RunAsync(command, null, cancellationToken);
        if (result.ExitCode != 0)
        {
            EnsureMissing(result);
        }
    }

    private async Task<CommandResult> RunAsync(string[] command, string? input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (executable is null)
        {
            throw new InvalidOperationException("The system Secret Service tool is unavailable.");
        }

        var directory = Environment.CurrentDirectory;
        var request = new ProcessRequest(executable, command, directory);
        var environment = new Dictionary<string, string?>
        {
            ["SECRET_BACKEND"] = "service",
            ["SNAP_NAME"] = null
        };
        request = request.WithEnvironment(environment);
        await using var process = await runner.StartAsync(request, cancellationToken);
        using var output = new StreamReader(process.StandardOutput, Utf8WithoutPreamble, detectEncodingFromByteOrderMarks: false);
        using var error = new StreamReader(process.StandardError);
        var stdout = output.ReadToEndAsync(cancellationToken);
        var stderr = error.ReadToEndAsync(cancellationToken);
        if (input is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(input);
            try
            {
                await process.StandardInput.WriteAsync(bytes, cancellationToken);
                await process.StandardInput.FlushAsync(cancellationToken);
            }
            finally
            {
                Array.Clear(bytes);
            }
        }

        await process.StandardInput.DisposeAsync();
        var code = await process.WaitForExitAsync(cancellationToken);
        var text = await stdout;
        var diagnostic = await stderr;
        return new CommandResult(code, text, diagnostic);
    }

    private static void EnsureMissing(CommandResult result)
    {
        var missing = result.ExitCode == 1 && string.IsNullOrWhiteSpace(result.Error);
        if (!missing)
        {
            throw new InvalidOperationException("The OS secret store could not access the credential.");
        }
    }

    private sealed record CommandResult(int ExitCode, string Output, string Error);
}
