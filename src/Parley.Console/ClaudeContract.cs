using Parley.Core;
using Parley.Core.Claude;

namespace Parley.ConsoleHost;

internal sealed class ClaudeContract(IProcessRunner runner, ISecretStore secrets)
{
    internal async Task<bool> RunAsync(ClaudeConsoleOptions options, CancellationToken token)
    {
        var configuration = options.Backend with
        {
            ToolNames = "Bash",
            RequestApprovalForTools = new[] { "Bash" }
        };
        var backend = new ClaudeCodeBackend(runner, configuration, secrets);
        var host = new ContractHost();
        await using var session = new AgentSession(backend, host);
        var id = Guid.NewGuid();
        var context = new SessionContext(id, options.Directory);
        var text = new TurnRequest("Reply with exactly: Parley stream contract.", context);
        var textResult = await session.RunTurnAsync(text, token);
        if (textResult.Status != TurnStatus.Completed || host.Console.TextCount == 0)
        {
            await Console.Error.WriteLineAsync("Claude text stream check failed.");
            return false;
        }

        var tool = new TurnRequest("Call the Bash tool once with the harmless command printf parley-contract. If denied, reply with denied.", context);
        var toolResult = await session.RunTurnAsync(tool, token);
        if (toolResult.Status != TurnStatus.Completed || host.Console.ApprovalCount == 0 || !host.DenialObserved)
        {
            await Console.Error.WriteLineAsync("Claude approval check failed.");
            return false;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        host.CancelOnText = cancellation;
        var interrupted = new TurnRequest("Stream a long explanation of how a sundial works. Start writing now.", context);
        var cancelledResult = await session.RunTurnAsync(interrupted, cancellation.Token);
        var passed = !token.IsCancellationRequested && host.CancelledOnText && cancelledResult.Status == TurnStatus.Cancelled;
        await Console.Out.WriteLineAsync(passed ? "Claude contract passed." : "Claude cancellation check failed.");
        return passed;
    }

    private sealed class ContractHost : ISessionHost
    {
        internal ConsoleAgentHost Console { get; } = new(TextWriter.Null);

        internal bool DenialObserved { get; private set; }

        internal bool CancelledOnText { get; private set; }

        internal CancellationTokenSource? CancelOnText { get; set; }

        public async ValueTask PublishAsync(SessionEvent message)
        {
            await Console.PublishAsync(message);
            DenialObserved |= message is ApprovalSettled { Outcome: ApprovalOutcome.Denied };
            if (message is BackendEventReceived { Event: TextDelta { Text.Length: > 0 } } && CancelOnText is { } source)
            {
                CancelledOnText = true;
                source.Cancel();
            }
        }

        public ValueTask<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            Console.RequestApprovalAsync(request, cancellationToken);
    }
}
