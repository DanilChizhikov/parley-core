using System.Globalization;
using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed record ConsoleSessionOptions(string Prompt, string[] BackendArguments)
{
    public string? Backend { get; init; }
    public PermissionMode Mode { get; init; }
    public bool Interactive { get; init; }
    public bool EnableMcp { get; init; }
    public string? GlobalMcpConfiguration { get; init; }
    public TurnExecutionOptions Execution { get; init; } = new()
    {
        Deadline = TimeSpan.FromMinutes(5),
        ToolDeadline = TimeSpan.FromSeconds(30)
    };

    internal static ConsoleSessionOptions Parse(string[] arguments)
    {
        var separator = Array.IndexOf(arguments, "--");
        if (separator < 0)
        {
            var interactive = arguments is ["--interactive", _, ..];
            var prompt = string.Join(' ', interactive ? arguments[1..] : arguments);
            return new ConsoleSessionOptions(prompt, []) { Interactive = interactive };
        }

        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var backend = new List<string>();
        for (var i = 0; i < separator; i++)
        {
            var argument = arguments[i];
            if (argument is "--interactive" or "--mcp")
            {
                if (!options.TryAdd(argument, string.Empty))
                {
                    throw Invalid();
                }
            }
            else if (argument is "--backend" or "--mode" or "--timeout-seconds" or "--tool-timeout-seconds" or "--mcp-config")
            {
                if (++i == separator || !options.TryAdd(argument, arguments[i]))
                {
                    throw Invalid();
                }
            }
            else
            {
                backend.Add(argument);
            }
        }

        var text = string.Join(' ', arguments[(separator + 1)..]);
        if (string.IsNullOrWhiteSpace(text))
        {
            throw Invalid();
        }

        var mode = options.GetValueOrDefault("--mode") switch
        {
            null or "manual" => PermissionMode.Manual,
            "accept-edits" => PermissionMode.AcceptEdits,
            "plan" => PermissionMode.Plan,
            _ => throw Invalid()
        };

        var turnTimeout = options.GetValueOrDefault("--timeout-seconds");
        var toolTimeout = options.GetValueOrDefault("--tool-timeout-seconds");
        var execution = new TurnExecutionOptions
        {
            Deadline = ParseDeadline(turnTimeout, 300),
            ToolDeadline = ParseDeadline(toolTimeout, 30)
        };
        var backendArguments = backend.ToArray();
        return new ConsoleSessionOptions(text, backendArguments)
        {
            Backend = options.GetValueOrDefault("--backend"),
            Interactive = options.ContainsKey("--interactive"),
            EnableMcp = options.ContainsKey("--mcp"),
            GlobalMcpConfiguration = options.GetValueOrDefault("--mcp-config"),
            Mode = mode,
            Execution = execution
        };
    }

    private static TimeSpan ParseDeadline(string? value, int defaultSeconds)
    {
        if (value is null)
        {
            return TimeSpan.FromSeconds(defaultSeconds);
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            seconds is <= 0 or > int.MaxValue / 1000)
        {
            throw Invalid();
        }

        return TimeSpan.FromSeconds(seconds);
    }

    private static ArgumentException Invalid() => new("Invalid session options.");
}
