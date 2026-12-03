using Parley.Core;
using Parley.Core.Claude;

namespace Parley.ConsoleHost;

internal sealed class ClaudeConsoleBackend(
    IProcessRunner runner, IClaudeInteractiveHost interactive, ISecretStore secrets) : IConsoleBackend
{
    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        try
        {
            var action = args.Length > 0 ? args[0] : null;
            if (action is "login" or "logout" or "setup-token" or "status")
            {
                var switches = args[1..];
                var authentication = ClaudeConsoleOptions.Parse(switches);
                return await AuthAsync(action, authentication, cancellationToken);
            }

            var options = ClaudeConsoleOptions.Parse(args);
            if (string.IsNullOrWhiteSpace(options.Prompt))
            {
                throw new ArgumentException("Supply a Claude prompt.");
            }

            var backend = new ClaudeCodeBackend(runner, options.Backend, secrets);
            var host = new ConsoleAgentHost(Console.Out);
            var id = Guid.NewGuid();
            var context = new SessionContext(id, options.Directory, options.Resume);
            var request = new TurnRequest(options.Prompt, context, options.Mode);
            return await host.RunAsync(backend, request, cancellationToken);
        }
        catch (ArgumentException)
        {
            await Console.Error.WriteLineAsync("Usage: parley run claude [options] <prompt|login|logout|setup-token|status>.");
            return 2;
        }
        catch (Exception error) when (error is AgentBackendException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            await Console.Error.WriteLineAsync("Claude setup or authentication failed.");
            return 1;
        }
    }

    public async Task<int> ContractAsync(string[] args, CancellationToken cancellationToken)
    {
        try
        {
            var options = ClaudeConsoleOptions.Parse(args);
            if (options.Prompt.Length != 0 || options.Resume is not null || options.Mode != PermissionMode.Manual)
            {
                throw new ArgumentException("The Claude contract uses fixed prompts in a fresh manual session.");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            var contract = new ClaudeContract(runner, secrets);
            var passed = await contract.RunAsync(options, timeout.Token);
            cancellationToken.ThrowIfCancellationRequested();
            return passed ? 0 : 1;
        }
        catch (ArgumentException)
        {
            await Console.Error.WriteLineAsync("Usage: parley contract claude [options].");
            return 2;
        }
        catch (Exception error) when (error is AgentBackendException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            await Console.Error.WriteLineAsync("Claude contract setup failed.");
            return 1;
        }
    }

    private async Task<int> AuthAsync(string action, ClaudeConsoleOptions options, CancellationToken token)
    {
        if (options.Prompt.Length != 0)
        {
            throw new ArgumentException("An authentication command takes options only.");
        }

        var commands = new ClaudeAuthCommands(runner, interactive, options.Backend);
        if (action == "status")
        {
            var status = await commands.GetStatusAsync(options.Directory, secrets, token);
            await Console.Out.WriteLineAsync(status.LoggedIn ? "Claude is signed in." : "Claude is signed out.");
            return status.LoggedIn ? 0 : 1;
        }

        var command = action switch
        {
            "login" => ClaudeAuthAction.Login,
            "logout" => ClaudeAuthAction.Logout,
            _ => ClaudeAuthAction.SetupToken
        };
        return await commands.RunInteractiveAsync(command, options.Directory, token);
    }
}
