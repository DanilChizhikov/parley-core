using System.Text;
using System.Text.Json;
using Parley.Core;
using Parley.Core.OpenAi;

namespace Parley.ConsoleHost;

internal sealed class OpenAiConsoleContract(OpenAiCompatibleOptions options, HttpClient client)
{
    private const string Marker = "PARLEY_CONTRACT_42";
    private const string TextPrompt = "Reply with exactly this plain text: " + Marker;
    private const string ToolPrompt = "Call the echo tool once with text set to " + Marker + ". Wait for the tool result and then respond in plain text without calling it again.";
    private const string CancellationPrompt = "Count each integer from 1 through 300 in plain text, one per line. Start with 1.";

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var text = await ProbeAsync((TextPrompt, null), false, (cancellationToken, null));
        if (text.Finished.Status != TurnStatus.Completed || !text.Host.Text.ToString().Contains(Marker, StringComparison.Ordinal))
        {
            return Fail("streamed text", text.Finished);
        }

        var echo = new Echo();
        var allowed = await ProbeAsync((ToolPrompt, echo), true, (cancellationToken, null));
        if (allowed.Finished.Status != TurnStatus.Completed || allowed.Host.Approvals == 0 || !allowed.Host.Echoed || echo.Calls != 1)
        {
            return Fail("approved echo", allowed.Finished);
        }

        var deniedEcho = new Echo();
        var denied = await ProbeAsync((ToolPrompt, deniedEcho), false, (cancellationToken, null));
        if (denied.Finished.Status != TurnStatus.Completed || denied.Host.Approvals == 0
            || !denied.Host.ToolError || deniedEcho.Calls != 0)
        {
            return Fail("denied echo", denied.Finished);
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var interrupted = await ProbeAsync((CancellationPrompt, null), false, (cancel.Token, cancel));
        cancellationToken.ThrowIfCancellationRequested();
        if (interrupted.Finished.Status != TurnStatus.Cancelled || interrupted.Host.Text.Length == 0)
        {
            return Fail("active stream cancellation", interrupted.Finished);
        }

        Console.WriteLine("OpenAI-compatible API contract passed.");
        return 0;
    }

    private async Task<(TurnFinished Finished, ContractHost Host)> ProbeAsync(
        (string Prompt, IOpenAiToolExecutor? Tools) probe, bool approve,
        (CancellationToken Token, CancellationTokenSource? Interrupt) cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        var duration = TimeSpan.FromSeconds(90);
        timeout.CancelAfter(duration);
        var host = new ContractHost(approve, cancellation.Interrupt);
        var backend = OpenAiConsoleBackend.CreateBackend(options, client, probe.Tools);
        await using var session = new AgentSession(backend, host);
        var context = OpenAiConsoleBackend.CreateSessionContext();
        var request = new TurnRequest(probe.Prompt, context);
        var finished = await session.RunTurnAsync(request, timeout.Token);
        return (finished, host);
    }

    private static int Fail(string stage, TurnFinished result)
    {
        Console.Error.WriteLine($"OpenAI-compatible API contract failed during {stage} ({result.Status}, {result.ErrorCode ?? "none"}).");
        return 1;
    }

    private sealed class ContractHost(bool approve, CancellationTokenSource? interrupt) : ISessionHost
    {
        public StringBuilder Text { get; } = new();
        public int Approvals { get; private set; }
        public bool Echoed { get; private set; }
        public bool ToolError { get; private set; }

        public ValueTask PublishAsync(SessionEvent message)
        {
            switch (message)
            {
                case BackendEventReceived { Event: TextDelta delta } when delta.Text.Length > 0:
                    Text.Append(delta.Text);
                    interrupt?.Cancel();
                    break;
                case BackendEventReceived { Event: ToolCompleted completed }:
                    Echoed |= !completed.IsError && completed.Result == Marker;
                    ToolError |= completed.IsError;
                    break;
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<ApprovalDecision> RequestApprovalAsync(
            ApprovalRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Approvals++;
            var decision = new ApprovalDecision(approve);
            return ValueTask.FromResult(decision);
        }
    }

    private sealed class Echo : IOpenAiToolExecutor
    {
        public int Calls { get; private set; }

        public IReadOnlyList<OpenAiToolDescriptor> Tools { get; } =
        [
            new("echo", "Returns the supplied text unchanged.",
                """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""")
        ];

        public ValueTask<ToolCompleted> ExecuteAsync(ToolCall call, SessionContext session, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            using var arguments = JsonDocument.Parse(call.ArgumentsJson);
            var found = arguments.RootElement.TryGetProperty("text", out var value);
            var text = found && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var result = new ToolCompleted(call.Id, text ?? "Expected text.", text is null);
            return ValueTask.FromResult(result);
        }
    }
}
