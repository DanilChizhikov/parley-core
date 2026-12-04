namespace Parley.ConsoleHost;

internal static class BackendRegistration
{
    internal static Dictionary<string, IConsoleBackend> Create()
    {
        var backends = new Dictionary<string, IConsoleBackend>(StringComparer.Ordinal);

        var claudeRunner = new ConsoleProcessRunner();
        var claudeHost = new ClaudeInteractiveHost();
        var secrets = OsSecretStore.Create(claudeRunner);
        var claude = new ClaudeConsoleBackend(claudeRunner, claudeHost, secrets);
        backends.Add("claude", claude);

        var codexRunner = new ConsoleProcessRunner();
        var codex = new CodexConsoleBackend(codexRunner);
        backends.Add("codex", codex);

        var openAi = new OpenAiConsoleBackend();
        backends.Add("openai", openAi);

        return backends;
    }
}
