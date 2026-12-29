using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using Parley.ConsoleHost;
using Parley.Core.Claude;

namespace Parley.Core.Tests;

[TestClass]
public sealed class ClaudeToolSnapshotTests
{
    [TestMethod]
    public async Task FinalAssistantToolInputReplacesMissingPartialAndCompleteStreamOnce()
    {
        var sink = new CaptureSink();
        var mapper = new ClaudeStreamMapper(sink);
        await Feed(mapper, StreamStart("msg"));
        await Feed(mapper, StreamBlock("missing", "ExitPlanMode", 0));
        await Feed(mapper, StreamBlock("partial", "TaskCreate", 1));
        await Feed(mapper, StreamBlock("complete", "TodoWrite", 2));
        await Feed(mapper, StreamDelta(1, "{\"subject\":"));
        await Feed(mapper, StreamDelta(2, "{\"todos\":[]}"));
        await Feed(mapper, Final("msg", "partial", "TaskCreate", new JObject { ["subject"] = "Review" }));
        await Feed(mapper, StreamDelta(0, "{\"plan\":"));
        await Feed(mapper, Final("msg", "missing", "ExitPlanMode", new JObject { ["plan"] = "Actual plan" }));
        await Feed(mapper, Final("msg", "complete", "TodoWrite", new JObject { ["todos"] = new JArray() }));
        await Feed(mapper, Final("msg", "complete", "TodoWrite", new JObject { ["todos"] = new JArray() }));
        await Feed(mapper, StreamDelta(2, "late"));
        await Feed(mapper, Final("other", "final-only", "TaskUpdate", new JObject { ["taskId"] = "1", ["status"] = "completed" }));
        var starts = sink.Events.OfType<ToolStarted>().ToArray();
        Assert.AreEqual(4, starts.Length);
        Assert.AreEqual("{\"taskId\":\"1\",\"status\":\"completed\"}", starts[3].Call.ArgumentsJson);
        var snapshots = sink.Events.OfType<ToolInputSnapshot>().ToArray();
        CollectionAssert.AreEqual(new[] { "partial", "missing", "complete" }, snapshots.Select(value => value.CallId).ToArray());
        Assert.AreEqual("{\"subject\":\"Review\"}", snapshots[0].ArgumentsJson);
        Assert.AreEqual("{\"plan\":\"Actual plan\"}", snapshots[1].ArgumentsJson);
        Assert.AreEqual("{\"todos\":[]}", snapshots[2].ArgumentsJson);
        CollectionAssert.AreEqual(new[] { "partial", "complete", "missing" }, sink.Events.OfType<ToolInputDelta>().Select(value => value.CallId).ToArray());
    }

    [TestMethod]
    public async Task KnownMessageCannotBeReplacedBySameToolIdentityInDistinctMessage()
    {
        var sink = new CaptureSink();
        var mapper = new ClaudeStreamMapper(sink);
        await Feed(mapper, StreamStart("message-a"));
        await Feed(mapper, StreamBlock("same", "TaskCreate", 2));
        await Feed(mapper, Final("message-b", "same", "TaskCreate", new JObject { ["subject"] = "Unrelated" }));
        Assert.AreEqual(0, sink.Events.OfType<ToolInputSnapshot>().Count());
        await Feed(mapper, StreamDelta(2, "{\"subject\":"));
        await Feed(mapper, Final("message-a", "same", "TaskCreate", new JObject { ["subject"] = "Original" }));
        Assert.AreEqual("{\"subject\":", sink.Events.OfType<ToolInputDelta>().Single().PartialJson);
        Assert.AreEqual("{\"subject\":\"Original\"}", sink.Events.OfType<ToolInputSnapshot>().Single().ArgumentsJson);

        await Feed(mapper, StreamStart(string.Empty));
        await Feed(mapper, StreamBlock("missing-message", "TodoWrite", 0));
        await Feed(mapper, Final("now-known", "missing-message", "TodoWrite", new JObject { ["todos"] = new JArray() }));
        Assert.AreEqual("{\"todos\":[]}", sink.Events.OfType<ToolInputSnapshot>().Last().ArgumentsJson);
    }

    [TestMethod]
    public async Task FinalAndStructuredResultsRequireExactToolIdentityAndUnambiguousTopLevelSuccess()
    {
        var sink = new CaptureSink();
        var mapper = new ClaudeStreamMapper(sink);
        await Feed(mapper, StreamStart("msg", "parent"));
        await Feed(mapper, StreamBlock("nested", "TaskCreate", 0, "parent"));
        await Feed(mapper, Final("msg", "nested", "TaskCreate", new JObject { ["subject"] = "wrong parent" }));
        await Feed(mapper, Final("msg", "nested", "TaskUpdate", new JObject { ["subject"] = "wrong name" }, "parent"));
        Assert.AreEqual(0, sink.Events.OfType<ToolInputSnapshot>().Count());
        await Feed(mapper, Final("msg", "nested", "TaskCreate", new JObject { ["subject"] = "nested" }, "parent"));
        Assert.AreEqual("{\"subject\":\"nested\"}", sink.Events.OfType<ToolInputSnapshot>().Single().ArgumentsJson);

        var names = new[] { "TaskCreate", "TaskUpdate", "TaskGet", "TaskList", "TodoWrite", "Read" };
        for (var index = 0; index < names.Length; index++)
            await Feed(mapper, Final("main", names[index], names[index], new JObject()));

        var value = new JObject { ["task"] = new JObject { ["id"] = "1", ["subject"] = "Actual task" } };
        await Feed(mapper, Result("TaskCreate", value));
        await Feed(mapper, Result("TaskUpdate", value, error: true));
        await Feed(mapper, Result("TaskGet", value, parent: "different"));
        await Feed(mapper, Result("TaskList", value, ambiguous: true));
        await Feed(mapper, Result("TodoWrite", new JObject { ["payload"] = new string('x', 256_001) }));
        await Feed(mapper, Result("Read", value));
        await Feed(mapper, Result("nested", value, parent: "parent"));
        await Feed(mapper, Result("unknown", value));
        var completed = sink.Events.OfType<ToolCompleted>().ToArray();
        Assert.AreEqual(9, completed.Length);
        var structured = completed.Single(result => result.StructuredResultJson is not null);
        Assert.AreEqual("TaskCreate", structured.CallId);
        Assert.AreEqual("model-facing result", structured.Result);
        Assert.IsTrue(JToken.DeepEquals(value, JToken.Parse(structured.StructuredResultJson!)));
    }

    [TestMethod]
    public async Task JournalRoundTripUsesExistingRecordKindAndFieldsForExactReplacementAndTaskMetadata()
    {
        var folder = Directory.CreateTempSubdirectory("parley-claude-snapshot-");
        try
        {
            var store = new FileSessionStore(folder.FullName, ConsoleFileSystem.Instance);
            var metadata = await store.CreateAsync(new SessionCreateRequest(folder.FullName, "claude", new SessionCapabilitySnapshot([], [])), default);
            var host = new CaptureHost();
            await using var backend = new MapperBackend([
                StreamStart("message"),
                StreamBlock("task", "TaskCreate", 0),
                StreamDelta(0, "{\"subject\":"),
                Final("message", "task", "TaskCreate", new JObject { ["subject"] = "Review" }),
                Result("task", new JObject { ["task"] = new JObject { ["id"] = "1" } })
            ]);
            await using var session = new AgentSession(backend, host, new SessionBinding(store, metadata));
            var turn = await session.RunTurnAsync(new TurnRequest("Task", metadata.CreateContext()), default);
            Assert.AreEqual(TurnStatus.Completed, turn.Status);
            var reopened = new FileSessionStore(folder.FullName, ConsoleFileSystem.Instance);
            var records = new List<SessionRecord>();
            await foreach (var entry in reopened.ReadHistoryAsync(metadata.Id, cancellationToken: default))
                records.Add(entry.Record);
            var inputs = records.Where(record => record.Kind == "tool_input").ToArray();
            Assert.AreEqual(2, inputs.Length);
            Assert.AreEqual("{\"subject\":", inputs[0].ArgumentsJson);
            Assert.IsNull(inputs[0].UpdatedArgumentsJson);
            Assert.AreEqual(string.Empty, inputs[1].ArgumentsJson);
            Assert.AreEqual("{\"subject\":\"Review\"}", inputs[1].UpdatedArgumentsJson);
            var completion = records.Single(record => record.Kind == "tool_completed");
            Assert.AreEqual("model-facing result", completion.Result);
            Assert.AreEqual("{\"task\":{\"id\":\"1\"}}", completion.Text);
            Assert.IsTrue(host.Events.OfType<BackendEventReceived>().Any(message => message.Event is ToolInputSnapshot));
        }
        finally
        {
            folder.Delete(true);
        }
    }

    private static Task Feed(ClaudeStreamMapper mapper, JObject message) => mapper.HandleAsync(message, default);

    private static JObject StreamStart(string message, string? parent = null) =>
        Stream(new JObject { ["type"] = "message_start", ["message"] = new JObject { ["id"] = message } }, parent);

    private static JObject StreamBlock(string id, string name, int index, string? parent = null) =>
        Stream(new JObject { ["type"] = "content_block_start", ["index"] = index, ["content_block"] = Tool(id, name, new JObject()) }, parent);

    private static JObject StreamDelta(int index, string partial, string? parent = null) =>
        Stream(new JObject { ["type"] = "content_block_delta", ["index"] = index, ["delta"] = new JObject { ["type"] = "input_json_delta", ["partial_json"] = partial } }, parent);

    private static JObject Stream(JObject packet, string? parent) =>
        new JObject { ["type"] = "stream_event", ["parent_tool_use_id"] = parent, ["event"] = packet };

    private static JObject Final(string message, string id, string name, JObject input, string? parent = null) =>
        new JObject
        {
            ["type"] = "assistant", ["parent_tool_use_id"] = parent,
            ["message"] = new JObject { ["id"] = message, ["content"] = new JArray(Tool(id, name, input)) }
        };

    private static JObject Tool(string id, string name, JObject input) =>
        new JObject { ["type"] = "tool_use", ["id"] = id, ["name"] = name, ["input"] = input };

    private static JObject Result(string id, JObject structured, bool error = false, bool ambiguous = false, string? parent = null)
    {
        var blocks = new JArray(new JObject { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = "model-facing result", ["is_error"] = error });
        if (ambiguous)
            blocks.Add(new JObject { ["type"] = "tool_result", ["tool_use_id"] = "other", ["content"] = "other result" });
        return new JObject { ["type"] = "user", ["parent_tool_use_id"] = parent, ["message"] = new JObject { ["content"] = blocks }, ["tool_use_result"] = structured.DeepClone() };
    }

    private sealed class MapperBackend(IReadOnlyList<JObject> messages) : IAgentBackend
    {
        public async Task RunTurnAsync(TurnRequest request, IAgentSink sink, CancellationToken cancellationToken)
        {
            var mapper = new ClaudeStreamMapper(sink);
            for (var index = 0; index < messages.Count; index++)
                await mapper.HandleAsync(messages[index], cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CaptureSink : IAgentSink
    {
        public List<BackendEvent> Events { get; } = [];

        public ValueTask PublishAsync(BackendEvent message, CancellationToken cancellationToken)
        {
            Events.Add(message);
            return ValueTask.CompletedTask;
        }

        public ValueTask<ApprovalDecision> RequestApprovalAsync(ToolCall call, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new ApprovalDecision(false));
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
