using System.Text;
using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed class CodexConsoleHost(bool interactive, CancellationTokenSource? cancelOnText = null) : ISessionHost
{
    private readonly StringBuilder _contractText = new();

    public string ContractText => _contractText.ToString();
    public bool RecordContractText { get; init; }
    public bool ReceivedText { get; private set; }
    public int DeniedApprovals { get; private set; }

    public async ValueTask PublishAsync(SessionEvent message)
    {
        switch (message)
        {
            case BackendEventReceived { Event: TextDelta delta } when !string.IsNullOrWhiteSpace(delta.Text):
                ReceivedText = true;
                if (RecordContractText)
                {
                    _contractText.Append(delta.Text);
                }

                await Console.Out.WriteAsync(delta.Text);
                await Console.Out.FlushAsync();
                cancelOnText?.Cancel();
                break;
            case BackendEventReceived { Event: BackendSessionStarted started }:
                await Console.Error.WriteLineAsync($"Codex thread {started.BackendSessionId}");
                break;
            case TurnFinished finished:
                var code = finished.ErrorCode is null ? string.Empty : $" ({finished.ErrorCode})";
                await Console.Out.WriteLineAsync($"\nTurn {finished.Status}{code}.");
                break;
        }
    }

    public async ValueTask<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!interactive || Console.IsInputRedirected)
        {
            DeniedApprovals++;
            await Console.Error.WriteLineAsync($"Denied Codex request for {request.Call.Name}.");
            return new ApprovalDecision(false);
        }

        await Console.Error.WriteLineAsync($"\nCodex requests {request.Call.Name}\n{request.Call.ArgumentsJson}");
        var isQuestion = request.Call.Name == "AskUserQuestion";
        var prompt = isQuestion ? "Enter an answer (empty to decline)." : "Enter yes to approve or anything else to decline.";
        await Console.Error.WriteLineAsync(prompt);
        var read = Task.Run(Console.ReadLine, cancellationToken);
        var answer = await read.WaitAsync(cancellationToken);
        var allowed = isQuestion ? !string.IsNullOrWhiteSpace(answer) : answer == "yes";
        return new ApprovalDecision(allowed, Message: isQuestion ? answer : null);
    }
}
