using Parley.ConsoleHost;
using Parley.Core.Codex;

namespace Parley.Core.Tests;

internal sealed class ToolPolicyReplaySession : IAsyncDisposable
{
    private readonly DirectoryInfo _root;
    private readonly ProjectSessionStore _project;

    internal SessionAccess Owner { get; private set; }

    internal string CodexHome { get; }

    internal FileSessionStore Storage => new(_root.FullName, ConsoleFileSystem.Instance);

    private ToolPolicyReplaySession(DirectoryInfo root, ProjectSessionStore project, SessionAccess owner)
    {
        _root = root;
        _project = project;
        Owner = owner;
        var home = root.CreateSubdirectory("codex-state").FullName;
        CodexHome = OperatingSystem.IsMacOS() && home.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + home : home;
    }

    internal async Task ReopenAsync()
    {
        var id = Owner.Metadata.Id;
        await Owner.DisposeAsync();
        Owner = await _project.AcquireAsync(id, CancellationToken.None);
    }

    internal static async Task<ToolPolicyReplaySession> CreateAsync(string backend, bool worktree = false, bool nativeCodex = false)
    {
        var root = Directory.CreateTempSubdirectory("parley-tool-replay-");
        try
        {
            var storage = new FileSessionStore(root.FullName, ConsoleFileSystem.Instance);
            var locks = new OperatingSystemSessionFileLocks();
            var project = new ProjectSessionStore(storage, locks);
            var features = new List<string>();
            if (backend == "codex")
            {
                features.Add(nativeCodex ? CodexBackend.NativeToolPolicyCapability : CodexBackend.GovernedCapability);
            }

            if (worktree || backend == "codex")
            {
                features.Add(SessionToolPolicy.WorktreeCapability);
            }
            var capabilities = new SessionCapabilitySnapshot([], features);
            var working = root.CreateSubdirectory("worktree");
            var request = new SessionCreateRequest(working.FullName, backend, capabilities);
            var metadata = await storage.CreateAsync(request, CancellationToken.None);
            var owner = await project.AcquireAsync(metadata.Id, CancellationToken.None);
            return new ToolPolicyReplaySession(root, project, owner);
        }
        catch
        {
            root.Delete(true);
            throw;
        }
    }

    internal TurnRequest Turn(string tool, ToolEffect effect, PermissionMode mode, bool diagnosticGranted = false)
    {
        var definition = new ToolDefinition(tool, "Replay a bounded tool.", """{"type":"object"}""")
        {
            Effect = effect,
            RequiresUnityGrant = tool == "unity_test"
        };
        var runtime = new Runtime(definition);
        var registry = new ToolRegistry(runtime);
        var policy = new SessionToolPolicy(Owner, registry, runtime) { DiagnosticGrant = diagnosticGranted && effect == ToolEffect.Diagnostic
            ? new DiagnosticToolGrant(Owner, registry, tool) : null };
        var context = Owner.Metadata.CreateContext();
        return new TurnRequest("Replay", context, mode) { ToolPolicy = policy };
    }

    public async ValueTask DisposeAsync()
    {
        await Owner.DisposeAsync();
        _root.Delete(true);
    }

    private sealed class Runtime(ToolDefinition tool) : IToolProvider, IWorktreeToolExecutor
    {
        public IReadOnlyList<ToolDefinition> Tools { get; } = [tool];

        public bool ValidateArguments(ToolCall call) => true;

        public ValueTask<bool> VerifyWorktreeAsync(SessionMetadata session, CancellationToken cancellationToken) =>
            ValueTask.FromResult(true);

        public ValueTask<ToolCompleted> ExecuteAsync(BoundedToolInvocation invocation, CancellationToken cancellationToken)
        {
            var result = new ToolCompleted(invocation.Call.Id, "governed-result");
            return ValueTask.FromResult(result);
        }
    }
}
