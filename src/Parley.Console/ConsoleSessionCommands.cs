using Newtonsoft.Json;
using Parley.Core;

namespace Parley.ConsoleHost;

internal static class ConsoleSessionCommands
{
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        try
        {
            if (args is ["create", var root, var cwd, _, ..])
            {
                var prompt = string.Join(' ', args[3..]);
                var request = new CreateRequest(root, cwd, prompt);
                return await CreateAsync(request, cancellationToken);
            }

            if (args is ["history", var projectRoot, var id] && Guid.TryParse(id, out var sessionId))
            {
                var store = new FileSessionStore(projectRoot);
                await store.OpenAsync(sessionId, cancellationToken);
                await foreach (var entry in store.ReadHistoryAsync(sessionId, cancellationToken: cancellationToken))
                {
                    var json = JsonConvert.SerializeObject(entry.Record);
                    await Console.Out.WriteLineAsync(json);
                }

                return 0;
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or SessionPersistenceException)
        {
            Console.Error.WriteLine("Could not access the session transcript.");
            return 1;
        }

        Console.Error.WriteLine("Usage: parley session create <project-root> <cwd> <prompt> | session history <project-root> <session-id>");
        return 2;
    }

    private static async Task<int> CreateAsync(CreateRequest request, CancellationToken cancellationToken)
    {
        var store = new FileSessionStore(request.Root);
        var cwd = Path.GetFullPath(request.WorkingDirectory);
        var capabilities = new SessionCapabilitySnapshot(["describe_session"], ["approvals"]);
        var configuration = new SessionCreateRequest(cwd, "reference", capabilities);
        var metadata = await store.CreateAsync(configuration, cancellationToken);
        await Console.Out.WriteLineAsync($"Session {metadata.Id:D}");
        var backend = new ReferenceBackend();
        var host = new ReferenceHost(Console.Out, false);
        var binding = new SessionBinding(store, metadata);
        await using var session = new AgentSession(backend, host, binding);
        var context = metadata.CreateContext();
        var turnRequest = new TurnRequest(request.Prompt, context);
        var result = await session.RunTurnAsync(turnRequest, cancellationToken);
        return result.Status switch
        {
            TurnStatus.Completed => 0,
            TurnStatus.Cancelled => 130,
            _ => 1
        };
    }

    private sealed record CreateRequest(string Root, string WorkingDirectory, string Prompt);
}
