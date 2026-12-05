using Parley.Core;
using Parley.Core.OpenAi;

namespace Parley.ConsoleHost;

internal sealed class OpenAiConsoleBackend : IConsoleBackend
{
    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        var command = Parse(args);
        if (command is not { Prompt.Length: > 0 })
        {
            return Usage();
        }

        var context = CreateSessionContext();
        var request = new TurnRequest(command.Prompt, context);
        using var client = CreateClient();
        try
        {
            var backend = CreateBackend(command.Options, client);
            var host = new ConsoleAgentHost(Console.Out);
            return await host.RunAsync(backend, request, cancellationToken);
        }
        catch (ArgumentException)
        {
            return Usage();
        }
    }

    public async Task<int> ContractAsync(string[] args, CancellationToken cancellationToken)
    {
        var command = Parse(args);
        if (command is not { Prompt: null })
        {
            return Usage();
        }

        using var client = CreateClient();
        try
        {
            var contract = new OpenAiConsoleContract(command.Options, client);
            return await contract.RunAsync(cancellationToken);
        }
        catch (ArgumentException)
        {
            return Usage();
        }
    }

    internal static OpenAiCompatibleBackend CreateBackend(
        OpenAiCompatibleOptions options, HttpClient client, IOpenAiToolExecutor? tools = null)
    {
        ISecretStore? secrets = null;
        if (options.SecretReference is not null)
        {
            var runner = new ConsoleProcessRunner();
            secrets = OsSecretStore.Create(runner);
        }

        return new OpenAiCompatibleBackend(options, client, secrets, tools);
    }

    internal static SessionContext CreateSessionContext()
    {
        var id = Guid.NewGuid();
        var directory = Environment.CurrentDirectory;
        return new SessionContext(id, directory);
    }

    internal static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        return new HttpClient(handler);
    }

    private static int Usage()
    {
        Console.Error.WriteLine("Usage: parley run openai --endpoint URI --model MODEL [--secret-ref REF] [--text-tools] -- PROMPT");
        Console.Error.WriteLine("       parley contract openai --endpoint URI --model MODEL [--secret-ref REF] [--text-tools]");
        return 2;
    }

    internal static Command? Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var textTools = false;
        string? prompt = null;
        for (var i = 0; i < args.Length; i++)
        {
            var option = args[i];
            if (option == "--")
            {
                var promptArguments = args[(i + 1)..];
                prompt = string.Join(' ', promptArguments);
                break;
            }

            if (option == "--text-tools" && !textTools)
            {
                textTools = true;
                continue;
            }

            if (option is not ("--endpoint" or "--model" or "--secret-ref") || i + 1 >= args.Length)
            {
                return null;
            }

            var value = args[++i];
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal) || !values.TryAdd(option, value))
            {
                return null;
            }
        }

        if (!values.TryGetValue("--endpoint", out var endpoint)
            || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || !values.TryGetValue("--model", out var model))
        {
            return null;
        }

        values.TryGetValue("--secret-ref", out var secret);
        var options = new OpenAiCompatibleOptions(uri, model) { SecretReference = secret, TextToolCalls = textTools };
        return new Command(options, prompt);
    }

    internal sealed record Command(OpenAiCompatibleOptions Options, string? Prompt);
}
