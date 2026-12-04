using Newtonsoft.Json;
using Parley.Core;
using Parley.Core.Mcp;

namespace Parley.ConsoleHost;

internal static class ConsoleSessionCommands
{
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        try
        {
            if (args is ["create", var root, var cwd, _, ..])
            {
                var options = ConsoleSessionOptions.Parse(args[3..]);
                var request = new CreateRequest(root, cwd, options);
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
                var options = ConsoleSessionOptions.Parse(args[3..]);
                var request = new RunRequest(resumeRoot, resumed, options);
                return await ResumeAsync(request, cancellationToken);
            }

            if (args is ["takeover", var takeoverRoot, var takeoverId, var generation, _, ..] &&
                Guid.TryParse(takeoverId, out var selected) && Guid.TryParse(generation, out var expected))
            {
                var options = ConsoleSessionOptions.Parse(args[4..]);
                var lease = new SessionLeaseInfo(selected, expected);
                var request = new RunRequest(takeoverRoot, selected, options) { Expected = lease };
                return await ResumeAsync(request, cancellationToken);
            }
        }
        catch (ArgumentException)
        {
            return Usage();
        }
        catch (AgentBackendException error)
        {
            Console.Error.WriteLine($"Session backend setup failed ({error.Code}).");
            return 1;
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

        return Usage();
    }

    private static int Usage()
    {
        Console.Error.WriteLine("Usage: parley session create <root> <cwd> [--backend reference|claude|codex|openai] [options] -- <prompt>");
        Console.Error.WriteLine("       parley session run <root> <id> [options] -- <prompt>");
        Console.Error.WriteLine("       parley session takeover <root> <id> <generation> [options] -- <prompt>");
        Console.Error.WriteLine("       parley session history <root> <id>");
        Console.Error.WriteLine("       MCP options: --mcp [--mcp-config <global-file>]");
        return 2;
    }

    private static async Task<int> CreateAsync(CreateRequest request, CancellationToken cancellationToken)
    {
        var store = new FileSessionStore(request.Root);
        var cwd = Path.GetFullPath(request.WorkingDirectory);
        var backend = request.Options.Backend ?? "reference";
        if (backend is not ("reference" or "claude" or "openai" or "codex") || !Directory.Exists(cwd))
        {
            return Usage();
        }

        using var http = McpTransportFactory.CreateHttpInvoker();
        var mcpRequest = new ConsoleMcpRequest(request.Root, cwd, backend, request.Options);
        await using var mcp = await ConsoleMcp.ActivateAsync(mcpRequest, http, cancellationToken);
        var capabilities = ConsoleSessionBackends.Snapshot(backend, mcp);
        var configuration = new SessionCreateRequest(cwd, backend, capabilities);
        var metadata = await store.CreateAsync(configuration, cancellationToken);
        await Console.Out.WriteLineAsync($"Session {metadata.Id:D}");
        var run = new RunRequest(request.Root, metadata.Id, request.Options) { ActivatedMcp = mcp };
        return await RunTurnAsync(store, run, cancellationToken);
    }

    private static async Task<int> ResumeAsync(RunRequest request, CancellationToken cancellationToken)
    {
        var store = new FileSessionStore(request.Root);
        return await RunTurnAsync(store, request, cancellationToken);
    }

    private static async Task<int> RunTurnAsync(FileSessionStore store, RunRequest request, CancellationToken cancellationToken)
    {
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

        var options = request.Options;
        var metadata = access.Metadata;
        if (options.Backend is not null && options.Backend != metadata.Backend)
        {
            throw new ArgumentException("The stored session has a different backend.");
        }

        if (metadata.Backend != "reference")
        {
            var expected = ConsoleSessionBackends.Snapshot(metadata.Backend);
            var builtInTools = metadata.Capabilities.Tools.Where(name => !name.StartsWith(McpHub.ToolNamePrefix, StringComparison.Ordinal));
            if (!builtInTools.SequenceEqual(expected.Tools, StringComparer.Ordinal) ||
                !metadata.Capabilities.Features.SequenceEqual(expected.Features, StringComparer.Ordinal))
            {
                throw new AgentBackendException("session_capability_mismatch", "Stored capabilities differ from the console runtime.");
            }
        }

        using var http = McpTransportFactory.CreateHttpInvoker();
        var mcpRequest = new ConsoleMcpRequest(request.Root, metadata.WorkingDirectory, metadata.Backend, options);
        await using var resumedMcp = request.ActivatedMcp is null
            ? await ConsoleMcp.ActivateAsync(mcpRequest, http, cancellationToken)
            : null;
        var mcp = request.ActivatedMcp ?? resumedMcp;
        var builtIn = ConsoleSessionBackends.Tools;
        var registry = mcp is null ? new ToolRegistry(builtIn) : new ToolRegistry(builtIn, mcp);
        IBoundedToolExecutor executor = mcp is null ? builtIn : new ConsoleMcpTools(builtIn, mcp);
        var policy = metadata.Backend == "reference" ? null : new SessionToolPolicy(access, registry, executor);

        var context = await ConsoleSessionResume.CreateContextAsync(access, cancellationToken);
        using var client = OpenAiConsoleBackend.CreateClient();
        var backend = ConsoleSessionBackends.Create(metadata, options.BackendArguments, client);
        using var input = options.Interactive ? new StreamReader(Console.OpenStandardInput(), Console.InputEncoding) : null;
        var host = new ReferenceHost(Console.Out, false, input);
        var binding = access.CreateBinding();
        await using var session = new AgentSession(backend, host, binding);
        var turnRequest = new TurnRequest(options.Prompt, context, options.Mode)
        {
            Execution = options.Execution,
            ToolPolicy = policy
        };

        var interruptCount = 0;
        ConsoleCancelEventHandler force = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            if (Interlocked.Increment(ref interruptCount) > 1)
            {
                session.ForceStopTurn();
            }
        };
        Console.CancelKeyPress += force;
        TurnFinished result;
        try
        {
            result = await session.RunTurnAsync(turnRequest, cancellationToken);
        }
        finally
        {
            Console.CancelKeyPress -= force;
        }

        return result.Status switch
        {
            TurnStatus.Completed => 0,
            TurnStatus.Cancelled => 130,
            _ => 1
        };
    }

    private sealed record CreateRequest(string Root, string WorkingDirectory, ConsoleSessionOptions Options);

    private sealed record RunRequest(string Root, Guid Id, ConsoleSessionOptions Options)
    {
        public SessionLeaseInfo? Expected { get; init; }

        public McpHub? ActivatedMcp { get; init; }
    }
}
