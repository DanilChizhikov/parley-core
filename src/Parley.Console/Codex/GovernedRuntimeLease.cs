using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed class GovernedRuntimeLease
{
    private readonly GovernedDocker _docker;
    private readonly IDisposable _handle;
    private readonly SemaphoreSlim _reaping = new(1);
    private readonly (string Name, string Home, string Directory, string Workspace) _scope;

    public string Home => _scope.Home;

    public string Directory => _scope.Directory;

    private string? _id;
    private string? _image;

    public GovernedRuntimeLease(
        GovernedDocker docker, IDisposable handle, (string Name, string Home, string Directory, string Workspace) scope)
    {
        _docker = docker;
        _handle = handle;
        _scope = scope;
    }

    public async Task PrepareAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(8));
        _image = await _docker.BuildAsync(_scope.Workspace, deadline.Token);
    }

    public async Task<IRunningProcess> StartAsync(GovernedResponsesBroker broker, CancellationToken token)
    {
        var image = _image ?? throw new InvalidOperationException("The governed image has not been prepared.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        var setupToken = deadline.Token;
        var rollouts = Path.Combine(Home, "sessions");
        var spec = new GovernedContainerSpec(_scope.Name, image, Home, rollouts, Directory);
        var id = await _docker.CreateAsync(spec, setupToken);
        _id = id;
        var channel = _docker.Attach(id);
        var errorDrain = channel.StandardError.CopyToAsync(Stream.Null);
        try
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var ready = new byte[1];
            await channel.StandardOutput.ReadExactlyAsync(ready, setupToken);
            if (ready[0] != 0)
            {
                throw new IOException("The Codex model channel did not initialize.");
            }

            var appServer = _docker.LaunchAppServer(id);
            return new GovernedContainerProcess(appServer, (channel, errorDrain), (broker, this));
        }
        catch
        {
            await ReapAsync();
            await channel.DisposeAsync();
            await errorDrain;
            throw;
        }
    }

    public async Task ReapAsync()
    {
        await _reaping.WaitAsync();
        try
        {
            await _docker.ReapAsync(_scope.Name, _id);
            _id = null;
        }
        finally
        {
            _reaping.Release();
        }
    }

    public void Release() => _handle.Dispose();
}
