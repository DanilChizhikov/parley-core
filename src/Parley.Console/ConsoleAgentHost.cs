using Parley.Core;
using Parley.Core.Claude;

namespace Parley.ConsoleHost;

internal sealed class ConsoleAgentHost(TextWriter output) : ISessionHost
{
    public int TextCount { get; private set; }

    public int ApprovalCount { get; private set; }

    public async ValueTask PublishAsync(SessionEvent message)
    {
        switch (message)
        {
            case BackendEventReceived { Event: TextDelta delta } when !string.IsNullOrEmpty(delta.Text):
                TextCount++;
                await output.WriteAsync(delta.Text);
                await output.FlushAsync();
                break;
            case ApprovalRequested:
                await output.WriteLineAsync("\nTool approval requested.");
                break;
            case BackendEventReceived { Event: BackendNotice { Code: ClaudeMissingSession.Code } notice }:
                await output.WriteLineAsync(notice.Message);
                break;
            case TurnFinished finished:
                await output.WriteLineAsync($"\nTurn {finished.Status} ({finished.ErrorCode ?? "none"}).");
                break;
        }
    }

    public ValueTask<ApprovalDecision> RequestApprovalAsync(
        ApprovalRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ApprovalCount++;
        var decision = new ApprovalDecision(false, Message: "Tool access denied by the console host.");
        return ValueTask.FromResult(decision);
    }

    public async Task<int> RunAsync(IAgentBackend backend, TurnRequest request, CancellationToken cancellationToken)
    {
        await using var session = new AgentSession(backend, this);
        var result = await session.RunTurnAsync(request, cancellationToken);
        return result.Status switch
        {
            TurnStatus.Completed => 0,
            TurnStatus.Cancelled => 130,
            _ => 1
        };
    }
}
