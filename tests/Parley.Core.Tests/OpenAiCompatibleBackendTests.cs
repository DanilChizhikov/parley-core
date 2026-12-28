using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.ConsoleHost;
using Parley.Core.OpenAi;

namespace Parley.Core.Tests;

[TestClass]
public sealed class OpenAiCompatibleBackendTests
{
    private const string Done = "data: [DONE]\n";
    private const string Reply = "{\"choices\":[{\"delta\":{\"content\":\"done\"}}]}";

    [TestMethod]
    public async Task NativeReplayStreamsAndUsesApprovedArguments()
    {
        var replay = await ReadReplayAsync("native.sse");
        using var handler = new ReplayHandler(replay, Reply);
        using var client = new HttpClient(handler);
        var tools = new Echo();
        var options = Options() with { SecretReference = "test/key" };
        var secrets = new Secrets();
        await using var backend = new OpenAiCompatibleBackend(options, client, secrets, tools);
        var sink = new Sink { Decision = new ApprovalDecision(true, "{\"text\":\"after\"}") };

        await RunAsync(backend, sink);

        CollectionAssert.AreEqual(new[] { "Привет 🌍", "done" }, sink.Events.OfType<TextDelta>().Select(item => item.Text).ToArray());
        Assert.AreEqual("план", sink.Events.OfType<ReasoningDelta>().Single().Text);
        Assert.AreEqual(24L, sink.Events.OfType<UsageReported>().First().InputTokens);
        Assert.AreEqual("{\"text\":\"before\"}", sink.Approvals.Single().ArgumentsJson);
        Assert.AreEqual("{\"text\":\"after\"}", tools.Calls.Single().ArgumentsJson);
        Assert.AreEqual("{\"text\":\"after\"}", sink.Events.OfType<ToolCompleted>().Single().Result);
        Assert.AreEqual("{\"text\":\"before\"}", string.Concat(sink.Events.OfType<ToolInputDelta>().Select(item => item.PartialJson)));
        Assert.AreEqual("https://example.invalid/v1/chat/completions", handler.Endpoint);
        Assert.AreEqual("Bearer test-token", handler.Authorization);
        Assert.IsNull(client.DefaultRequestHeaders.Authorization);
        Assert.AreEqual("test/key", secrets.Lookup);
        StringAssert.Contains(handler.Bodies[1], "\"tool_call_id\":\"call_echo\"");
        StringAssert.Contains(handler.Bodies[1], "after");
    }

    [TestMethod]
    public async Task EstimatesContextWhenProviderOmitsUsage()
    {
        using var handler = new ReplayHandler(Reply);
        using var client = new HttpClient(handler);
        var options = Options() with { ContextWindow = 4096 };
        await using var backend = new OpenAiCompatibleBackend(options, client);
        var sink = new Sink();

        await RunAsync(backend, sink);

        var context = sink.Events.OfType<ContextUsageReported>().Single();
        Assert.AreEqual(4096L, context.WindowTokens);
        Assert.IsTrue(context.UsedTokens > 0);
        Assert.IsFalse(sink.Events.OfType<UsageReported>().Any());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GovernedNativeAndTextCallsUseTheSameRegistry(bool textTools)
    {
        var fixture = textTools ? "fallback.ndjson" : "native.sse";
        var replay = await ReadReplayAsync(fixture);
        using var handler = new ReplayHandler(replay, Reply);
        using var client = new HttpClient(handler);
        var legacy = new Echo();
        var options = Options() with { TextToolCalls = textTools };
        await using var backend = new OpenAiCompatibleBackend(options, client, null, legacy);
        await using var stored = await ToolPolicyReplaySession.CreateAsync("openai");
        var request = stored.Turn("echo", ToolEffect.Read, PermissionMode.Plan);
        var sink = new Sink();

        await backend.RunTurnAsync(request, sink, CancellationToken.None);

        Assert.AreEqual(0, legacy.Calls.Count);
        Assert.AreEqual(0, sink.Approvals.Count);
        Assert.AreEqual("governed-result", sink.Events.OfType<ToolCompleted>().Single().Result);
        Assert.AreEqual("echo", sink.Events.OfType<ToolStarted>().Single().Call.Name);
        StringAssert.Contains(handler.Bodies[1], "governed-result");
    }

    [TestMethod]
    [DataRow(false, true, true)]
    [DataRow(false, true, false)]
    [DataRow(false, false, true)]
    [DataRow(true, true, true)]
    [DataRow(true, true, false)]
    [DataRow(true, false, true)]
    public async Task PlanDiagnosticCatalogAndExecutionRespectGrantAndApproval(bool textTools, bool granted, bool approved)
    {
        var fixture = textTools ? "fallback.ndjson" : "native.sse";
        var replay = await ReadReplayAsync(fixture);
        using var handler = new ReplayHandler(replay, Reply);
        using var client = new HttpClient(handler);
        var options = Options() with { TextToolCalls = textTools };
        await using var backend = new OpenAiCompatibleBackend(options, client);
        await using var stored = await ToolPolicyReplaySession.CreateAsync("openai");
        var request = stored.Turn("echo", ToolEffect.Diagnostic, PermissionMode.Plan, _ => granted);
        var sink = new Sink { Decision = new ApprovalDecision(approved) };

        await backend.RunTurnAsync(request, sink, CancellationToken.None);

        Assert.AreEqual(granted, handler.Bodies[0].Contains("Replay a bounded tool.", StringComparison.Ordinal));
        Assert.AreEqual(granted ? 1 : 0, sink.Approvals.Count);
        Assert.AreEqual(!(granted && approved), sink.Events.OfType<ToolCompleted>().Single().IsError);
    }

    [TestMethod]
    public async Task TextReplaySeparatesReasoningAndReturnsDeniedToolResult()
    {
        var replay = await ReadReplayAsync("fallback.ndjson");
        using var handler = new ReplayHandler(replay.TrimEnd(), Reply);
        using var client = new HttpClient(handler);
        var tools = new Echo();
        var options = Options() with { TextToolCalls = true };
        await using var backend = new OpenAiCompatibleBackend(options, client, null, tools);
        var sink = new Sink { Decision = new ApprovalDecision(false) };

        await RunAsync(backend, sink);

        Assert.AreEqual("check", string.Concat(sink.Events.OfType<ReasoningDelta>().Select(item => item.Text)));
        Assert.AreEqual("Workingdone", string.Concat(sink.Events.OfType<TextDelta>().Select(item => item.Text)));
        Assert.AreEqual("echo", sink.Approvals.Single().Name);
        Assert.AreEqual(0, tools.Calls.Count);
        Assert.IsTrue(sink.Events.OfType<ToolCompleted>().Single().IsError);
        StringAssert.Contains(handler.Bodies[1], "<tool_response");
        Assert.IsNull(handler.Authorization);
    }

    [TestMethod]
    [DataRow(true, "text/event-stream")]
    [DataRow(false, "text/event-stream")]
    [DataRow(true, null)]
    [DataRow(false, null)]
    public async Task TruncatedSseFailsBeforeApprovalOrExecution(bool toolCall, string? mediaType)
    {
        var chunk = toolCall ? ToolChunk("echo", "{}") : Reply;
        var replay = $"data: {chunk}\n\n";
        using var handler = new ReplayHandler(replay, Reply) { MediaType = mediaType };
        using var client = new HttpClient(handler);
        var tools = new Echo();
        var options = Options();
        var backend = new OpenAiCompatibleBackend(options, client, null, tools);
        var host = new ApprovingHost();
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), ".");
        var request = new TurnRequest("hello", context);

        var result = await session.RunTurnAsync(request, default);

        Assert.AreEqual(TurnStatus.Failed, result.Status);
        Assert.AreEqual("openai_incomplete_stream", result.ErrorCode);
        Assert.AreEqual(0, host.ApprovalCount);
        Assert.AreEqual(0, tools.Calls.Count);
        Assert.AreEqual(1, handler.Bodies.Count);
    }

    [TestMethod]
    [DataRow("length")]
    [DataRow("content_filter")]
    public async Task IncompleteChoiceDoesNotExecuteToolsEvenWithDoneMarker(string reason)
    {
        var invocation = ToolChunk("echo", "{}");
        var terminal = $"{{\"choices\":[{{\"index\":0,\"finish_reason\":\"{reason}\"}}]}}";
        var replay = $"data: {invocation}\n\ndata: {terminal}\n\n{Done}";
        using var handler = new ReplayHandler(replay, Reply) { MediaType = "text/event-stream" };
        using var client = new HttpClient(handler);
        var tools = new Echo();
        var options = Options();
        var backend = new OpenAiCompatibleBackend(options, client, null, tools);
        var host = new ApprovingHost();
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), ".");
        var request = new TurnRequest("hello", context);

        var result = await session.RunTurnAsync(request, default);

        Assert.AreEqual(TurnStatus.Failed, result.Status);
        Assert.AreEqual("openai_incomplete_stream", result.ErrorCode);
        Assert.AreEqual(0, host.ApprovalCount);
        Assert.AreEqual(0, tools.Calls.Count);
        Assert.AreEqual(1, handler.Bodies.Count);
    }

    [TestMethod]
    [DataRow("data: [DONE]\n\n")]
    [DataRow("data: {\"choices\":[{\"index\":0,\"finish_reason\":\"stop\"}]}\n\ndata: {\"choices\":[],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":2}}\n\n")]
    public async Task SseAcceptsAnExplicitTerminalMarker(string terminal)
    {
        var replay = $"data: {Reply}\n\n{terminal}";
        using var handler = new ReplayHandler(replay) { MediaType = "text/event-stream" };
        using var client = new HttpClient(handler);
        var options = Options();
        await using var backend = new OpenAiCompatibleBackend(options, client);
        var sink = new Sink();

        await RunAsync(backend, sink);

        Assert.AreEqual("done", sink.Events.OfType<TextDelta>().Single().Text);
    }

    [TestMethod]
    public async Task OtherChoiceFinishDoesNotCompleteThePrimaryChoice()
    {
        const string otherChoice = "{\"choices\":[{\"index\":1,\"finish_reason\":\"stop\"}]}";
        var replay = $"data: {Reply}\n\ndata: {otherChoice}\n\n";
        using var handler = new ReplayHandler(replay) { MediaType = "text/event-stream" };
        using var client = new HttpClient(handler);
        var options = Options();
        await using var backend = new OpenAiCompatibleBackend(options, client);
        var sink = new Sink();

        var error = await Assert.ThrowsExactlyAsync<AgentBackendException>(() => RunAsync(backend, sink));

        Assert.AreEqual("openai_incomplete_stream", error.Code);
    }

    [TestMethod]
    public async Task DeclaredNdjsonAcceptsEofAfterACompleteRecord()
    {
        using var handler = new ReplayHandler(Reply) { MediaType = "application/x-ndjson" };
        using var client = new HttpClient(handler);
        var options = Options();
        await using var backend = new OpenAiCompatibleBackend(options, client);
        var sink = new Sink();

        await RunAsync(backend, sink);

        Assert.AreEqual("done", sink.Events.OfType<TextDelta>().Single().Text);
    }

    [TestMethod]
    [DataRow("text/event-stream", Reply)]
    [DataRow("application/x-ndjson", "data: [DONE]\n\n")]
    [DataRow(null, "garbage\n")]
    public async Task UnexpectedStreamFramingFails(string? mediaType, string invalid)
    {
        var replay = mediaType == "application/x-ndjson" ? Reply + "\n" + invalid : invalid;
        using var handler = new ReplayHandler(replay) { MediaType = mediaType };
        using var client = new HttpClient(handler);
        var options = Options();
        await using var backend = new OpenAiCompatibleBackend(options, client);
        var sink = new Sink();

        var error = await Assert.ThrowsExactlyAsync<AgentBackendException>(() => RunAsync(backend, sink));

        Assert.AreEqual("openai_invalid_stream", error.Code);
    }

    [TestMethod]
    [DataRow("missing", "{}", PermissionMode.Manual)]
    [DataRow("echo", "[]", PermissionMode.Manual)]
    [DataRow("echo", "{}", PermissionMode.Plan)]
    public Task ToolErrorsReturnToTheModelWithoutExecution(string name, string arguments, PermissionMode mode)
    {
        var call = (Name: name, Arguments: arguments);
        var approval = (Mode: mode, UpdatedArguments: (string?)null, ExpectedRequests: 0);
        return AssertToolErrorAsync(call, approval);
    }

    [TestMethod]
    public Task InvalidApprovalArgumentsDoNotReachExecutor()
    {
        var call = (Name: "echo", Arguments: "{}");
        var approval = (Mode: PermissionMode.AcceptEdits, UpdatedArguments: (string?)"[]", ExpectedRequests: 1);
        return AssertToolErrorAsync(call, approval);
    }

    [TestMethod]
    public async Task RoundLimitRetainsCoherentHistory()
    {
        var call = ToolChunk("echo", "{}");
        using var handler = new ReplayHandler(call, Reply);
        using var client = new HttpClient(handler);
        var options = Options() with { MaxRounds = 1 };
        var tools = new Echo();
        await using var backend = new OpenAiCompatibleBackend(options, client, null, tools);
        var sink = new Sink();
        var session = new SessionContext(Guid.NewGuid(), ".");
        var first = new TurnRequest("first", session);
        var second = new TurnRequest("second", session);

        var error = await Assert.ThrowsExactlyAsync<AgentBackendException>(() => backend.RunTurnAsync(first, sink, default));
        Assert.AreEqual("openai_round_limit", error.Code);
        await backend.RunTurnAsync(second, sink, default);

        StringAssert.Contains(handler.Bodies[1], "first");
        StringAssert.Contains(handler.Bodies[1], "\"tool_call_id\":\"call_test\"");
        StringAssert.Contains(handler.Bodies[1], "second");
    }

    [TestMethod]
    public async Task CompactReplacesPriorHistory()
    {
        using var handler = new ReplayHandler(Reply, Reply, Reply);
        using var client = new HttpClient(handler);
        var options = Options();
        await using var backend = new OpenAiCompatibleBackend(options, client);
        var sink = new Sink();
        var session = new SessionContext(Guid.NewGuid(), ".");
        var first = new TurnRequest("old prompt", session);
        var compact = new TurnRequest("/compact", session);
        var next = new TurnRequest("new prompt", session);

        await backend.RunTurnAsync(first, sink, default);
        await backend.RunTurnAsync(compact, sink, default);
        await backend.RunTurnAsync(next, sink, default);

        StringAssert.Contains(handler.Bodies[1], "old prompt");
        StringAssert.Contains(handler.Bodies[2], "Summary of our earlier conversation");
        Assert.IsFalse(handler.Bodies[2].Contains("old prompt", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ContextBudgetElidesOldOutputAndKeepsRecentHistory()
    {
        var call = ToolChunk("echo", "{}");
        using var handler = new ReplayHandler(call, Reply, Reply, Reply, Reply);
        using var client = new HttpClient(handler);
        var tools = new Echo { Result = new string('X', 5000) };
        var options = Options() with { ContextWindow = 2048 };
        await using var backend = new OpenAiCompatibleBackend(options, client, null, tools);
        var sink = new Sink();
        var session = new SessionContext(Guid.NewGuid(), ".");

        for (var i = 0; i < 4; i++)
        {
            var request = new TurnRequest($"prompt {i}", session);
            await backend.RunTurnAsync(request, sink, default);
        }

        StringAssert.Contains(handler.Bodies[1], tools.Result);
        StringAssert.Contains(handler.Bodies[4], "older tool output removed");
        StringAssert.Contains(handler.Bodies[4], "\"tool_call_id\":\"call_test\"");
        StringAssert.Contains(handler.Bodies[4], "prompt 0");
        StringAssert.Contains(handler.Bodies[4], "prompt 3");
        Assert.IsFalse(handler.Bodies[4].Contains(tools.Result, StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, "openai_authentication")]
    [DataRow(HttpStatusCode.TooManyRequests, "openai_rate_limited")]
    [DataRow(HttpStatusCode.BadGateway, "openai_http_error")]
    public async Task HttpErrorsDoNotExposeResponseBody(HttpStatusCode status, string code)
    {
        using var handler = new ReplayHandler("secret error body") { Status = status };
        using var client = new HttpClient(handler);
        var options = Options();
        await using var backend = new OpenAiCompatibleBackend(options, client);
        var sink = new Sink();

        var error = await Assert.ThrowsExactlyAsync<AgentBackendException>(() => RunAsync(backend, sink));

        Assert.AreEqual(code, error.Code);
        Assert.IsFalse(error.Message.Contains("secret error body", StringComparison.Ordinal));
        Assert.IsTrue(handler.LastStream!.Disposed);
    }

    [TestMethod]
    public async Task ActiveReadCancelsAndDisposesStreamWithoutOwningClient()
    {
        using var handler = new ReplayHandler(Done) { WaitForCancellation = true };
        using var client = new HttpClient(handler);
        var options = Options();
        var backend = new OpenAiCompatibleBackend(options, client);
        var sink = new Sink();
        using var cancellation = new CancellationTokenSource();
        var session = new SessionContext(Guid.NewGuid(), ".");
        var request = new TurnRequest("hello", session);

        var running = backend.RunTurnAsync(request, sink, cancellation.Token);
        await handler.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        try
        {
            await running.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Fail("The active request should cancel.");
        }
        catch (OperationCanceledException)
        {
            Assert.IsTrue(handler.LastStream!.Disposed);
        }

        await backend.DisposeAsync();
        Assert.IsFalse(handler.Disposed);
    }

    [TestMethod]
    public async Task CancellationSettlesPendingApprovalWithoutCallingExecutor()
    {
        var call = ToolChunk("echo", "{}");
        using var handler = new ReplayHandler(call);
        using var client = new HttpClient(handler);
        var options = Options();
        var tools = new Echo();
        var backend = new OpenAiCompatibleBackend(options, client, null, tools);
        var host = new WaitingHost();
        await using var session = new AgentSession(backend, host);
        using var cancellation = new CancellationTokenSource();
        var context = new SessionContext(Guid.NewGuid(), ".");
        var request = new TurnRequest("hello", context);

        var running = session.RunTurnAsync(request, cancellation.Token);
        var timeout = TimeSpan.FromSeconds(10);
        await host.Requested.Task.WaitAsync(timeout);
        cancellation.Cancel();
        var result = await running.WaitAsync(timeout);

        Assert.AreEqual(TurnStatus.Cancelled, result.Status);
        Assert.AreEqual(ApprovalOutcome.Cancelled, host.Events.OfType<ApprovalSettled>().Single().Outcome);
        Assert.AreEqual(0, tools.Calls.Count);
        Assert.IsTrue(handler.LastStream!.Disposed);
    }

    [TestMethod]
    public async Task UnauthenticatedRunDoesNotInheritClientCredentials()
    {
        using var handler = new ReplayHandler(Reply);
        using var client = new HttpClient(handler);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "unrelated-token");
        var options = Options();
        await using var backend = new OpenAiCompatibleBackend(options, client);
        var sink = new Sink();

        var error = await Assert.ThrowsExactlyAsync<AgentBackendException>(() => RunAsync(backend, sink));

        Assert.AreEqual("openai_http_config", error.Code);
        Assert.AreEqual(0, handler.Bodies.Count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ColdResumeReusesToolRoundsWithoutToolPolicy(bool textTools)
    {
        var directory = Directory.CreateTempSubdirectory("parley-openai-resume-");
        try
        {
            var binding = await BindAsync(directory);
            var options = Options() with { TextToolCalls = textTools };
            var fixture = textTools ? "fallback.ndjson" : "native.sse";
            var replay = await ReadReplayAsync(fixture);
            using var handler = new ReplayHandler(replay.TrimEnd(), Reply, Reply);
            using var client = new HttpClient(handler);
            var tools = new Echo { Result = "unique diagnostic result" };
            var backend = new OpenAiCompatibleBackend(options, client, null, tools);
            var context = binding.Metadata.CreateContext();
            var first = new TurnRequest("initial prompt", context);
            var next = new TurnRequest("follow-up", context);

            await CompleteBoundTurnAsync(backend, binding, first);
            var reopened = new OpenAiCompatibleBackend(options, client);
            await CompleteBoundTurnAsync(reopened, binding, next);

            var warm = JsonNode.Parse(handler.Bodies[1])!["messages"]!.AsArray();
            var cold = JsonNode.Parse(handler.Bodies[2])!["messages"]!.AsArray();
            Assert.IsTrue(JsonNode.DeepEquals(warm[1], cold[1]));
            Assert.IsTrue(JsonNode.DeepEquals(warm[2], cold[2]));
            Assert.IsTrue(JsonNode.DeepEquals(warm[3], cold[3]));
            StringAssert.Contains(cold[3]!["content"]!.GetValue<string>(), "unique diagnostic result");
            Assert.AreEqual(textTools ? "user" : "tool", cold[3]!["role"]!.GetValue<string>());
            if (!textTools)
            {
                Assert.AreEqual("call_echo", cold[3]!["tool_call_id"]!.GetValue<string>());
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ImagePayloadIsTransientAndUsesVisionSetting(bool vision)
    {
        var directory = Directory.CreateTempSubdirectory("parley-openai-image-");
        try
        {
            var binding = await BindAsync(directory);
            var options = Options() with { Vision = vision };
            using var handler = new ReplayHandler(Reply, Reply);
            using var client = new HttpClient(handler);
            var backend = new OpenAiCompatibleBackend(options, client);
            var image = new TurnImage("image/png", "parley image fixture"u8.ToArray());
            var context = binding.Metadata.CreateContext();
            var first = new TurnRequest(string.Empty, context) { Images = [image] };
            await CompleteBoundTurnAsync(backend, binding, first);

            var reopened = new OpenAiCompatibleBackend(options, client);
            var next = new TurnRequest("follow-up", context);
            await CompleteBoundTurnAsync(reopened, binding, next);

            var data = "cGFybGV5IGltYWdlIGZpeHR1cmU=";
            var initial = JsonNode.Parse(handler.Bodies[0])!["messages"]![1]!["content"]!;
            if (vision)
            {
                Assert.AreEqual("data:image/png;base64," + data, initial[1]!["image_url"]!["url"]!.GetValue<string>());
            }
            else
            {
                StringAssert.Contains(initial.GetValue<string>(), "vision is off");
            }

            StringAssert.Contains(handler.Bodies[1], "1 image attachment(s) unavailable");
            Assert.IsFalse(handler.Bodies[1].Contains(data, StringComparison.Ordinal));
            var history = Path.Combine(directory.FullName, ".parley", "sessions", binding.Metadata.Id.ToString("D"), "messages.jsonl");
            var transcript = await File.ReadAllTextAsync(history);
            StringAssert.Contains(transcript, "\"imageCount\":1");
            Assert.IsFalse(transcript.Contains(data, StringComparison.Ordinal));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    public async Task ColdCompactionRestoresLegacyTextAndDropsIncompleteTurns()
    {
        var directory = Directory.CreateTempSubdirectory("parley-openai-compact-");
        try
        {
            var binding = await BindAsync(directory);
            var turn = Guid.NewGuid();
            var legacy = new SessionRecord[]
            {
                new("turn_started", turn) { Prompt = "old prompt", Mode = "Manual" },
                new("text", turn) { Text = "old response" },
                new("turn_finished", turn) { Status = "Completed" },
                new("turn_started", Guid.NewGuid()) { Prompt = "unfinished prompt", Mode = "Manual" }
            };
            for (var i = 0; i < legacy.Length; i++)
            {
                await binding.Store.AppendAsync(binding.Metadata.Id, legacy[i], default);
            }

            using var handler = new ReplayHandler(Reply, Reply);
            using var client = new HttpClient(handler);
            var options = Options();
            var context = binding.Metadata.CreateContext();
            var compact = new TurnRequest("/compact", context);
            var backend = new OpenAiCompatibleBackend(options, client);
            await CompleteBoundTurnAsync(backend, binding, compact);

            var next = new TurnRequest("after compacting", context);
            var reopened = new OpenAiCompatibleBackend(options, client);
            await CompleteBoundTurnAsync(reopened, binding, next);

            StringAssert.Contains(handler.Bodies[0], "old response");
            Assert.IsFalse(handler.Bodies[0].Contains("unfinished prompt", StringComparison.Ordinal));
            StringAssert.Contains(handler.Bodies[1], "Summary of our earlier conversation");
            Assert.IsFalse(handler.Bodies[1].Contains("old response", StringComparison.Ordinal));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    public async Task PersistentTurnDoesNotWriteCredentialOrBackendConfiguration()
    {
        var directory = Directory.CreateTempSubdirectory("parley-openai-session-");
        try
        {
            using var handler = new ReplayHandler(Reply);
            using var client = new HttpClient(handler);
            var options = Options() with { SecretReference = "test/key" };
            var secrets = new Secrets();
            var store = new FileSessionStore(directory.FullName, ConsoleFileSystem.Instance);
            var snapshot = new SessionCapabilitySnapshot([], []);
            var configuration = new SessionCreateRequest(directory.FullName, "openai", snapshot);
            var metadata = await store.CreateAsync(configuration, default);
            var binding = new SessionBinding(store, metadata);
            var backend = new OpenAiCompatibleBackend(options, client, secrets);
            var host = new ApprovingHost();
            await using var session = new AgentSession(backend, host, binding);
            var context = metadata.CreateContext();
            var request = new TurnRequest("hello", context);

            var result = await session.RunTurnAsync(request, default);

            Assert.AreEqual(TurnStatus.Completed, result.Status);
            Assert.AreEqual("Bearer test-token", handler.Authorization);
            Assert.AreEqual("test/key", secrets.Lookup);
            var root = Path.Combine(directory.FullName, ".parley", "sessions");
            var sessionPath = Path.Combine(root, metadata.Id.ToString("D"));
            var metadataPath = Path.Combine(sessionPath, "meta.json");
            var historyPath = Path.Combine(sessionPath, "messages.jsonl");
            var metaJson = await File.ReadAllTextAsync(metadataPath);
            var historyJson = await File.ReadAllTextAsync(historyPath);
            var persisted = metaJson + historyJson;
            Assert.IsFalse(persisted.Contains("test-token", StringComparison.Ordinal));
            Assert.IsFalse(persisted.Contains("test/key", StringComparison.Ordinal));
            Assert.IsFalse(persisted.Contains("example.invalid", StringComparison.Ordinal));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private static OpenAiCompatibleOptions Options()
    {
        var endpoint = new Uri("https://example.invalid/v1/");
        return new OpenAiCompatibleOptions(endpoint, "demo");
    }

    private static async Task<SessionBinding> BindAsync(DirectoryInfo directory)
    {
        var store = new FileSessionStore(directory.FullName, ConsoleFileSystem.Instance);
        var snapshot = new SessionCapabilitySnapshot([], []);
        var configuration = new SessionCreateRequest(directory.FullName, "openai", snapshot);
        var metadata = await store.CreateAsync(configuration, default);
        return new SessionBinding(store, metadata);
    }

    private static async Task CompleteBoundTurnAsync(IAgentBackend backend, SessionBinding binding, TurnRequest request)
    {
        var host = new ApprovingHost();
        await using var session = new AgentSession(backend, host, binding);
        var result = await session.RunTurnAsync(request, default);
        Assert.AreEqual(TurnStatus.Completed, result.Status, result.ErrorCode);
    }

    private static async Task AssertToolErrorAsync(
        (string Name, string Arguments) invocation,
        (PermissionMode Mode, string? UpdatedArguments, int ExpectedRequests) approval)
    {
        var call = ToolChunk(invocation.Name, invocation.Arguments);
        using var handler = new ReplayHandler(call, Reply);
        using var client = new HttpClient(handler);
        var tools = new Echo();
        var options = Options();
        await using var backend = new OpenAiCompatibleBackend(options, client, null, tools);
        var decision = new ApprovalDecision(true, approval.UpdatedArguments);
        var sink = new Sink { Decision = decision };

        await RunAsync(backend, sink, approval.Mode);

        Assert.AreEqual(approval.ExpectedRequests, sink.Approvals.Count);
        Assert.AreEqual(0, tools.Calls.Count);
        var completed = sink.Events.OfType<ToolCompleted>().Single();
        Assert.IsTrue(completed.IsError);
        Assert.AreEqual(2, handler.Bodies.Count);
    }

    private static Task RunAsync(IAgentBackend backend, Sink sink, PermissionMode mode = PermissionMode.Manual)
    {
        var session = new SessionContext(Guid.NewGuid(), ".");
        var request = new TurnRequest("hello", session, mode);
        return backend.RunTurnAsync(request, sink, default);
    }

    private static Task<string> ReadReplayAsync(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Replay", "openai", "v1", name);
        return File.ReadAllTextAsync(path);
    }

    private static string ToolChunk(string name, string arguments)
    {
        var function = new { name, arguments };
        var call = new { index = 0, id = "call_test", function };
        var delta = new { tool_calls = new[] { call } };
        var chunk = new { choices = new[] { new { delta } } };
        return JsonSerializer.Serialize(chunk);
    }

    private sealed class Sink : IAgentSink
    {
        public List<BackendEvent> Events { get; } = [];
        public List<ToolCall> Approvals { get; } = [];
        public ApprovalDecision Decision { get; init; } = new(true);

        public ValueTask PublishAsync(BackendEvent message, CancellationToken cancellationToken)
        {
            Events.Add(message);
            return ValueTask.CompletedTask;
        }

        public ValueTask<ApprovalDecision> RequestApprovalAsync(ToolCall call, CancellationToken cancellationToken)
        {
            Approvals.Add(call);
            return ValueTask.FromResult(Decision);
        }
    }

    private sealed class Echo : IOpenAiToolExecutor
    {
        public IReadOnlyList<OpenAiToolDescriptor> Tools { get; } = [new("echo", "Echo text", "{\"type\":\"object\"}")];
        public List<ToolCall> Calls { get; } = [];
        public string? Result { get; init; }

        public ValueTask<ToolCompleted> ExecuteAsync(ToolCall call, SessionContext session, CancellationToken cancellationToken)
        {
            Calls.Add(call);
            var completed = new ToolCompleted(call.Id, Result ?? call.ArgumentsJson);
            return ValueTask.FromResult(completed);
        }
    }

    private sealed class WaitingHost : ISessionHost
    {
        private readonly TaskCompletionSource<ApprovalDecision> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<SessionEvent> Events { get; } = [];
        public TaskCompletionSource Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask PublishAsync(SessionEvent message)
        {
            Events.Add(message);
            return ValueTask.CompletedTask;
        }

        public ValueTask<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken)
        {
            Requested.SetResult();
            return new ValueTask<ApprovalDecision>(_decision.Task);
        }
    }

    private sealed class ApprovingHost : ISessionHost
    {
        public int ApprovalCount { get; private set; }

        public ValueTask PublishAsync(SessionEvent message) => ValueTask.CompletedTask;

        public ValueTask<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken)
        {
            ApprovalCount++;
            var decision = new ApprovalDecision(true);
            return ValueTask.FromResult(decision);
        }
    }

    private sealed class Secrets : ISecretStore
    {
        public string? Lookup { get; private set; }

        public ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken)
        {
            Lookup = key;
            return ValueTask.FromResult<string?>("test-token");
        }

        public ValueTask SetAsync(string key, string value, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask DeleteAsync(string key, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class ReplayHandler(params string[] responses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public string? Endpoint { get; private set; }
        public string? Authorization { get; private set; }
        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        public string? MediaType { get; init; }
        public bool WaitForCancellation { get; init; }
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ReplayStream? LastStream { get; private set; }
        public bool Disposed { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Endpoint = request.RequestUri!.AbsoluteUri;
            Authorization = request.Headers.Authorization?.ToString();
            var index = Bodies.Count;
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            var bytes = Encoding.UTF8.GetBytes(responses[index]);
            var reading = WaitForCancellation ? Reading : null;
            LastStream = new ReplayStream(bytes, reading);
            var content = new StreamContent(LastStream);
            if (MediaType is not null)
            {
                content.Headers.ContentType = new MediaTypeHeaderValue(MediaType);
            }

            return new HttpResponseMessage(Status) { Content = content };
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class ReplayStream(byte[] bytes, TaskCompletionSource? reading) : MemoryStream(bytes)
    {
        public bool Disposed { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (reading is not null)
            {
                reading.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return await base.ReadAsync(buffer[..1], cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
