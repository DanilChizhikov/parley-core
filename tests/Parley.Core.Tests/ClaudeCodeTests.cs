using System.Text;
using System.Threading.Channels;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Parley.Core.Claude;

namespace Parley.Core.Tests;

[TestClass]
public sealed class ClaudeCodeTests
{
    [TestMethod]
    [DataRow("default", null)]
    [DataRow("admitted", null)]
    [DataRow("refused", "fixture_admission_denied")]
    [DataRow("ordinary-runner", "claude_attachment_scope_unavailable")]
    [DataRow("native-manual", "claude_attachment_scope_unavailable")]
    [DataRow("plan", "claude_attachment_scope_unavailable")]
    [DataRow("accept-edits", "claude_attachment_scope_unavailable")]
    [DataRow("continuation", "claude_attachment_scope_unavailable")]
    public async Task AttachmentDirectoryRequiresExactOwnerBoundManualLaunch(string scenario, string? error)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var fake = new AttachmentReplayRunner(scenario == "refused");
        var ordinary = new ReplayRunner();
        var directory = new ClaudeAttachmentDirectory(SyntheticAttachmentPath());
        var options = new ClaudeOptions("claude")
        {
            AttachmentDirectory = scenario == "default" ? null : directory,
            UseNativeToolPolicy = scenario == "native-manual"
        };
        IProcessRunner runner = scenario == "ordinary-runner" ? ordinary : fake;
        var backend = new ClaudeCodeBackend(runner, options);
        var host = new ReplayHost();
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var mode = scenario switch
        {
            "plan" => PermissionMode.Plan,
            "accept-edits" => PermissionMode.AcceptEdits,
            _ => PermissionMode.Manual
        };
        var request = new TurnRequest("hello", context, mode) { Continuation = scenario == "continuation" };

        var finished = await session.RunTurnAsync(request, deadline.Token);

        Assert.AreEqual(error is null ? TurnStatus.Completed : TurnStatus.Failed, finished.Status);
        Assert.AreEqual(error, finished.ErrorCode);
        ordinary.Starts.Should().Be(0);
        fake.OrdinaryStarts.Should().Be(scenario == "default" ? 1 : 0);
        if (scenario is "admitted" or "refused")
        {
            fake.Admitted.Should().NotBeNull();
            fake.Admitted!.Session.Should().Be(context);
            fake.Admitted.AttachmentDirectory.Should().Be(directory);
            fake.Admitted.Process.WorkingDirectory.Should().Be(context.WorkingDirectory);
            fake.Admitted.Process.Arguments.Where(arg => arg.StartsWith("--add-dir", StringComparison.Ordinal))
                .Should().Equal("--add-dir=" + directory.Path);
            fake.Admitted.Process.Arguments.Should().Contain("--strict-mcp-config");
            fake.Admitted.Process.Arguments.Should().Contain("--permission-mode");
            fake.Admitted.Process.Arguments.Should().Contain("default");
            fake.Replay.Starts.Should().Be(scenario == "admitted" ? 1 : 0);
            if (scenario == "admitted")
            {
                fake.Replay.Process.Disposed.Should().BeTrue();
            }
        }
        else
        {
            fake.Admitted.Should().BeNull();
            if (scenario == "default")
            {
                fake.Replay.Request!.Arguments.Should().NotContain(arg => arg.StartsWith("--add-dir", StringComparison.Ordinal));
                fake.Replay.Process.Disposed.Should().BeFalse();
            }
        }
    }

    [TestMethod]
    public async Task FailedAttachmentDrainRefusesNextTurnAndDetachedDiscovery()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runner = new AttachmentReplayRunner(false);
        runner.Replay.Process.FailDispose = true;
        var options = new ClaudeOptions("claude")
        {
            AttachmentDirectory = new ClaudeAttachmentDirectory(SyntheticAttachmentPath())
        };
        var backend = new ClaudeCodeBackend(runner, options);
        var host = new ReplayHost();
        var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var request = new TurnRequest("hello", context);

        var first = await session.RunTurnAsync(request, deadline.Token);
        var second = await session.RunTurnAsync(request, deadline.Token);

        Assert.AreEqual(TurnStatus.Failed, first.Status);
        Assert.AreEqual("claude_attachment_drain_unconfirmed", first.ErrorCode);
        Assert.AreEqual(TurnStatus.Failed, second.Status);
        Assert.AreEqual("claude_attachment_drain_unconfirmed", second.ErrorCode);
        runner.Replay.Starts.Should().Be(1);
        runner.OrdinaryStarts.Should().Be(0);
        Func<Task> discover = async () => await backend.ReadModelsAsync("/project", deadline.Token);
        var failure = await discover.Should().ThrowAsync<AgentBackendException>();
        failure.Which.Code.Should().Be("claude_attachment_drain_unconfirmed");
        runner.OrdinaryStarts.Should().Be(0);
        Func<Task> dispose = async () => await session.DisposeAsync();
        var disposal = await dispose.Should().ThrowAsync<AgentBackendException>();
        disposal.Which.Code.Should().Be("claude_attachment_drain_unconfirmed");
    }

    [TestMethod]
    public void AttachmentDirectoryRejectsNoncanonicalRootAndControlPaths()
    {
        var root = Path.GetPathRoot(AppContext.BaseDirectory)!;
        var canonical = SyntheticAttachmentPath();
        var invalid = new[]
        {
            "", "relative/path", root, canonical + Path.DirectorySeparatorChar,
            Path.Combine(canonical, "..", "other"), Path.Combine(canonical, ".", "nested"),
            canonical + "\nitem", canonical + "\0item",
            canonical + Path.DirectorySeparatorChar + Path.DirectorySeparatorChar + "nested"
        };
        for (var i = 0; i < invalid.Length; i++)
        {
            var path = invalid[i];
            Action create = () => _ = new ClaudeAttachmentDirectory(path);
            create.Should().Throw<ArgumentException>();
        }
        new ClaudeAttachmentDirectory(canonical).Path.Should().Be(canonical);
    }

    private static string SyntheticAttachmentPath() =>
        Path.Combine(Path.GetPathRoot(AppContext.BaseDirectory)!, "synthetic", "topic attachments");

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReportsNativeFinalResultWithoutRepeatingVisibleDeltas(bool report)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runner = new ReplayRunner();
        var options = new ClaudeOptions("claude");
        var backend = new ClaudeCodeBackend(runner, options);
        var host = new ReplayHost();
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var request = new TurnRequest("hello", context) { ReportFinalAnswer = report };

        var finished = await session.RunTurnAsync(request, deadline.Token);

        Assert.AreEqual(TurnStatus.Completed, finished.Status);
        var events = host.Events.OfType<BackendEventReceived>().Select(item => item.Event).ToArray();
        events.OfType<TextDelta>().Select(item => item.Text).Should().Equal("Before approval. ");
        events.OfType<FinalAnswerCompleted>().Select(item => item.Text).Should()
            .Equal(report ? new[] { "Before approval." } : Array.Empty<string>());
        if (report)
        {
            host.Events[^2].Should().Be(new BackendEventReceived(finished.TurnId, new FinalAnswerCompleted("Before approval.")));
        }
    }

    [TestMethod]
    [DataRow("missing", TurnStatus.Completed)]
    [DataRow("failure", TurnStatus.Failed)]
    [DataRow("unrelated", TurnStatus.Failed)]
    [DataRow("missing-success-flag", TurnStatus.Completed)]
    public async Task DoesNotReportUnconfirmedNativeFinalResult(string scenario, TurnStatus status)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var process = new RecoveryProcess(null, output =>
        {
            output.Send("""{"type":"assistant","message":{"content":[{"type":"text","text":"progress"}]}}""");
            var terminal = new JObject
            {
                ["type"] = "result",
                ["subtype"] = "success",
                ["is_error"] = false,
                ["result"] = "do not report this"
            };
            if (scenario == "missing")
            {
                terminal.Remove("result");
            }
            else if (scenario == "missing-success-flag")
            {
                terminal.Remove("is_error");
            }
            else if (scenario == "failure")
            {
                terminal["is_error"] = true;
            }
            else if (scenario == "unrelated")
            {
                terminal["origin"] = "task-notification";
            }
            var json = terminal.ToString(Newtonsoft.Json.Formatting.None);
            output.Send(json);
            if (scenario == "unrelated")
            {
                output.Send("""{"type":"system","subtype":"session_state_changed","state":"idle"}""");
                output.Complete();
            }
        });
        var runner = Substitute.For<IProcessRunner>();
        runner.StartAsync(Arg.Any<ProcessRequest>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IRunningProcess>(process));
        var options = new ClaudeOptions("claude");
        var backend = new ClaudeCodeBackend(runner, options);
        var host = new ReplayHost();
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var request = new TurnRequest("hello", context) { ReportFinalAnswer = true };

        var finished = await session.RunTurnAsync(request, deadline.Token);

        Assert.AreEqual(status, finished.Status);
        if (scenario == "unrelated")
        {
            Assert.AreEqual("claude_process_exited", finished.ErrorCode);
        }
        host.Events.OfType<BackendEventReceived>().Select(item => item.Event)
            .OfType<FinalAnswerCompleted>().Should().BeEmpty();
    }

    [TestMethod]
    [DataRow("background", false)]
    [DataRow("foreign-uuid", false)]
    [DataRow("foreign-uuids", false)]
    [DataRow("contradictory-uuids", false)]
    [DataRow("foreign-session", false)]
    [DataRow("exact", true)]
    [DataRow("exact-origin", true)]
    [DataRow("exact-origin-before-echo", true)]
    public async Task FinalResultRequiresIndependentPromptAndSessionCorrelation(string scenario, bool expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        const string sessionId = "11111111-1111-4111-8111-111111111111";
        const string foreignId = "22222222-2222-4222-8222-222222222222";
        RecoveryProcess? process = null;
        process = new RecoveryProcess(null, output =>
        {
            var id = (string)process!.UserMessages[^1]["uuid"]!;
            output.Send($$$"""{"type":"system","subtype":"init","session_id":"{{{sessionId}}}"}""");
            if (scenario != "exact-origin-before-echo")
            {
                output.Send($$$"""{"type":"user","isReplay":true,"uuid":"{{{id}}}"}""");
            }
            var terminal = new JObject
            {
                ["type"] = "result", ["subtype"] = "success", ["is_error"] = false,
                ["result"] = "native final", ["session_id"] = sessionId
            };
            switch (scenario)
            {
                case "background":
                    terminal["origin"] = "task-notification";
                    terminal["session_id"] = foreignId;
                    break;
                case "foreign-uuid":
                    terminal["user_message_uuid"] = foreignId;
                    break;
                case "foreign-uuids":
                    terminal["user_message_uuids"] = new JArray(id, foreignId);
                    break;
                case "contradictory-uuids":
                    terminal["user_message_uuid"] = id;
                    terminal["user_message_uuids"] = new JArray(foreignId);
                    break;
                case "foreign-session":
                    terminal["user_message_uuid"] = id;
                    terminal["session_id"] = foreignId;
                    break;
                case "exact-origin":
                case "exact-origin-before-echo":
                    terminal["origin"] = "task-notification";
                    terminal["user_message_uuid"] = id;
                    break;
                case "exact":
                    terminal["user_message_uuid"] = id;
                    terminal["user_message_uuids"] = new JArray(id);
                    break;
            }
            if (!expected)
            {
                terminal["result"] = "unrelated result";
                output.Send(terminal.ToString(Newtonsoft.Json.Formatting.None));
                output.Send("""{"type":"system","subtype":"session_state_changed","state":"idle"}""");
                var current = new JObject
                {
                    ["type"] = "result", ["subtype"] = "success", ["is_error"] = false,
                    ["result"] = "native final", ["session_id"] = sessionId, ["user_message_uuid"] = id
                };
                output.Send(current.ToString(Newtonsoft.Json.Formatting.None));
            }
            else
            {
                output.Send(terminal.ToString(Newtonsoft.Json.Formatting.None));
            }
        });
        var runner = Substitute.For<IProcessRunner>();
        runner.StartAsync(Arg.Any<ProcessRequest>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IRunningProcess>(process));
        var backend = new ClaudeCodeBackend(runner, new ClaudeOptions("claude"));
        var host = new ReplayHost();
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var request = new TurnRequest("hello", context) { ReportFinalAnswer = true };

        var finished = await session.RunTurnAsync(request, deadline.Token);

        Assert.AreEqual(TurnStatus.Completed, finished.Status);
        var events = host.Events.OfType<BackendEventReceived>().Select(item => item.Event).ToArray();
        events.OfType<FinalAnswerCompleted>().Select(item => item.Text).Should().Equal("native final");
        events.OfType<TextDelta>().Select(item => item.Text).Should().NotContain("unrelated result");
        events.OfType<BackendSessionStarted>().Should().ContainSingle().Which.BackendSessionId.Should().Be(sessionId);
        var next = await session.RunTurnAsync(request, deadline.Token);
        Assert.AreEqual(TurnStatus.Completed, next.Status);
        ((string?)process.UserMessages[^1]["session_id"]).Should().Be(sessionId);
    }

    [TestMethod]
    [DataRow("2.1.283", false)]
    [DataRow("2.1.284", true)]
    [DataRow(null, false)]
    public async Task UltracodeRequiresIndependentToggleAndModelSupport(string? version, bool enabled)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var payload = JObject.Parse("""
            {"models":[{"value":"opus","supportedEffortLevels":["low","xhigh","max","ultracode"]},
                       {"value":"older","supportedEffortLevels":["low","high","max"]}]}
            """);
        payload["claude_code_version"] = version;
        var process = new RecoveryProcess(null, _ => Assert.Fail("Unexpected prompt."), payload);
        var runner = Substitute.For<IProcessRunner>();
        runner.StartAsync(Arg.Any<ProcessRequest>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IRunningProcess>(process));
        var options = new ClaudeOptions("claude");
        await using var backend = new ClaudeCodeBackend(runner, options);

        var catalog = await backend.ReadModelsAsync("/project", deadline.Token);

        Assert.AreEqual(enabled, catalog.Models[0].SupportsUltracode);
        Assert.IsFalse(catalog.Models[1].SupportsUltracode);
        catalog.Models[0].ReasoningEfforts.Should().Equal("low", "xhigh", "max");
        catalog.ReasoningEfforts.Should().NotContain("ultracode");
    }

    [TestMethod]
    [DataRow("low", true)]
    [DataRow("max", false)]
    public async Task LaunchKeepsUltracodeSeparateFromEffort(string effort, bool enabled)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runner = new ReplayRunner();
        var options = new ClaudeOptions("claude") { Effort = effort, Ultracode = enabled };
        var backend = new ClaudeCodeBackend(runner, options);
        var host = new ReplayHost();
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var request = new TurnRequest("hello", context);

        var result = await session.RunTurnAsync(request, timeout.Token);

        Assert.AreEqual(TurnStatus.Completed, result.Status);
        var args = runner.Request!.Arguments;
        args.Should().ContainSingle(arg => arg == $"--effort={effort}");
        var argument = args.Single(arg => arg.StartsWith("--settings=", StringComparison.Ordinal));
        var settings = JObject.Parse(argument["--settings=".Length..]);
        Assert.AreEqual(enabled, (bool?)settings["ultracode"]);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task LaunchUsesOnlyExplicitHostOptionsWithoutChangingPolicy(bool disableBackgroundTasks, bool disableCron)
    {
        const string title = "Daily review --allow-dangerously-skip-permissions";
        const string prompt = "First line.\nSecond line with \"quoted\" instructions.";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runner = new ReplayRunner();
        var options = new ClaudeOptions("claude")
        {
            SessionName = title,
            AppendSystemPrompt = prompt,
            DisableBackgroundTasks = disableBackgroundTasks,
            DisableCron = disableCron
        };
        var backend = new ClaudeCodeBackend(runner, options);
        var host = new ReplayHost();
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var request = new TurnRequest("hello", context);

        var result = await session.RunTurnAsync(request, timeout.Token);

        result.Status.Should().Be(TurnStatus.Completed);
        var launch = runner.Request!;
        launch.Arguments.Should().ContainSingle(arg => arg == "--name=" + title);
        launch.Arguments.Should().ContainSingle(arg => arg == "--append-system-prompt=" + prompt);
        launch.Arguments.Should().NotContain("--allow-dangerously-skip-permissions");
        launch.Arguments.Should().Contain("--strict-mcp-config");
        var sources = Array.IndexOf(launch.Arguments.ToArray(), "--setting-sources");
        sources.Should().BeGreaterThanOrEqualTo(0);
        launch.Arguments[sources + 1].Should().BeEmpty();
        var argument = launch.Arguments.Single(arg => arg.StartsWith("--settings=", StringComparison.Ordinal));
        var settings = JObject.Parse(argument["--settings=".Length..]);
        settings["disableAllHooks"]!.Value<bool>().Should().BeTrue();
        launch.Environment.ContainsKey("CLAUDE_CODE_DISABLE_BACKGROUND_TASKS").Should().Be(disableBackgroundTasks);
        launch.Environment.ContainsKey("CLAUDE_CODE_DISABLE_CRON").Should().Be(disableCron);
        if (disableBackgroundTasks)
        {
            launch.Environment["CLAUDE_CODE_DISABLE_BACKGROUND_TASKS"].Should().Be("1");
        }
        if (disableCron)
        {
            launch.Environment["CLAUDE_CODE_DISABLE_CRON"].Should().Be("1");
        }
    }

    [TestMethod]
    public async Task DefaultHostOptionsDoNotChangeLaunch()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runner = new ReplayRunner();
        var options = new ClaudeOptions("claude");
        var backend = new ClaudeCodeBackend(runner, options);
        var host = new ReplayHost();
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var request = new TurnRequest("hello", context);

        var result = await session.RunTurnAsync(request, timeout.Token);

        result.Status.Should().Be(TurnStatus.Completed);
        var launch = runner.Request!;
        launch.Arguments.Should().NotContain(arg => arg.StartsWith("--name=", StringComparison.Ordinal));
        launch.Arguments.Should().NotContain(arg => arg.StartsWith("--append-system-prompt=", StringComparison.Ordinal));
        launch.Environment.Should().NotContainKey("CLAUDE_CODE_DISABLE_BACKGROUND_TASKS");
        launch.Environment.Should().NotContainKey("CLAUDE_CODE_DISABLE_CRON");
    }

    [TestMethod]
    public void InvalidHostTextIsRejectedBeforeLaunch()
    {
        var runner = new ReplayRunner();
        var invalid = new[]
        {
            new ClaudeOptions("claude") { SessionName = "name\nother" },
            new ClaudeOptions("claude") { SessionName = new string('x', 513) },
            new ClaudeOptions("claude") { AppendSystemPrompt = "bad\0text" },
            new ClaudeOptions("claude") { AppendSystemPrompt = new string('x', 32769) },
        };
        for (var i = 0; i < invalid.Length; i++)
        {
            var options = invalid[i];
            Action create = () => _ = new ClaudeCodeBackend(runner, options);
            create.Should().Throw<ArgumentException>();
        }
        runner.Starts.Should().Be(0);
    }

    [TestMethod]
    public async Task ReadsNativeModelsWithoutSendingAPrompt()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var payload = JObject.Parse("""
            {"models":[{"value":"sonnet","displayName":"Sonnet","description":"Coding"},{"value":"opus"}]}
            """);
        var process = new RecoveryProcess(null, _ => Assert.Fail("Model discovery sent a prompt."), payload);
        var runner = Substitute.For<IProcessRunner>();
        runner.StartAsync(Arg.Any<ProcessRequest>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IRunningProcess>(process));
        var options = new ClaudeOptions("claude");
        await using var backend = new ClaudeCodeBackend(runner, options);

        var catalog = await backend.ReadModelsAsync("/project", deadline.Token);

        Assert.AreEqual(new BackendModel("sonnet", "Sonnet", "Coding"), catalog.Models[0]);
        Assert.AreEqual(new BackendModel("opus", "opus", null), catalog.Models[1]);
        Assert.AreEqual(0, process.UserMessages.Count);
    }

    [TestMethod]
    public async Task ReadsPlanWindowsWithoutSendingAPrompt()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var process = new ReplayProcess
        {
            PlanUsage = JObject.Parse("""
                {"rate_limits_available":true,"rate_limits":{"five_hour":{"utilization":31,"resets_at":"2030-01-01T00:00:00Z"},"seven_day":{"utilization":44,"resets_at":1893456000}}}
                """)
        };
        var runner = Substitute.For<IProcessRunner>();
        runner.StartAsync(Arg.Any<ProcessRequest>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IRunningProcess>(process));
        var options = new ClaudeOptions("claude");
        await using var backend = new ClaudeCodeBackend(runner, options);

        var limits = await backend.ReadPlanLimitsAsync("/project", deadline.Token);

        var reset = DateTimeOffset.FromUnixTimeSeconds(1893456000);
        Assert.AreEqual(new PlanLimitsReported(new PlanLimitWindow(31, reset), new PlanLimitWindow(44, reset)), limits);
        Assert.AreEqual(true, (bool?)process.UsageRequest?["skip_behaviors"]);
        Assert.AreEqual(0, process.Prompts);
        Assert.IsTrue(process.Disposed);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ContextTelemetryPreservesSuccessfulTurnAndPartialLimits(bool replies)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runner = new ReplayRunner();
        runner.Process.ContextUsage = replies ? new JObject { ["totalTokens"] = 800, ["maxTokens"] = 2000 } : null;
        var host = new ReplayHost();
        var options = new ClaudeOptions("claude") { ReportContextUsage = true };
        var backend = new ClaudeCodeBackend(runner, options);
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var request = new TurnRequest("hello", context);

        var result = await session.RunTurnAsync(request, deadline.Token);

        Assert.AreEqual(TurnStatus.Completed, result.Status);
        var events = host.Events.OfType<BackendEventReceived>().Select(item => item.Event).ToArray();
        Assert.AreEqual(75d, events.OfType<PlanLimitsReported>().Single().Session!.UsedPercent);
        Assert.IsNull(events.OfType<PlanLimitsReported>().Single().Weekly);
        var contexts = events.OfType<ContextUsageReported>().ToArray();
        Assert.AreEqual(replies ? 1 : 0, contexts.Length);
        if (replies)
        {
            Assert.AreEqual(new ContextUsageReported(800, 2000), contexts[0]);
        }
    }

    [TestMethod]
    [DataRow("result", true, null)]
    [DataRow("stderr", true, null)]
    [DataRow("progress", false, "claude_session_not_found")]
    [DataRow("unrelated", false, "claude_turn_failed")]
    public async Task RestartsOnlyAnUnstartedMissingConversation(string failure, bool recovers, string? code)
    {
        const string staleId = "22222222-2222-4222-8222-222222222222";
        const string newId = "33333333-3333-4333-8333-333333333333";
        var diagnostic = $"No conversation found with session ID: {staleId}";
        var stderr = failure == "stderr" ? diagnostic : null;
        var lost = new RecoveryProcess(stderr, output =>
        {
            if (failure == "progress")
            {
                output.Send("""{"type":"assistant","message":{"content":[{"type":"text","text":"Started."}]}}""");
            }

            var message = failure == "unrelated" ? "Unrelated failure" : diagnostic;
            var detail = new JArray(message);
            var result = new JObject { ["type"] = "result", ["is_error"] = true, ["errors"] = detail };
            output.Send(result.ToString(Newtonsoft.Json.Formatting.None));
        });
        var recovered = new RecoveryProcess(null, output =>
        {
            var result = new JObject { ["type"] = "result", ["subtype"] = "success", ["session_id"] = newId, ["result"] = "done" };
            output.Send(result.ToString(Newtonsoft.Json.Formatting.None));
        });
        var runner = Substitute.For<IProcessRunner>();
        var first = ValueTask.FromResult<IRunningProcess>(lost);
        var second = ValueTask.FromResult<IRunningProcess>(recovered);
        runner.StartAsync(Arg.Any<ProcessRequest>(), Arg.Any<CancellationToken>()).Returns(first, second);
        var host = new ReplayHost();
        var options = new ClaudeOptions("claude");
        var backend = new ClaudeCodeBackend(runner, options);
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project", staleId);
        var image = new TurnImage("image/png", "hello"u8.ToArray());
        var request = new TurnRequest(string.Empty, context) { Images = [image] };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var finished = await session.RunTurnAsync(request, deadline.Token);

        Assert.AreEqual(recovers ? TurnStatus.Completed : TurnStatus.Failed, finished.Status);
        Assert.AreEqual(code, finished.ErrorCode);
        Assert.AreEqual(1, host.Events.OfType<TurnFinished>().Count());
        var requests = runner.ReceivedCalls().Select(call => (ProcessRequest)call.GetArguments()[0]!).ToArray();
        Assert.AreEqual(recovers ? 2 : 1, requests.Length);
        Assert.IsTrue(requests[0].Arguments.Contains("--resume=" + staleId));
        if (recovers)
        {
            Assert.IsFalse(requests[1].Arguments.Any(argument => argument.StartsWith("--resume=", StringComparison.Ordinal)));
            var content = (JArray)recovered.UserMessages.Single()["message"]!["content"]!;
            Assert.AreEqual(1, content.Count);
            Assert.AreEqual("image/png", (string?)content[0]["source"]!["media_type"]);
            Assert.AreEqual("aGVsbG8=", (string?)content[0]["source"]!["data"]);
            var events = host.Events.OfType<BackendEventReceived>().Select(item => item.Event).ToArray();
            Assert.AreEqual(newId, events.OfType<BackendSessionStarted>().Single().BackendSessionId);
            Assert.AreEqual("claude_session_not_found", events.OfType<BackendNotice>().Single().Code);
        }
    }

    [TestMethod]
    [DataRow("result")]
    [DataRow("stderr")]
    public async Task StrictResumeDoesNotRestartAMissingConversation(string failure)
    {
        const string staleId = "22222222-2222-4222-8222-222222222222";
        var diagnostic = $"No conversation found with session ID: {staleId}";
        var stderr = failure == "stderr" ? diagnostic : null;
        var lost = new RecoveryProcess(stderr, output =>
        {
            var detail = new JArray(diagnostic);
            var result = new JObject { ["type"] = "result", ["is_error"] = true, ["errors"] = detail };
            var json = result.ToString(Newtonsoft.Json.Formatting.None);
            output.Send(json);
        });
        var runner = Substitute.For<IProcessRunner>();
        runner.StartAsync(Arg.Any<ProcessRequest>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IRunningProcess>(lost));
        var options = new ClaudeOptions("claude") { AllowMissingSessionFallback = false };
        var backend = new ClaudeCodeBackend(runner, options);
        var host = new ReplayHost();
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project", staleId);
        var request = new TurnRequest("hello", context);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var finished = await session.RunTurnAsync(request, deadline.Token);

        finished.Status.Should().Be(TurnStatus.Failed);
        finished.ErrorCode.Should().Be("claude_session_not_found");
        host.Events.OfType<TurnFinished>().Should().ContainSingle();
        var requests = runner.ReceivedCalls().Select(call => (ProcessRequest)call.GetArguments()[0]!).ToArray();
        requests.Should().ContainSingle();
        requests[0].Arguments.Should().Contain("--resume=" + staleId);
        var events = host.Events.OfType<BackendEventReceived>().Select(item => item.Event).ToArray();
        events.OfType<BackendNotice>().Should().BeEmpty();
        events.OfType<BackendSessionStarted>().Should().BeEmpty();
        lost.UserMessages.Should().HaveCount(failure == "stderr" ? 0 : 1);
    }

    [TestMethod]
    public async Task StrictResumeKeepsAnExistingConversation()
    {
        const string sessionId = "22222222-2222-4222-8222-222222222222";
        var process = new RecoveryProcess(null, output =>
        {
            var result = new JObject { ["type"] = "result", ["subtype"] = "success", ["session_id"] = sessionId, ["result"] = "done" };
            var json = result.ToString(Newtonsoft.Json.Formatting.None);
            output.Send(json);
        });
        var runner = Substitute.For<IProcessRunner>();
        runner.StartAsync(Arg.Any<ProcessRequest>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IRunningProcess>(process));
        var options = new ClaudeOptions("claude") { AllowMissingSessionFallback = false };
        var backend = new ClaudeCodeBackend(runner, options);
        var host = new ReplayHost();
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project", sessionId);
        var request = new TurnRequest("hello", context);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var finished = await session.RunTurnAsync(request, deadline.Token);

        finished.Status.Should().Be(TurnStatus.Completed);
        var requests = runner.ReceivedCalls().Select(call => (ProcessRequest)call.GetArguments()[0]!).ToArray();
        requests.Should().ContainSingle();
        requests[0].Arguments.Should().Contain("--resume=" + sessionId);
        var events = host.Events.OfType<BackendEventReceived>().Select(item => item.Event).ToArray();
        events.OfType<BackendSessionStarted>().Should().ContainSingle(item => item.BackendSessionId == sessionId);
        process.UserMessages.Should().ContainSingle();
    }

    [TestMethod]
    public async Task ReplaysTextAndApprovalAndKeepsProcessForNextTurn()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runner = new ReplayRunner();
        var host = new ReplayHost();
        var options = new ClaudeOptions("claude");
        var backend = new ClaudeCodeBackend(runner, options);
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project", "22222222-2222-4222-8222-222222222222");
        var request = new TurnRequest("hello", context);

        var first = await session.RunTurnAsync(request, timeout.Token);
        var second = await session.RunTurnAsync(request, timeout.Token);

        first.Status.Should().Be(TurnStatus.Completed);
        second.Status.Should().Be(TurnStatus.Completed);
        runner.Starts.Should().Be(1);
        runner.Request!.Arguments.Should().Contain("--resume=22222222-2222-4222-8222-222222222222");
        runner.Request.Arguments.Should().NotContain("--allow-dangerously-skip-permissions");
        var events = host.Events.OfType<BackendEventReceived>().Select(item => item.Event).ToArray();
        events.OfType<TextDelta>().Select(item => item.Text).Should().Equal("Before approval. ", "Before approval. ");
        events.OfType<ToolCompleted>().Should().HaveCount(2);
        events.OfType<BackendNotice>().Should().Contain(item => item.Code == "claude_rate_limit");
        events.OfType<UsageReported>().Should().HaveCount(2);
        host.Events.OfType<ApprovalSettled>().Should().OnlyContain(item => item.Outcome == ApprovalOutcome.Denied);
    }

    [TestMethod]
    public async Task CancelInterruptsWhileApprovalIsPendingAndKeepsTheProcessWhenClaudeEndsTheTurn()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var host = new ReplayHost { WaitForDecision = true };
        var runner = new ReplayRunner();
        var options = new ClaudeOptions("claude");
        var backend = new ClaudeCodeBackend(runner, options);
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var request = new TurnRequest("hello", context);
        var turn = session.RunTurnAsync(request, cancellation.Token);
        await host.Approval.Task.WaitAsync(timeout.Token);

        cancellation.Cancel();
        var result = await turn.WaitAsync(timeout.Token);

        result.Status.Should().Be(TurnStatus.Cancelled);
        runner.Process.Interrupted.Should().BeTrue();
        runner.Process.Disposed.Should().BeFalse();
        host.Events.OfType<ApprovalSettled>().Should().ContainSingle(item => item.Outcome == ApprovalOutcome.Cancelled);
    }

    [TestMethod]
    public async Task NativeCancelSettlesApprovalWithoutInterruptingTurn()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var host = new ReplayHost { WaitForDecision = true };
        var runner = new ReplayRunner();
        var options = new ClaudeOptions("claude");
        var backend = new ClaudeCodeBackend(runner, options);
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var request = new TurnRequest("hello", context);
        var turn = session.RunTurnAsync(request, timeout.Token);
        await host.Approval.Task.WaitAsync(timeout.Token);

        runner.Process.CancelApproval();
        var result = await turn.WaitAsync(timeout.Token);

        result.Status.Should().Be(TurnStatus.Completed);
        runner.Process.Interrupted.Should().BeFalse();
        host.Events.OfType<ApprovalSettled>().Should().ContainSingle(item => item.Outcome == ApprovalOutcome.Cancelled);
    }

    [TestMethod]
    public async Task ApprovalJournalFailureStopsClaudeWhileItIsWaitingForTheResponse()
    {
        var runner = new ReplayRunner();
        var host = new ReplayHost();
        var options = new ClaudeOptions("claude");
        var backend = new ClaudeCodeBackend(runner, options);
        var storage = Substitute.For<ISessionStore>();
        var snapshot = new SessionCapabilitySnapshot([], []);
        var configuration = new SessionCreateRequest("/project", "claude", snapshot);
        var metadata = new SessionMetadata(Guid.NewGuid(), DateTimeOffset.UtcNow, configuration);
        var failure = new IOException("disk full");
        var failed = ValueTask.FromException(failure);
        storage.AppendAsync(metadata.Id, Arg.Is<SessionRecord>(record => record.Kind == "approval_requested"), default)
            .Returns(failed);
        var binding = new SessionBinding(storage, metadata);
        await using var session = new AgentSession(backend, host, binding);
        var context = metadata.CreateContext();
        var request = new TurnRequest("hello", context);
        var timeout = TimeSpan.FromSeconds(10);

        var error = await Assert.ThrowsExactlyAsync<SessionPersistenceException>(
            () => session.RunTurnAsync(request, default).WaitAsync(timeout));

        Assert.AreSame(failure, error.InnerException);
        Assert.IsTrue(runner.Process.Disposed);
        Assert.IsFalse(host.Approval.Task.IsCompleted);
        Assert.IsFalse(host.Events.OfType<TurnFinished>().Any());
    }

    [TestMethod]
    public async Task FullAutoAndPredispatchCancellationDoNotLaunchChild()
    {
        var runner = new ReplayRunner();
        var host = new ReplayHost();
        var options = new ClaudeOptions("claude");
        var backend = new ClaudeCodeBackend(runner, options);
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var fullAuto = new TurnRequest("hello", context, PermissionMode.FullAuto);
        var rejected = await session.RunTurnAsync(fullAuto, CancellationToken.None);
        var cancelledToken = new CancellationToken(canceled: true);
        var request = new TurnRequest("hello", context);
        var cancelled = await session.RunTurnAsync(request, cancelledToken);

        rejected.ErrorCode.Should().Be("unsupported_permission_mode");
        cancelled.Status.Should().Be(TurnStatus.Cancelled);
        runner.Starts.Should().Be(0);
    }

    [TestMethod]
    public async Task ReadsReferencedCredentialsOnlyForChildEnvironment()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runner = new ReplayRunner();
        var host = new ReplayHost();
        var secrets = new ReplaySecretStore();
        var authentication = new ClaudeAuthProfile { Method = ClaudeAuthMethod.ApiKey, SecretPrefix = "replay" };
        var options = new ClaudeOptions("claude") { Authentication = authentication };
        var backend = new ClaudeCodeBackend(runner, options, secrets);
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var request = new TurnRequest("hello", context);

        var result = await session.RunTurnAsync(request, timeout.Token);

        result.Status.Should().Be(TurnStatus.Completed);
        secrets.Key.Should().Be("replay/apiKey");
        runner.Request!.Environment["ANTHROPIC_API_KEY"].Should().Be("replay-value");
        runner.Request.Environment["CLAUDE_CODE_OAUTH_TOKEN"].Should().BeNull();
        runner.Request.Arguments.Should().NotContain(item => item.Contains("replay-value"));
    }

    [TestMethod]
    [DataRow(ClaudeAuthMethod.CliDefault, true)]
    [DataRow(ClaudeAuthMethod.Subscription, false)]
    public async Task CliSignInCarriesOnlyUserSignInSettings(ClaudeAuthMethod method, bool imported)
    {
        var folder = Path.Combine(Path.GetTempPath(), "parley-claude-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "settings.json"), """
                {
                  "apiKeyHelper": "/opt/key-helper.sh",
                  "availableModels": ["claude-opus-4-6", "claude-sonnet-5"],
                  "permissions": { "allow": ["Bash"] },
                  "hooks": { "Stop": [] },
                  "env": {
                    "ANTHROPIC_BASE_URL": "https://gateway.example",
                    "ANTHROPIC_DEFAULT_OPUS_MODEL": "claude-opus-5-5",
                    "CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY": "1",
                    "BASH_MAX_OUTPUT_LENGTH": "1000"
                  }
                }
                """);

            var settings = await ReadLaunchSettingsAsync(new ClaudeAuthProfile { Method = method, ConfigDirectory = folder });

            settings["permissions"].Should().BeNull();
            settings["hooks"].Should().BeNull();
            settings["disableAllHooks"]!.Value<bool>().Should().BeTrue();
            if (!imported)
            {
                settings.Properties().Select(property => property.Name).Should().Equal("disableAllHooks");
                return;
            }

            settings["apiKeyHelper"]!.Value<string>().Should().Be("/opt/key-helper.sh");
            settings["availableModels"]!.Values<string>().Should().Equal("claude-opus-4-6", "claude-sonnet-5");
            var environment = (JObject)settings["env"]!;
            environment.Properties().Select(property => property.Name).Should().BeEquivalentTo(
                "ANTHROPIC_BASE_URL", "ANTHROPIC_DEFAULT_OPUS_MODEL", "CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY");
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("{ not json")]
    public async Task CliSignInStartsWithoutReadableUserSettings(string? content)
    {
        var folder = Path.Combine(Path.GetTempPath(), "parley-claude-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            if (content is not null)
            {
                await File.WriteAllTextAsync(Path.Combine(folder, "settings.json"), content);
            }

            var profile = new ClaudeAuthProfile { Method = ClaudeAuthMethod.CliDefault, ConfigDirectory = folder };
            var settings = await ReadLaunchSettingsAsync(profile);

            settings.Properties().Select(property => property.Name).Should().Equal("disableAllHooks");
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [TestMethod]
    public async Task ReportsFailedSignInAsAuthenticationRequired()
    {
        var process = new RecoveryProcess(null, output =>
        {
            output.Send("""
                {"type":"assistant","error":"authentication_failed","message":{"content":[{"type":"text","text":"Failed to authenticate"}]}}
                """);
            output.Send("""{"type":"result","subtype":"success","is_error":true,"result":"Failed to authenticate"}""");
        });
        var runner = Substitute.For<IProcessRunner>();
        runner.StartAsync(Arg.Any<ProcessRequest>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IRunningProcess>(process));
        var host = new ReplayHost();
        var backend = new ClaudeCodeBackend(runner, new ClaudeOptions("claude"));
        await using var session = new AgentSession(backend, host);
        var request = new TurnRequest("hello", new SessionContext(Guid.NewGuid(), "/project"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var finished = await session.RunTurnAsync(request, deadline.Token);

        finished.Status.Should().Be(TurnStatus.Failed);
        finished.ErrorCode.Should().Be("claude_auth_required");
        var events = host.Events.OfType<BackendEventReceived>().Select(item => item.Event);
        events.OfType<BackendNotice>().Should().Contain(notice => notice.Code == "claude_auth_required");
    }

    private static async Task<JObject> ReadLaunchSettingsAsync(ClaudeAuthProfile authentication)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runner = new ReplayRunner();
        var options = new ClaudeOptions("claude") { Authentication = authentication };
        var backend = new ClaudeCodeBackend(runner, options);
        await using var session = new AgentSession(backend, new ReplayHost());
        var request = new TurnRequest("hello", new SessionContext(Guid.NewGuid(), "/project"));

        var result = await session.RunTurnAsync(request, timeout.Token);

        result.Status.Should().Be(TurnStatus.Completed);
        var argument = runner.Request!.Arguments.Single(item => item.StartsWith("--settings=", StringComparison.Ordinal));
        return JObject.Parse(argument["--settings=".Length..]);
    }

    [TestMethod]
    [DataRow(PermissionMode.Plan, 0)]
    [DataRow(PermissionMode.Manual, 1)]
    public async Task ControlRequestsRespectPermissionMode(PermissionMode mode, int expectedInvocations)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runner = new ReplayRunner();
        runner.Process.CheckToolPolicy = true;
        var host = new ReplayHost { Approve = true };
        var bridge = new ReplayToolBridge();
        var options = new ClaudeOptions("claude") { ToolBridge = bridge };
        var backend = new ClaudeCodeBackend(runner, options);
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var request = new TurnRequest("hello", context, mode);

        var result = await session.RunTurnAsync(request, timeout.Token);

        result.Status.Should().Be(TurnStatus.Completed);
        bridge.Invocations.Should().Be(expectedInvocations);
        runner.Process.McpWasError.Should().Be(mode == PermissionMode.Plan);
        var expectedPermission = mode == PermissionMode.Plan ? "deny" : "allow";
        runner.Process.Permission.Should().Be(expectedPermission);
        host.Events.OfType<ApprovalRequested>().Should().HaveCount(expectedInvocations * 2);
    }

    [TestMethod]
    [DataRow("success", false, 1)]
    [DataRow("error", true, 1)]
    [DataRow("denied", true, 0)]
    [DataRow("plan", true, 0)]
    [DataRow("unknown", true, 0)]
    [DataRow("legacy", false, 1)]
    public async Task TypedHostToolResultUsesExistingRegistrationAndApproval(string scenario, bool isError, int invocations)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runner = new ReplayRunner();
        runner.Process.CheckToolPolicy = true;
        runner.Process.InspectCatalog = true;
        var approved = scenario != "denied";
        var host = new ReplayHost { Decision = new ApprovalDecision(approved, """{"approved":true}""") };
        var typed = new TypedReplayToolBridge(scenario == "unknown" ? "other" : "test", scenario == "error");
        var legacy = new ReplayToolBridge();
        var options = new ClaudeOptions("claude") { ToolBridge = scenario == "legacy" ? legacy : typed };
        var backend = new ClaudeCodeBackend(runner, options);
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var mode = scenario == "plan" ? PermissionMode.Plan : PermissionMode.Manual;
        var request = new TurnRequest("hello", context, mode);

        var result = await session.RunTurnAsync(request, deadline.Token);

        result.Status.Should().Be(TurnStatus.Completed);
        runner.Process.McpWasError.Should().Be(isError);
        var expectedText = scenario switch
        {
            "legacy" => "Tool result.",
            "denied" => "Host tool access denied.",
            "plan" => "Host tools are disabled in Plan mode.",
            "unknown" => "Unknown host tool.",
            _ => "Typed result."
        };
        runner.Process.McpText.Should().Be(expectedText);
        legacy.Invocations.Should().Be(scenario == "legacy" ? invocations : 0);
        typed.Invocations.Should().Be(scenario == "legacy" ? 0 : invocations);
        typed.StringInvocations.Should().Be(0);
        if (typed.Invocations != 0)
        {
            typed.Call!.Name.Should().Be("test");
            typed.Call.ArgumentsJson.Should().Be("""{"approved":true}""");
        }
        var shouldRequest = scenario is not ("plan" or "unknown");
        host.Events.OfType<ApprovalRequested>().Count(item => item.Call.Name == "test").Should().Be(shouldRequest ? 1 : 0);
    }

    [TestMethod]
    [DataRow(ToolEffect.Read, false)]
    [DataRow(ToolEffect.Edit, true)]
    public async Task GovernedMcpDispatchesThroughRegistryAndDeniesNativeTools(ToolEffect effect, bool denied)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runner = new ReplayRunner();
        runner.Process.CheckToolPolicy = true;
        var host = new ReplayHost { Approve = true };
        var legacy = new ReplayToolBridge();
        var options = new ClaudeOptions("claude") { ToolBridge = legacy, ToolNames = "Bash" };
        var backend = new ClaudeCodeBackend(runner, options);
        await using var stored = await ToolPolicyReplaySession.CreateAsync("claude");
        var binding = stored.Owner.CreateBinding();
        await using var session = new AgentSession(backend, host, binding);
        var request = stored.Turn("test", effect, PermissionMode.Plan);

        var result = await session.RunTurnAsync(request, deadline.Token);

        result.Status.Should().Be(TurnStatus.Completed);
        runner.Request!.Arguments.Should().Contain("--tools=");
        runner.Process.Permission.Should().Be("deny");
        runner.Process.McpWasError.Should().Be(denied);
        legacy.Invocations.Should().Be(0);
        host.Events.OfType<ApprovalRequested>().Should().BeEmpty();
        var completed = host.Events.OfType<BackendEventReceived>().Select(item => item.Event).OfType<ToolCompleted>().Single();
        completed.IsError.Should().Be(denied);
        if (!denied)
        {
            completed.Result.Should().Be("governed-result");
        }
    }

    [TestMethod]
    [DataRow(ToolEffect.Diagnostic, true, true)]
    [DataRow(ToolEffect.Diagnostic, true, false)]
    [DataRow(ToolEffect.Diagnostic, false, true)]
    [DataRow(ToolEffect.Opaque, true, true)]
    public async Task PlanDiagnosticCatalogAndExecutionRespectGrantAndApproval(ToolEffect effect, bool granted, bool approved)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runner = new ReplayRunner();
        runner.Process.CheckToolPolicy = true;
        runner.Process.InspectCatalog = true;
        var host = new ReplayHost { Approve = approved };
        var options = new ClaudeOptions("claude") { UseNativeToolPolicy = true };
        var backend = new ClaudeCodeBackend(runner, options);
        await using var stored = await ToolPolicyReplaySession.CreateAsync("claude");
        await using var session = new AgentSession(backend, host, stored.Owner.CreateBinding());
        var request = stored.Turn("test", effect, PermissionMode.Plan, granted);

        var result = await session.RunTurnAsync(request, deadline.Token);

        var allowed = effect == ToolEffect.Diagnostic && granted;
        Assert.AreEqual(TurnStatus.Completed, result.Status);
        Assert.AreEqual(effect != ToolEffect.Diagnostic || granted ? 1 : 0, runner.Process.Catalog!.Count);
        Assert.AreEqual(allowed ? 1 : 0, host.Events.OfType<ApprovalRequested>().Count());
        Assert.AreEqual(!(allowed && approved), runner.Process.McpWasError);
        Assert.AreEqual("deny", runner.Process.Permission);
    }

    [TestMethod]
    public async Task NativeClaudePlanCatalogKeepsEditThroughApprovedModeTransition()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runner = new ReplayRunner();
        runner.Process.CheckToolPolicy = true;
        runner.Process.InspectCatalog = true;
        runner.Process.ApprovePlanThenTool = true;
        var decision = new ApprovalDecision(true) { ApprovedMode = PermissionMode.AcceptEdits };
        var host = new ReplayHost { Decision = decision };
        var options = new ClaudeOptions("claude") { UseNativeToolPolicy = true };
        var backend = new ClaudeCodeBackend(runner, options);
        await using var stored = await ToolPolicyReplaySession.CreateAsync("claude");
        await using var session = new AgentSession(backend, host, stored.Owner.CreateBinding());
        var request = stored.Turn("test", ToolEffect.Edit, PermissionMode.Plan);

        var result = await session.RunTurnAsync(request, deadline.Token);

        Assert.AreEqual(TurnStatus.Completed, result.Status);
        Assert.AreEqual("test", (string?)runner.Process.Catalog![0]!["name"]);
        Assert.AreEqual("allow", runner.Process.PlanPermission);
        Assert.AreEqual(false, runner.Process.McpWasError);
        Assert.AreEqual(1, host.Events.OfType<ApprovalRequested>().Count());
    }

    [TestMethod]
    [DataRow(true, true, null)]
    [DataRow(true, false, "tool_mode_unavailable")]
    [DataRow(false, true, "claude_governed_runtime_unavailable")]
    public async Task ClaudeFullAutoRequiresGovernedRuntimeAndWorktree(bool governed, bool worktree, string? errorCode)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var process = new ReplayRunner();
        process.Process.CheckToolPolicy = true;
        var runner = new GovernedRunner(process);
        var host = new ReplayHost { Approve = true };
        var options = new ClaudeOptions("claude");
        var backend = new ClaudeCodeBackend(governed ? runner : process, options);
        await using var stored = await ToolPolicyReplaySession.CreateAsync("claude", worktree);
        await using var session = new AgentSession(backend, host, stored.Owner.CreateBinding());
        var request = stored.Turn("test", ToolEffect.Process, PermissionMode.FullAuto);

        var result = await session.RunTurnAsync(request, deadline.Token);

        Assert.AreEqual(errorCode, result.ErrorCode);
        Assert.AreEqual(errorCode is null, process.Request is not null);
        if (errorCode is null)
        {
            Assert.AreEqual(TurnStatus.Completed, result.Status);
            Assert.AreEqual(false, process.Process.McpWasError);
            Assert.AreEqual("deny", process.Process.Permission);
            Assert.IsFalse(host.Events.OfType<ApprovalRequested>().Any());
        }
    }

    [TestMethod]
    [DataRow(PermissionMode.Manual, "default", "allow")]
    [DataRow(PermissionMode.AcceptEdits, "acceptEdits", "allow")]
    [DataRow(PermissionMode.Plan, "plan", "deny")]
    public async Task NativeToolsPreserveTheRegistryAndMode(PermissionMode mode, string expectedMode, string permission)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runner = new ReplayRunner();
        runner.Process.CheckToolPolicy = true;
        var host = new ReplayHost { Approve = true };
        var options = new ClaudeOptions("claude") { UseNativeToolPolicy = true };
        var backend = new ClaudeCodeBackend(runner, options);
        await using var stored = await ToolPolicyReplaySession.CreateAsync("claude");
        var binding = stored.Owner.CreateBinding();
        await using var session = new AgentSession(backend, host, binding);
        var request = stored.Turn("test", ToolEffect.Read, mode);

        var result = await session.RunTurnAsync(request, deadline.Token);

        Assert.AreEqual(TurnStatus.Completed, result.Status);
        var arguments = runner.Request!.Arguments;
        var modeIndex = arguments.ToList().IndexOf("--permission-mode");
        Assert.IsTrue(modeIndex >= 0);
        Assert.AreEqual(expectedMode, arguments[modeIndex + 1]);
        Assert.IsFalse(arguments.Contains("--tools="));
        Assert.AreEqual(permission, runner.Process.Permission);
        Assert.IsFalse(runner.Process.McpWasError);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PlanPreservesQuestionsAndMapsOnlySubmittedAnswers(bool legacy)
    {
        const string input = """
            {"questions":[{"id":"a","question":"First?"},{"id":"b","question":"Second?","multiSelect":true},
                {"question":"Third?"},{"id":"d","question":"Skipped?"}]}
            """;
        const string byId = """{"answers":{"a":"One","b":["Two","Other"],"Third?":"Free text"}}""";
        const string byPrompt = """{"answers":{"First?":"One","Second?":["Two","Other"],"Third?":"Free text"}}""";
        var decision = new ApprovalDecision(true, legacy ? byPrompt : byId);
        var call = new ToolCall("q", "AskUserQuestion", input);
        var (response, approval) = await ReplayPlanRequestAsync(call, decision, legacy);

        Assert.AreEqual(call.Name, approval?.Name);
        Assert.AreEqual("allow", (string?)response["behavior"]);
        var updated = response["updatedInput"];
        var original = JObject.Parse(input);
        var expected = JObject.Parse(byPrompt);
        Assert.IsTrue(JToken.DeepEquals(original["questions"], updated?["questions"]));
        Assert.IsTrue(JToken.DeepEquals(expected["answers"], updated?["answers"]));
    }

    [TestMethod]
    [DataRow("ExitPlanMode", true)]
    [DataRow("AskUserQuestion", true)]
    [DataRow("Bash", false)]
    [DataRow("mcp__parley__unknown", false)]
    public async Task PlanForwardsOnlyInteractiveApprovalsAndHonorsDenial(string tool, bool forwarded)
    {
        var call = new ToolCall("control", tool, "{}");
        var decision = new ApprovalDecision(false);
        var (response, approval) = await ReplayPlanRequestAsync(call, decision, false);

        Assert.AreEqual("deny", (string?)response["behavior"]);
        Assert.AreEqual(forwarded ? tool : null, approval?.Name);
        Assert.AreEqual(tool == "ExitPlanMode", approval?.IsPlanReview == true);
    }

    [TestMethod]
    public async Task PlanApprovalCarriesTheSelectedEditMode()
    {
        var call = new ToolCall("review", "ExitPlanMode", """{"plan":"Fix"}""");
        var decision = new ApprovalDecision(true) { ApprovedMode = PermissionMode.AcceptEdits };
        var (response, _) = await ReplayPlanRequestAsync(call, decision, false);
        Assert.AreEqual("allow", (string?)response["behavior"]);
        Assert.AreEqual("acceptEdits", (string?)response["updatedPermissions"]?[0]?["mode"]);
    }

    [TestMethod]
    [DataRow(PermissionMode.Manual, true, false, false, true)]
    [DataRow(PermissionMode.AcceptEdits, true, false, false, true)]
    [DataRow(PermissionMode.Manual, false, false, false, false)]
    [DataRow(PermissionMode.AcceptEdits, true, true, false, false)]
    [DataRow(PermissionMode.BypassPermissions, true, false, false, false)]
    [DataRow(PermissionMode.AcceptEdits, true, false, true, false)]
    public async Task NativePlanModeAppliedOnlyAfterSuccessfulAllowWire(PermissionMode selected, bool allowed,
        bool invalidInput, bool failWire, bool expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runner = new ReplayRunner();
        runner.Process.Control = new ToolCall("review", "ExitPlanMode", """{"plan":"Fix"}""");
        runner.Process.FailPlanResponseWrite = failWire;
        var decision = new ApprovalDecision(allowed, invalidInput ? "{invalid" : null) { ApprovedMode = selected };
        var host = new ReplayHost { Decision = decision };
        var options = new ClaudeOptions("claude") { UseNativeToolPolicy = true };
        var backend = new ClaudeCodeBackend(runner, options);
        await using var stored = await ToolPolicyReplaySession.CreateAsync("claude");
        await using var session = new AgentSession(backend, host, stored.Owner.CreateBinding());
        var request = stored.Turn("test", ToolEffect.Read, PermissionMode.Plan);

        await session.RunTurnAsync(request, deadline.Token);

        var applied = host.Events.OfType<BackendEventReceived>().Select(message => message.Event).OfType<PermissionModeApplied>().ToArray();
        Assert.AreEqual(expected ? 1 : 0, applied.Length);
        if (expected)
        {
            Assert.AreEqual(selected, applied[0].Mode);
            Assert.AreEqual("allow", (string?)runner.Process.ControlResponse?["behavior"]);
            Assert.AreEqual(selected == PermissionMode.Manual ? "default" : "acceptEdits",
                (string?)runner.Process.ControlResponse?["updatedPermissions"]?[0]?["mode"]);
        }

        Assert.AreEqual(failWire, runner.Process.PlanResponseWriteFailed);
    }

    [TestMethod]
    public async Task ReviewModeRequiresApprovalAndBypassEndsThePlanningProcess()
    {
        var call = new ToolCall("review", "ExitPlanMode", """{"plan":"Fix"}""");
        var manual = new ApprovalDecision(true) { ApprovedMode = PermissionMode.Manual };
        var (review, _) = await ReplayPlanRequestAsync(call, manual, false);
        Assert.AreEqual("default", (string?)review["updatedPermissions"]?[0]?["mode"]);
        var bypass = new ApprovalDecision(true) { ApprovedMode = PermissionMode.BypassPermissions };
        var (restart, _) = await ReplayPlanRequestAsync(call, bypass, false);
        Assert.AreEqual("deny", (string?)restart["behavior"]);
        Assert.AreEqual(true, (bool?)restart["interrupt"]);
        Assert.IsNull(restart["updatedPermissions"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BypassRestartDependsOnThePlanningResult(bool fails)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runner = new ReplayRunner();
        runner.Process.Control = new ToolCall("review", "ExitPlanMode", "{}");
        if (fails)
        {
            runner.Process.ControlResult = """{"type":"result","subtype":"error_during_execution","is_error":true}""";
        }
        var decision = new ApprovalDecision(true) { ApprovedMode = PermissionMode.BypassPermissions };
        var host = new ReplayHost { Decision = decision };
        var options = new ClaudeOptions("claude") { UseNativeToolPolicy = true };
        var backend = new ClaudeCodeBackend(runner, options);
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var request = new TurnRequest("Plan", context, PermissionMode.Plan);

        var result = await session.RunTurnAsync(request, timeout.Token);

        Assert.AreEqual(fails ? TurnStatus.Failed : TurnStatus.Completed, result.Status);
        Assert.AreEqual(fails ? "claude_turn_failed" : null, result.ErrorCode);
        Assert.AreEqual(fails ? 0 : 1, host.Events.Count(message => message is BackendEventReceived
        {
            Event: BackendNotice { Code: ClaudeCodeBackend.PlanRestartNotice }
        }));
        Assert.IsTrue(runner.Process.Disposed);
    }

    private static async Task<(JObject Response, ToolCall? Approval)> ReplayPlanRequestAsync(
        ToolCall call, ApprovalDecision decision, bool legacy)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var runner = new ReplayRunner();
        runner.Process.Control = call;
        var host = new ReplayHost { Decision = decision };
        var options = new ClaudeOptions("claude") { UseNativeToolPolicy = !legacy };
        var backend = new ClaudeCodeBackend(runner, options);
        await using var stored = await ToolPolicyReplaySession.CreateAsync("claude");
        var binding = stored.Owner.CreateBinding();
        await using var session = new AgentSession(backend, host, binding);
        var registry = new ToolRegistry();
        var executor = Substitute.For<IBoundedToolExecutor>();
        var policy = new SessionToolPolicy(stored.Owner, registry, executor) { UseLegacyPermissionModes = legacy };
        var context = stored.Owner.Metadata.CreateContext();
        var request = new TurnRequest("Plan", context, PermissionMode.Plan) { ToolPolicy = policy };

        var result = await session.RunTurnAsync(request, deadline.Token);

        Assert.AreEqual(TurnStatus.Completed, result.Status, result.ErrorCode);
        Assert.IsNotNull(runner.Process.ControlResponse);
        var approval = host.Events.OfType<ApprovalRequested>().SingleOrDefault();
        return (runner.Process.ControlResponse, approval?.Call);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LiveInputIsAcknowledgedOnceEvenWhenTheFirstResultArrivesEarly(bool earlyResult)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var token = deadline.Token;
        RecoveryProcess? process = null;
        process = new RecoveryProcess(null, output =>
        {
            var prompts = process!.UserMessages;
            if (prompts.Count == 2 && earlyResult)
            {
                output.Send("""{"type":"result","subtype":"success","session_id":"replay"}""");
                output.Send("""{"type":"system","subtype":"session_state_changed","state":"idle"}""");
            }
            var id = (string)prompts[^1]["uuid"]!;
            var echo = new JObject { ["type"] = "user", ["isReplay"] = true, ["uuid"] = id };
            var json = echo.ToString(Newtonsoft.Json.Formatting.None);
            output.Send(json);
            if (prompts.Count == 2)
            {
                output.Send(json);
                output.Send("""{"type":"result","subtype":"success","session_id":"replay"}""");
            }
        });
        var runner = Substitute.For<IProcessRunner>();
        runner.StartAsync(Arg.Any<ProcessRequest>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IRunningProcess>(process));
        var options = new ClaudeOptions("claude");
        var backend = new ClaudeCodeBackend(runner, options);
        var host = new ReplayHost();
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var input = new TurnInput();
        var request = new TurnRequest("Start", context) { Input = input };
        var running = session.RunTurnAsync(request, token);
        while (!input.Accepted || !input.Available)
        {
            await Task.Delay(10, token);
        }
        var result = await input.SendAsync("Follow up", []).WaitAsync(token);
        var finished = await running.WaitAsync(token);
        Assert.AreEqual(InputDelivery.Delivered, result);
        Assert.AreEqual(TurnStatus.Completed, finished.Status);
        Assert.AreEqual("next", (string?)process.UserMessages[1]["priority"]);
        Assert.AreNotEqual((string?)process.UserMessages[0]["uuid"], (string?)process.UserMessages[1]["uuid"]);
        Assert.AreEqual(1, host.Events.Count(item => item is BackendEventReceived { Event: BackendNotice { Code: TurnInput.Notice } }));
        Assert.IsFalse(input.Available);
    }

    [TestMethod]
    public async Task EarlyClaudeResultDoesNotSuppressTheNextResultText()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var token = timeout.Token;
        RecoveryProcess? process = null;
        process = new RecoveryProcess(null, output =>
        {
            var prompts = process!.UserMessages;
            if (prompts.Count == 2)
            {
                output.Send("""{"type":"result","subtype":"success","result":"First response"}""");
            }

            var echo = new JObject { ["type"] = "user", ["isReplay"] = true, ["uuid"] = prompts[^1]["uuid"] };
            output.Send(echo.ToString(Newtonsoft.Json.Formatting.None));
            if (prompts.Count == 1)
            {
                output.Send("""{"type":"assistant","message":{"id":"first","content":[{"type":"text","text":"First response"}]}}""");
            }
            else
            {
                output.Send("""{"type":"result","subtype":"success","result":"Second response"}""");
            }
        });
        var runner = Substitute.For<IProcessRunner>();
        runner.StartAsync(Arg.Any<ProcessRequest>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IRunningProcess>(process));
        var options = new ClaudeOptions("claude");
        var backend = new ClaudeCodeBackend(runner, options);
        var host = new ReplayHost();
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), "/project");
        var input = new TurnInput();
        var request = new TurnRequest("Start", context) { Input = input };
        var running = session.RunTurnAsync(request, token);
        while (!input.Accepted || !input.Available)
        {
            await Task.Delay(10, token);
        }

        var delivery = await input.SendAsync("Follow up", []).WaitAsync(token);
        var result = await running.WaitAsync(token);

        Assert.AreEqual(InputDelivery.Delivered, delivery);
        Assert.AreEqual(TurnStatus.Completed, result.Status);
        var text = host.Events.OfType<BackendEventReceived>().Select(message => message.Event).OfType<TextDelta>()
            .Select(delta => delta.Text).ToArray();
        string[] expected = ["First response", "Second response"];
        CollectionAssert.AreEqual(expected, text);
    }

    private sealed class GovernedRunner(ReplayRunner process) : IGovernedClaudeRunner
    {
        public ValueTask<IRunningProcess> StartAsync(ProcessRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("FullAuto must use the governed runtime.");

        public ValueTask<IRunningProcess> StartGovernedAsync(ProcessRequest request, CancellationToken cancellationToken) =>
            process.StartAsync(request, cancellationToken);
    }

    private sealed class ReplayToolBridge : IClaudeToolBridge
    {
        public IReadOnlyList<ClaudeHostTool> Tools { get; } =
            [new ClaudeHostTool("test", "Run a replay tool.", """{"type":"object"}""")];

        public int Invocations { get; private set; }

        public ValueTask<string> InvokeAsync(ToolCall call, CancellationToken cancellationToken)
        {
            Invocations++;
            return ValueTask.FromResult("Tool result.");
        }
    }

    private sealed class TypedReplayToolBridge(string name, bool isError) : IClaudeToolResultBridge
    {
        public IReadOnlyList<ClaudeHostTool> Tools { get; } =
            [new ClaudeHostTool(name, "Run a replay tool.", """{"type":"object"}""")];

        public int Invocations { get; private set; }

        public int StringInvocations { get; private set; }

        public ToolCall? Call { get; private set; }

        public ValueTask<string> InvokeAsync(ToolCall call, CancellationToken cancellationToken)
        {
            StringInvocations++;
            throw new InvalidOperationException("The typed invocation must be preferred.");
        }

        public ValueTask<ClaudeHostToolResult> InvokeWithResultAsync(ToolCall call, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Invocations++;
            Call = call;
            return ValueTask.FromResult(new ClaudeHostToolResult("Typed result.", isError));
        }
    }

    private sealed class ReplaySecretStore : ISecretStore
    {
        public string? Key { get; private set; }

        public ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken)
        {
            Key = key;
            return ValueTask.FromResult<string?>("replay-value");
        }

        public ValueTask SetAsync(string key, string value, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask DeleteAsync(string key, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class ReplayHost : ISessionHost
    {
        public ApprovalDecision? Decision { get; init; }

        public bool WaitForDecision { get; init; }

        public bool Approve { get; init; }

        public List<SessionEvent> Events { get; } = [];

        public TaskCompletionSource Approval { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask PublishAsync(SessionEvent message)
        {
            Events.Add(message);
            return ValueTask.CompletedTask;
        }

        public async ValueTask<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken)
        {
            Approval.TrySetResult();
            if (WaitForDecision)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return Decision ?? new ApprovalDecision(Approve);
        }
    }

    private sealed class AttachmentReplayRunner(bool refuse) : IClaudeAttachmentDirectoryRunner
    {
        public ReplayRunner Replay { get; } = new();

        public int OrdinaryStarts { get; private set; }

        public ClaudeAttachmentProcessRequest? Admitted { get; private set; }

        public ValueTask<IRunningProcess> StartAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            OrdinaryStarts++;
            return Replay.StartAsync(request, cancellationToken);
        }

        public ValueTask<IRunningProcess> StartWithAttachmentDirectoryAsync(
            ClaudeAttachmentProcessRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Admitted = request;
            if (refuse)
            {
                throw new AgentBackendException("fixture_admission_denied", "Synthetic owner denied the directory.");
            }

            return Replay.StartAsync(request.Process, cancellationToken);
        }
    }

    private sealed class ReplayRunner : IProcessRunner
    {
        public int Starts { get; private set; }

        public ProcessRequest? Request { get; private set; }

        public ReplayProcess Process { get; } = new();

        public ValueTask<IRunningProcess> StartAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            Request = request;
            Starts++;
            return ValueTask.FromResult<IRunningProcess>(Process);
        }
    }

    private sealed class ReplayProcess : IRunningProcess
    {
        private readonly ReplayOutput _output = new();
        private readonly string[] _fixture;

        public bool Interrupted { get; private set; }

        public bool Disposed { get; private set; }

        public bool FailDispose { get; set; }

        public ToolCall? Control { get; set; }

        public JObject? ControlResponse { get; private set; }

        public string ControlResult { get; set; } = """{"type":"result","subtype":"success","session_id":"replay"}""";

        public bool CheckToolPolicy { get; set; }

        public bool InspectCatalog { get; set; }

        public bool ApprovePlanThenTool { get; set; }

        public bool FailPlanResponseWrite { get; set; }

        public bool PlanResponseWriteFailed { get; private set; }

        public string? PlanPermission { get; private set; }

        public JArray? Catalog { get; private set; }

        public bool? McpWasError { get; private set; }

        public string? McpText { get; private set; }

        public string? Permission { get; private set; }

        public JObject? PlanUsage { get; init; }

        public JObject? ContextUsage { get; set; }

        public JObject? UsageRequest { get; private set; }

        public int Prompts { get; private set; }

        public Stream StandardInput { get; }

        public Stream StandardOutput => _output;

        public Stream StandardError => Stream.Null;

        public ReplayProcess()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Replay", "claude", "v1", "turn.jsonl");
            _fixture = File.ReadAllLines(path);
            StandardInput = new ReplayInput(OnCommand);
        }

        public ValueTask<int> WaitForExitAsync(CancellationToken cancellationToken) => ValueTask.FromResult(0);

        public ValueTask TerminateAsync(CancellationToken cancellationToken)
        {
            _output.Complete();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            if (FailDispose)
            {
                _output.Complete();
                throw new IOException("Synthetic drain uncertainty.");
            }

            return TerminateAsync(CancellationToken.None);
        }

        public void CancelApproval()
        {
            _output.Send("""{"type":"control_cancel_request","request_id":"permission_1"}""");
            SendFixture(6, _fixture.Length);
        }

        private void OnCommand(JObject command)
        {
            var subtype = (string?)command["request"]?["subtype"];
            if (subtype is "initialize" or "set_permission_mode")
            {
                Reply(command, null);
            }
            else if (subtype == "get_usage")
            {
                UsageRequest = (JObject?)command["request"];
                Reply(command, PlanUsage);
            }
            else if (subtype == "get_context_usage" && ContextUsage is { } usage)
            {
                Reply(command, usage);
            }
            else if (subtype == "interrupt")
            {
                Interrupted = true;
            }
            else if ((string?)command["type"] == "user" && Control is { } call)
            {
                var request = new JObject
                {
                    ["subtype"] = "can_use_tool",
                    ["tool_name"] = call.Name,
                    ["tool_use_id"] = call.Id,
                    ["input"] = JObject.Parse(call.ArgumentsJson)
                };
                var message = new JObject { ["type"] = "control_request", ["request_id"] = "control", ["request"] = request };
                var json = message.ToString(Newtonsoft.Json.Formatting.None);
                _output.Send(json);
            }
            else if ((string?)command["response"]?["request_id"] == "control")
            {
                var response = (JObject?)command["response"]?["response"];
                if (FailPlanResponseWrite && !PlanResponseWriteFailed && (string?)response?["behavior"] == "allow")
                {
                    PlanResponseWriteFailed = true;
                    throw new IOException("Synthetic permission response write failure.");
                }

                ControlResponse = response;
                _output.Send(ControlResult);
            }
            else if ((string?)command["type"] == "user")
            {
                Prompts++;
                if (CheckToolPolicy)
                {
                    if (InspectCatalog)
                    {
                        _output.Send("""
                            {"type":"control_request","request_id":"catalog","request":{"subtype":"mcp_message","server_name":"parley","message":{"jsonrpc":"2.0","id":2,"method":"tools/list"}}}
                            """);
                    }
                    else
                    {
                        SendToolCall();
                    }
                }
                else
                {
                    SendFixture(0, 5);
                }
            }
            else if ((string?)command["response"]?["request_id"] == "catalog")
            {
                Catalog = (JArray?)command["response"]?["response"]?["mcp_response"]?["result"]?["tools"];
                if (ApprovePlanThenTool)
                {
                    _output.Send("""
                        {"type":"control_request","request_id":"plan-review","request":{"subtype":"can_use_tool","tool_name":"ExitPlanMode","tool_use_id":"plan","input":{"plan":"Inspect then edit."}}}
                        """);
                }
                else
                {
                    SendToolCall();
                }
            }
            else if ((string?)command["response"]?["request_id"] == "plan-review")
            {
                PlanPermission = (string?)command["response"]?["response"]?["behavior"];
                SendToolCall();
            }
            else if ((string?)command["response"]?["request_id"] == "mcp")
            {
                var result = command["response"]?["response"]?["mcp_response"]?["result"];
                McpWasError = (bool?)result?["isError"];
                McpText = (string?)result?["content"]?[0]?["text"];
                if (ApprovePlanThenTool)
                {
                    _output.Send("""{"type":"result","subtype":"success","session_id":"replay"}""");
                }
                else
                {
                    _output.Send("""
                        {"type":"control_request","request_id":"policy","request":{"subtype":"can_use_tool","tool_name":"Bash","input":{}}}
                        """);
                }
            }
            else if ((string?)command["response"]?["request_id"] == "policy")
            {
                Permission = (string?)command["response"]?["response"]?["behavior"];
                _output.Send("""{"type":"result","subtype":"success","session_id":"replay"}""");
            }
            else if ((string?)command["response"]?["response"]?["behavior"] == "deny")
            {
                SendFixture(5, _fixture.Length);
            }
        }

        private void SendToolCall()
        {
            _output.Send("""
                {"type":"control_request","request_id":"mcp","request":{"subtype":"mcp_message","server_name":"parley","message":{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"test","arguments":{}}}}}
                """);
        }

        private void Reply(JObject command, JObject? payload)
        {
            var body = new JObject { ["subtype"] = "success", ["request_id"] = command["request_id"] };
            if (payload is not null)
            {
                body["response"] = payload;
            }

            var reply = new JObject { ["type"] = "control_response", ["response"] = body };
            var json = reply.ToString(Newtonsoft.Json.Formatting.None);
            _output.Send(json);
        }

        private void SendFixture(int from, int to)
        {
            for (var i = from; i < to; i++)
            {
                _output.Send(_fixture[i]);
            }
        }
    }

    private sealed class RecoveryProcess : IRunningProcess
    {
        private readonly ReplayOutput _output = new();

        public Stream StandardInput { get; }
        public Stream StandardOutput => _output;
        public Stream StandardError { get; }
        public List<JObject> UserMessages { get; } = [];

        public RecoveryProcess(string? stderr, Action<ReplayOutput> onUser, JObject? initialize = null)
        {
            StandardError = new MemoryStream(Encoding.UTF8.GetBytes(stderr ?? string.Empty));
            StandardInput = new ReplayInput(command =>
            {
                if ((string?)command["request"]?["subtype"] == "initialize")
                {
                    if (stderr is not null)
                    {
                        _output.Complete();
                        return;
                    }

                    var response = new JObject
                    {
                        ["subtype"] = "success",
                        ["request_id"] = command["request_id"],
                        ["response"] = initialize
                    };
                    var message = new JObject { ["type"] = "control_response", ["response"] = response };
                    _output.Send(message.ToString(Newtonsoft.Json.Formatting.None));
                }
                else if ((string?)command["type"] == "user")
                {
                    UserMessages.Add(command);
                    onUser(_output);
                }
            });
        }

        public ValueTask<int> WaitForExitAsync(CancellationToken cancellationToken) => ValueTask.FromResult(0);

        public ValueTask TerminateAsync(CancellationToken cancellationToken)
        {
            _output.Complete();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => TerminateAsync(CancellationToken.None);
    }

    private sealed class ReplayInput(Action<JObject> receive) : MemoryStream
    {
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var bytes = buffer.AsMemory(offset, count);
            return WriteAsync(bytes, cancellationToken).AsTask();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var json = Encoding.UTF8.GetString(buffer.Span);
            var message = JObject.Parse(json);
            receive(message);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ReplayOutput : MemoryStream
    {
        private readonly Channel<byte[]> _lines = Channel.CreateUnbounded<byte[]>();

        public void Send(string line)
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            _lines.Writer.TryWrite(bytes);
        }

        public void Complete() => _lines.Writer.TryComplete();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var bytes = buffer.AsMemory(offset, count);
            return ReadAsync(bytes, cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!await _lines.Reader.WaitToReadAsync(cancellationToken) || !_lines.Reader.TryRead(out var line))
            {
                return 0;
            }

            line.CopyTo(buffer);
            return line.Length;
        }
    }
}
