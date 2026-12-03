namespace Parley.ConsoleHost;

internal static partial class BackendRegistration
{
    static partial void RegisterClaude(IDictionary<string, IConsoleBackend> backends)
    {
        var runner = new ConsoleProcessRunner();
        var host = new ClaudeInteractiveHost();
        var secrets = OsSecretStore.Create(runner);
        var claude = new ClaudeConsoleBackend(runner, host, secrets);
        backends.Add("claude", claude);
    }
}
