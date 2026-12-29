using System.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using Parley.ConsoleHost;
using Parley.Core.Codex;
using Parley.Core.OpenAi;

namespace Parley.Core.Tests;

[TestClass]
public sealed class ProviderPlanResponseTests
{
    [TestMethod]
    [DataRow(PermissionMode.Plan, true)]
    [DataRow(PermissionMode.Manual, false)]
    public async Task OpenAiReportsExactFinalTextOnlyAsActualPlanModeResponse(PermissionMode mode, bool expected)
    {
        using var handler = new ReplayHandler(TextRound("Inspect project.", " Then verify."));
        using var client = new HttpClient(handler);
        await using var backend = new OpenAiCompatibleBackend(Options(), client);
        var sink = new CaptureSink();
        await backend.RunTurnAsync(Request(mode), sink, default);
        var text = string.Concat(sink.Events.OfType<TextDelta>().Select(item => item.Text));
        Assert.AreEqual("Inspect project. Then verify.", text);
        var reports = sink.Events.OfType<PlanModeResponseReported>().ToArray();
        Assert.AreEqual(expected ? 1 : 0, reports.Length);
        if (expected)
            Assert.AreEqual(text, reports[0].Text);
        Assert.AreEqual(0, sink.Events.OfType<CodexPlanUpdated>().Count());
    }

    [TestMethod]
    public async Task IntermediateToolRoundDoesNotBecomeProposedPlan()
    {
        var tools = new JObject
        {
            ["content"] = "Gathering facts.",
            ["tool_calls"] = new JArray(new JObject
            {
                ["index"] = 0, ["id"] = "call_fixture", ["function"] = new JObject
                {
                    ["name"] = "read_fixture", ["arguments"] = "{}"
                }
            })
        };
        using var handler = new ReplayHandler(Chunk(tools) + Finish("tool_calls"), TextRound("Proposed final plan."));
        using var client = new HttpClient(handler);
        await using var backend = new OpenAiCompatibleBackend(Options(), client);
        var sink = new CaptureSink();
        await backend.RunTurnAsync(Request(PermissionMode.Plan), sink, default);
        Assert.AreEqual("Proposed final plan.", sink.Events.OfType<PlanModeResponseReported>().Single().Text);
        Assert.AreEqual("Gathering facts.Proposed final plan.", string.Concat(sink.Events.OfType<TextDelta>().Select(item => item.Text)));
        Assert.AreEqual("{}", sink.Events.OfType<ToolStarted>().Single().Call.ArgumentsJson);
        Assert.IsTrue(sink.Events.OfType<ToolCompleted>().Single().IsError);
    }

    [TestMethod]
    public async Task FailedAndCancelledAndEmptyResponsesNeverBecomePlan()
    {
        using var failed = new ReplayHandler(Chunk(new JObject { ["content"] = "partial" }) + Finish("length"));
        using var failedClient = new HttpClient(failed);
        await using var failedBackend = new OpenAiCompatibleBackend(Options(), failedClient);
        var failedSink = new CaptureSink();
        await Assert.ThrowsExceptionAsync<AgentBackendException>(() => failedBackend.RunTurnAsync(Request(PermissionMode.Plan), failedSink, default));
        Assert.AreEqual(0, failedSink.Events.OfType<PlanModeResponseReported>().Count());

        using var cancelled = new ReplayHandler(TextRound("partial", "more"));
        using var cancelledClient = new HttpClient(cancelled);
        await using var cancelledBackend = new OpenAiCompatibleBackend(Options(), cancelledClient);
        using var cancellation = new CancellationTokenSource();
        var cancelledSink = new CaptureSink(cancellation);
        try
        {
            await cancelledBackend.RunTurnAsync(Request(PermissionMode.Plan), cancelledSink, cancellation.Token);
            Assert.Fail("The cancelled turn completed.");
        }
        catch (OperationCanceledException)
        {
            Assert.IsTrue(cancellation.IsCancellationRequested);
        }
        Assert.AreEqual(0, cancelledSink.Events.OfType<PlanModeResponseReported>().Count());

        using var empty = new ReplayHandler(TextRound(" "));
        using var emptyClient = new HttpClient(empty);
        await using var emptyBackend = new OpenAiCompatibleBackend(Options(), emptyClient);
        var emptySink = new CaptureSink();
        await emptyBackend.RunTurnAsync(Request(PermissionMode.Plan), emptySink, default);
        Assert.AreEqual(0, emptySink.Events.OfType<PlanModeResponseReported>().Count());
    }

    [TestMethod]
    public async Task BoundOpenAiPlanModeResponsePreservesExistingRoundRecordAndOrdinaryText()
    {
        var directory = Directory.CreateTempSubdirectory("parley-plan-response-");
        try
        {
            var store = new FileSessionStore(directory.FullName, ConsoleFileSystem.Instance);
            var metadata = await store.CreateAsync(new SessionCreateRequest(directory.FullName, "openai", new SessionCapabilitySnapshot([], [])), default);
            using var handler = new ReplayHandler(TextRound("Actual proposal."));
            using var client = new HttpClient(handler);
            var backend = new OpenAiCompatibleBackend(Options(), client);
            var host = new CaptureHost();
            await using var session = new AgentSession(backend, host, new SessionBinding(store, metadata));
            var turn = await session.RunTurnAsync(new TurnRequest("Plan", metadata.CreateContext(), PermissionMode.Plan), default);
            Assert.AreEqual(TurnStatus.Completed, turn.Status);
            var records = new List<SessionRecord>();
            var reopened = new FileSessionStore(directory.FullName, ConsoleFileSystem.Instance);
            await foreach (var entry in reopened.ReadHistoryAsync(metadata.Id, cancellationToken: default))
                records.Add(entry.Record);
            var round = records.Single(record => record.Kind == "openai_round");
            Assert.AreEqual(PlanModeResponseReported.JournalCode, round.Code);
            Assert.AreEqual("Actual proposal.", round.Text);
            var group = JArray.Parse(round.Result!);
            Assert.AreEqual("Actual proposal.", (string?)group.Single()["content"]);
            Assert.AreEqual("Actual proposal.", string.Concat(records.Where(record => record.Kind == "text").Select(record => record.Text)));
            var reported = host.Events.OfType<BackendEventReceived>().Select(value => value.Event).OfType<PlanModeResponseReported>().Single();
            Assert.AreEqual("Actual proposal.", reported.Text);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    public async Task CancellationAtCommittedOpenAiRoundPreservesHistoryWithoutPromotingPlan()
    {
        var directory = Directory.CreateTempSubdirectory("parley-plan-cancel-");
        try
        {
            using var cancellation = new CancellationTokenSource();
            var underlying = new FileSessionStore(directory.FullName, ConsoleFileSystem.Instance);
            var store = new CancelOnPlanCommit(underlying, cancellation);
            var metadata = await store.CreateAsync(new SessionCreateRequest(directory.FullName, "openai", new SessionCapabilitySnapshot([], [])), default);
            using var handler = new ReplayHandler(TextRound("Proposal captured before cancellation."));
            using var client = new HttpClient(handler);
            var backend = new OpenAiCompatibleBackend(Options(), client);
            var host = new CaptureHost();
            await using var session = new AgentSession(backend, host, new SessionBinding(store, metadata));
            var turn = await session.RunTurnAsync(new TurnRequest("Plan", metadata.CreateContext(), PermissionMode.Plan), cancellation.Token);
            Assert.AreEqual(TurnStatus.Cancelled, turn.Status);
            Assert.IsTrue(store.Committed);
            Assert.AreEqual(0, host.Events.OfType<BackendEventReceived>().Select(value => value.Event).OfType<PlanModeResponseReported>().Count());
            var records = new List<SessionRecord>();
            var reopened = new FileSessionStore(directory.FullName, ConsoleFileSystem.Instance);
            await foreach (var entry in reopened.ReadHistoryAsync(metadata.Id, cancellationToken: default))
                records.Add(entry.Record);
            var round = records.Single(record => record.Kind == "openai_round");
            Assert.AreEqual("Proposal captured before cancellation.", (string?)JArray.Parse(round.Result!).Single()["content"]);
            Assert.AreEqual(PlanModeResponseReported.JournalCode, round.Code);
            Assert.AreEqual(nameof(TurnStatus.Cancelled), records.Single(record => record.Kind == "turn_finished").Status);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    public async Task CodexRetainsNativeCompletePlanSnapshotsAndFinalPlanItem()
    {
        var sink = new CaptureSink();
        var mapper = new CodexEventMapper(sink);
        await mapper.PublishAsync("turn/plan/updated", JObject.Parse("""{"plan":[{"step":"Inspect","status":"pending"}],"explanation":"First"}"""), default);
        await mapper.PublishAsync("turn/plan/updated", JObject.Parse("""{"plan":[{"step":"Inspect","status":"completed"},{"step":"Verify","status":"in_progress"}]}"""), default);
        await mapper.PublishAsync("item/started", JObject.Parse("""{"item":{"id":"plan","type":"plan","text":""}}"""), default);
        await mapper.PublishAsync("item/completed", JObject.Parse("""{"item":{"id":"plan","type":"plan","text":"Final approved-format proposal"}}"""), default);
        var snapshots = sink.Events.OfType<CodexPlanUpdated>().ToArray();
        Assert.AreEqual(2, snapshots.Length);
        Assert.AreEqual("pending", snapshots[0].Steps.Single().Status);
        CollectionAssert.AreEqual(new[] { "completed", "in_progress" }, snapshots[1].Steps.Select(step => step.Status).ToArray());
        Assert.AreEqual("Final approved-format proposal", mapper.PlanText);
        Assert.AreEqual("Final approved-format proposal", sink.Events.OfType<ToolCompleted>().Single().Result);
        Assert.AreEqual(0, sink.Events.OfType<PlanModeResponseReported>().Count());
    }

    private static OpenAiCompatibleOptions Options() => new(new Uri("https://example.invalid/v1/"), "fixture-model");

    private static TurnRequest Request(PermissionMode mode) => new("Plan", new SessionContext(Guid.NewGuid(), "/fixture"), mode);

    private static string TextRound(params string[] content) =>
        string.Concat(content.Select(text => Chunk(new JObject { ["content"] = text }))) + Finish("stop");

    private static string Chunk(JObject delta) =>
        "data: " + new JObject { ["choices"] = new JArray(new JObject { ["delta"] = delta }) }.ToString(Newtonsoft.Json.Formatting.None) + "\n\n";

    private static string Finish(string reason) =>
        "data: " + new JObject { ["choices"] = new JArray(new JObject { ["delta"] = new JObject(), ["finish_reason"] = reason }) }.ToString(Newtonsoft.Json.Formatting.None) + "\n\ndata: [DONE]\n\n";

    private sealed class ReplayHandler(params string[] replies) : HttpMessageHandler
    {
        private int _next;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var content = new StringContent(replies[_next++], System.Text.Encoding.UTF8, "text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class CaptureSink(CancellationTokenSource? cancelOnText = null) : IAgentSink
    {
        public List<BackendEvent> Events { get; } = [];

        public ValueTask PublishAsync(BackendEvent message, CancellationToken cancellationToken)
        {
            Events.Add(message);
            if (message is TextDelta)
                cancelOnText?.Cancel();
            return ValueTask.CompletedTask;
        }

        public ValueTask<ApprovalDecision> RequestApprovalAsync(ToolCall call, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new ApprovalDecision(false));
    }

    private sealed class CancelOnPlanCommit(ISessionStore inner, CancellationTokenSource cancellation) : ISessionStore
    {
        public bool Committed { get; private set; }

        public ValueTask<SessionMetadata> CreateAsync(SessionCreateRequest request, CancellationToken cancellationToken) =>
            inner.CreateAsync(request, cancellationToken);

        public ValueTask<SessionMetadata> OpenAsync(Guid sessionId, CancellationToken cancellationToken) =>
            inner.OpenAsync(sessionId, cancellationToken);

        public async ValueTask AppendAsync(Guid sessionId, SessionRecord record, CancellationToken cancellationToken)
        {
            await inner.AppendAsync(sessionId, record, cancellationToken);
            if (record.Kind == "openai_round" && record.Code == PlanModeResponseReported.JournalCode)
            {
                Committed = true;
                cancellation.Cancel();
            }
        }

        public IAsyncEnumerable<SessionHistoryEntry> ReadHistoryAsync(Guid sessionId, long position = 0, CancellationToken cancellationToken = default) =>
            inner.ReadHistoryAsync(sessionId, position, cancellationToken);
    }

    private sealed class CaptureHost : ISessionHost
    {
        public List<SessionEvent> Events { get; } = [];

        public ValueTask PublishAsync(SessionEvent message)
        {
            Events.Add(message);
            return ValueTask.CompletedTask;
        }

        public ValueTask<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new ApprovalDecision(false));
    }
}
