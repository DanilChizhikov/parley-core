using Parley.Core;
using Parley.Core.Codex;

namespace Parley.ConsoleHost;

internal sealed class CodexConsoleBackend(IProcessRunner runner) : IConsoleBackend
{
    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        try
        {
            if (args.Length > 0 && args[0] == "auth")
            {
                var auth = new CodexConsoleAuth(runner);
                return await auth.RunAsync(args[1..], cancellationToken);
            }

            var options = CodexConsoleOptions.Parse(args);
            if (string.IsNullOrWhiteSpace(options.Prompt) || !Directory.Exists(options.Directory) ||
                (options.Resume is not null && options.KeyName is not null))
            {
                return Usage();
            }

            var host = new CodexConsoleHost(options.Interactive);
            var turn = new ConsoleTurn(options, options.Prompt, host);
            var result = await ExecuteAsync(turn, cancellationToken);
            return ExitCode(result);
        }
        catch (ArgumentException)
        {
            return Usage();
        }
    }

    public async Task<int> ContractAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args.Length == 0 || args[0] != "--real")
        {
            Console.Error.WriteLine("Use contract codex --real to run against an authorized Codex account.");
            return 2;
        }

        try
        {
            var options = CodexConsoleOptions.Parse(args[1..]);
            if (options.Mode != PermissionMode.Manual || options.Interactive || options.Resume is not null ||
                options.Prompt.Length > 0 || !Directory.Exists(options.Directory))
            {
                return Usage();
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            var success = await VerifyStreamingAsync(options, timeout.Token)
                && await VerifyDenialAsync(options, timeout.Token)
                && await VerifyCancellationAsync(options, timeout.Token);
            cancellationToken.ThrowIfCancellationRequested();
            Console.Out.WriteLine(success ? "Codex contract passed." : "Codex contract failed.");
            return success ? 0 : 1;
        }
        catch (ArgumentException)
        {
            return Usage();
        }
    }

    private async Task<bool> VerifyStreamingAsync(CodexConsoleOptions options, CancellationToken token)
    {
        const string expected = "PARLEY_CODEX_READY";
        const string prompt = "Reply with exactly PARLEY_CODEX_READY. Do not call tools.";
        var host = new CodexConsoleHost(false) { RecordContractText = true };
        var turn = new ConsoleTurn(options, prompt, host);
        var result = await ExecuteAsync(turn, token);
        return result.Status == TurnStatus.Completed && host.ContractText.Trim() == expected;
    }

    private async Task<bool> VerifyDenialAsync(CodexConsoleOptions options, CancellationToken token)
    {
        const string prompt = "Request approval to run a shell command that creates a local file named parley-codex-contract.tmp. If approval is denied, do not retry or use another tool. Reply with DENIED.";
        var host = new CodexConsoleHost(false) { RecordContractText = true };
        var turn = new ConsoleTurn(options, prompt, host);
        var result = await ExecuteAsync(turn, token);
        return result.Status == TurnStatus.Completed && host.DeniedApprovals > 0 &&
            host.ContractText.Contains("DENIED", StringComparison.Ordinal);
    }

    private async Task<bool> VerifyCancellationAsync(CodexConsoleOptions options, CancellationToken token)
    {
        const string prompt = "Write a long numbered list of at least 100 facts about arithmetic. Do not call tools.";
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var host = new CodexConsoleHost(false, cancellation);
        var turn = new ConsoleTurn(options, prompt, host);
        var result = await ExecuteAsync(turn, cancellation.Token);
        return result.Status == TurnStatus.Cancelled && host.ReceivedText && !token.IsCancellationRequested;
    }

    private async Task<TurnFinished> ExecuteAsync(ConsoleTurn turn, CancellationToken token)
    {
        var options = turn.Options;
        CodexApiKey? profile = null;
        if (options.KeyName is not null)
        {
            var store = OsSecretStore.Create(runner);
            var home = new CodexTemporaryHome();
            profile = new CodexApiKey(options.KeyName, store, home);
        }

        var configuration = new CodexOptions(options.Executable, options.Model, profile);
        var backend = new CodexBackend(runner, configuration);
        await using var session = new AgentSession(backend, turn.Host);
        var id = Guid.NewGuid();
        var context = new SessionContext(id, options.Directory, options.Resume);
        var request = new TurnRequest(turn.Prompt, context, options.Mode);
        return await turn.Host.Plan.RunAsync(session, request, token);
    }

    private static int ExitCode(TurnFinished result)
    {
        return result.Status switch { TurnStatus.Completed => 0, TurnStatus.Cancelled => 130, _ => 1 };
    }

    private static int Usage()
    {
        Console.Error.WriteLine("Usage: run codex [--cli path] [--cwd path] [--model id] [--resume id] [--key-ref name] [--mode manual|accept-edits|plan] [--interactive] -- prompt");
        Console.Error.WriteLine("       run codex auth login|device-login|status|logout [--cli path]");
        Console.Error.WriteLine("       run codex auth key-store|key-status|key-delete name");
        Console.Error.WriteLine("       contract codex --real [--cli path] [--cwd path] [--model id] [--key-ref name]");
        return 2;
    }

    private sealed record ConsoleTurn(CodexConsoleOptions Options, string Prompt, CodexConsoleHost Host);
}
