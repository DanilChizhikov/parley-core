using System.ComponentModel;
using System.Text;
using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed class CodexConsoleAuth(IProcessRunner runner)
{
    public async Task<int> RunAsync(string[] args, CancellationToken token)
    {
        if (args.Length == 0)
        {
            throw new ArgumentException("A Codex authentication action is required.");
        }

        try
        {
            return args[0] is "key-store" or "key-status" or "key-delete"
                ? await RunSecretCommandAsync(args, token)
                : await RunNativeCommandAsync(args, token);
        }
        catch (Exception exception) when (exception is Win32Exception or IOException or InvalidOperationException or PlatformNotSupportedException)
        {
            Console.Error.WriteLine("Could not complete the Codex authentication action.");
            return 1;
        }
    }

    private async Task<int> RunNativeCommandAsync(string[] args, CancellationToken token)
    {
        if (args.Length != 1 && (args.Length != 3 || args[1] != "--cli" || string.IsNullOrWhiteSpace(args[2])))
        {
            throw new ArgumentException("Unsupported Codex authentication options.");
        }

        string[] command = args[0] switch
        {
            "login" => ["login"],
            "device-login" => ["login", "--device-auth"],
            "status" => ["login", "status"],
            "logout" => ["logout"],
            _ => throw new ArgumentException("Unsupported Codex authentication action.")
        };
        var executable = args.Length == 3 ? args[2] : "codex";
        var directory = Environment.CurrentDirectory;
        var request = new ProcessRequest(executable, command, directory);
        await using var process = await runner.StartAsync(request, token);
        await process.StandardInput.DisposeAsync();
        var stdout = Console.OpenStandardOutput();
        var stderr = Console.OpenStandardError();
        var read = process.StandardOutput.CopyToAsync(stdout, token);
        var readError = process.StandardError.CopyToAsync(stderr, token);
        var exit = process.WaitForExitAsync(token).AsTask();
        await Task.WhenAll(read, readError, exit);
        return await exit;
    }

    private async Task<int> RunSecretCommandAsync(string[] args, CancellationToken token)
    {
        if (args.Length != 2 || string.IsNullOrWhiteSpace(args[1]))
        {
            throw new ArgumentException("A secret store reference is required.");
        }

        var store = OsSecretStore.Create(runner);
        var name = args[1];
        switch (args[0])
        {
            case "key-store":
                var key = await ReadKeyAsync(token);
                if (string.IsNullOrWhiteSpace(key))
                {
                    throw new ArgumentException("An API key is required.");
                }

                await store.SetAsync(name, key, token);
                return 0;
            case "key-status":
                var value = await store.GetAsync(name, token);
                var exists = !string.IsNullOrWhiteSpace(value);
                Console.Out.WriteLine(exists ? "API key is stored." : "API key is missing.");
                return exists ? 0 : 1;
            default:
                await store.DeleteAsync(name, token);
                return 0;
        }
    }

    private static async Task<string?> ReadKeyAsync(CancellationToken token)
    {
        if (Console.IsInputRedirected)
        {
            return await Console.In.ReadLineAsync(token);
        }

        Console.Error.WriteLine("Enter the API key.");
        var read = Task.Run(() => ReadTerminalKey(token), token);
        return await read.WaitAsync(token);
    }

    private static string ReadTerminalKey(CancellationToken token)
    {
        var buffer = new StringBuilder();
        while (!token.IsCancellationRequested)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                return buffer.ToString();
            }

            if (key.Key == ConsoleKey.Backspace && buffer.Length > 0)
            {
                buffer.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
            {
                buffer.Append(key.KeyChar);
            }
        }

        throw new OperationCanceledException(token);
    }
}
