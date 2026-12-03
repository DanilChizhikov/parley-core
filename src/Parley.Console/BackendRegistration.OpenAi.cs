namespace Parley.ConsoleHost;

internal static partial class BackendRegistration
{
    static partial void RegisterOpenAi(IDictionary<string, IConsoleBackend> backends)
    {
        var backend = new OpenAiConsoleBackend();
        backends.Add("openai", backend);
    }
}
