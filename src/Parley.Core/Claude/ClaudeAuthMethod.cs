namespace Parley.Core.Claude
{
    public enum ClaudeAuthMethod : byte
    {
        CliDefault = 0,
        Subscription = 1,
        Console = 2,
        Sso = 3,
        OAuthToken = 4,
        ApiKey = 5,
        Gateway = 6,
        ApiKeyHelper = 7,
        Bedrock = 8,
        Vertex = 9,
        Foundry = 10,
        AnthropicProfile = 11
    }
}
