using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.ConsoleHost;

namespace Parley.Core.Tests;

[TestClass]
public sealed class ToolPolicyTests
{
    private DirectoryInfo _root = null!;
    private DirectoryInfo _working = null!;
    private FileSessionStore _storage = null!;
    private ProjectSessionStore _project = null!;
    private static readonly CancellationToken Token = CancellationToken.None;

    [TestInitialize]
    public void Initialize()
    {
        _root = Directory.CreateTempSubdirectory("parley-policy-");
        _working = _root.CreateSubdirectory("project");
        _storage = new FileSessionStore(_root.FullName, ConsoleFileSystem.Instance);
        var locks = new OperatingSystemSessionFileLocks();
        _project = new ProjectSessionStore(_storage, locks);
    }

    [TestCleanup]
    public void Cleanup() => _root.Delete(true);

    [TestMethod]
    [DataRow(PermissionMode.Manual, ToolEffect.Read, true, 1)]
    [DataRow(PermissionMode.Manual, ToolEffect.Edit, true, 1)]
    [DataRow(PermissionMode.AcceptEdits, ToolEffect.Read, true, 0)]
    [DataRow(PermissionMode.AcceptEdits, ToolEffect.Edit, true, 0)]
    [DataRow(PermissionMode.AcceptEdits, ToolEffect.Process, true, 1)]
    [DataRow(PermissionMode.AcceptEdits, ToolEffect.Opaque, true, 1)]
    [DataRow(PermissionMode.Plan, ToolEffect.Read, true, 0)]
    [DataRow(PermissionMode.Plan, ToolEffect.UserInput, true, 1)]
    [DataRow(PermissionMode.Plan, ToolEffect.Edit, false, 0)]
    [DataRow(PermissionMode.Plan, ToolEffect.Process, false, 0)]
    [DataRow(PermissionMode.Plan, ToolEffect.Opaque, false, 0)]
    [DataRow(PermissionMode.FullAuto, ToolEffect.Process, true, 0)]
    [DataRow(PermissionMode.FullAuto, ToolEffect.UserInput, true, 1)]
    public async Task DispatchesOnlyEffectsAllowedByMode(PermissionMode mode, ToolEffect effect, bool allowed, int approvals)
    {
        await using var owner = await AcquireAsync(true);
        var runtime = new Runtime { IsWorktree = true };
        var definition = Define(effect);
        var policy = Configure(owner, definition, runtime);
        var sink = new Sink();
        var call = new ToolCall("tool-1", definition.Name, "{}");

        var result = await policy.DispatchAsync(call, (mode, sink), Token);

        Assert.AreEqual(!allowed, result.IsError);
        Assert.AreEqual(allowed ? 1 : 0, runtime.Executions.Count);
        Assert.AreEqual(approvals, sink.Approvals);
        Assert.AreEqual(call, ((ToolStarted)sink.Events[0]).Call);
        Assert.AreEqual(result, sink.Events[1]);
    }

    [TestMethod]
    [DataRow(false, true, false, 0)]
    [DataRow(true, false, false, 1)]
    [DataRow(true, true, true, 1)]
    public async Task PlanDiagnosticsRequireHostGrantAndApproval(bool granted, bool approved, bool executed, int approvals)
    {
        await using var owner = await AcquireAsync();
        var runtime = new Runtime();
        var definition = Define(ToolEffect.Diagnostic);
        var tools = new ToolRegistry(new Provider(definition));
        var policy = new SessionToolPolicy(owner, tools, runtime) { DiagnosticGrant = granted ? new DiagnosticToolGrant(owner, tools, definition.Name) : null };
        var sink = new Sink { Decide = () => new ApprovalDecision(approved) };
        var call = new ToolCall("diagnostic", definition.Name, "{}");

        Assert.AreEqual(granted ? 1 : 0, policy.AdvertisedTools(PermissionMode.Plan).Count);
        var result = await policy.DispatchAsync(call, (PermissionMode.Plan, sink), Token);

        Assert.AreEqual(!executed, result.IsError);
        Assert.AreEqual(executed ? 1 : 0, runtime.Executions.Count);
        Assert.AreEqual(approvals, sink.Approvals);
    }

    [TestMethod]
    public async Task BoundedInvocationCarriesTheOriginalDispatchToken()
    {
        await using var owner = await AcquireAsync();
        using var caller = new CancellationTokenSource();
        var runtime = new Runtime();
        var definition = Define(ToolEffect.Read);
        var policy = Configure(owner, definition, runtime);
        var call = new ToolCall("read", definition.Name, "{}");
        var sink = new Sink();
        var result = await policy.DispatchAsync(call, (PermissionMode.Plan, sink), caller.Token);
        Assert.IsFalse(result.IsError);
        Assert.AreEqual(caller.Token, runtime.Executions.Single().CallerCancellationToken);
    }

    [TestMethod]
    public async Task DiagnosticGrantRevokedDuringApprovalCannotExecute()
    {
        await using var owner = await AcquireAsync();
        var runtime = new Runtime();
        var definition = Define(ToolEffect.Diagnostic);
        var tools = new ToolRegistry(new Provider(definition));
        var grant = new DiagnosticToolGrant(owner, tools, definition.Name);
        var policy = new SessionToolPolicy(owner, tools, runtime) { DiagnosticGrant = grant };
        var sink = new Sink
        {
            Decide = () =>
            {
                grant.Revoke();
                return new ApprovalDecision(true);
            }
        };
        var call = new ToolCall("diagnostic", definition.Name, "{}");

        Assert.HasCount(1, policy.AdvertisedTools(PermissionMode.Plan));
        var result = await policy.DispatchAsync(call, (PermissionMode.Plan, sink), Token);
        Assert.IsTrue(result.IsError);
        Assert.AreEqual(1, sink.Approvals);
        Assert.IsEmpty(runtime.Executions);
        Assert.IsEmpty(policy.AdvertisedTools(PermissionMode.Plan));
    }

    [TestMethod]
    [DataRow("allow")]
    [DataRow("revoke")]
    [DataRow("cancel")]
    [DataRow("takeover")]
    public async Task DiagnosticAdmissionRechecksGrantAndLeaseAfterWaitingForGate(string reason)
    {
        var nativeLocks = new OperatingSystemSessionFileLocks();
        var locks = new AdmissionGate(nativeLocks);
        _project = new ProjectSessionStore(_storage, locks);
        await using var owner = await AcquireAsync();
        using var caller = new CancellationTokenSource();
        var checks = 0;
        var runtime = new Runtime
        {
            Validate = () =>
            {
                if (Interlocked.Increment(ref checks) == 2)
                {
                    locks.Block();
                }

                return true;
            }
        };
        var definition = Define(ToolEffect.Diagnostic);
        var tools = new ToolRegistry(new Provider(definition));
        var grant = new DiagnosticToolGrant(owner, tools, definition.Name);
        var policy = new SessionToolPolicy(owner, tools, runtime) { DiagnosticGrant = grant };
        var sink = new Sink();
        var call = new ToolCall("diagnostic", definition.Name, "{}");
        var dispatch = policy.DispatchAsync(call, (PermissionMode.Plan, sink), caller.Token).AsTask();
        SessionAccess? replacement = null;
        try
        {
            await locks.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (reason == "takeover")
                replacement = await new ProjectSessionStore(_storage, nativeLocks).TakeoverAsync(owner.ActiveLease!, Token);
            else if (reason == "cancel")
                caller.Cancel();
            else if (reason == "revoke")
                grant.Revoke();
            locks.Release();
            if (reason == "takeover")
                await Assert.ThrowsExactlyAsync<SessionOwnershipException>(() => dispatch);
            else if (reason == "cancel")
                await Assert.ThrowsAsync<OperationCanceledException>(() => dispatch);
            else
                Assert.AreEqual(reason != "allow", (await dispatch).IsError);
            Assert.AreEqual(reason == "allow" ? 1 : 0, runtime.Executions.Count);
            Assert.AreEqual(1, sink.Approvals);
        }
        finally
        {
            locks.Release();
            if (replacement is not null)
                await replacement.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task DiagnosticGrantCannotAuthorizeAnotherRegistryOrNonDiagnosticName()
    {
        await using var owner = await AcquireAsync();
        var runtime = new Runtime();
        var definition = Define(ToolEffect.Diagnostic);
        var tools = new ToolRegistry(new Provider(definition));
        var other = new ToolRegistry(new Provider(definition));
        var grant = new DiagnosticToolGrant(owner, tools, definition.Name);
        var policy = new SessionToolPolicy(owner, other, runtime) { DiagnosticGrant = grant };
        var sink = new Sink();
        Assert.IsEmpty(policy.ThreadTools());
        Assert.IsTrue((await policy.DispatchAsync(new ToolCall("forged", definition.Name, "{}"), (PermissionMode.Plan, sink), Token)).IsError);
        Assert.IsEmpty(runtime.Executions);
        Assert.AreEqual(0, sink.Approvals);
        Assert.ThrowsExactly<ArgumentException>(() => new DiagnosticToolGrant(owner, tools, "unknown"));
        Assert.ThrowsExactly<ArgumentException>(() => new DiagnosticToolGrant(owner,
            new ToolRegistry(new Provider(Define(ToolEffect.Opaque))), definition.Name));

        await using var replacement = await _project.TakeoverAsync(owner.ActiveLease!, Token);
        var replacementPolicy = new SessionToolPolicy(replacement, tools, runtime) { DiagnosticGrant = grant };
        Assert.IsEmpty(replacementPolicy.ThreadTools());
        Assert.IsTrue((await replacementPolicy.DispatchAsync(
            new ToolCall("stale", definition.Name, "{}"), (PermissionMode.Plan, sink), Token)).IsError);
        Assert.IsEmpty(runtime.Executions);
        Assert.AreEqual(0, sink.Approvals);
    }

    [TestMethod]
    public async Task DiagnosticApprovalCannotReplaceArgumentsWithAnUnsafePath()
    {
        await using var owner = await AcquireAsync();
        var runtime = new Runtime();
        var definition = Define(ToolEffect.Diagnostic) with { PathArguments = ["path"] };
        var tools = new ToolRegistry(new Provider(definition));
        var policy = new SessionToolPolicy(owner, tools, runtime) { DiagnosticGrant = new DiagnosticToolGrant(owner, tools, definition.Name) };
        var sink = new Sink { Decide = () => new ApprovalDecision(true, """{"path":"../outside"}""") };
        var call = new ToolCall("diagnostic", definition.Name, """{"path":"inside"}""");

        var result = await policy.DispatchAsync(call, (PermissionMode.Plan, sink), Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(1, sink.Approvals);
        Assert.IsEmpty(runtime.Executions);
    }

    [TestMethod]
    [DataRow(PermissionMode.Manual)]
    [DataRow(PermissionMode.AcceptEdits)]
    [DataRow(PermissionMode.FullAuto)]
    public async Task DiagnosticGrantIsRequiredOutsidePlanToo(PermissionMode mode)
    {
        await using var owner = await AcquireAsync(true);
        var runtime = new Runtime { IsWorktree = true };
        var definition = Define(ToolEffect.Diagnostic);
        var policy = Configure(owner, definition, runtime);
        var sink = new Sink();
        var call = new ToolCall("diagnostic", definition.Name, "{}");

        Assert.IsEmpty(policy.AdvertisedTools(mode));
        var result = await policy.DispatchAsync(call, (mode, sink), Token);
        Assert.IsTrue(result.IsError);
        Assert.AreEqual(0, sink.Approvals);
        Assert.IsEmpty(runtime.Executions);
    }

    [TestMethod]
    public async Task PlanCatalogExcludesWriteProcessOpaqueAndUngrantableUnityTools()
    {
        await using var owner = await AcquireAsync();
        var runtime = new Runtime();
        var definitions = new[]
        {
            Define(ToolEffect.Read) with { Name = "read" },
            Define(ToolEffect.UserInput) with { Name = "question" },
            Define(ToolEffect.Diagnostic) with { Name = "diagnostic" },
            Define(ToolEffect.Diagnostic) with { Name = "other" },
            Define(ToolEffect.Edit) with { Name = "edit" },
            Define(ToolEffect.Process) with { Name = "process" },
            Define(ToolEffect.Opaque) with { Name = "opaque" },
            Define(ToolEffect.Read) with { Name = "unity", RequiresUnityGrant = true },
        };
        var providers = definitions.Select(tool => new Provider(tool)).ToArray();
        var tools = new ToolRegistry(providers);
        var policy = new SessionToolPolicy(owner, tools, runtime)
        {
            UnityGranted = true,
            DiagnosticGrant = new DiagnosticToolGrant(owner, tools, "diagnostic")
        };
        CollectionAssert.AreEqual(new[] { "read", "question", "diagnostic" },
            policy.AdvertisedTools(PermissionMode.Plan).Select(tool => tool.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "read", "question", "diagnostic", "edit", "process", "opaque", "unity" },
            policy.ThreadTools().Select(tool => tool.Name).ToArray());

        var sink = new Sink();
        var call = new ToolCall("forged", "other", "{}");
        Assert.IsTrue((await policy.DispatchAsync(call, (PermissionMode.Plan, sink), Token)).IsError);
        Assert.AreEqual(0, sink.Approvals);
    }

    [TestMethod]
    [DataRow(PermissionMode.Manual, ToolEffect.Read, false, true, 0)]
    [DataRow(PermissionMode.Auto, ToolEffect.Edit, false, true, 1)]
    [DataRow(PermissionMode.DontAsk, ToolEffect.Read, false, true, 0)]
    [DataRow(PermissionMode.DontAsk, ToolEffect.Edit, false, false, 0)]
    [DataRow(PermissionMode.DontAsk, ToolEffect.UserInput, false, false, 0)]
    [DataRow(PermissionMode.BypassPermissions, ToolEffect.Process, false, true, 0)]
    [DataRow(PermissionMode.BypassPermissions, ToolEffect.Opaque, true, false, 0)]
    public async Task CompatibleModesKeepUnityGrantAndPromptRules(
        PermissionMode mode, ToolEffect effect, bool unity, bool allowed, int approvals)
    {
        await using var owner = await AcquireAsync();
        var runtime = new Runtime();
        var definition = Define(effect) with { RequiresUnityGrant = unity };
        var registry = new ToolRegistry(new Provider(definition));
        var policy = new SessionToolPolicy(owner, registry, runtime) { UseLegacyPermissionModes = true };
        var sink = new Sink();
        var call = new ToolCall("tool-1", definition.Name, "{}");

        var result = await policy.DispatchAsync(call, (mode, sink), Token);

        Assert.AreEqual(!allowed, result.IsError);
        Assert.AreEqual(allowed ? 1 : 0, runtime.Executions.Count);
        Assert.AreEqual(approvals, sink.Approvals);
    }

    [TestMethod]
    public async Task ApprovalCannotGrantUnityOrChangeAnUnregisteredTool()
    {
        await using var owner = await AcquireAsync();
        var runtime = new Runtime();
        var definition = Define(ToolEffect.Opaque) with { RequiresUnityGrant = true };
        var policy = Configure(owner, definition, runtime);
        var sink = new Sink();
        var call = new ToolCall("tool-1", definition.Name, "{}");

        var ungranted = await policy.DispatchAsync(call, (PermissionMode.Manual, sink), Token);
        var unknown = await policy.DispatchAsync(call with { Name = "unregistered" }, (PermissionMode.Manual, sink), Token);
        Assert.IsTrue(ungranted.IsError);
        Assert.IsTrue(unknown.IsError);
        Assert.AreEqual(0, sink.Approvals);
        Assert.AreEqual(0, runtime.Executions.Count);

        var registry = new ToolRegistry(new Provider(definition));
        var granted = new SessionToolPolicy(owner, registry, runtime) { UnityGranted = true };
        var result = await granted.DispatchAsync(call, (PermissionMode.Manual, sink), Token);
        Assert.IsFalse(result.IsError);
        Assert.AreEqual(1, sink.Approvals);
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task FullAutoRequiresBothSnapshotAndVerifiedWorktree(bool advertised, bool verified)
    {
        await using var owner = await AcquireAsync(advertised);
        var runtime = new Runtime { IsWorktree = verified };
        var policy = Configure(owner, Define(ToolEffect.Process), runtime);

        await Assert.ThrowsExactlyAsync<AgentBackendException>(
            () => policy.EnsureAvailableAsync(PermissionMode.FullAuto, Token).AsTask());

        Assert.AreEqual(0, runtime.Executions.Count);
    }

    [TestMethod]
    public async Task InvalidOriginalAndReplacementArgumentsNeverReachExecutor()
    {
        await using var owner = await AcquireAsync();
        var runtime = new Runtime();
        var definition = Define(ToolEffect.Edit) with { PathArguments = ["source", "destination"] };
        var policy = Configure(owner, definition, runtime);
        var sink = new Sink();
        var call = new ToolCall("tool-1", definition.Name, "{}");

        string[] invalid = [
            "[]",
            """{"source":"one","source":"two","destination":"three"}""",
            """{"source":"one","destination":"../other"}""",
            """{"source":"one","destination":["two","../other"]}""",
            """{"source":"one"}"""
        ];
        for (var i = 0; i < invalid.Length; i++)
        {
            var result = await policy.DispatchAsync(call with { ArgumentsJson = invalid[i] }, (PermissionMode.Manual, sink), Token);
            Assert.IsTrue(result.IsError, invalid[i]);
        }
        Assert.AreEqual(0, sink.Approvals);

        sink.Decide = () => new ApprovalDecision(true, invalid[2]);
        var valid = call with { ArgumentsJson = """{"source":"one","destination":"two"}""" };
        var replaced = await policy.DispatchAsync(valid, (PermissionMode.Manual, sink), Token);
        Assert.IsTrue(replaced.IsError);
        Assert.AreEqual(1, sink.Approvals);
        Assert.AreEqual(0, runtime.Executions.Count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LinkedDirectoryIsRejectedBeforeOrAfterApproval(bool replaceDuringApproval)
    {
        if (OperatingSystem.IsWindows() && !CanCreateSymbolicLink())
        {
            Assert.Inconclusive("The current Windows account cannot create symbolic links.");
        }

        await using var owner = await AcquireAsync();
        var outside = _root.CreateSubdirectory("outside");
        var link = Path.Combine(_working.FullName, "nested");
        if (!replaceDuringApproval)
        {
            Directory.CreateSymbolicLink(link, outside.FullName);
        }
        else
        {
            Directory.CreateDirectory(link);
        }

        var runtime = new Runtime();
        var definition = Define(ToolEffect.Edit) with { PathArguments = ["path"] };
        var policy = Configure(owner, definition, runtime);
        var sink = new Sink
        {
            Decide = () =>
            {
                Directory.Delete(link);
                Directory.CreateSymbolicLink(link, outside.FullName);
                return new ApprovalDecision(true);
            }
        };
        var call = new ToolCall("tool-1", definition.Name, """{"path":"nested/file"}""");

        var result = await policy.DispatchAsync(call, (PermissionMode.Manual, sink), Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(replaceDuringApproval ? 1 : 0, sink.Approvals);
        Assert.AreEqual(0, runtime.Executions.Count);
    }

    [TestMethod]
    public async Task StaleLeaseCannotExecuteAfterTheHostApproves()
    {
        await using var owner = await AcquireAsync();
        var runtime = new Runtime();
        var definition = Define(ToolEffect.Edit);
        var policy = Configure(owner, definition, runtime);
        var sink = new Sink();
        var call = new ToolCall("tool-1", definition.Name, "{}");
        SessionAccess? replacement = null;
        sink.DecideAsync = async () =>
        {
            replacement = await _project.TakeoverAsync(owner.ActiveLease!, Token);
            return new ApprovalDecision(true);
        };

        try
        {
            await Assert.ThrowsExactlyAsync<SessionOwnershipException>(
                () => policy.DispatchAsync(call, (PermissionMode.Manual, sink), Token).AsTask());
            Assert.AreEqual(0, runtime.Executions.Count);
        }
        finally
        {
            if (replacement is not null)
            {
                await replacement.DisposeAsync();
            }
        }
    }

    [TestMethod]
    public async Task WorktreeLossDuringUserInputPreventsFullAutoDispatch()
    {
        await using var owner = await AcquireAsync(true);
        var runtime = new Runtime { IsWorktree = true };
        var policy = Configure(owner, Define(ToolEffect.UserInput), runtime);
        var sink = new Sink
        {
            Decide = () =>
            {
                runtime.IsWorktree = false;
                return new ApprovalDecision(true);
            }
        };
        var call = new ToolCall("tool-1", "sample", "{}");
        var failure = await Assert.ThrowsExactlyAsync<AgentBackendException>(
            () => policy.DispatchAsync(call, (PermissionMode.FullAuto, sink), Token).AsTask());

        Assert.AreEqual("tool_mode_unavailable", failure.Code);
        Assert.AreEqual(0, runtime.Executions.Count);
    }

    [TestMethod]
    [DataRow(".parley/sessions")]
    [DataRow(".git")]
    [DataRow("nested/.git/config")]
    public async Task ToolPathsCannotTargetProtectedProjectState(string path)
    {
        await using var owner = await AcquireAsync();
        var runtime = new Runtime();
        var definition = Define(ToolEffect.Edit) with { PathArguments = ["path"] };
        var policy = Configure(owner, definition, runtime);
        var sink = new Sink();
        var folder = _working.CreateSubdirectory("nested");
        folder.CreateSubdirectory(".git");
        _working.CreateSubdirectory(".parley");
        var arguments = System.Text.Json.JsonSerializer.Serialize(new { path });
        var call = new ToolCall("tool-1", definition.Name, arguments);

        var result = await policy.DispatchAsync(call, (PermissionMode.AcceptEdits, sink), Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(0, runtime.Executions.Count);
    }

    [TestMethod]
    public async Task LinkedWorkingDirectoryAncestorIsRejected()
    {
        if (OperatingSystem.IsWindows() && !CanCreateSymbolicLink())
        {
            Assert.Inconclusive("The current Windows account cannot create symbolic links.");
        }

        var parent = _root.CreateSubdirectory("real");
        parent.CreateSubdirectory("project");
        var link = Path.Combine(_root.FullName, "redirect");
        Directory.CreateSymbolicLink(link, parent.FullName);
        var working = Path.Combine(link, "project");
        var capabilities = new SessionCapabilitySnapshot([], []);
        var configuration = new SessionCreateRequest(working, "test", capabilities);
        var metadata = await _storage.CreateAsync(configuration, Token);
        await using var owner = await _project.AcquireAsync(metadata.Id, Token);
        var runtime = new Runtime();
        var definition = Define(ToolEffect.Edit) with { PathArguments = ["path"] };
        var policy = Configure(owner, definition, runtime);
        var sink = new Sink();
        var call = new ToolCall("tool-1", definition.Name, """{"path":"file"}""");

        var result = await policy.DispatchAsync(call, (PermissionMode.AcceptEdits, sink), Token);

        Assert.IsTrue(result.IsError);
        Assert.AreEqual(0, runtime.Executions.Count);
    }

    private bool CanCreateSymbolicLink()
    {
        var link = Path.Combine(_root.FullName, "probe");
        try
        {
            Directory.CreateSymbolicLink(link, _working.FullName);
            Directory.Delete(link);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<SessionAccess> AcquireAsync(bool worktree = false)
    {
        string[] features = worktree ? [SessionToolPolicy.WorktreeCapability] : [];
        var capabilities = new SessionCapabilitySnapshot([], features);
        var request = new SessionCreateRequest(_working.FullName, "test", capabilities);
        var session = await _storage.CreateAsync(request, Token);
        return await _project.AcquireAsync(session.Id, Token);
    }

    private static ToolDefinition Define(ToolEffect effect) =>
        new("sample", "A sample tool", """{"type":"object"}""") { Effect = effect };

    private static SessionToolPolicy Configure(SessionAccess owner, ToolDefinition definition, Runtime runtime)
    {
        var provider = new Provider(definition);
        var registry = new ToolRegistry(provider);
        return new SessionToolPolicy(owner, registry, runtime);
    }

    private sealed class Provider(ToolDefinition tool) : IToolProvider
    {
        public IReadOnlyList<ToolDefinition> Tools { get; } = [tool];
    }

    private sealed class AdmissionGate(ISessionFileLocks locks) : ISessionFileLocks
    {
        private volatile bool _blocked;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Block() => _blocked = true;
        public void Release() => _blocked = false;

        public IDisposable? TryAcquire(string path)
        {
            if (_blocked && Path.GetFileName(path) == "session.lock")
            {
                Entered.TrySetResult();
                return null;
            }

            return locks.TryAcquire(path);
        }
    }

    private sealed class Runtime : IWorktreeToolExecutor
    {
        public bool IsWorktree { get; set; }
        public List<BoundedToolInvocation> Executions { get; } = [];
        public Func<bool> Validate { get; init; } = () => true;
        public bool ValidateArguments(ToolCall call) => Validate();

        public ValueTask<ToolCompleted> ExecuteAsync(BoundedToolInvocation invocation, CancellationToken cancellationToken)
        {
            Executions.Add(invocation);
            return ValueTask.FromResult(new ToolCompleted(invocation.Call.Id, "completed"));
        }

        public ValueTask<bool> VerifyWorktreeAsync(SessionMetadata session, CancellationToken cancellationToken) =>
            ValueTask.FromResult(IsWorktree);
    }

    private sealed class Sink : IAgentSink
    {
        public Func<ApprovalDecision> Decide { get; set; } = () => new ApprovalDecision(true);
        public Func<Task<ApprovalDecision>>? DecideAsync { get; set; }
        public int Approvals { get; private set; }
        public List<BackendEvent> Events { get; } = [];

        public ValueTask PublishAsync(BackendEvent message, CancellationToken cancellationToken)
        {
            Events.Add(message);
            return ValueTask.CompletedTask;
        }

        public async ValueTask<ApprovalDecision> RequestApprovalAsync(ToolCall call, CancellationToken cancellationToken)
        {
            Approvals++;
            return DecideAsync is null ? Decide() : await DecideAsync();
        }
    }
}
