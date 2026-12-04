using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed class GovernedContainerProcess : IRunningProcess
{
    private readonly IRunningProcess _appServer;
    private readonly IRunningProcess _channel;
    private readonly Task _channelErrors;
    private readonly GovernedRuntimeLease _lease;
    private readonly Task _relay;
    private readonly CancellationTokenSource _stop = new();

    public Stream StandardInput => _appServer.StandardInput;

    public Stream StandardOutput => _appServer.StandardOutput;

    public Stream StandardError => _appServer.StandardError;

    private int _disposed;

    public GovernedContainerProcess(
        IRunningProcess appServer, (IRunningProcess Process, Task Errors) channel,
        (GovernedResponsesBroker Broker, GovernedRuntimeLease Lease) runtime)
    {
        _appServer = appServer;
        _channel = channel.Process;
        _channelErrors = channel.Errors;
        _lease = runtime.Lease;
        _relay = RelayAsync(runtime.Broker);
    }

    public ValueTask<int> WaitForExitAsync(CancellationToken cancellationToken) =>
        _appServer.WaitForExitAsync(cancellationToken);

    public async ValueTask TerminateAsync(CancellationToken cancellationToken)
    {
        await _stop.CancelAsync();
        await _lease.ReapAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await TerminateAsync(CancellationToken.None);
        }
        finally
        {
            await _appServer.DisposeAsync();
            await _channel.DisposeAsync();
            await _channelErrors;
            await _relay.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _stop.Dispose();
        }
    }

    private async Task RelayAsync(GovernedResponsesBroker broker)
    {
        var token = _stop.Token;
        try
        {
            await broker.RelayAsync(_channel, token);
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                await _lease.ReapAsync();
            }
        }
    }
}
