using Parley.Core;
using Parley.Core.Claude;

namespace Parley.ConsoleHost;

internal sealed record ClaudeConsoleOptions(ClaudeOptions Backend, string Directory, string Prompt)
{
    internal string? Resume { get; init; }

    internal PermissionMode Mode { get; init; }

    internal static ClaudeConsoleOptions Parse(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var prompt = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var argument = args[i];
            if (argument == "--")
            {
                prompt.AddRange(args[(i + 1)..]);
                break;
            }

            if (!argument.StartsWith("--", StringComparison.Ordinal))
            {
                prompt.Add(argument);
                continue;
            }

            if (++i == args.Length || !options.TryAdd(argument, args[i]))
            {
                throw new ArgumentException("Each Claude option needs a single value.");
            }
        }

        var executable = ClaudeCliLocator.Find(Take(options, "--cli")) ??
            throw new AgentBackendException("claude_cli_missing", "Claude Code CLI was not found.");
        var directory = Path.GetFullPath(Take(options, "--cwd") ?? Environment.CurrentDirectory);
        var profile = ReadProfile(options, directory);
        var backend = new ClaudeOptions(executable)
        {
            Authentication = profile,
            Model = Take(options, "--model"),
            Effort = Take(options, "--effort")
        };
        var mode = Take(options, "--mode") switch
        {
            null or "manual" => PermissionMode.Manual,
            "accept-edits" => PermissionMode.AcceptEdits,
            "plan" => PermissionMode.Plan,
            _ => throw new ArgumentException("Use --mode manual, accept-edits or plan.")
        };
        var resume = Take(options, "--resume");
        if (options.Count != 0)
        {
            throw new ArgumentException("Unknown Claude option.");
        }

        var text = string.Join(' ', prompt);
        return new ClaudeConsoleOptions(backend, directory, text) { Resume = resume, Mode = mode };
    }

    private static ClaudeAuthProfile ReadProfile(Dictionary<string, string> options, string directory)
    {
        var method = Take(options, "--auth") switch
        {
            null or "default" => ClaudeAuthMethod.CliDefault,
            "subscription" => ClaudeAuthMethod.Subscription,
            "console" => ClaudeAuthMethod.Console,
            "sso" => ClaudeAuthMethod.Sso,
            "oauth" => ClaudeAuthMethod.OAuthToken,
            "api-key" => ClaudeAuthMethod.ApiKey,
            "gateway" => ClaudeAuthMethod.Gateway,
            "helper" => ClaudeAuthMethod.ApiKeyHelper,
            "bedrock" => ClaudeAuthMethod.Bedrock,
            "vertex" => ClaudeAuthMethod.Vertex,
            "foundry" => ClaudeAuthMethod.Foundry,
            "profile" => ClaudeAuthMethod.AnthropicProfile,
            _ => throw new ArgumentException("Unknown Claude login method.")
        };
        var bedrock = Take(options, "--bedrock-credentials") switch
        {
            null or "default" => ClaudeBedrockCredentials.DefaultChain,
            "profile" => ClaudeBedrockCredentials.Profile,
            "access-keys" => ClaudeBedrockCredentials.AccessKeys,
            "bearer" => ClaudeBedrockCredentials.BearerToken,
            _ => throw new ArgumentException("Unknown Bedrock credential source.")
        };
        var foundry = Take(options, "--foundry-credentials") switch
        {
            null or "api-key" => false,
            "entra" => true,
            _ => throw new ArgumentException("Use --foundry-credentials api-key or entra.")
        };
        var config = Take(options, "--config-dir");
        var google = Take(options, "--google-credentials");
        return new ClaudeAuthProfile
        {
            Method = method,
            SecretPrefix = Take(options, "--secret-ref"),
            ConfigDirectory = config is null ? null : Path.GetFullPath(config, directory),
            LoginEmail = Take(options, "--email"),
            BaseUrl = Take(options, "--base-url"),
            ApiKeyHelper = Take(options, "--api-key-helper"),
            BedrockCredentials = bedrock,
            AwsRegion = Take(options, "--aws-region"),
            AwsProfile = Take(options, "--aws-profile"),
            BedrockBaseUrl = Take(options, "--bedrock-base-url"),
            VertexRegion = Take(options, "--vertex-region"),
            VertexProjectId = Take(options, "--vertex-project"),
            GoogleCredentialsPath = google is null ? null : Path.GetFullPath(google, directory),
            FoundryResource = Take(options, "--foundry-resource"),
            FoundryBaseUrl = Take(options, "--foundry-base-url"),
            FoundryUseEntraId = foundry,
            AnthropicProfile = Take(options, "--anthropic-profile")
        };
    }

    private static string? Take(Dictionary<string, string> options, string key) =>
        options.Remove(key, out var value) ? value : null;
}
