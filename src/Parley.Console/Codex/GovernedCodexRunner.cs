using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Parley.Core;
using Parley.Core.Codex;

namespace Parley.ConsoleHost;

internal sealed class GovernedCodexRunner : ILeasedGovernedCodexRunner
{
    private readonly string _root;
    private readonly string _userHome;
    private readonly Uri _endpoint;
    private readonly string? _secretReference;
    private readonly ISecretStore _secrets;
    private readonly ConcurrentDictionary<string, GovernedRuntimeLease> _leases = new(StringComparer.Ordinal);

    public GovernedCodexRunner(Uri endpoint, string? secretReference, ISecretStore secrets)
    {
        _endpoint = ValidateEndpoint(endpoint);
        _secretReference = secretReference;
        _secrets = secrets;
        _userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _root = Path.Combine(_userHome, ".parley-codex-runtime-v1");
    }

    internal GovernedCodexRunner((Uri Endpoint, string? SecretReference, string StateRoot) settings, ISecretStore secrets)
        : this(settings.Endpoint, settings.SecretReference, secrets)
    {
        _root = settings.StateRoot;
    }

    public ValueTask<IRunningProcess> StartAsync(ProcessRequest request, CancellationToken cancellationToken) =>
        throw new AgentBackendException("codex_governed_required", "The isolated Codex runner requires a governed session.");

    public async ValueTask<IAsyncDisposable> AcquireRuntimeAsync(SessionMetadata session, CancellationToken cancellationToken)
    {
        var docker = new GovernedDocker(_userHome);
        await docker.ConnectAsync(cancellationToken);
        var root = PreparePrivateDirectory(_root);
        var id = session.Id.ToString("N");
        var workspace = Path.Combine(root, id);
        PreparePrivateDirectory(workspace);
        var home = Path.Combine(workspace, "codex");
        var pwd = CanonicalDirectory(session.WorkingDirectory);
        ValidateDirectory(pwd, root);
        PreparePrivateDirectory(home);
        var rollouts = Path.Combine(home, "sessions");
        PreparePrivateDirectory(rollouts);
        var lockPath = Path.Combine(workspace, "runtime.lock");
        RejectLink(lockPath);
        var locker = new OperatingSystemSessionFileLocks();
        IDisposable? handle;
        while ((handle = locker.TryAcquire(lockPath)) is null)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }

        var keyBytes = Encoding.UTF8.GetBytes(home);
        var hash = SHA256.HashData(keyBytes);
        var name = "parley-codex-" + Convert.ToHexStringLower(hash);
        var lease = new GovernedRuntimeLease(docker, handle, (name, home, pwd, workspace));
        try
        {
            await lease.ReapAsync();
            await lease.PrepareAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!_leases.TryAdd(home, lease))
            {
                throw new InvalidOperationException("The governed runtime is already registered.");
            }

            return new Registration(lease, _leases);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public ValueTask<string> GetProtectedHomeAsync(SessionMetadata session, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = session.Id.ToString("N");
        var home = Path.Combine(_root, id, "codex");
        var canonical = CanonicalDirectory(home);
        if (!_leases.ContainsKey(canonical))
        {
            throw new AgentBackendException("codex_runtime_lock_required", "The governed runtime lock is required.");
        }

        return ValueTask.FromResult(canonical);
    }

    public async ValueTask<IRunningProcess> StartGovernedAsync(ProcessRequest request, CancellationToken cancellationToken)
    {
        if (!request.Environment.TryGetValue("CODEX_HOME", out var home) || home is null ||
            !_leases.TryGetValue(home, out var lease) || request.Arguments.Count != 1 ||
            request.Arguments[0] != "app-server" || CanonicalDirectory(request.WorkingDirectory) != lease.Directory)
        {
            throw new AgentBackendException("codex_runtime_request_invalid", "The governed app-server request is outside its runtime scope.");
        }

        string? authorization = null;
        if (_secretReference is not null)
        {
            authorization = await _secrets.GetAsync(_secretReference, cancellationToken);
            if (string.IsNullOrWhiteSpace(authorization) || authorization.Any(character => character <= ' ' || character >= 127))
            {
                throw new AgentBackendException("codex_secret_unavailable", "The configured Codex API credential is unavailable.");
            }
        }

        var broker = new GovernedResponsesBroker(_endpoint, authorization);
        return await lease.StartAsync(broker, cancellationToken);
    }

    private static Uri ValidateEndpoint(Uri endpoint)
    {
        if (!endpoint.IsAbsoluteUri || (endpoint.Scheme != Uri.UriSchemeHttps &&
            !(endpoint.IsLoopback && endpoint.Scheme == Uri.UriSchemeHttp)) ||
            endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
        {
            throw new AgentBackendException("codex_model_endpoint_invalid", "Use an HTTPS Responses base URL or a local HTTP loopback fixture.");
        }

        var normalized = endpoint.AbsoluteUri.TrimEnd('/') + "/";
        return new Uri(normalized);
    }

    private static string PreparePrivateDirectory(string path)
    {
        RejectLink(path);
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(path, ownerOnly);
            if (File.GetUnixFileMode(path) != ownerOnly)
            {
                throw new UnauthorizedAccessException("Governed Codex state must be private to the host account.");
            }
        }

        var canonical = CanonicalDirectory(path);
        if (canonical.IndexOfAny([':', ',', '\r', '\n']) >= 0)
        {
            throw new ArgumentException("The path cannot be represented as a Docker mount.");
        }

        return canonical;
    }

    private static void RejectLink(string path)
    {
        var entry = new FileInfo(path);
        if (entry.LinkTarget is not null)
        {
            throw new UnauthorizedAccessException("Governed Codex runtime state cannot be a symbolic link.");
        }
    }

    private static string CanonicalDirectory(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var volume = Path.GetPathRoot(fullPath)!;
        var components = fullPath[volume.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        var directory = volume;
        for (var i = 0; i < components.Length; i++)
        {
            var child = Path.Combine(directory, components[i]);
            var info = new DirectoryInfo(child);
            var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
            directory = resolved?.FullName ?? child;
        }

        return directory;
    }

    private static void ValidateDirectory(string project, string state)
    {
        var reserved = new[] { state, "/bin", "/dev", "/etc", "/lib", "/opt", "/proc", "/run", "/sbin", "/sys", "/tmp", "/usr" };
        if (project.IndexOfAny([':', ',', '\r', '\n']) >= 0 || project == "/")
        {
            throw InvalidDirectory();
        }

        for (var i = 0; i < reserved.Length; i++)
        {
            var mount = reserved[i];
            if (IsWithin(mount, project) || (mount != "/tmp" && IsWithin(project, mount)))
            {
                throw InvalidDirectory();
            }
        }
    }

    private static bool IsWithin(string path, string parent)
    {
        var comparison = OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(path, parent, comparison) || path.StartsWith(parent + "/", comparison);
    }

    private static AgentBackendException InvalidDirectory() =>
        new("codex_container_directory_invalid", "The project path overlaps reserved container or protected state paths.");

    private sealed class Registration(
        GovernedRuntimeLease lease, ConcurrentDictionary<string, GovernedRuntimeLease> leases) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await lease.ReapAsync();
            leases.TryRemove(lease.Home, out _);
            lease.Release();
        }
    }
}
