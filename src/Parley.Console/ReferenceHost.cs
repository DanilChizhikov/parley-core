using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed class ReferenceHost(TextWriter output, bool approve) : ISessionHost
{
    public async ValueTask PublishAsync(SessionEvent message)
    {
        switch (message)
        {
            case BackendEventReceived { Event: TextDelta delta }:
                await output.WriteAsync(delta.Text);
                break;
            case ApprovalRequested request:
                await output.WriteLineAsync();
                await output.WriteLineAsync($"Approval requested for {request.Call.Name}.");
                break;
            case BackendEventReceived { Event: ToolCompleted result }:
                await output.WriteLineAsync(result.Result);
                break;
            case TurnFinished finished:
                await output.WriteLineAsync($"Turn {finished.Status}.");
                break;
        }
    }

    public ValueTask<ApprovalDecision> RequestApprovalAsync(
        ApprovalRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var decision = new ApprovalDecision(approve);
        return ValueTask.FromResult(decision);
    }
}
