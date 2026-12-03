using System.Text;
using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed class KeychainCommandStore(IProcessRunner runner, bool macOs) : ISecretStore
{
    public async ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken)
    {
        var command = macOs
            ? new[] { "find-generic-password", "-s", OsSecretStore.Service, "-a", Account(key), "-w" }
            : new[] { "lookup", "service", OsSecretStore.Service, "account", key };
        var result = await RunAsync(command, null, cancellationToken);
        if (result.ExitCode == 0)
        {
            return result.Output.TrimEnd('\r', '\n');
        }

        EnsureMissing(result);
        return null;
    }

    public async ValueTask SetAsync(string key, string value, CancellationToken cancellationToken)
    {
        var command = macOs
            ? new[] { "-i" }
            : new[] { "store", "--label=Parley", "service", OsSecretStore.Service, "account", key };
        var input = macOs ? MacStoreInput(key, value) : value;
        var result = await RunAsync(command, input, cancellationToken);
        if (result.ExitCode != 0 || result.Error.Length != 0)
        {
            throw new InvalidOperationException("The OS secret store could not save the credential.");
        }
    }

    public async ValueTask DeleteAsync(string key, CancellationToken cancellationToken)
    {
        var command = macOs
            ? new[] { "delete-generic-password", "-s", OsSecretStore.Service, "-a", Account(key) }
            : new[] { "clear", "service", OsSecretStore.Service, "account", key };
        var result = await RunAsync(command, null, cancellationToken);
        if (result.ExitCode != 0)
        {
            EnsureMissing(result);
        }
    }

    private async Task<CommandResult> RunAsync(string[] command, string? input, CancellationToken cancellationToken)
    {
        var tool = macOs ? "/usr/bin/security" : "secret-tool";
        var directory = Environment.CurrentDirectory;
        var request = new ProcessRequest(tool, command, directory);
        await using var process = await runner.StartAsync(request, cancellationToken);
        using var output = new StreamReader(process.StandardOutput);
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

    private void EnsureMissing(CommandResult result)
    {
        var missing = macOs
            ? result.ExitCode == 44
            : result.ExitCode == 1 && string.IsNullOrWhiteSpace(result.Error);
        if (!missing)
        {
            throw new InvalidOperationException("The OS secret store could not access the credential.");
        }
    }

    private static string MacStoreInput(string key, string value)
    {
        var account = Account(key);
        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            var hex = Convert.ToHexString(bytes);
            return $"add-generic-password -U -s {OsSecretStore.Service} -a {account} -l Parley-{account} -X {hex}\n";
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    private static string Account(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        for (var i = 0; i < key.Length; i++)
        {
            var character = key[i];
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('/' or '-' or '_'))
            {
                throw new ArgumentException("Invalid credential reference.", nameof(key));
            }
        }

        return key;
    }

    private sealed record CommandResult(int ExitCode, string Output, string Error);
}
