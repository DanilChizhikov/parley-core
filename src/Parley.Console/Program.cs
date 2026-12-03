using Parley.ConsoleHost;
using Parley.Core;

var approve = args.Length > 0 && args[0] == "--approve";
var promptArguments = approve ? args[1..] : args;
var prompt = promptArguments.Length == 0 ? "hello" : string.Join(' ', promptArguments);

using var cancellation = new CancellationTokenSource();
ConsoleCancelEventHandler cancel = (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};
Console.CancelKeyPress += cancel;

try
{
    var backend = new ReferenceBackend();
    var host = new ReferenceHost(Console.Out, approve);
    await using var session = new AgentSession(backend, host);
    var sessionId = Guid.NewGuid();
    var context = new SessionContext(sessionId, Environment.CurrentDirectory);
    var request = new TurnRequest(prompt, context);
    var result = await session.RunTurnAsync(request, cancellation.Token);
    return result.Status switch
    {
        TurnStatus.Completed => 0,
        TurnStatus.Cancelled => 130,
        _ => 1
    };
}
finally
{
    Console.CancelKeyPress -= cancel;
}
