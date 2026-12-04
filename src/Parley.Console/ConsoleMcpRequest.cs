namespace Parley.ConsoleHost;

internal sealed record ConsoleMcpRequest(
    string ProjectRoot, string WorkingDirectory, string Backend, ConsoleSessionOptions Options);
