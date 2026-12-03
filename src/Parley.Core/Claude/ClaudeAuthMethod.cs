namespace Parley.Core.Claude
{
    public enum ClaudeAuthMethod : byte
    {
        CliDefault,
        Subscription,
        Console,
        Sso,
        OAuthToken,
        ApiKey,
        Gateway,
        ApiKeyHelper,
        Bedrock,
        Vertex,
        Foundry,
        AnthropicProfile
    }
}
