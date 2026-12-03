namespace Parley.ConsoleHost;

internal interface IConsoleBackend
{
    Task<int> RunAsync(string[] args, CancellationToken cancellationToken);

    Task<int> ContractAsync(string[] args, CancellationToken cancellationToken);
}
