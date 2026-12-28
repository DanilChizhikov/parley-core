namespace Parley.Core.Codex
{
    public sealed record CodexOptions(string Executable = "codex", string? Model = null, CodexApiKey? ApiKey = null)
    {
        public string? ReasoningEffort { get; init; }

        public string? DeveloperInstructions { get; init; }

        public string? ThreadDeveloperInstructions { get; init; }

        public string? NativeHome { get; init; }

        public bool UseNativeToolPolicy { get; init; }
    }
}
