using Newtonsoft.Json.Linq;
using Parley.Core;
using Parley.Core.Codex;

namespace Parley.ConsoleHost;

internal sealed class ConsolePlanReview
{
    private ApprovalDecision? _decision;

    internal async Task<TurnFinished> RunAsync(AgentSession session, TurnRequest request, CancellationToken cancellationToken)
    {
        while (true)
        {
            _decision = null;
            var result = await session.RunTurnAsync(request, cancellationToken);
            if (result.Status != TurnStatus.Completed || cancellationToken.IsCancellationRequested || _decision is not { } decision)
            {
                return result;
            }

            if (!decision.Allowed && string.IsNullOrWhiteSpace(decision.Message))
            {
                return result;
            }

            request = request with
            {
                Prompt = decision.Allowed ? "Implement the plan." : decision.Message!,
                Mode = decision.Allowed ? PermissionMode.Manual : PermissionMode.Plan,
                Session = request.Session with { BackendSessionId = null },
                Images = Array.Empty<TurnImage>()
            };
        }
    }

    internal async ValueTask<ApprovalDecision> ReviewAsync(ApprovalRequest request,
        (TextWriter Output, Func<CancellationToken, ValueTask<string?>> Read) console, CancellationToken cancellationToken)
    {
        await console.Output.WriteLineAsync();
        await PrintFinalAsync(console.Output, request);
        await console.Output.WriteLineAsync("Approve with yes, enter feedback to revise, or leave blank to decline.");
        var answer = (await console.Read(cancellationToken))?.Trim();
        cancellationToken.ThrowIfCancellationRequested();
        var approved = string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase);
        var declined = string.Equals(answer, "no", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(answer, "n", StringComparison.OrdinalIgnoreCase);
        var decision = new ApprovalDecision(approved, Message: approved || declined ? null : answer);
        _decision = decision;
        return decision;
    }

    internal static Task PrintFinalAsync(TextWriter output, ApprovalRequest request)
    {
        var arguments = JObject.Parse(request.Call.ArgumentsJson);
        return output.WriteLineAsync((string?)arguments["plan"]);
    }

    internal static async Task PrintStepsAsync(TextWriter output, CodexPlanUpdated plan)
    {
        await output.WriteLineAsync();
        if (!string.IsNullOrWhiteSpace(plan.Explanation))
        {
            await output.WriteLineAsync(plan.Explanation);
        }

        for (var i = 0; i < plan.Steps.Count; i++)
        {
            var step = plan.Steps[i];
            await output.WriteLineAsync($"[{step.Status}] {step.Text}");
        }
    }
}
