using Parley.Core;
using Parley.Core.Claude;
using Parley.Core.Codex;
using Parley.Core.Mcp;

namespace Parley.ConsoleHost;

internal static class ConsoleSessionBackends
{
    internal static ConsoleSessionTools Tools { get; } = new();

    internal static SessionCapabilitySnapshot Snapshot(string backend, McpHub? mcp = null)
    {
        IEnumerable<string> tools = backend == "reference" ? [ConsoleSessionTools.DescribeSession] : Tools.Tools.Select(tool => tool.Name);
        if (mcp is not null)
        {
            var externalTools = mcp.Tools.Select(tool => tool.Name);
            tools = tools.Concat(externalTools);
        }
        string[] features = backend == "codex" ? ["approvals", CodexBackend.GovernedCapability] : ["approvals"];
        return new SessionCapabilitySnapshot(tools, features);
    }

    internal static IAgentBackend Create(SessionMetadata metadata, string[] arguments, HttpClient client)
    {
        var runner = new ConsoleProcessRunner();
        IAgentBackend backend = metadata.Backend switch
        {
            "reference" when arguments.Length == 0 => new ReferenceBackend(),
            "claude" => CreateClaude(runner, metadata, arguments),
            "openai" => CreateOpenAi(arguments, client),
            "codex" => CreateCodex(runner, arguments),
            _ => throw new ArgumentException("Unknown backend or invalid backend options.")
        };
        return backend;
    }

    private static ClaudeCodeBackend CreateClaude(IProcessRunner runner, SessionMetadata metadata, string[] arguments)
    {
        var configured = new[] { "--cwd", metadata.WorkingDirectory };
        var options = ClaudeConsoleOptions.Parse([.. configured, .. arguments]);
        if (options.Resume is not null || options.Prompt.Length != 0 || options.Mode != PermissionMode.Manual)
        {
            throw new ArgumentException("The session owns the Claude working directory and resume identifier.");
        }

        var secrets = OsSecretStore.Create(runner);
        return new ClaudeCodeBackend(runner, options.Backend, secrets);
    }

    private static IAgentBackend CreateOpenAi(string[] arguments, HttpClient client)
    {
        var parsed = OpenAiConsoleBackend.Parse(arguments);
        if (parsed is not { Prompt: null })
        {
            throw new ArgumentException("Supply an OpenAI-compatible endpoint and model.");
        }

        return OpenAiConsoleBackend.CreateBackend(parsed.Options, client);
    }

    private static CodexBackend CreateCodex(IProcessRunner process, string[] arguments)
    {
        Uri? endpoint = null;
        string? reference = null;
        for (var i = 0; i < arguments.Length; i++)
        {
            var option = arguments[i];
            if (++i == arguments.Length)
            {
                throw new ArgumentException("A Codex option requires a value.");
            }

            var value = arguments[i];
            if (option == "--endpoint" && endpoint is null && Uri.TryCreate(value, UriKind.Absolute, out var uri))
            {
                endpoint = uri;
            }
            else if (option == "--secret-ref" && reference is null && !string.IsNullOrWhiteSpace(value))
            {
                reference = value;
            }
            else
            {
                throw new ArgumentException("Unknown or invalid Codex option.");
            }
        }

        if (endpoint is null)
        {
            throw new ArgumentException("Supply a Codex Responses endpoint.");
        }

        var secrets = OsSecretStore.Create(process);
        var runner = new GovernedCodexRunner(endpoint, reference, secrets);
        var options = new CodexOptions("codex");
        return new CodexBackend(runner, options);
    }
}
