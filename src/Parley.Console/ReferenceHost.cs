using Parley.Core;
using Parley.Core.Claude;
using Parley.Core.Codex;

namespace Parley.ConsoleHost;

internal sealed class ReferenceHost(TextWriter output, bool approve, TextReader? input = null) : ISessionHost
{
    internal ConsolePlanReview Plan { get; } = new();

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
            case BackendEventReceived { Event: CodexPlanUpdated plan }:
                await ConsolePlanReview.PrintStepsAsync(output, plan);
                break;
            case BackendEventReceived { Event: BackendNotice { Code: ClaudeMissingSession.Code } notice }:
                await output.WriteLineAsync(notice.Message);
                break;
            case TurnLivenessChanged changed:
                await output.WriteLineAsync($"Turn {changed.State}.");
                break;
            case TurnFinished finished:
                var code = finished.ErrorCode is null ? string.Empty : $" ({finished.ErrorCode})";
                await output.WriteLineAsync($"Turn {finished.Status}{code}.");
                break;
        }
    }

    public async ValueTask<ApprovalDecision> RequestApprovalAsync(
        ApprovalRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Call.IsPlanReview)
        {
            if (input is null)
            {
                return new ApprovalDecision(false);
            }

            var console = (Output: output, Read: (Func<CancellationToken, ValueTask<string?>>)input.ReadLineAsync);
            return await Plan.ReviewAsync(request, console, cancellationToken);
        }

        if (input is null)
        {
            return new ApprovalDecision(approve);
        }

        if (request.Call.Name == ConsoleSessionTools.AskUser)
        {
            await output.WriteLineAsync(request.Call.ArgumentsJson);
            var response = await input.ReadLineAsync(cancellationToken);
            var supplied = !string.IsNullOrWhiteSpace(response);
            return new ApprovalDecision(supplied, Message: supplied ? response : null);
        }

        var answer = await input.ReadLineAsync(cancellationToken);
        var allowed = string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase);
        return new ApprovalDecision(allowed);
    }
}
