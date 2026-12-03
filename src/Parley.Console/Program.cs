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
    if (args.Length > 0 && args[0] == "session")
    {
        return await ConsoleSessionCommands.RunAsync(args[1..], cancellation.Token);
    }

    if (args.Length > 0 && args[0] is "run" or "contract")
    {
        var backends = BackendRegistration.Create();
        if (args.Length < 2 || !backends.TryGetValue(args[1], out var selected))
        {
            var available = backends.Count == 0 ? "none" : string.Join(", ", backends.Keys);
            Console.Error.WriteLine($"Usage: parley <run|contract> <backend> [options]. Available backends: {available}.");
            return 2;
        }

        var options = args[2..];
        return args[0] == "run"
            ? await selected.RunAsync(options, cancellation.Token)
            : await selected.ContractAsync(options, cancellation.Token);
    }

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
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    return 130;
}
finally
{
    Console.CancelKeyPress -= cancel;
}
