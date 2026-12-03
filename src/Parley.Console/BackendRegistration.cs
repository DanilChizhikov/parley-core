namespace Parley.ConsoleHost;

internal static partial class BackendRegistration
{
    internal static Dictionary<string, IConsoleBackend> Create()
    {
        var backends = new Dictionary<string, IConsoleBackend>(StringComparer.Ordinal);
        RegisterClaude(backends);
        RegisterCodex(backends);
        RegisterOpenAi(backends);
        return backends;
    }

    private static partial void RegisterClaude(IDictionary<string, IConsoleBackend> backends);

    private static partial void RegisterCodex(IDictionary<string, IConsoleBackend> backends);

    private static partial void RegisterOpenAi(IDictionary<string, IConsoleBackend> backends);
}
