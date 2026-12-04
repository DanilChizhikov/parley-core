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

            if (args is ["run", var resumeRoot, var resumeId, _, ..] && Guid.TryParse(resumeId, out var resumed))
            {
                return await ResumeAsync(resumeRoot, new RunRequest(resumed, args[3..]), cancellationToken);
            }

            if (args is ["takeover", var takeoverRoot, var takeoverId, var generation, _, ..] &&
                Guid.TryParse(takeoverId, out var selected) && Guid.TryParse(generation, out var expected))
            {
                var request = new RunRequest(selected, args[4..]) { Expected = new SessionLeaseInfo(selected, expected) };
                return await ResumeAsync(takeoverRoot, request, cancellationToken);
            }
        }
        catch (Exception error) when (error is SessionOwnershipException or SessionPersistenceException { InnerException: SessionOwnershipException })
        {
            Console.Error.WriteLine("Write ownership was lost.");
            return 1;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or SessionPersistenceException)
        {
            Console.Error.WriteLine("Could not access the session transcript.");
            return 1;
        }

        Console.Error.WriteLine("Usage: parley session create <root> <cwd> <prompt> | session history <root> <id> | session run <root> <id> [--interactive] <prompt> | session takeover <root> <id> <generation> [--interactive] <prompt>");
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
        var run = new RunRequest(metadata.Id, [request.Prompt]);
        return await RunTurnAsync(store, run, cancellationToken);
    }

    private static async Task<int> ResumeAsync(string root, RunRequest request, CancellationToken cancellationToken)
    {
        var store = new FileSessionStore(root);
        var metadata = await store.OpenAsync(request.Id, cancellationToken);
        if (metadata.Backend != "reference")
        {
            Console.Error.WriteLine("This command only runs reference sessions.");
            return 2;
        }

        return await RunTurnAsync(store, request, cancellationToken);
    }

    private static async Task<int> RunTurnAsync(FileSessionStore store, RunRequest request, CancellationToken cancellationToken)
    {
        var interactive = request.Arguments is ["--interactive", _, ..];
        var promptArguments = interactive ? request.Arguments[1..] : request.Arguments;
        var locks = new OperatingSystemSessionFileLocks();
        var project = new ProjectSessionStore(store, locks);
        await using var access = request.Expected is null
            ? await project.AcquireAsync(request.Id, cancellationToken)
            : await project.TakeoverAsync(request.Expected, cancellationToken);
        if (!access.IsWritable)
        {
            Console.Error.WriteLine(access.ActiveLease is { } active
                ? $"Read-only. Active session {active.SessionId:D}, generation {active.Generation:D}."
                : "The requested lease generation is no longer current.");
            return 1;
        }

        var backend = new ReferenceBackend();
        using var input = interactive ? new StreamReader(Console.OpenStandardInput(), Console.InputEncoding) : null;
        var host = new ReferenceHost(Console.Out, false, input);
        var binding = access.CreateBinding();
        await using var session = new AgentSession(backend, host, binding);
        var context = access.Metadata.CreateContext();
        var prompt = string.Join(' ', promptArguments);
        var turnRequest = new TurnRequest(prompt, context);
        var result = await session.RunTurnAsync(turnRequest, cancellationToken);
        return result.Status switch
        {
            TurnStatus.Completed => 0,
            TurnStatus.Cancelled => 130,
            _ => 1
        };
    }

    private sealed record CreateRequest(string Root, string WorkingDirectory, string Prompt);

    private sealed record RunRequest(Guid Id, string[] Arguments)
    {
        public SessionLeaseInfo? Expected { get; init; }
    }
}
