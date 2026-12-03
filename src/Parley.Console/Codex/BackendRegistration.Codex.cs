namespace Parley.ConsoleHost;

internal static partial class BackendRegistration
{
    private static partial void RegisterCodex(IDictionary<string, IConsoleBackend> backends)
    {
        var runner = new ConsoleProcessRunner();
        var codex = new CodexConsoleBackend(runner);
        backends.Add("codex", codex);
    }
}
