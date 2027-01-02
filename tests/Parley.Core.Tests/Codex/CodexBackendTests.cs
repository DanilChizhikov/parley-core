using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using Parley.ConsoleHost;
using Parley.Core.Codex;

namespace Parley.Core.Tests;

[TestClass]
public sealed class CodexBackendTests
{
    [TestMethod]
    public async Task PersistentIsAvailableOnlyOnTheAdvertisingModel()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var process = new CodexReplay();
        var options = new CodexOptions();
        await using var backend = new CodexBackend(process, options);
        var discovery = backend.ReadModelsAsync("/project", token);
        await ExpectMethodAsync(process, "initialize", token);
        process.Send("""{"id":1,"result":{}}""");
        await ExpectMethodAsync(process, "initialized", token);
        await ExpectMethodAsync(process, "account/read", token);
        process.Send("""{"id":2,"result":{"requiresOpenaiAuth":false}}""");
        await ExpectMethodAsync(process, "model/list", token);
        process.Send("""
            {"id":3,"result":{"data":[{"model":"one","supportedReasoningEfforts":[{"reasoningEffort":"low"},{"reasoningEffort":"persistent"}]},{"model":"two"}]}}
            """);

        var catalog = await discovery.WaitAsync(token);

        Assert.IsTrue(catalog.Models[0].SupportsPersistent);
        Assert.IsFalse(catalog.Models[1].SupportsPersistent);
        CollectionAssert.AreEqual(new[] { "low" }, catalog.Models[0].ReasoningEfforts!.ToArray());
        CollectionAssert.AreEqual(new[] { "low" }, catalog.ReasoningEfforts.ToArray());
    }

    [TestMethod]
    public async Task PersistentIsSentAsTheSingleEffortForPlanTurns()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var process = new CodexReplay();
        var lines = CodexReplay.Load("turn");
        var options = new CodexOptions { ReasoningEffort = "persistent" };
        var backend = new CodexBackend(process, options);
        var host = new TurnHost();
        await using var session = new AgentSession(backend, host);
        var request = Turn() with { Mode = PermissionMode.Plan };
        var running = session.RunTurnAsync(request, token);
        await OpenThreadAsync(process, lines, token);
        var start = await ExpectMethodAsync(process, "turn/start", token);
        var parameters = start["params"]!;
        Assert.AreEqual("persistent", parameters["effort"]!.GetValue<string>());
        Assert.AreEqual("persistent", parameters["collaborationMode"]!["settings"]!["reasoning_effort"]!.GetValue<string>());
        process.Send(lines[6]);
        process.Send(lines[15]);
        Assert.AreEqual(TurnStatus.Completed, (await running.WaitAsync(token)).Status);
    }

    [TestMethod]
    public async Task ListsModelsAcrossPagesBeforeOpeningAnyThread()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var process = new CodexReplay();
        var options = new CodexOptions();
        await using var backend = new CodexBackend(process, options);
        var discovery = backend.ReadModelsAsync("/project", token);
        await ExpectMethodAsync(process, "initialize", token);
        process.Send("""{"id":1,"result":{}}""");
        await ExpectMethodAsync(process, "initialized", token);
        await ExpectMethodAsync(process, "account/read", token);
        process.Send("""{"id":2,"result":{"requiresOpenaiAuth":false}}""");
        await ExpectMethodAsync(process, "model/list", token);
        process.Send("""
            {"id":3,"result":{"data":[{"model":"first","displayName":"First","supportedReasoningEfforts":[{"reasoningEffort":"high"}]},{"model":"private","hidden":true}],"nextCursor":"more"}}
            """);
        var next = await ExpectMethodAsync(process, "model/list", token);
        Assert.AreEqual("more", next["params"]!["cursor"]!.GetValue<string>());
        process.Send("""{"id":4,"result":{"data":[{"model":"second"}],"nextCursor":null}}""");

        var catalog = await discovery.WaitAsync(token);

        CollectionAssert.AreEqual(new[] { "first", "second" }, catalog.Models.Select(model => model.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "high" }, catalog.ReasoningEfforts.ToArray());
        Assert.IsFalse(process.HasPendingRequest());
    }

    [TestMethod]
    public async Task ReadsPlanWindowsBeforeOpeningAnyThread()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var process = new CodexReplay();
        var options = new CodexOptions();
        await using var backend = new CodexBackend(process, options);
        var discovery = backend.ReadPlanLimitsAsync("/project", token);
        await ExpectMethodAsync(process, "initialize", token);
        process.Send("""{"id":1,"result":{}}""");
        await ExpectMethodAsync(process, "initialized", token);
        await ExpectMethodAsync(process, "account/read", token);
        process.Send("""{"id":2,"result":{"requiresOpenaiAuth":false}}""");
        await ExpectMethodAsync(process, "account/rateLimits/read", token);
        process.Send("""
            {"id":3,"result":{"rateLimits":{"primary":{"usedPercent":50}},"rateLimitsByLimitId":{"codex":{"primary":{"usedPercent":17,"windowDurationMins":10080},"secondary":{"usedPercent":5,"windowDurationMins":300,"resetsAt":1893456000}}}}}
            """);

        var limits = await discovery.WaitAsync(token);

        var session = new PlanLimitWindow(5, DateTimeOffset.FromUnixTimeSeconds(1893456000));
        var weekly = new PlanLimitWindow(17, null);
        Assert.AreEqual(new PlanLimitsReported(session, weekly), limits);
        Assert.IsFalse(process.HasPendingRequest());
    }

    [TestMethod]
    public async Task ReportsContextAndDeduplicatesUsageWithoutDroppingPartialLimits()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var process = new CodexReplay();
        var lines = CodexReplay.Load("turn");
        var host = new TurnHost();
        await using var session = CreateSession(process, host);
        var request = Turn();
        var running = session.RunTurnAsync(request, token);
        await OpenThreadAsync(process, lines, token);
        await ExpectMethodAsync(process, "turn/start", token);
        process.Send(lines[3]);
        process.Send(lines[6]);
        const string usage = """
            {"method":"thread/tokenUsage/updated","params":{"threadId":"thread-example","turnId":"turn-example","tokenUsage":{"last":{"inputTokens":12,"cachedInputTokens":4,"outputTokens":3,"reasoningOutputTokens":2,"totalTokens":15},"total":{"totalTokens":15},"modelContextWindow":1000}}}
            """;
        process.Send(usage);
        process.Send(usage);
        process.Send("""{"method":"account/rateLimits/updated","params":{"rateLimits":{"primary":{"usedPercent":9}}}}""");
        process.Send(lines[15]);

        var finished = await running.WaitAsync(token);

        Assert.AreEqual(TurnStatus.Completed, finished.Status);
        var events = host.Events.OfType<BackendEventReceived>().Select(item => item.Event).ToArray();
        var report = events.OfType<UsageReported>().Single();
        Assert.AreEqual(4L, report.CacheReadTokens);
        Assert.AreEqual(2L, report.ReasoningTokens);
        Assert.IsTrue(report.InputIncludesCachedTokens);
        var context = new ContextUsageReported(15, 1000);
        CollectionAssert.AreEqual(new[] { context, context }, events.OfType<ContextUsageReported>().ToArray());
        var limits = new PlanLimitsReported(new PlanLimitWindow(9, null), null);
        Assert.AreEqual(limits, events.OfType<PlanLimitsReported>().Single());
    }

    [TestMethod]
    [DataRow("yes", "default", "Implement the plan.")]
    [DataRow("Include tests", "plan", "Include tests")]
    [DataRow("no", null, null)]
    [DataRow(null, null, null)]
    public async Task ConsoleContinuesReviewedPlanInTheSameThread(string? answer, string? nextMode, string? nextPrompt)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var first = new CodexReplay();
        var next = new CodexReplay();
        var runner = Substitute.For<IProcessRunner>();
        var initial = ValueTask.FromResult<IRunningProcess>(first);
        var followUp = ValueTask.FromResult<IRunningProcess>(next);
        runner.StartAsync(Arg.Any<ProcessRequest>(), Arg.Any<CancellationToken>()).Returns(initial, followUp);
        using var input = answer is null ? null : new StringReader(answer);
        using var output = new StringWriter();
        var host = new ReferenceHost(output, false, input);
        var options = new CodexOptions();
        var backend = new CodexBackend(runner, options);
        await using var session = new AgentSession(backend, host);
        var image = new TurnImage("image/png", "hello"u8.ToArray());
        var request = Turn() with { Mode = PermissionMode.Plan, Prompt = string.Empty, Images = [image] };
        var lines = CodexReplay.Load("turn");
        var running = host.Plan.RunAsync(session, request, token);
        await OpenThreadAsync(first, lines, token);
        var start = await ExpectMethodAsync(first, "turn/start", token);
        var items = start["params"]!["input"]!.AsArray();
        Assert.AreEqual(1, items.Count);
        Assert.AreEqual("image", items[0]!["type"]!.GetValue<string>());
        Assert.AreEqual("data:image/png;base64,aGVsbG8=", items[0]!["url"]!.GetValue<string>());
        Assert.AreEqual("plan", start["params"]!["collaborationMode"]!["mode"]!.GetValue<string>());
        SendPlan(first, lines);

        if (nextMode is not null)
        {
            var replay = new OpeningReplay(next, lines);
            await OpenThreadAsync(replay, token, resume: true);
            var continuation = await ExpectMethodAsync(next, "turn/start", token);
            var parameters = continuation["params"]!;
            Assert.AreEqual("thread-example", parameters["threadId"]!.GetValue<string>());
            Assert.AreEqual(nextMode, parameters["collaborationMode"]!["mode"]!.GetValue<string>());
            Assert.AreEqual(nextPrompt, parameters["input"]![0]!["text"]!.GetValue<string>());
            next.Send(lines[6]);
            next.Send(lines[15]);
        }

        var finished = await running.WaitAsync(token);
        Assert.AreEqual(TurnStatus.Completed, finished.Status);
        Assert.AreEqual(nextMode is null ? 1 : 2, runner.ReceivedCalls().Count());
        var transcript = output.ToString();
        StringAssert.Contains(transcript, "[pending] Inspect the project");
        StringAssert.Contains(transcript, "[completed] Inspect the project");
        StringAssert.Contains(transcript, "# Final plan");
        Assert.IsFalse(first.HasPendingRequest());
    }

    [TestMethod]
    [DataRow("Blocking thread instructions", null)]
    [DataRow(null, "Legacy collaboration instructions")]
    [DataRow("Separate thread instructions", "Separate collaboration instructions")]
    [DataRow(null, null)]
    public async Task CollaborationPresetsAndThreadInstructionsRemainIndependent(string? threadInstructions, string? collaborationInstructions)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var first = new CodexReplay();
        var next = new CodexReplay();
        var runner = Substitute.For<IProcessRunner>();
        var initial = ValueTask.FromResult<IRunningProcess>(first);
        var followUp = ValueTask.FromResult<IRunningProcess>(next);
        runner.StartAsync(Arg.Any<ProcessRequest>(), Arg.Any<CancellationToken>()).Returns(initial, followUp);
        var host = new TurnHost { HoldFirstApproval = true };
        var options = new CodexOptions
        {
            DeveloperInstructions = collaborationInstructions,
            ThreadDeveloperInstructions = threadInstructions
        };
        var backend = new CodexBackend(runner, options);
        await using var session = new AgentSession(backend, host);
        var request = Turn() with { Mode = PermissionMode.Plan };
        var lines = CodexReplay.Load("turn");
        var running = session.RunTurnAsync(request, token);
        var opening = new OpeningReplay(first, lines);
        var thread = await ThreadParametersAsync(opening, token, resume: false);
        var expectedThread = threadInstructions ?? collaborationInstructions;
        Assert.AreEqual(expectedThread, thread["developerInstructions"]?.GetValue<string>());
        Assert.AreEqual(expectedThread is not null, thread.AsObject().ContainsKey("developerInstructions"));
        Assert.AreEqual("read-only", thread["sandbox"]!.GetValue<string>());
        var start = await ExpectMethodAsync(first, "turn/start", token);
        var parameters = start["params"]!;
        Assert.AreEqual("plan", parameters["collaborationMode"]!["mode"]!.GetValue<string>());
        var settings = parameters["collaborationMode"]!["settings"]!.AsObject();
        Assert.IsTrue(settings.ContainsKey("developer_instructions"));
        Assert.AreEqual(collaborationInstructions, settings["developer_instructions"]?.GetValue<string>());
        Assert.AreEqual("never", parameters["approvalPolicy"]!.GetValue<string>());
        Assert.AreEqual("readOnly", parameters["sandboxPolicy"]!["type"]!.GetValue<string>());
        first.Send(lines[6]);
        first.Send("""
            {"id":"denied-write","method":"item/fileChange/requestApproval","params":{"threadId":"thread-example","turnId":"turn-example","itemId":"write"}}
            """);
        var denied = await first.ReceiveAsync(token);
        Assert.AreEqual("denied-write", denied["id"]!.GetValue<string>());
        Assert.AreEqual("decline", denied["result"]!["decision"]!.GetValue<string>());
        Assert.IsFalse(host.ApprovalStarted.Task.IsCompleted);
        first.Send(lines[13]);
        await host.ApprovalStarted.Task.WaitAsync(token);
        Assert.IsFalse(running.IsCompleted);
        Assert.IsFalse(first.HasPendingRequest());
        var decision = new ApprovalDecision(true, """{"answers":{"color":["Blue"]}}""");
        host.Approval.SetResult(decision);
        var answer = await first.ReceiveAsync(token);
        Assert.AreEqual("question-1", answer["id"]!.GetValue<string>());
        Assert.AreEqual("Blue", answer["result"]!["answers"]!["color"]!["answers"]![0]!.GetValue<string>());
        first.Send("""
            {"method":"item/completed","params":{"threadId":"thread-example","turnId":"turn-example","item":{"id":"plan-example","type":"plan","text":"# Final plan"}}}
            """);
        first.Send(lines[15]);
        Assert.AreEqual(TurnStatus.Completed, (await running.WaitAsync(token)).Status);
        var approvals = host.Events.OfType<ApprovalRequested>().Select(message => message.Call).ToArray();
        Assert.HasCount(2, approvals);
        Assert.AreEqual("AskUserQuestion", approvals[0].Name);
        Assert.AreEqual("ExitPlanMode", approvals[1].Name);
        Assert.IsTrue(approvals[1].IsPlanReview);
        StringAssert.Contains(approvals[1].ArgumentsJson, "# Final plan");

        var following = request with { Prompt = "Implement the plan.", Mode = PermissionMode.Manual };
        var continuation = session.RunTurnAsync(following, token);
        var resume = new OpeningReplay(next, lines);
        var resumed = await ThreadParametersAsync(resume, token, resume: true);
        Assert.AreEqual("thread-example", resumed["threadId"]!.GetValue<string>());
        Assert.AreEqual(expectedThread, resumed["developerInstructions"]?.GetValue<string>());
        Assert.AreEqual(expectedThread is not null, resumed.AsObject().ContainsKey("developerInstructions"));
        var continued = await ExpectMethodAsync(next, "turn/start", token);
        var collaboration = continued["params"]!["collaborationMode"]!;
        Assert.AreEqual("default", collaboration["mode"]!.GetValue<string>());
        var defaultSettings = collaboration["settings"]!.AsObject();
        Assert.IsTrue(defaultSettings.ContainsKey("developer_instructions"));
        Assert.AreEqual(collaborationInstructions, defaultSettings["developer_instructions"]?.GetValue<string>());
        next.Send(lines[6]);
        next.Send(lines[15]);
        Assert.AreEqual(TurnStatus.Completed, (await continuation.WaitAsync(token)).Status);
    }

    private static async Task<JsonNode> ThreadParametersAsync(OpeningReplay replay, CancellationToken token, bool resume)
    {
        var process = replay.Process;
        await ExpectMethodAsync(process, "initialize", token);
        process.Send(replay.Lines[0]);
        await ExpectMethodAsync(process, "initialized", token);
        await ExpectMethodAsync(process, "account/read", token);
        process.Send(replay.Lines[1]);
        var method = resume ? "thread/resume" : "thread/start";
        var thread = await ExpectMethodAsync(process, method, token);
        process.Send(replay.Lines[2]);
        return thread["params"]!;
    }

    [TestMethod]
    public async Task CancelSettlesPlanReviewWithoutSendingANativeApproval()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var token = deadline.Token;
        var process = new CodexReplay();
        var host = new TurnHost { HoldFirstApproval = true };
        await using var session = CreateSession(process, host);
        var request = Turn() with { Mode = PermissionMode.Plan };
        var lines = CodexReplay.Load("turn");
        var running = session.RunTurnAsync(request, cancellation.Token);
        await OpenThreadAsync(process, lines, token);
        await ExpectMethodAsync(process, "turn/start", token);
        SendPlan(process, lines);
        await host.ApprovalStarted.Task.WaitAsync(token);

        cancellation.Cancel();
        var result = await running.WaitAsync(token);

        Assert.AreEqual(TurnStatus.Cancelled, result.Status);
        var approval = host.Events.OfType<ApprovalRequested>().Single();
        Assert.IsTrue(approval.Call.IsPlanReview);
        Assert.AreEqual("ExitPlanMode", approval.Call.Name);
        StringAssert.Contains(approval.Call.ArgumentsJson, "# Final plan");
        Assert.AreEqual(ApprovalOutcome.Cancelled, host.Events.OfType<ApprovalSettled>().Single().Outcome);
        Assert.IsFalse(process.HasPendingRequest());
    }

    [TestMethod]
    [DataRow(false, null, "decline")]
    [DataRow(true, null, "accept")]
    [DataRow(true, "{\"command\":\"ls\"}", "decline")]
    public async Task ReplaysInterleavedTurnAndPreservesRequestIds(bool allow, string? update, string nativeDecision)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var process = new CodexReplay();
        var lines = CodexReplay.Load("turn");
        var host = new TurnHost { HoldFirstApproval = true };
        await using var session = CreateSession(process, host);
        var request = Turn();
        var running = session.RunTurnAsync(request, token);
        await OpenThreadAsync(process, lines, token);
        await ExpectMethodAsync(process, "turn/start", token);
        for (var i = 3; i <= 11; i++)
        {
            process.Send(lines[i]);
        }

        var unknown = await process.ReceiveAsync(token);
        Assert.AreEqual("10", unknown["id"]!.GetValue<string>());
        Assert.AreEqual(-32601, unknown["error"]!["code"]!.GetValue<int>());
        var decision = new ApprovalDecision(allow, update);
        host.Approval.SetResult(decision);
        var denial = await process.ReceiveAsync(token);
        Assert.AreEqual(10, denial["id"]!.GetValue<int>());
        Assert.AreEqual(nativeDecision, denial["result"]!["decision"]!.GetValue<string>());
        process.Send(lines[12]);
        process.Send(lines[13]);
        var answer = await process.ReceiveAsync(token);
        Assert.AreEqual("question-1", answer["id"]!.GetValue<string>());
        Assert.AreEqual("Blue", answer["result"]!["answers"]!["color"]!["answers"]![0]!.GetValue<string>());
        process.Send(lines[14]);
        process.Send(lines[15]);

        var finished = await running.WaitAsync(token);
        Assert.AreEqual(TurnStatus.Completed, finished.Status);
        var events = host.Events.OfType<BackendEventReceived>().Select(message => message.Event).ToArray();
        CollectionAssert.AreEqual(new[] { "Hello ", "world" }, events.OfType<TextDelta>().Select(delta => delta.Text).ToArray());
        Assert.IsTrue(events.Contains(new UsageReported(12, 3)));
        Assert.IsTrue(events.Contains(new ToolCompleted("cmd-example", "/example")));
        Assert.IsFalse(process.Terminated);
        Assert.IsTrue(process.InputClosed);
        Assert.IsTrue(process.Disposed);
        Assert.IsTrue(process.ErrorDrained);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancellationInterruptsActiveTurnAndSettlesApproval(bool approval)
    {
        var timeout = TimeSpan.FromSeconds(10);
        using var deadline = new CancellationTokenSource(timeout);
        using var cancellation = new CancellationTokenSource();
        var process = new CodexReplay();
        var lines = CodexReplay.Load("interrupted");
        var host = new TurnHost { HoldFirstApproval = true };
        await using var session = CreateSession(process, host);
        var request = Turn("thread-example");
        var running = session.RunTurnAsync(request, cancellation.Token);
        var replay = new OpeningReplay(process, lines);
        await OpenThreadAsync(replay, deadline.Token, resume: true);
        await ExpectMethodAsync(process, "turn/start", deadline.Token);
        process.Send(lines[3]);
        if (approval)
        {
            process.Send(lines[4]);
            await host.ApprovalStarted.Task.WaitAsync(deadline.Token);
        }

        cancellation.Cancel();
        var interrupt = await ExpectMethodAsync(process, "turn/interrupt", deadline.Token);
        Assert.AreEqual("turn-example", interrupt["params"]!["turnId"]!.GetValue<string>());
        process.Send(lines[5]);
        process.Send(lines[6]);
        var finished = await running.WaitAsync(deadline.Token);
        Assert.AreEqual(TurnStatus.Cancelled, finished.Status);
        Assert.AreEqual(approval, host.Events.OfType<ApprovalSettled>().Any(settlement => settlement.Outcome == ApprovalOutcome.Cancelled));
        Assert.IsTrue(process.Disposed);
    }

    [TestMethod]
    public async Task UnsupportedPermissionModeDoesNotStartProcess()
    {
        var process = new CodexReplay();
        var host = new TurnHost();
        await using var session = CreateSession(process, host);
        var request = Turn() with { Mode = PermissionMode.FullAuto };
        var finished = await session.RunTurnAsync(request, CancellationToken.None);
        Assert.AreEqual("codex_permission_mode_unsupported", finished.ErrorCode);
        Assert.IsNull(process.Request);
    }

    [TestMethod]
    public async Task GovernedCodexWithoutRuntimeCapabilityFailsBeforeStarting()
    {
        var process = new CodexReplay();
        var host = new TurnHost();
        var options = new CodexOptions();
        var backend = new CodexBackend(process, options);
        await using var stored = await ToolPolicyReplaySession.CreateAsync("codex");
        var binding = stored.Owner.CreateBinding();
        await using var session = new AgentSession(backend, host, binding);
        var request = stored.Turn("test", ToolEffect.Read, PermissionMode.Manual);

        var result = await session.RunTurnAsync(request, CancellationToken.None);

        Assert.AreEqual("codex_governed_runtime_unavailable", result.ErrorCode);
        Assert.IsNull(process.Request);
    }

    [TestMethod]
    [DataRow(PermissionMode.AcceptEdits, true)]
    [DataRow(PermissionMode.AcceptEdits, false)]
    [DataRow(PermissionMode.Plan, true)]
    [DataRow(PermissionMode.Manual, true)]
    public async Task OnlyNativeEditTurnsIncludeSelectedFolders(PermissionMode mode, bool includeFolders)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        await using var stored = await ToolPolicyReplaySession.CreateAsync("codex", nativeCodex: true);
        var parent = Path.GetDirectoryName(stored.CodexHome)!;
        var first = Directory.CreateDirectory(Path.Combine(parent, "Library A")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(parent, "Library B")).FullName;
        string[] folders = includeFolders ? [first, second, first] : [];
        var options = new CodexOptions(Model: "replay")
        {
            UseNativeToolPolicy = true,
            NativeHome = stored.CodexHome,
            AdditionalWritableRoots = folders
        };
        var process = new CodexReplay();
        var backend = new CodexBackend(process, options);
        var host = new TurnHost();
        var binding = stored.Owner.CreateBinding();
        await using var session = new AgentSession(backend, host, binding);
        var request = stored.Turn("test", ToolEffect.Read, mode);
        var lines = CodexReplay.Load("turn");
        var opening = new OpeningReplay(process, lines);
        var running = session.RunTurnAsync(request, token);
        await OpenThreadAsync(opening, token, false);
        var turn = await ExpectMethodAsync(process, "turn/start", token);
        var sandbox = turn["params"]!["sandboxPolicy"]!;
        if (mode == PermissionMode.AcceptEdits)
        {
            var roots = sandbox["writableRoots"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();
            string[] expected = includeFolders ? [first, second] : [];
            CollectionAssert.AreEqual(expected, roots);
        }
        else
        {
            Assert.AreEqual("readOnly", sandbox["type"]!.GetValue<string>());
            Assert.IsNull(sandbox["writableRoots"]);
        }

        process.Send(lines[6]);
        process.Send(lines[15]);
        var result = await running.WaitAsync(token);
        Assert.AreEqual(TurnStatus.Completed, result.Status);
    }

    [TestMethod]
    public async Task InvalidAdditionalFoldersFailBeforeLaunchingCodex()
    {
        await using var stored = await ToolPolicyReplaySession.CreateAsync("codex", nativeCodex: true);
        var options = new CodexOptions { UseNativeToolPolicy = true, AdditionalWritableRoots = ["../other"] };
        var process = new CodexReplay();
        var backend = new CodexBackend(process, options);
        var host = new TurnHost();
        var binding = stored.Owner.CreateBinding();
        await using var session = new AgentSession(backend, host, binding);
        var request = stored.Turn("test", ToolEffect.Read, PermissionMode.AcceptEdits);
        var result = await session.RunTurnAsync(request, CancellationToken.None);
        Assert.AreEqual("codex_workspace_folder_invalid", result.ErrorCode);
        Assert.IsNull(process.Request);
    }

    [TestMethod]
    public async Task NativePolicyUsesProfileAndDeniesUnityToolWithoutGrant()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var process = new CodexReplay();
        await using var stored = await ToolPolicyReplaySession.CreateAsync("codex", nativeCodex: true);
        var options = new CodexOptions
        {
            UseNativeToolPolicy = true,
            NativeHome = stored.CodexHome,
            ReasoningEffort = "high"
        };
        var host = new TurnHost();
        var backend = new CodexBackend(process, options);
        await using var session = new AgentSession(backend, host, stored.Owner.CreateBinding());
        var request = stored.Turn("unity_test", ToolEffect.Read, PermissionMode.AcceptEdits);
        var lines = CodexReplay.Load("turn");
        var running = session.RunTurnAsync(request, token);
        await ExpectMethodAsync(process, "initialize", token);
        Assert.AreEqual(stored.CodexHome, process.Request!.Environment["CODEX_HOME"]);
        process.Send(lines[0]);
        await ExpectMethodAsync(process, "initialized", token);
        await ExpectMethodAsync(process, "account/read", token);
        process.Send(lines[1]);
        var thread = await ExpectMethodAsync(process, "thread/start", token);
        Assert.AreEqual("unity_test", thread["params"]!["dynamicTools"]![0]!["name"]!.GetValue<string>());
        process.Send(lines[2]);
        var turn = await ExpectMethodAsync(process, "turn/start", token);
        Assert.AreEqual("high", turn["params"]!["effort"]!.GetValue<string>());
        process.Send(lines[6]);
        process.Send("""
            {"id":99,"method":"item/tool/call","params":{"threadId":"thread-example","turnId":"turn-example","callId":"test","tool":"unity_test","arguments":{}}}
            """);
        var denial = await process.ReceiveAsync(token);
        Assert.IsFalse(denial["result"]!["success"]!.GetValue<bool>());
        process.Send(lines[15]);
        Assert.AreEqual(TurnStatus.Completed, (await running.WaitAsync(token)).Status);
        Assert.IsFalse(host.Events.OfType<ApprovalRequested>().Any());
    }

    [TestMethod]
    [DataRow(ToolEffect.Diagnostic, true, true)]
    [DataRow(ToolEffect.Diagnostic, true, false)]
    [DataRow(ToolEffect.Diagnostic, false, true)]
    [DataRow(ToolEffect.Opaque, true, true)]
    public async Task NativePlanDiagnosticCatalogAndExecutionRespectGrantAndApproval(ToolEffect effect, bool granted, bool approved)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var process = new CodexReplay();
        await using var stored = await ToolPolicyReplaySession.CreateAsync("codex", nativeCodex: true);
        var options = new CodexOptions { UseNativeToolPolicy = true, NativeHome = stored.CodexHome };
        var host = new TurnHost { DiagnosticDecision = new ApprovalDecision(approved) };
        var backend = new CodexBackend(process, options);
        await using var session = new AgentSession(backend, host, stored.Owner.CreateBinding());
        var request = stored.Turn("test", effect, PermissionMode.Plan, granted);
        var lines = CodexReplay.Load("turn");

        var running = session.RunTurnAsync(request, token);
        await ExpectMethodAsync(process, "initialize", token);
        process.Send(lines[0]);
        await ExpectMethodAsync(process, "initialized", token);
        await ExpectMethodAsync(process, "account/read", token);
        process.Send(lines[1]);
        var thread = await ExpectMethodAsync(process, "thread/start", token);
        var allowed = effect == ToolEffect.Diagnostic && granted;
        Assert.AreEqual(effect != ToolEffect.Diagnostic || granted ? 1 : 0, thread["params"]!["dynamicTools"]!.AsArray().Count);
        process.Send(lines[2]);
        var turn = await ExpectMethodAsync(process, "turn/start", token);
        Assert.AreEqual("readOnly", turn["params"]!["sandboxPolicy"]!["type"]!.GetValue<string>());
        Assert.AreEqual("never", turn["params"]!["approvalPolicy"]!.GetValue<string>());
        process.Send(lines[6]);
        process.Send("""
            {"id":99,"method":"item/tool/call","params":{"threadId":"thread-example","turnId":"turn-example","callId":"test","tool":"test","arguments":{}}}
            """);
        var response = await process.ReceiveAsync(token);
        Assert.AreEqual(allowed && approved, response["result"]!["success"]!.GetValue<bool>());
        process.Send(lines[15]);
        Assert.AreEqual(TurnStatus.Completed, (await running.WaitAsync(token)).Status);
        Assert.AreEqual(allowed ? 1 : 0, host.Events.OfType<ApprovalRequested>().Count());
    }

    [TestMethod]
    [DataRow(PermissionMode.Manual)]
    [DataRow(PermissionMode.AcceptEdits)]
    public async Task NativePlanThreadRetainsEditDeclarationForApprovedFollowUp(PermissionMode approvedMode)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        await using var stored = await ToolPolicyReplaySession.CreateAsync("codex", nativeCodex: true);
        var options = new CodexOptions { UseNativeToolPolicy = true, NativeHome = stored.CodexHome };
        var host = new TurnHost { DiagnosticDecision = new ApprovalDecision(true) };
        var lines = CodexReplay.Load("turn");

        var first = new CodexReplay();
        await using (var session = new AgentSession(new CodexBackend(first, options), host, stored.Owner.CreateBinding()))
        {
            var plan = stored.Turn("test", ToolEffect.Edit, PermissionMode.Plan);
            var running = session.RunTurnAsync(plan, token);
            await ExpectMethodAsync(first, "initialize", token);
            first.Send(lines[0]);
            await ExpectMethodAsync(first, "initialized", token);
            await ExpectMethodAsync(first, "account/read", token);
            first.Send(lines[1]);
            var thread = await ExpectMethodAsync(first, "thread/start", token);
            Assert.AreEqual("test", thread["params"]!["dynamicTools"]![0]!["name"]!.GetValue<string>());
            first.Send(lines[2]);
            await ExpectMethodAsync(first, "turn/start", token);
            first.Send(lines[6]);
            first.Send("""
                {"id":99,"method":"item/tool/call","params":{"threadId":"thread-example","turnId":"turn-example","callId":"plan","tool":"test","arguments":{}}}
                """);
            var denial = await first.ReceiveAsync(token);
            Assert.IsFalse(denial["result"]!["success"]!.GetValue<bool>());
            first.Send(lines[15]);
            Assert.AreEqual(TurnStatus.Completed, (await running.WaitAsync(token)).Status);
        }

        await stored.ReopenAsync();
        var second = new CodexReplay();
        await using var resumed = new AgentSession(new CodexBackend(second, options), host, stored.Owner.CreateBinding());
        var request = stored.Turn("test", ToolEffect.Edit, approvedMode);
        request = request with { Session = request.Session with { BackendSessionId = "thread-example" } };
        var continuing = resumed.RunTurnAsync(request, token);
        await ExpectMethodAsync(second, "initialize", token);
        second.Send(lines[0]);
        await ExpectMethodAsync(second, "initialized", token);
        await ExpectMethodAsync(second, "account/read", token);
        second.Send(lines[1]);
        var resume = await ExpectMethodAsync(second, "thread/resume", token);
        Assert.IsNull(resume["params"]!["dynamicTools"]);
        second.Send(lines[2]);
        await ExpectMethodAsync(second, "turn/start", token);
        second.Send(lines[6]);
        second.Send("""
            {"id":99,"method":"item/tool/call","params":{"threadId":"thread-example","turnId":"turn-example","callId":"approved","tool":"test","arguments":{}}}
            """);
        var granted = await second.ReceiveAsync(token);
        Assert.IsTrue(granted["result"]!["success"]!.GetValue<bool>());
        second.Send(lines[15]);
        Assert.AreEqual(TurnStatus.Completed, (await continuing.WaitAsync(token)).Status);
        Assert.AreEqual(approvedMode == PermissionMode.Manual ? 1 : 0, host.Events.OfType<ApprovalRequested>().Count());
    }

    [TestMethod]
    public async Task NativePlanResumeRefusesPreviouslyAdvertisedDiagnosticAfterGrantRevocation()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var process = new CodexReplay();
        await using var stored = await ToolPolicyReplaySession.CreateAsync("codex", nativeCodex: true);
        var options = new CodexOptions { UseNativeToolPolicy = true, NativeHome = stored.CodexHome };
        var host = new TurnHost();
        var backend = new CodexBackend(process, options);
        await using var session = new AgentSession(backend, host, stored.Owner.CreateBinding());
        var request = stored.Turn("test", ToolEffect.Diagnostic, PermissionMode.Plan, true);
        Assert.HasCount(1, request.ToolPolicy!.AdvertisedTools(PermissionMode.Plan));
        request.ToolPolicy.DiagnosticGrant!.Revoke();
        Assert.IsEmpty(request.ToolPolicy.AdvertisedTools(PermissionMode.Plan));
        request = request with { Session = request.Session with { BackendSessionId = "thread-example" } };
        var lines = CodexReplay.Load("turn");

        var running = session.RunTurnAsync(request, token);
        await ExpectMethodAsync(process, "initialize", token);
        process.Send(lines[0]);
        await ExpectMethodAsync(process, "initialized", token);
        await ExpectMethodAsync(process, "account/read", token);
        process.Send(lines[1]);
        var thread = await ExpectMethodAsync(process, "thread/resume", token);
        Assert.IsNull(thread["params"]!["dynamicTools"]);
        process.Send(lines[2]);
        await ExpectMethodAsync(process, "turn/start", token);
        process.Send(lines[6]);
        process.Send("""
            {"id":99,"method":"item/tool/call","params":{"threadId":"thread-example","turnId":"turn-example","callId":"stale","tool":"test","arguments":{}}}
            """);
        var response = await process.ReceiveAsync(token);
        Assert.IsFalse(response["result"]!["success"]!.GetValue<bool>());
        process.Send(lines[15]);
        Assert.AreEqual(TurnStatus.Completed, (await running.WaitAsync(token)).Status);
        Assert.IsFalse(host.Events.OfType<ApprovalRequested>().Any());
    }

    [TestMethod]
    public async Task NativeForkStartsTheTurnOnTheNewThread()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var process = new CodexReplay();
        var host = new TurnHost();
        await using var session = CreateSession(process, host);
        var request = Turn();
        request = request with { Session = request.Session with { ForkBackendSessionId = "parent-thread" } };
        var lines = CodexReplay.Load("turn");
        var running = session.RunTurnAsync(request, token);
        await ExpectMethodAsync(process, "initialize", token);
        process.Send(lines[0]);
        await ExpectMethodAsync(process, "initialized", token);
        await ExpectMethodAsync(process, "account/read", token);
        process.Send(lines[1]);
        var fork = await ExpectMethodAsync(process, "thread/fork", token);
        Assert.AreEqual("parent-thread", fork["params"]!["threadId"]!.GetValue<string>());
        process.Send(lines[2]);
        var turn = await ExpectMethodAsync(process, "turn/start", token);
        Assert.AreEqual("thread-example", turn["params"]!["threadId"]!.GetValue<string>());
        process.Send(lines[6]);
        process.Send(lines[15]);
        Assert.AreEqual(TurnStatus.Completed, (await running.WaitAsync(token)).Status);
    }

    [TestMethod]
    public async Task GovernedCodexDeniesPermissionEscalationAndKeepsUserInput()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var process = new CodexReplay();
        var host = new TurnHost();
        var options = new CodexOptions();
        await using var stored = await ToolPolicyReplaySession.CreateAsync("codex");
        var runner = new GovernedCodexReplay(process, stored);
        var backend = new CodexBackend(runner, options);
        var binding = stored.Owner.CreateBinding();
        await using var session = new AgentSession(backend, host, binding);
        var request = stored.Turn("test", ToolEffect.Edit, PermissionMode.AcceptEdits);
        var lines = CodexReplay.Load("turn");

        var running = session.RunTurnAsync(request, token);
        await runner.OpenAsync(false, token);
        var start = await ExpectMethodAsync(process, "turn/start", token);
        Assert.AreEqual("never", start["params"]!["approvalPolicy"]!.GetValue<string>());
        Assert.AreEqual("readOnly", start["params"]!["sandboxPolicy"]!["type"]!.GetValue<string>());

        process.Send(runner.Line(3));
        process.Send(runner.Line(4));
        process.Send("""{"id":"permission","method":"item/permissions/requestApproval","params":{"threadId":"thread-example","turnId":"turn-example","itemId":"permissions","permissions":{"network":{"enabled":true}}}}""".Replace("thread-example", GovernedCodexReplay.ThreadId));
        var denial = await process.ReceiveAsync(token);
        Assert.AreEqual("permission", denial["id"]!.GetValue<string>());
        Assert.AreEqual(0, denial["result"]!["permissions"]!.AsObject().Count);
        process.Send(lines[13].Replace("thread-example", GovernedCodexReplay.ThreadId));
        var answer = await process.ReceiveAsync(token);
        Assert.AreEqual("question-1", answer["id"]!.GetValue<string>());
        Assert.AreEqual("Blue", answer["result"]!["answers"]!["color"]!["answers"]![0]!.GetValue<string>());
        process.Send(lines[14].Replace("thread-example", GovernedCodexReplay.ThreadId));
        process.Send(lines[15].Replace("thread-example", GovernedCodexReplay.ThreadId));

        var result = await running.WaitAsync(token);
        Assert.AreEqual(TurnStatus.Completed, result.Status);
        Assert.AreEqual(1, host.Events.OfType<ApprovalRequested>().Count());
    }

    [TestMethod]
    public async Task ResumeErrorProducesStableCodeAndCleansUp()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var process = new CodexReplay();
        var host = new TurnHost();
        await using var session = CreateSession(process, host);
        var request = Turn("missing-thread");
        var running = session.RunTurnAsync(request, deadline.Token);
        var lines = CodexReplay.Load("failed");
        var replay = new OpeningReplay(process, lines);
        await OpenThreadAsync(replay, deadline.Token, resume: true);
        var finished = await running;
        Assert.AreEqual("codex_resume_failed", finished.ErrorCode);
        Assert.IsTrue(process.Disposed);
    }

    [TestMethod]
    public async Task PrematureProcessExitProducesStableCode()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var process = new CodexReplay();
        var host = new TurnHost();
        await using var session = CreateSession(process, host);
        var request = Turn();
        var running = session.RunTurnAsync(request, deadline.Token);
        await ExpectMethodAsync(process, "initialize", deadline.Token);
        process.Exit(2);
        var finished = await running;
        Assert.AreEqual("codex_process_exited", finished.ErrorCode);
        Assert.IsTrue(process.Disposed);
    }

    [TestMethod]
    public async Task NativeResolutionClearsBlockingHostDecisionBeforeTerminalEvent()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var process = new CodexReplay();
        var lines = CodexReplay.Load("resolved");
        var host = new TurnHost { HoldFirstApproval = true };
        await using var session = CreateSession(process, host);
        var request = Turn();
        var running = session.RunTurnAsync(request, token);
        await OpenThreadAsync(process, lines, token);
        await ExpectMethodAsync(process, "turn/start", token);
        process.Send(lines[3]);
        process.Send(lines[4]);
        await host.ApprovalStarted.Task.WaitAsync(token);
        process.Send(lines[5]);
        process.Send(lines[6]);
        process.Send(lines[7]);
        await host.TextReceived.Task.WaitAsync(token);
        process.Send(lines[8]);
        var finished = await running.WaitAsync(token);
        var settled = host.Events.OfType<ApprovalSettled>().Single();
        Assert.AreEqual(ApprovalOutcome.Cancelled, settled.Outcome);
        Assert.AreEqual(TurnStatus.Completed, finished.Status);
    }

    [TestMethod]
    public async Task CancellationTerminatesProcessWhenInterruptHasNoTerminalNotification()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancellation = new CancellationTokenSource();
        var token = deadline.Token;
        var process = new CodexReplay();
        var lines = CodexReplay.Load("interrupted");
        var host = new TurnHost();
        await using var session = CreateSession(process, host);
        var request = Turn();
        var running = session.RunTurnAsync(request, cancellation.Token);
        await OpenThreadAsync(process, lines, token);
        await ExpectMethodAsync(process, "turn/start", token);
        process.Send(lines[3]);
        cancellation.Cancel();
        await ExpectMethodAsync(process, "turn/interrupt", token);
        process.Send(lines[5]);
        var finished = await running.WaitAsync(token);
        Assert.AreEqual(TurnStatus.Cancelled, finished.Status);
        Assert.IsTrue(process.Terminated);
        Assert.IsTrue(process.Disposed);
    }

    [TestMethod]
    [DataRow("0.161.0", false)]
    [DataRow("0.162.0", true)]
    public async Task ApiKeyModeRequiresEphemeralCredentialsBeforeReadingSecret(string version, bool supported)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var versionProcess = new CodexReplay();
        versionProcess.Send("codex-cli " + version);
        versionProcess.Exit(0);
        var server = new CodexReplay();
        var runner = Substitute.For<IProcessRunner>();
        var first = ValueTask.FromResult<IRunningProcess>(versionProcess);
        var second = ValueTask.FromResult<IRunningProcess>(server);
        runner.StartAsync(Arg.Any<ProcessRequest>(), Arg.Any<CancellationToken>()).Returns(first, second);
        var secret = Guid.NewGuid().ToString("N");
        var store = Substitute.For<ISecretStore>();
        store.GetAsync("example", Arg.Any<CancellationToken>()).Returns(secret);
        var home = new TemporaryHome(Path.GetTempPath());
        var profile = new CodexApiKey("example", store, home);
        var options = new CodexOptions(ApiKey: profile);
        var backend = new CodexBackend(runner, options);
        var host = new TurnHost();
        await using (var session = new AgentSession(backend, host))
        {
            var request = Turn();
            var running = session.RunTurnAsync(request, token);
            if (supported)
            {
                await ExpectMethodAsync(server, "initialize", token);
                server.Send("""{"id":1,"result":{}}""");
                await ExpectMethodAsync(server, "initialized", token);
                var login = await ExpectMethodAsync(server, "account/login/start", token);
                Assert.IsTrue(login["params"]!["apiKey"]!.GetValue<string>() == secret);
                server.Send("""{"id":2,"error":{"code":-32600,"message":"Synthetic rejection"}}""");
                var finished = await running.WaitAsync(token);
                Assert.AreEqual("codex_auth_failed", finished.ErrorCode);
            }
            else
            {
                var finished = await running.WaitAsync(token);
                Assert.AreEqual("codex_api_key_version_unsupported", finished.ErrorCode);
                _ = store.DidNotReceive().GetAsync("example", Arg.Any<CancellationToken>());
            }
        }

        foreach (var call in runner.ReceivedCalls())
        {
            var request = (ProcessRequest)call.GetArguments()[0]!;
            Assert.AreEqual(home.DirectoryPath, request.Environment["CODEX_HOME"]);
            Assert.IsFalse(request.Arguments.Contains(secret));
            Assert.IsFalse(request.Environment.Values.Contains(secret));
            if (request.Arguments[0] == "app-server")
            {
                CollectionAssert.AreEqual(new[] { "app-server", "-c", "cli_auth_credentials_store=ephemeral" }, request.Arguments.ToArray());
            }
        }

        Assert.IsTrue(home.Disposed);
    }

    [TestMethod]
    public async Task DeferredQuestionsWaitForAnAnswerAndInvalidateEarlyPlans()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var process = new CodexReplay();
        var host = new TurnHost { HoldFirstApproval = true };
        await using var session = CreateSession(process, host);
        var lines = CodexReplay.Load("turn");
        var request = Turn() with { Mode = PermissionMode.Plan, Input = new TurnInput() };
        var running = session.RunTurnAsync(request, token);
        await OpenThreadAsync(process, lines, token);
        await ExpectMethodAsync(process, "turn/start", token);
        process.Send(lines[3]);
        process.Send("""
            {"method":"item/started","params":{"threadId":"thread-example","turnId":"turn-example","item":{"id":"plan-example","type":"plan"}}}
            """);
        process.Send("""
            {"method":"item/completed","params":{"threadId":"thread-example","turnId":"turn-example","item":{"id":"choice","type":"agentMessage","delivery":"async","text":"Choose a color?","questions":[{"title":"Choose a color?","options":["Blue","Green"]}]}}}
            """);
        SendPlan(process, lines);
        await host.ApprovalStarted.Task.WaitAsync(token);
        Assert.IsFalse(running.IsCompleted);
        var decision = new ApprovalDecision(true, """{"answers":{"choice:0":"Blue"}}""");
        host.Approval.SetResult(decision);
        var result = await running.WaitAsync(token);
        Assert.AreEqual(TurnStatus.Completed, result.Status);
        var call = host.Events.OfType<ApprovalRequested>().Single().Call;
        Assert.AreEqual("AskUserQuestion", call.Name);
        Assert.IsTrue(call.IsDeferredQuestion);
        Assert.AreEqual(2, ToolQuestion.Parse(call.ArgumentsJson).Single().Choices.Count);
        Assert.IsFalse(host.Events.OfType<BackendEventReceived>().Any(e => e.Event is TextDelta));
        var completed = host.Events.OfType<BackendEventReceived>().Select(message => message.Event).OfType<ToolCompleted>().Single();
        Assert.AreEqual("plan-example", completed.CallId);
        Assert.AreEqual(string.Empty, completed.Result);
        Assert.IsFalse(completed.IsError);
    }

    [TestMethod]
    public async Task LiveInputTargetsActiveTurnAndWaitsForAcknowledgement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var process = new CodexReplay();
        var host = new TurnHost();
        await using var session = CreateSession(process, host);
        var input = new TurnInput();
        var request = Turn() with { Input = input };
        var lines = CodexReplay.Load("turn");
        var running = session.RunTurnAsync(request, token);
        await OpenThreadAsync(process, lines, token);
        await ExpectMethodAsync(process, "turn/start", token);
        process.Send(lines[3]);
        process.Send(lines[6]);
        process.Send(lines[7]);
        await host.TextReceived.Task.WaitAsync(token);
        var sending = input.SendAsync("More", []);
        var steer = await ExpectMethodAsync(process, "turn/steer", token);
        Assert.AreEqual("turn-example", (string?)steer["params"]!["expectedTurnId"]);
        Assert.IsFalse(sending.IsCompleted);
        var reply = new JsonObject { ["id"] = steer["id"]!.DeepClone(), ["result"] = new JsonObject { ["turnId"] = "turn-example" } };
        process.Send(reply.ToJsonString());
        Assert.AreEqual(InputDelivery.Delivered, await sending.WaitAsync(token));
        process.Send(lines[15]);
        await running.WaitAsync(token);
        Assert.IsFalse(input.Available);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ForeignEventsDoNotCloseTheInputAndMissingAcknowledgementsAreNotReplayed(bool rejected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var process = new CodexReplay();
        var host = new TurnHost();
        await using var session = CreateSession(process, host);
        var input = new TurnInput();
        var request = Turn() with { Input = input };
        var lines = CodexReplay.Load("turn");
        var running = session.RunTurnAsync(request, token);
        await OpenThreadAsync(process, lines, token);
        await ExpectMethodAsync(process, "turn/start", token);
        process.Send(lines[3]);
        process.Send("""{"method":"turn/completed","params":{"threadId":"other","turn":{"id":"other","status":"completed"}}}""");
        process.Send(lines[6]);
        process.Send(lines[7]);
        await host.TextReceived.Task.WaitAsync(token);
        Assert.IsTrue(input.Available);
        var sending = input.SendAsync("Extra", []);
        var steer = await ExpectMethodAsync(process, "turn/steer", token);
        Assert.AreEqual(InputDelivery.Rejected, await input.SendAsync("Duplicate", []));
        if (rejected)
        {
            var reply = new JsonObject { ["id"] = steer["id"]!.DeepClone(), ["error"] = new JsonObject() };
            process.Send(reply.ToJsonString());
        }
        process.Send(lines[15]);
        await running.WaitAsync(token);
        var expected = rejected ? InputDelivery.Rejected : InputDelivery.Unconfirmed;
        Assert.AreEqual(expected, await sending.WaitAsync(token));
        Assert.IsFalse(host.Events.Any(item => item is BackendEventReceived { Event: BackendNotice { Code: TurnInput.Notice } }));
    }

    [TestMethod]
    [DataRow("final", true, " exact final ")]
    [DataRow("fallback", true, "last text")]
    [DataRow("commentary", true, null)]
    [DataRow("empty-final", true, null)]
    [DataRow("malformed-final", true, null)]
    [DataRow("duplicate", true, null)]
    [DataRow("duplicate-type", true, null)]
    [DataRow("identical-duplicate", true, " exact final ")]
    [DataRow("partial", true, null)]
    [DataRow("question", true, null)]
    [DataRow("final", false, null)]
    [DataRow("failed", true, null)]
    public async Task ReportsOnlyConfirmedNativeCompletedAnswer(string scenario, bool report, string? expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var process = new CodexReplay();
        var lines = CodexReplay.Load("turn");
        var host = new TurnHost();
        await using var session = CreateSession(process, host);
        var request = Turn() with { ReportFinalAnswer = report };
        var running = session.RunTurnAsync(request, token);
        await OpenThreadAsync(process, lines, token);
        await ExpectMethodAsync(process, "turn/start", token);
        process.Send(lines[3]);
        process.Send(lines[6]);
        process.Send(lines[5]);
        process.Send(lines[7]);
        if (scenario != "partial")
        {
            var completed = new JsonObject
            {
                ["method"] = "item/completed",
                ["params"] = new JsonObject
                {
                    ["threadId"] = "thread-example",
                    ["turnId"] = "turn-example",
                    ["item"] = new JsonObject { ["id"] = "text-1", ["type"] = "agentMessage", ["text"] = " exact final " }
                }
            };
            if (scenario is not ("fallback" or "commentary" or "empty-final" or "malformed-final"))
            {
                completed["params"]!["item"]!["phase"] = "final_answer";
            }
            if (scenario == "question")
            {
                completed["params"]!["item"]!["questions"] = new JsonArray(new JsonObject { ["title"] = "Which option?" });
            }
            process.Send(completed.ToJsonString());
            if (scenario is "duplicate" or "identical-duplicate" or "duplicate-type")
            {
                if (scenario == "duplicate")
                {
                    completed["params"]!["item"]!["text"] = "conflicting final";
                }
                else if (scenario == "duplicate-type")
                {
                    completed["params"]!["item"]!["type"] = "contextCompaction";
                }
                process.Send(completed.ToJsonString());
            }
            var second = new JsonObject
            {
                ["method"] = "item/completed",
                ["params"] = new JsonObject
                {
                    ["threadId"] = "thread-example", ["turnId"] = "turn-example",
                    ["item"] = new JsonObject { ["id"] = "text-2", ["type"] = "agentMessage", ["text"] = "last text" }
                }
            };
            if (scenario != "fallback")
            {
                second["params"]!["item"]!["phase"] = scenario is "empty-final" or "malformed-final" ? "final_answer" : "commentary";
            }
            if (scenario == "empty-final")
            {
                second["params"]!["item"]!["text"] = "";
            }
            if (scenario == "malformed-final")
            {
                second["params"]!["item"]!.AsObject().Remove("text");
            }
            process.Send(second.ToJsonString());
        }
        process.Send("""{"method":"item/completed","params":{"threadId":"other-thread","turnId":"turn-example","item":{"id":"foreign","type":"agentMessage","phase":"final_answer","text":"foreign"}}}""");
        process.Send("""{"method":"item/completed","params":{"threadId":"thread-example","turnId":"other-turn","item":{"id":"foreign-turn","type":"agentMessage","phase":"final_answer","text":"foreign turn"}}}""");
        process.Send("""{"method":"item/completed","params":{"threadId":"thread-example","item":{"id":"unbound","type":"agentMessage","phase":"final_answer","text":"unbound"}}}""");
        process.Send(scenario == "failed"
            ? """{"method":"turn/completed","params":{"threadId":"thread-example","turn":{"id":"turn-example","status":"failed"}}}"""
            : lines[15]);

        var finished = await running.WaitAsync(token);

        Assert.AreEqual(scenario == "failed" ? TurnStatus.Failed : TurnStatus.Completed, finished.Status);
        var events = host.Events.OfType<BackendEventReceived>().Select(item => item.Event).ToArray();
        var answers = events.OfType<FinalAnswerCompleted>().Select(item => item.Text).ToArray();
        CollectionAssert.AreEqual(expected is null ? Array.Empty<string>() : new[] { expected }, answers);
        var visible = events.OfType<TextDelta>().Select(item => item.Text).ToArray();
        if (scenario is "final" or "fallback" or "question" or "failed")
        {
            CollectionAssert.AreEqual(new[] { "Hello ", "world", "last text", "unbound" }, visible);
        }
        else if (scenario == "partial")
        {
            CollectionAssert.AreEqual(new[] { "Hello ", "world", "unbound" }, visible);
        }
        else
        {
            Assert.IsFalse(visible.Contains("foreign") || visible.Contains("foreign turn"));
        }
    }

    private static async Task OpenThreadAsync(CodexReplay process, string[] lines, CancellationToken token)
    {
        var replay = new OpeningReplay(process, lines);
        await OpenThreadAsync(replay, token, resume: false);
    }

    private static void SendPlan(CodexReplay process, string[] lines)
    {
        process.Send(lines[6]);
        process.Send("""
            {"method":"turn/plan/updated","params":{"threadId":"thread-example","turnId":"turn-example","plan":[{"step":"Inspect the project","status":"pending"}]}}
            """);
        process.Send("""
            {"method":"turn/plan/updated","params":{"threadId":"thread-example","turnId":"turn-example","plan":[{"step":"Inspect the project","status":"completed"}]}}
            """);
        process.Send("""
            {"method":"item/completed","params":{"threadId":"thread-example","turnId":"turn-example","item":{"id":"plan-example","type":"plan","text":"# Final plan"}}}
            """);
        process.Send(lines[15]);
    }

    private static async Task OpenThreadAsync(OpeningReplay replay, CancellationToken token, bool resume)
    {
        var process = replay.Process;
        await ExpectMethodAsync(process, "initialize", token);
        process.Send(replay.Lines[0]);
        await ExpectMethodAsync(process, "initialized", token);
        await ExpectMethodAsync(process, "account/read", token);
        process.Send(replay.Lines[1]);
        var method = resume ? "thread/resume" : "thread/start";
        await ExpectMethodAsync(process, method, token);
        process.Send(replay.Lines[2]);
    }

    private static async Task<JsonObject> ExpectMethodAsync(CodexReplay process, string method, CancellationToken token)
    {
        var message = await process.ReceiveAsync(token);
        Assert.AreEqual(method, message["method"]!.GetValue<string>());
        return message;
    }

    private static AgentSession CreateSession(CodexReplay process, TurnHost host)
    {
        var options = new CodexOptions();
        var backend = new CodexBackend(process, options);
        return new AgentSession(backend, host);
    }

    private static TurnRequest Turn(string? threadId = null)
    {
        var sessionId = Guid.NewGuid();
        var context = new SessionContext(sessionId, "/example", threadId);
        return new TurnRequest("Say hello", context);
    }

    private sealed record OpeningReplay(CodexReplay Process, string[] Lines);

    private sealed class TemporaryHome(string directory) : ICodexTemporaryHome
    {
        public string DirectoryPath { get; } = directory;
        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TurnHost : ISessionHost
    {
        public List<SessionEvent> Events { get; } = [];
        public TaskCompletionSource ApprovalStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource TextReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<ApprovalDecision> Approval { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HoldFirstApproval { get; init; }
        public ApprovalDecision? DiagnosticDecision { get; init; }

        public ValueTask PublishAsync(SessionEvent message)
        {
            Events.Add(message);
            if (message is BackendEventReceived { Event: TextDelta })
            {
                TextReceived.TrySetResult();
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken)
        {
            if (HoldFirstApproval && ApprovalStarted.TrySetResult())
            {
                return new ValueTask<ApprovalDecision>(Approval.Task);
            }

            var decision = DiagnosticDecision ?? new ApprovalDecision(true, "{\"answers\":{\"color\":[\"Blue\"]}}");
            return ValueTask.FromResult(decision);
        }
    }
}
