using System;

namespace Parley.Core.OpenAi
{
    public sealed record OpenAiCompatibleOptions(Uri Endpoint, string Model)
    {
        public string? SecretReference { get; init; }
        public string SystemPrompt { get; init; } = "You are Parley, a coding assistant.";
        public bool TextToolCalls { get; init; }
        public bool Vision { get; init; }
        public int ContextWindow { get; init; } = 8192;
        public int MaxTokens { get; init; } = 1024;
        public int MaxRounds { get; init; } = 8;
        public double Temperature { get; init; } = 0.2;
    }
}
