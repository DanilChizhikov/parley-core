using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed class ReferenceBackend : IAgentBackend
{
    public async Task RunTurnAsync(TurnRequest request, IAgentSink sink, CancellationToken cancellationToken)
    {
        var prefix = new TextDelta("Echo: ");
        await sink.PublishAsync(prefix, cancellationToken);
        var text = new TextDelta(request.Prompt);
        await sink.PublishAsync(text, cancellationToken);

        var call = new ToolCall("reference", "describe_session", "{}");
        var started = new ToolStarted(call);
        await sink.PublishAsync(started, cancellationToken);
        var decision = await sink.RequestApprovalAsync(call, cancellationToken);
        var description = decision.Allowed ? "Reference session is active." : "Tool declined.";
        var completed = new ToolCompleted(call.Id, description);
        await sink.PublishAsync(completed, cancellationToken);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
