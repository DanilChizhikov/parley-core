namespace Parley.ConsoleHost;

internal static partial class BackendRegistration
{
    private static partial void RegisterOpenAi(IDictionary<string, IConsoleBackend> backends)
    {
        var backend = new OpenAiConsoleBackend();
        backends.Add("openai", backend);
    }
}
