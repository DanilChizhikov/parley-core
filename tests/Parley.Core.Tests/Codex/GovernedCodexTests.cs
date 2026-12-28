using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.Core.Codex;

namespace Parley.Core.Tests;

[TestClass]
public sealed class GovernedCodexTests
{
    [TestMethod]
    [DataRow("resume")]
    [DataRow("missing-rollout")]
    [DataRow("tampered-rollout")]
    [DataRow("tampered-snapshot")]
    [DataRow("changed-catalog")]
    [DataRow("downgrade")]
    [DataRow("foreign-thread")]
    public async Task OnlyMatchingGovernedStateCanResume(string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var stored = await ToolPolicyReplaySession.CreateAsync("codex");
        var first = new CodexReplay();
        var initial = new GovernedCodexReplay(first, stored);
        var host = new Host();
        var options = new CodexOptions();
        await using (var session = new AgentSession(new CodexBackend(initial, options), host, stored.Owner.CreateBinding()))
        {
            var request = stored.Turn("test", ToolEffect.Edit, PermissionMode.FullAuto);
            var run = session.RunTurnAsync(request, token);
            var setup = await initial.OpenAsync(false, token);
            var declarations = setup["params"]!["dynamicTools"]!;
            Assert.AreEqual("test", declarations[0]!["name"]!.GetValue<string>());
            Assert.AreEqual("legacy", setup["params"]!["historyMode"]!.GetValue<string>());
            Assert.IsFalse(setup["params"]!["ephemeral"]!.GetValue<bool>());
            var start = await initial.ExpectAsync("turn/start", token);
            Assert.AreEqual(request.Prompt, start["params"]!["input"]![0]!["text"]!.GetValue<string>());

            await foreach (var entry in stored.Owner.ReadHistoryAsync(cancellationToken: token))
            {
                if (entry.Record.Kind == "backend_session_started")
                {
                    var snapshot = JsonNode.Parse(entry.Record.GovernedSnapshot!)!;
                    Assert.AreEqual(GovernedCodexReplay.ThreadId, snapshot["threadId"]!.GetValue<string>());
                    Assert.AreEqual("Edit", snapshot["tools"]![0]!["effect"]!.GetValue<string>());
                    host.SnapshotSeen = true;
                }
            }

            Assert.IsTrue(host.SnapshotSeen);
            await CheckDispatchAsync(first, initial, token);
            if (scenario != "missing-rollout")
            {
                var persisted = scenario == "tampered-rollout" ? new JsonArray() : declarations;
                await initial.PersistRolloutAsync(persisted);
            }

            Assert.AreEqual(TurnStatus.Completed, (await run).Status);
        }

        if (scenario == "tampered-snapshot")
        {
            var poisoned = new SessionRecord("backend_session_started", Guid.NewGuid())
            {
                BackendSessionId = GovernedCodexReplay.ThreadId,
                GovernedSnapshot = """{"version":1,"threadId":"forged"}"""
            };
            await stored.Owner.CreateBinding().Store.AppendAsync(stored.Owner.Metadata.Id, poisoned, token);
        }

        await stored.ReopenAsync();
        var second = new CodexReplay();
        var resumed = new GovernedCodexReplay(second, stored);
        await using var reopened = new AgentSession(new CodexBackend(resumed, options), host, stored.Owner.CreateBinding());
        var tool = scenario == "changed-catalog" ? "different" : "test";
        var turn = stored.Turn(tool, ToolEffect.Edit, PermissionMode.FullAuto);
        if (scenario == "foreign-thread")
        {
            turn = turn with { Session = turn.Session with { BackendSessionId = Guid.NewGuid().ToString() } };
        }
        else if (scenario == "downgrade")
        {
            turn = turn with { ToolPolicy = null, Mode = PermissionMode.Manual };
        }

        var resumedTurn = reopened.RunTurnAsync(turn, token);
        if (scenario == "resume")
        {
            var resume = await resumed.OpenAsync(true, token);
            var parameters = resume["params"]!;
            Assert.AreEqual(GovernedCodexReplay.ThreadId, parameters["threadId"]!.GetValue<string>());
            Assert.IsNull(parameters["path"]);
            Assert.IsNull(parameters["dynamicTools"]);
            await resumed.ExpectAsync("turn/start", token);
            await CheckDispatchAsync(second, resumed, token);
            Assert.AreEqual(TurnStatus.Completed, (await resumedTurn).Status);
            Assert.AreEqual(2, host.Executions);
        }
        else
        {
            var code = scenario == "downgrade" ? "codex_governed_policy_required" : "codex_governed_state_invalid";
            Assert.AreEqual(code, (await resumedTurn).ErrorCode);
            Assert.IsNull(second.Request);
        }
    }

    [TestMethod]
    public async Task ExistingFullCatalogCanResumePlanThenManualWithoutLosingEditTool()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var stored = await ToolPolicyReplaySession.CreateAsync("codex");
        var host = new Host { ApproveManual = true };
        var options = new CodexOptions();
        PermissionMode[] modes = [PermissionMode.FullAuto, PermissionMode.Plan, PermissionMode.Manual];
        for (var i = 0; i < modes.Length; i++)
        {
            if (i != 0)
                await stored.ReopenAsync();
            var process = new CodexReplay();
            var replay = new GovernedCodexReplay(process, stored);
            await using var session = new AgentSession(new CodexBackend(replay, options), host, stored.Owner.CreateBinding());
            var request = stored.Turn("test", ToolEffect.Edit, modes[i]);
            var running = session.RunTurnAsync(request, token);
            var setup = await replay.OpenAsync(i != 0, token);
            var declarations = setup["params"]!["dynamicTools"];
            if (i == 0)
                Assert.AreEqual("test", declarations![0]!["name"]!.GetValue<string>());
            else
                Assert.IsNull(declarations);
            await replay.ExpectAsync("turn/start", token);
            if (i == 0)
                await replay.PersistRolloutAsync(declarations!);
            process.Send(replay.Line(3));
            process.Send(replay.Line(4));
            process.Send(replay.Line(5));
            var response = await process.ReceiveAsync(token);
            Assert.AreEqual(modes[i] != PermissionMode.Plan, response["result"]!["success"]!.GetValue<bool>());
            process.Send(replay.Line(6));
            Assert.AreEqual(TurnStatus.Completed, (await running.WaitAsync(token)).Status);
        }
        Assert.AreEqual(2, host.Executions);
    }

    [TestMethod]
    [DataRow("unverified-version")]
    [DataRow("missing-snapshot")]
    public async Task GovernedStartRejectsUnverifiableState(string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var stored = await ToolPolicyReplaySession.CreateAsync("codex");
        var process = new CodexReplay();
        var runner = new GovernedCodexReplay(process, stored);
        var options = new CodexOptions();
        var host = new Host();
        await using var session = new AgentSession(new CodexBackend(runner, options), host, stored.Owner.CreateBinding());
        var turn = stored.Turn("test", ToolEffect.Read, PermissionMode.Manual);
        if (scenario == "missing-snapshot")
        {
            turn = turn with { Session = turn.Session with { BackendSessionId = GovernedCodexReplay.ThreadId } };
        }

        var running = session.RunTurnAsync(turn, token);
        if (scenario == "unverified-version")
        {
            await runner.ExpectAsync("initialize", token);
            process.Send(runner.Line(0).Replace("0.169.1", "0.170.0", StringComparison.Ordinal));
        }

        Assert.AreEqual("codex_governed_state_invalid", (await running).ErrorCode);
        Assert.AreEqual(0, host.Executions);
    }

    private static async Task CheckDispatchAsync(CodexReplay process, GovernedCodexReplay replay, CancellationToken token)
    {
        process.Send(replay.Line(3));
        process.Send(replay.Line(4));
        var call = replay.Line(5);
        process.Send(call.Replace("turn-example", "different-turn", StringComparison.Ordinal));
        var foreignTurn = await process.ReceiveAsync(token);
        Assert.AreEqual(-32602, foreignTurn["error"]!["code"]!.GetValue<int>());
        process.Send(call.Replace(GovernedCodexReplay.ThreadId, "different-thread", StringComparison.Ordinal));
        var foreignThread = await process.ReceiveAsync(token);
        Assert.AreEqual(-32602, foreignThread["error"]!["code"]!.GetValue<int>());

        process.Send(call);
        var success = await process.ReceiveAsync(token);
        Assert.IsTrue(success["result"]!["success"]!.GetValue<bool>());
        Assert.AreEqual("inputText", success["result"]!["contentItems"]![0]!["type"]!.GetValue<string>());
        Assert.AreEqual("governed-result", success["result"]!["contentItems"]![0]!["text"]!.GetValue<string>());

        string[] denials =
        [
            call.Replace("call-example", "duplicate", StringComparison.Ordinal),
            call.Replace("call-one", "repeat-request", StringComparison.Ordinal),
            call.Replace("call-example", "alien", StringComparison.Ordinal)
                .Replace("call-one", "call-two", StringComparison.Ordinal).Replace("null", "\"alien\"", StringComparison.Ordinal),
            call.Replace("call-example", "unknown", StringComparison.Ordinal)
                .Replace("call-one", "call-three", StringComparison.Ordinal).Replace("\"test\"", "\"unknown\"", StringComparison.Ordinal)
        ];
        for (var i = 0; i < denials.Length; i++)
        {
            process.Send(denials[i]);
            var denial = await process.ReceiveAsync(token);
            Assert.IsFalse(denial["result"]!["success"]!.GetValue<bool>());
        }

        process.Send(replay.Line(6));
    }

    private sealed class Host : ISessionHost
    {
        public bool SnapshotSeen { get; set; }
        public bool ApproveManual { get; init; }
        public int Executions { get; private set; }

        public ValueTask PublishAsync(SessionEvent message)
        {
            if (message is BackendEventReceived { Event: ToolCompleted { IsError: false } })
            {
                Executions++;
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            ApproveManual ? ValueTask.FromResult(new ApprovalDecision(true)) :
                throw new AssertFailedException("An edit in FullAuto must not request approval.");
    }
}
