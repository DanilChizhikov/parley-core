namespace Parley.Core.Claude
{
    public sealed record ClaudeAuthProfile
    {
        public ClaudeAuthMethod Method { get; init; }

        public string? SecretPrefix { get; init; }

        public string? ConfigDirectory { get; init; }

        public string? LoginEmail { get; init; }

        public string? BaseUrl { get; init; }

        public string? ApiKeyHelper { get; init; }

        public ClaudeBedrockCredentials BedrockCredentials { get; init; }

        public string? AwsRegion { get; init; }

        public string? AwsProfile { get; init; }

        public string? BedrockBaseUrl { get; init; }

        public string? VertexRegion { get; init; }

        public string? VertexProjectId { get; init; }

        public string? GoogleCredentialsPath { get; init; }

        public string? FoundryResource { get; init; }

        public string? FoundryBaseUrl { get; init; }

        public bool FoundryUseEntraId { get; init; }

        public string? AnthropicProfile { get; init; }
    }
}
