using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using Parley.ConsoleHost;
using Parley.Core.Codex;

namespace Parley.Core.Tests;

[TestClass]
public sealed class GovernedCodexStartupTests
{
    [TestMethod]
    public async Task GovernedPolicyCannotBeRemovedByReplacingBindingMetadata()
    {
        await using var stored = await ToolPolicyReplaySession.CreateAsync("codex");
        var backend = Substitute.For<IAgentBackend>();
        var host = new StartupHost(_ => ValueTask.CompletedTask);
        var binding = stored.Owner.CreateBinding();
        var stripped = new SessionCapabilitySnapshot([], []);
        var metadata = binding.Metadata with
        {
            Configuration = binding.Metadata.Configuration with { Capabilities = stripped }
        };
        var replaced = binding with { Metadata = metadata };
        await using var session = new AgentSession(backend, host, replaced);
        var request = stored.Turn("test", ToolEffect.Read, PermissionMode.Manual);
        request = request with
        {
            Session = request.Session with { BackendSessionId = GovernedCodexReplay.ThreadId },
            ToolPolicy = null
        };

        var result = await session.RunTurnAsync(request, CancellationToken.None);

        Assert.AreEqual(TurnStatus.Failed, result.Status);
        Assert.AreEqual("codex_governed_policy_required", result.ErrorCode);
        await backend.DidNotReceiveWithAnyArgs().RunTurnAsync(request, null!, default);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancellationFromStartupEventLeavesFirstTurnRetryable(bool reopen)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var token = timeout.Token;
        await using var stored = await ToolPolicyReplaySession.CreateAsync("codex");
        var first = new CodexReplay();
        var initial = new GovernedCodexReplay(first, stored);
        var second = new CodexReplay();
        var replacementId = Guid.NewGuid().ToString("D");
        var retry = new GovernedCodexReplay(second, stored, replacementId);
        var runner = new SequencedRunner(initial, retry);
        var options = new CodexOptions();
        var host = new StartupHost(started =>
        {
            Assert.IsTrue(started.IsPending);
            if (started.BackendSessionId == GovernedCodexReplay.ThreadId)
            {
                cancel.Cancel();
            }

            return ValueTask.CompletedTask;
        });
        await using var session = new AgentSession(new CodexBackend(runner, options), host, stored.Owner.CreateBinding());
        var request = stored.Turn("test", ToolEffect.Read, PermissionMode.Manual);
        var firstTurn = session.RunTurnAsync(request, cancel.Token);
        await initial.OpenAsync(false, token);
        Assert.AreEqual(TurnStatus.Cancelled, (await firstTurn).Status);
        Assert.IsFalse(first.HasPendingRequest());
        Assert.IsFalse(File.Exists(initial.PathOnDisk));
        await AssertStartupHistoryAsync(stored.Owner, [("backend_session_pending", GovernedCodexReplay.ThreadId)], token);

        if (reopen)
        {
            await session.DisposeAsync();
            await stored.ReopenAsync();
            await using var reopened = new AgentSession(new CodexBackend(runner, options), host, stored.Owner.CreateBinding());
            await VerifyReplacementAsync(reopened, stored, (second, retry, replacementId));
        }
        else
        {
            await VerifyReplacementAsync(session, stored, (second, retry, replacementId));
        }
    }

    [TestMethod]
    public async Task TakeoverDuringStartupEventLeavesCandidateUncommitted()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var stored = await ToolPolicyReplaySession.CreateAsync("codex");
        var first = new CodexReplay();
        var initial = new GovernedCodexReplay(first, stored);
        var store = new ProjectSessionStore(stored.Storage, new OperatingSystemSessionFileLocks());
        var observed = stored.Owner.ActiveLease!;
        SessionAccess? replacementOwner = null;
        var host = new StartupHost(async started =>
        {
            Assert.IsTrue(started.IsPending);
            replacementOwner = await store.TakeoverAsync(observed, token);
        });
        var options = new CodexOptions();
        await using var session = new AgentSession(new CodexBackend(initial, options), host, stored.Owner.CreateBinding());
        var request = stored.Turn("test", ToolEffect.Read, PermissionMode.Manual);
        var firstTurn = session.RunTurnAsync(request, token);
        await initial.OpenAsync(false, token);
        try
        {
            try
            {
                await firstTurn;
                Assert.Fail("The previous owner finished a turn after takeover.");
            }
            catch (Exception error) when (error is SessionPersistenceException or SessionOwnershipException)
            {
            }

            Assert.IsNotNull(replacementOwner);
            Assert.IsTrue(replacementOwner.IsWritable);
            Assert.IsFalse(first.HasPendingRequest());
            Assert.IsFalse(File.Exists(initial.PathOnDisk));
            await AssertStartupHistoryAsync(replacementOwner, [("backend_session_pending", GovernedCodexReplay.ThreadId)], token);
        }
        finally
        {
            if (replacementOwner is not null)
            {
                await replacementOwner.DisposeAsync();
            }
        }
    }

    private static async Task VerifyReplacementAsync(
        AgentSession session, ToolPolicyReplaySession stored,
        (CodexReplay Process, GovernedCodexReplay Runner, string Id) retry)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var request = stored.Turn("test", ToolEffect.Read, PermissionMode.Manual);
        var explicitId = request.Session with { BackendSessionId = GovernedCodexReplay.ThreadId };
        var refused = await session.RunTurnAsync(request with { Session = explicitId }, token);
        Assert.AreEqual("codex_governed_state_invalid", refused.ErrorCode);
        Assert.IsNull(retry.Process.Request);

        var turn = session.RunTurnAsync(request, token);
        var setup = await retry.Runner.OpenAsync(false, token);
        await retry.Runner.ExpectAsync("turn/start", token);
        (string, string)[] expected =
        [
            ("backend_session_pending", GovernedCodexReplay.ThreadId),
            ("backend_session_pending", retry.Id),
            ("backend_session_started", retry.Id)
        ];
        await AssertStartupHistoryAsync(stored.Owner, expected, token);
        await retry.Runner.PersistRolloutAsync(setup["params"]!["dynamicTools"]!);
        retry.Process.Send(retry.Runner.Line(3));
        retry.Process.Send(retry.Runner.Line(4));
        retry.Process.Send(retry.Runner.Line(6));
        Assert.AreEqual(TurnStatus.Completed, (await turn).Status);
    }

    private static async Task AssertStartupHistoryAsync(
        SessionAccess access, (string, string)[] expected, CancellationToken token)
    {
        var records = new List<(string, string)>();
        await foreach (var entry in access.ReadHistoryAsync(cancellationToken: token))
        {
            var record = entry.Record;
            if (record.Kind is "backend_session_pending" or "backend_session_started")
            {
                records.Add((record.Kind, record.BackendSessionId!));
            }
        }

        CollectionAssert.AreEqual(expected, records.ToArray());
    }

    private sealed class StartupHost(Func<BackendSessionStarted, ValueTask> onStarted) : ISessionHost
    {
        public ValueTask PublishAsync(SessionEvent message) =>
            message is BackendEventReceived { Event: BackendSessionStarted started }
                ? onStarted(started)
                : ValueTask.CompletedTask;

        public ValueTask<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            throw new AssertFailedException("No approval is expected during thread startup.");
    }

    private sealed class SequencedRunner(GovernedCodexReplay first, GovernedCodexReplay second) : IGovernedCodexRunner
    {
        private int _starts;

        public ValueTask<IRunningProcess> StartAsync(ProcessRequest request, CancellationToken cancellationToken) =>
            first.StartAsync(request, cancellationToken);

        public ValueTask<string> GetProtectedHomeAsync(SessionMetadata session, CancellationToken cancellationToken) =>
            first.GetProtectedHomeAsync(session, cancellationToken);

        public ValueTask<IRunningProcess> StartGovernedAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            var runner = ++_starts == 1 ? first : second;
            return runner.StartGovernedAsync(request, cancellationToken);
        }
    }
}
