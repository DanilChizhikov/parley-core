namespace Parley.Core.Codex
{
    public sealed record CodexOptions(string Executable = "codex", string? Model = null, CodexApiKey? ApiKey = null);
}
