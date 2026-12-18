using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using Parley.Core.Claude;

namespace Parley.Core.Tests;

/// <summary>
/// The Claude process lives across turns: background tasks keep running, output the CLI produces on its own is
/// delivered as a continuation turn, and results of other CLI turns do not end a prompt turn early.
/// Message shapes follow what claude 2.1.347 emits with --replay-user-messages and session state events.
/// </summary>
[TestClass]
public sealed class ClaudeBackgroundTests
{
    private const string Session = "33333333-3333-4333-8333-333333333333";

    [TestMethod]
    public async Task KeepsOneProcessAcrossTurnsWithNewEquivalentPolicies()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cli = new ScriptedClaude();
        cli.OnPrompt = (prompt, id) => cli.Answer(id, "Reply to " + prompt);
        var runner = new ScriptedRunner(cli);
        var backend = new ClaudeCodeBackend(runner, new ClaudeOptions("claude"));
        var host = new ActivityHost();
        await using var stored = await ToolPolicyReplaySession.CreateAsync("claude");
        await using var session = new AgentSession(backend, host, stored.Owner.CreateBinding());

        var first = await session.RunTurnAsync(stored.Turn("test", ToolEffect.Read, PermissionMode.Manual), deadline.Token);
        var second = await session.RunTurnAsync(stored.Turn("test", ToolEffect.Read, PermissionMode.Manual), deadline.Token);

        first.Status.Should().Be(TurnStatus.Completed);
        second.Status.Should().Be(TurnStatus.Completed);
        runner.Starts.Should().Be(1);
        runner.Request!.Arguments.Should().Contain("--replay-user-messages");
        runner.Request.Environment.Should().ContainKey("CLAUDE_CODE_EMIT_SESSION_STATE_EVENTS");
    }

    [TestMethod]
    public async Task SlashCommandsAreDisabledUnlessTheHostAllowsThem()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var allowed in new[] { false, true })
        {
            var cli = new ScriptedClaude();
            cli.OnPrompt = (_, id) => cli.Answer(id, "ok");
            var runner = new ScriptedRunner(cli);
            var options = new ClaudeOptions("claude") { DisableSlashCommands = !allowed };
            await using var session = new AgentSession(new ClaudeCodeBackend(runner, options), new ActivityHost());

            await session.RunTurnAsync(new TurnRequest("/alpha one", new SessionContext(Guid.NewGuid(), "/project")), deadline.Token);

            runner.Request!.Arguments.Contains("--disable-slash-commands").Should().Be(!allowed);
        }
    }

    [TestMethod]
    public async Task SwitchesPermissionModeOnTheRunningProcess()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cli = new ScriptedClaude();
        cli.OnPrompt = (_, id) => cli.Answer(id, "ok");
        var runner = new ScriptedRunner(cli);
        await using var session = new AgentSession(new ClaudeCodeBackend(runner, new ClaudeOptions("claude")), new ActivityHost());
        var context = new SessionContext(Guid.NewGuid(), "/project");

        await session.RunTurnAsync(new TurnRequest("one", context, PermissionMode.Manual), deadline.Token);
        var second = await session.RunTurnAsync(new TurnRequest("two", context, PermissionMode.AcceptEdits), deadline.Token);

        second.Status.Should().Be(TurnStatus.Completed);
        runner.Starts.Should().Be(1);
        cli.Controls.Should().Contain(item => (string?)item["subtype"] == "set_permission_mode" && (string?)item["mode"] == "acceptEdits");
    }

    [TestMethod]
    public async Task ResultOfANotificationTurnBeforeThePromptIsTakenDoesNotEndTheTurn()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cli = new ScriptedClaude();
        cli.OnPrompt = (_, id) =>
        {
            cli.Send(ScriptedClaude.Init());
            cli.Send(ScriptedClaude.Text("Notification handled."));
            cli.Send(ScriptedClaude.Result("Notification handled.", notification: true));
            cli.Answer(id, "Here is the status.");
        };
        var host = new ActivityHost();
        await using var session = new AgentSession(new ClaudeCodeBackend(new ScriptedRunner(cli), new ClaudeOptions("claude")), host);

        var result = await session.RunTurnAsync(new TurnRequest("status", new SessionContext(Guid.NewGuid(), "/project")), deadline.Token);

        result.Status.Should().Be(TurnStatus.Completed);
        var text = string.Concat(host.Texts(result.TurnId));
        text.Should().Contain("Here is the status.");
        text.Should().Contain("Notification handled.");
    }

    [TestMethod]
    public async Task DeliversATurnTheCliStartsAfterABackgroundTaskFinishes()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cli = new ScriptedClaude();
        cli.OnPrompt = (_, id) =>
        {
            cli.Echo(id);
            cli.Send(ScriptedClaude.Init());
            cli.Send(ScriptedClaude.TaskStarted("task1", "toolu_agent", "Review docs"));
            cli.Send(ScriptedClaude.Text("Started an agent."));
            cli.Send(ScriptedClaude.Result("Started an agent."));
        };
        var host = new ActivityHost();
        var backend = new ClaudeCodeBackend(new ScriptedRunner(cli), new ClaudeOptions("claude"));
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");

        var first = await session.RunTurnAsync(new TurnRequest("launch", context), deadline.Token);
        host.Tasks.Should().ContainSingle(item => item.TaskId == "task1" && item.ToolUseId == "toolu_agent");

        cli.Send(ScriptedClaude.Subagent("toolu_agent", "Reading files."));
        cli.Send(ScriptedClaude.TaskNotification("task1", "toolu_agent", "Docs are fine."));
        cli.Send("""{"type":"system","subtype":"background_tasks_changed","tasks":[]}""");
        cli.Send(ScriptedClaude.Init());
        cli.Send(ScriptedClaude.Text("The agent finished: docs are fine."));
        cli.Send(ScriptedClaude.Result("The agent finished: docs are fine.", notification: true));
        await host.Pending.Task.WaitAsync(deadline.Token);

        session.HasPendingTurn.Should().BeTrue();
        var continuation = await session.RunTurnAsync(new TurnRequest(string.Empty, context) { Continuation = true }, deadline.Token);

        first.Status.Should().Be(TurnStatus.Completed);
        continuation.Status.Should().Be(TurnStatus.Completed);
        host.Events.OfType<TurnStarted>().Last().IsContinuation.Should().BeTrue();
        string.Concat(host.Texts(continuation.TurnId)).Should().Be("The agent finished: docs are fine.");
        host.Finished.Should().ContainSingle(item => item.TaskId == "task1" && item.Summary == "Docs are fine.");
        host.Tasks.Should().BeEmpty();
        session.HasPendingTurn.Should().BeFalse();
        cli.Prompts.Should().Be(1);
    }

    [TestMethod]
    public async Task OutputRightAfterTheFinalResultStartsTheNextTurn()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cli = new ScriptedClaude();
        cli.OnPrompt = (_, id) =>
        {
            // The CLI begins its notification turn in the same burst as the prompt's result.
            cli.Answer(id, "Answer.");
            cli.Send(ScriptedClaude.Init());
            cli.Send(ScriptedClaude.Text("Follow-up."));
            cli.Send(ScriptedClaude.Result("Follow-up.", notification: true));
        };
        var host = new ActivityHost();
        await using var session = new AgentSession(new ClaudeCodeBackend(new ScriptedRunner(cli), new ClaudeOptions("claude")), host);
        var context = new SessionContext(Guid.NewGuid(), "/project");

        var first = await session.RunTurnAsync(new TurnRequest("question", context), deadline.Token);
        await host.Pending.Task.WaitAsync(deadline.Token);
        var continuation = await session.RunTurnAsync(new TurnRequest(string.Empty, context) { Continuation = true }, deadline.Token);

        string.Concat(host.Texts(first.TurnId)).Should().Be("Answer.");
        string.Concat(host.Texts(continuation.TurnId)).Should().Be("Follow-up.");
    }

    [TestMethod]
    public async Task APerBlockAssistantMessageDoesNotRepeatStreamedText()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cli = new ScriptedClaude();
        cli.OnPrompt = (_, id) =>
        {
            // Claude 2.1.347 streams thinking at index 0 and text at index 1, then sends one assistant message per block.
            cli.Echo(id);
            cli.Send("""{"type":"stream_event","parent_tool_use_id":null,"event":{"type":"message_start","message":{"id":"msg_a"}}}""");
            cli.Send("""{"type":"stream_event","parent_tool_use_id":null,"event":{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}}""");
            cli.Send("""{"type":"assistant","parent_tool_use_id":null,"message":{"id":"msg_a","content":[{"type":"thinking","thinking":""}]}}""");
            cli.Send("""{"type":"stream_event","parent_tool_use_id":null,"event":{"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}}""");
            cli.Send("""{"type":"stream_event","parent_tool_use_id":null,"event":{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"Reading the "}}}""");
            cli.Send("""{"type":"stream_event","parent_tool_use_id":null,"event":{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"notes."}}}""");
            cli.Send("""{"type":"assistant","parent_tool_use_id":null,"message":{"id":"msg_a","content":[{"type":"text","text":"Reading the notes."}]}}""");
            cli.Send(ScriptedClaude.Result("Reading the notes."));
        };
        var host = new ActivityHost();
        await using var session = new AgentSession(new ClaudeCodeBackend(new ScriptedRunner(cli), new ClaudeOptions("claude")), host);

        var result = await session.RunTurnAsync(new TurnRequest("go", new SessionContext(Guid.NewGuid(), "/project")), deadline.Token);

        string.Concat(host.Texts(result.TurnId)).Should().Be("Reading the notes.");
    }

    [TestMethod]
    public async Task AnAgentResumedWithSendMessageIsTrackedOnTheNewCall()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cli = new ScriptedClaude();
        cli.OnPrompt = (_, id) => cli.Answer(id, "ok");
        var host = new ActivityHost();
        await using var session = new AgentSession(new ClaudeCodeBackend(new ScriptedRunner(cli), new ClaudeOptions("claude")), host);
        await session.RunTurnAsync(new TurnRequest("go", new SessionContext(Guid.NewGuid(), "/project")), deadline.Token);

        // The order the CLI uses: the live list first, then task_started with the call.
        cli.Send("""{"type":"system","subtype":"background_tasks_changed","tasks":[{"task_id":"a1","run_id":"r1","task_type":"local_agent","description":"Docs"}]}""");
        cli.Send("""{"type":"system","subtype":"task_started","task_id":"a1","run_id":"r1","tool_use_id":"agent_call","task_type":"local_agent","description":"Docs"}""");
        cli.Send("""{"type":"system","subtype":"task_notification","task_id":"a1","run_id":"r1","tool_use_id":"agent_call","status":"completed","summary":"phase 1"}""");
        cli.Send("""{"type":"system","subtype":"background_tasks_changed","tasks":[]}""");
        cli.Send("""{"type":"system","subtype":"background_tasks_changed","tasks":[{"task_id":"a1","run_id":"r2","task_type":"local_agent","description":"Docs"}]}""");
        cli.Send("""{"type":"system","subtype":"task_started","task_id":"a1","run_id":"r2","tool_use_id":"send_call","task_type":"local_agent","description":"Docs"}""");
        var resumed = await WaitForAsync(() => host.Tasks.SingleOrDefault(task => task.ToolUseId == "send_call"), deadline.Token);
        cli.Send("""{"type":"system","subtype":"task_notification","task_id":"a1","run_id":"r2","tool_use_id":"send_call","status":"completed","summary":"phase 2"}""");
        cli.Send("""{"type":"system","subtype":"background_tasks_changed","tasks":[]}""");
        await WaitForAsync(() => host.Finished.Count == 2 ? host.Finished : null, deadline.Token);

        resumed.Should().NotBeNull();
        host.Finished.Select(task => (task.ToolUseId, task.Summary)).Should().Equal(("agent_call", "phase 1"), ("send_call", "phase 2"));
        host.History.SelectMany(tasks => tasks).Where(task => task.ToolUseId == "agent_call").Should().HaveCount(1,
            "after the first run ends, the agent's original call is never reported as running again");
    }

    [TestMethod]
    public async Task AnEmptyNotificationTurnBetweenTurnsIsIgnored()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cli = new ScriptedClaude();
        cli.OnPrompt = (_, id) => cli.Answer(id, "ok");
        var host = new ActivityHost();
        await using var session = new AgentSession(new ClaudeCodeBackend(new ScriptedRunner(cli), new ClaudeOptions("claude")), host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        await session.RunTurnAsync(new TurnRequest("go", context), deadline.Token);

        cli.Send(ScriptedClaude.Init());
        cli.Send(ScriptedClaude.Result(string.Empty, notification: true));
        var next = await session.RunTurnAsync(new TurnRequest("again", context), deadline.Token);

        session.HasPendingTurn.Should().BeFalse();
        host.Pending.Task.IsCompleted.Should().BeFalse();
        string.Concat(host.Texts(next.TurnId)).Should().Be("ok");
    }

    private static async Task<T> WaitForAsync<T>(Func<T?> probe, CancellationToken token) where T : class
    {
        while (true)
        {
            if (probe() is { } value)
            {
                return value;
            }

            await Task.Delay(10, token);
        }
    }

    [TestMethod]
    public async Task ContinuationIsStoredWithAnEmptyPrompt()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cli = new ScriptedClaude();
        cli.OnPrompt = (_, id) => cli.Answer(id, "Started.");
        var host = new ActivityHost();
        await using var stored = await ToolPolicyReplaySession.CreateAsync("claude");
        await using var session = new AgentSession(new ClaudeCodeBackend(new ScriptedRunner(cli), new ClaudeOptions("claude")), host,
            stored.Owner.CreateBinding());
        await session.RunTurnAsync(stored.Turn("test", ToolEffect.Read, PermissionMode.Manual), deadline.Token);

        cli.Send(ScriptedClaude.Init());
        cli.Send(ScriptedClaude.Text("Done."));
        cli.Send(ScriptedClaude.Result("Done.", notification: true));
        await host.Pending.Task.WaitAsync(deadline.Token);
        var request = stored.Turn("test", ToolEffect.Read, PermissionMode.Manual) with { Prompt = "ignored", Continuation = true };
        var continuation = await session.RunTurnAsync(request, deadline.Token);

        var history = new List<SessionRecord>();
        await foreach (var entry in stored.Storage.ReadHistoryAsync(stored.Owner.Metadata.Id, cancellationToken: deadline.Token))
        {
            history.Add(entry.Record);
        }

        var started = history.Where(item => item.Kind == "turn_started").ToArray();
        started.Should().HaveCount(2);
        started[1].TurnId.Should().Be(continuation.TurnId);
        started[1].Prompt.Should().BeEmpty();
        var marker = history[history.IndexOf(started[1]) + 1];
        marker.Kind.Should().Be("notice");
        marker.Code.Should().Be(TurnStarted.ContinuationNotice);
        marker.TurnId.Should().Be(continuation.TurnId);
        history.Should().NotContain(item => item.Kind == "notice" && item.Code == TurnStarted.ContinuationNotice && item.TurnId != continuation.TurnId);
        history.Should().Contain(item => item.Kind == "text" && item.TurnId == continuation.TurnId && item.Text == "Done.");
    }

    [TestMethod]
    public async Task AsksForASubagentsApprovalBetweenTurns()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cli = new ScriptedClaude();
        cli.OnPrompt = (_, id) => cli.Answer(id, "Agent started.");
        var host = new ActivityHost { Approve = true };
        await using var session = new AgentSession(new ClaudeCodeBackend(new ScriptedRunner(cli), new ClaudeOptions("claude")), host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        await session.RunTurnAsync(new TurnRequest("launch", context), deadline.Token);

        cli.Send("""
            {"type":"control_request","request_id":"sub1","request":{"subtype":"can_use_tool","tool_name":"Bash","tool_use_id":"toolu_sub_bash","input":{"command":"ls"}}}
            """);
        await host.Pending.Task.WaitAsync(deadline.Token);
        var continuation = await session.RunTurnAsync(new TurnRequest(string.Empty, context) { Continuation = true }, deadline.Token);

        continuation.Status.Should().Be(TurnStatus.Completed);
        host.Events.OfType<ApprovalRequested>().Should().ContainSingle(item => item.TurnId == continuation.TurnId);
        var reply = await cli.Response("sub1").Task.WaitAsync(deadline.Token);
        ((string?)reply["behavior"]).Should().Be("allow");
    }

    [TestMethod]
    public async Task AnswersToolListRequestsBetweenTurnsWithoutOpeningATurn()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cli = new ScriptedClaude();
        cli.OnPrompt = (_, id) => cli.Answer(id, "ok");
        var host = new ActivityHost();
        await using var stored = await ToolPolicyReplaySession.CreateAsync("claude");
        await using var session = new AgentSession(new ClaudeCodeBackend(new ScriptedRunner(cli), new ClaudeOptions("claude")), host,
            stored.Owner.CreateBinding());
        await session.RunTurnAsync(stored.Turn("test", ToolEffect.Read, PermissionMode.Manual), deadline.Token);

        cli.Send("""
            {"type":"control_request","request_id":"list1","request":{"subtype":"mcp_message","server_name":"parley","message":{"jsonrpc":"2.0","id":7,"method":"tools/list"}}}
            """);
        var reply = await cli.Response("list1").Task.WaitAsync(deadline.Token);

        reply["mcp_response"]!["result"]!["tools"]!.Should().ContainSingle();
        session.HasPendingTurn.Should().BeFalse();
    }

    [TestMethod]
    public async Task StoppingATurnKeepsTheProcessWhenClaudeClosesIt()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var cli = new ScriptedClaude();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cli.OnPrompt = (prompt, id) =>
        {
            if (prompt == "long")
            {
                cli.Echo(id);
                cli.Send(ScriptedClaude.Text("Working"));
                started.TrySetResult();
            }
            else
            {
                cli.Answer(id, "Next answer.");
            }
        };
        cli.OnInterrupt = () => cli.Send("""{"type":"result","subtype":"error_during_execution","is_error":true}""");
        var runner = new ScriptedRunner(cli);
        await using var session = new AgentSession(new ClaudeCodeBackend(runner, new ClaudeOptions("claude")), new ActivityHost());
        var context = new SessionContext(Guid.NewGuid(), "/project");

        var turn = session.RunTurnAsync(new TurnRequest("long", context), cancellation.Token);
        await started.Task.WaitAsync(deadline.Token);
        cancellation.Cancel();
        var stopped = await turn.WaitAsync(deadline.Token);
        var next = await session.RunTurnAsync(new TurnRequest("again", context), deadline.Token);

        stopped.Status.Should().Be(TurnStatus.Cancelled);
        cli.Interrupted.Should().BeTrue();
        cli.Disposed.Should().BeFalse();
        next.Status.Should().Be(TurnStatus.Completed);
        runner.Starts.Should().Be(1);
    }

    [TestMethod]
    public async Task StoppingATurnEndsTheProcessWhenClaudeDoesNotCloseIt()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var cli = new ScriptedClaude();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cli.OnPrompt = (_, id) =>
        {
            cli.Echo(id);
            started.TrySetResult();
        };
        var options = new ClaudeOptions("claude") { InterruptGrace = TimeSpan.FromMilliseconds(100) };
        await using var session = new AgentSession(new ClaudeCodeBackend(new ScriptedRunner(cli), options), new ActivityHost());

        var turn = session.RunTurnAsync(new TurnRequest("long", new SessionContext(Guid.NewGuid(), "/project")), cancellation.Token);
        await started.Task.WaitAsync(deadline.Token);
        cancellation.Cancel();
        var stopped = await turn.WaitAsync(deadline.Token);

        stopped.Status.Should().Be(TurnStatus.Cancelled);
        cli.Interrupted.Should().BeTrue();
        cli.Disposed.Should().BeTrue();
    }

    [TestMethod]
    public async Task ForceStopEndsTheProcess()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cli = new ScriptedClaude();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cli.OnPrompt = (_, id) =>
        {
            cli.Echo(id);
            started.TrySetResult();
        };
        await using var session = new AgentSession(new ClaudeCodeBackend(new ScriptedRunner(cli), new ClaudeOptions("claude")), new ActivityHost());

        var turn = session.RunTurnAsync(new TurnRequest("long", new SessionContext(Guid.NewGuid(), "/project")), deadline.Token);
        await started.Task.WaitAsync(deadline.Token);
        session.ForceStopTurn().Should().BeTrue();
        var stopped = await turn.WaitAsync(deadline.Token);

        stopped.Status.Should().Be(TurnStatus.Cancelled);
        cli.Disposed.Should().BeTrue();
    }

    private sealed class ActivityHost : ISessionHost, IBackgroundActivityHost
    {
        private readonly object _gate = new();

        public bool Approve { get; init; }

        public List<SessionEvent> Events { get; } = [];

        public IReadOnlyList<BackgroundTask> Tasks { get; private set; } = [];

        public ConcurrentQueue<BackgroundTask> Finished { get; } = new();

        public TaskCompletionSource Pending { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IEnumerable<string> Texts(Guid turn)
        {
            lock (_gate)
            {
                return Events.OfType<BackendEventReceived>().Where(item => item.TurnId == turn)
                    .Select(item => item.Event).OfType<TextDelta>().Select(item => item.Text!).ToArray();
            }
        }

        public ValueTask PublishAsync(SessionEvent message)
        {
            lock (_gate)
            {
                Events.Add(message);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new ApprovalDecision(Approve));

        public void OnBackgroundTurnPending() => Pending.TrySetResult();

        public ConcurrentQueue<IReadOnlyList<BackgroundTask>> History { get; } = new();

        public void OnBackgroundTasksChanged(IReadOnlyList<BackgroundTask> tasks)
        {
            Tasks = tasks;
            History.Enqueue(tasks);
        }

        public void OnBackgroundTaskFinished(BackgroundTask task) => Finished.Enqueue(task);
    }

    private sealed class ScriptedRunner(ScriptedClaude process) : IProcessRunner
    {
        public int Starts { get; private set; }

        public ProcessRequest? Request { get; private set; }

        public ValueTask<IRunningProcess> StartAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            Request = request;
            Starts++;
            return ValueTask.FromResult<IRunningProcess>(process);
        }
    }

    /// <summary>A fake claude CLI. Each prompt is handed to <see cref="OnPrompt"/> with the prompt's uuid.</summary>
    private sealed class ScriptedClaude : IRunningProcess
    {
        private readonly Output _output = new();

        public ScriptedClaude()
        {
            StandardInput = new Input(OnCommand);
        }

        public Action<string, string>? OnPrompt { get; set; }

        public Action? OnInterrupt { get; set; }

        public int Prompts { get; private set; }

        public bool Interrupted { get; private set; }

        public bool Disposed { get; private set; }

        public ConcurrentQueue<JObject> Controls { get; } = new();

        public ConcurrentDictionary<string, TaskCompletionSource<JObject>> Responses { get; } = new();

        public Stream StandardInput { get; }

        public Stream StandardOutput => _output;

        public Stream StandardError => Stream.Null;

        public TaskCompletionSource<JObject> Response(string id) =>
            Responses.GetOrAdd(id, _ => new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously));

        public void Send(string line) => _output.Send(line.Trim());

        public void Echo(string id) => Send($$$"""{"type":"user","isReplay":true,"uuid":"{{{id}}}","parent_tool_use_id":null,"message":{"role":"user","content":"prompt"}}""");

        /// <summary>Takes the prompt and answers it, the way the CLI does for a prompt with no background events around it.</summary>
        public void Answer(string id, string text)
        {
            Echo(id);
            Send(Init());
            Send(Text(text));
            Send(Result(text));
            Send("""{"type":"system","subtype":"session_state_changed","state":"idle"}""");
        }

        public static string Init() => $$"""{"type":"system","subtype":"init","session_id":"{{Session}}"}""";

        public static string Text(string text) =>
            new JObject
            {
                ["type"] = "assistant",
                ["parent_tool_use_id"] = null,
                ["session_id"] = Session,
                ["message"] = new JObject
                {
                    ["id"] = "msg_" + Guid.NewGuid().ToString("N"),
                    ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = text })
                }
            }.ToString(Newtonsoft.Json.Formatting.None);

        public static string Subagent(string parent, string text) =>
            new JObject
            {
                ["type"] = "assistant",
                ["parent_tool_use_id"] = parent,
                ["session_id"] = Session,
                ["message"] = new JObject
                {
                    ["id"] = "msg_" + Guid.NewGuid().ToString("N"),
                    ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = text })
                }
            }.ToString(Newtonsoft.Json.Formatting.None);

        public static string Result(string text, bool notification = false)
        {
            var result = new JObject
            {
                ["type"] = "result",
                ["subtype"] = "success",
                ["is_error"] = false,
                ["session_id"] = Session,
                ["result"] = text,
                ["usage"] = new JObject { ["input_tokens"] = 3, ["output_tokens"] = 2 }
            };
            if (notification)
            {
                result["origin"] = new JObject { ["kind"] = "task-notification", ["producer"] = "session-task" };
            }

            return result.ToString(Newtonsoft.Json.Formatting.None);
        }

        public static string TaskStarted(string task, string tool, string description) =>
            $$"""{"type":"system","subtype":"task_started","task_id":"{{task}}","tool_use_id":"{{tool}}","description":"{{description}}","task_type":"local_agent","is_backgrounded":true}""";

        public static string TaskNotification(string task, string tool, string summary) =>
            $$"""{"type":"system","subtype":"task_notification","task_id":"{{task}}","tool_use_id":"{{tool}}","status":"completed","summary":"{{summary}}"}""";

        public ValueTask<int> WaitForExitAsync(CancellationToken cancellationToken) => ValueTask.FromResult(0);

        public ValueTask TerminateAsync(CancellationToken cancellationToken)
        {
            _output.Complete();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return TerminateAsync(CancellationToken.None);
        }

        private void OnCommand(JObject command)
        {
            switch ((string?)command["type"])
            {
                case "control_request":
                    var request = (JObject)command["request"]!;
                    Controls.Enqueue(request);
                    if ((string?)request["subtype"] == "interrupt")
                    {
                        Interrupted = true;
                        OnInterrupt?.Invoke();
                    }

                    var body = new JObject { ["subtype"] = "success", ["request_id"] = command["request_id"], ["response"] = new JObject() };
                    Send(new JObject { ["type"] = "control_response", ["response"] = body }.ToString(Newtonsoft.Json.Formatting.None));
                    break;
                case "control_response":
                    var id = (string)command["response"]!["request_id"]!;
                    Response(id).TrySetResult((JObject?)command["response"]!["response"] ?? new JObject());
                    break;
                case "user":
                    Prompts++;
                    var text = (string?)command["message"]!["content"]!.Last!["text"] ?? string.Empty;
                    OnPrompt?.Invoke(text, (string)command["uuid"]!);
                    break;
            }
        }

        private sealed class Input(Action<JObject> receive) : MemoryStream
        {
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                receive(JObject.Parse(Encoding.UTF8.GetString(buffer.Span)));
                return ValueTask.CompletedTask;
            }
        }

        private sealed class Output : MemoryStream
        {
            private readonly Channel<byte[]> _lines = Channel.CreateUnbounded<byte[]>();
            private byte[]? _rest;

            public void Send(string line) => _lines.Writer.TryWrite(Encoding.UTF8.GetBytes(line + "\n"));

            public void Complete() => _lines.Writer.TryComplete();

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_rest is null)
                {
                    if (!await _lines.Reader.WaitToReadAsync(cancellationToken) || !_lines.Reader.TryRead(out var line))
                    {
                        return 0;
                    }

                    _rest = line;
                }

                var count = Math.Min(buffer.Length, _rest.Length);
                _rest.AsSpan(0, count).CopyTo(buffer.Span);
                _rest = count == _rest.Length ? null : _rest[count..];
                return count;
            }
        }
    }
}
