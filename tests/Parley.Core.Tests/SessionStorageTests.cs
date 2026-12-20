using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using Parley.ConsoleHost;

namespace Parley.Core.Tests;

[TestClass]
public sealed class SessionStorageTests
{
    private DirectoryInfo _root = null!;
    private FileSessionStore _store = null!;

    [TestInitialize]
    public void CreateDirectory()
    {
        _root = Directory.CreateTempSubdirectory("parley-sessions-");
        _store = new FileSessionStore(_root.FullName, ConsoleFileSystem.Instance);
    }

    [TestCleanup]
    public void DeleteDirectory() => _root.Delete(true);

    [TestMethod]
    public async Task BoundSessionPersistsEventsAndExactToolPayloadsInOrder()
    {
        var metadata = await CreateAsync();
        var host = new Host();
        var awaitRun = async (IAgentSink sink, CancellationToken token) =>
        {
            var text = new TextDelta("Привет 🌍\n");
            var reasoning = new ReasoningDelta("private reasoning");
            var call = new ToolCall("1", "echo", "{ \"raw\": \"🌍\" }");
            var started = new ToolStarted(call);
            var input = new ToolInputDelta(call.Id, call.ArgumentsJson);
            var completed = new ToolCompleted(call.Id, "raw\nresult");
            await sink.PublishAsync(text, token);
            await sink.PublishAsync(reasoning, token);
            await sink.PublishAsync(started, token);
            await sink.PublishAsync(input, token);
            await sink.RequestApprovalAsync(call, token);
            await sink.PublishAsync(completed, token);
        };
        var backend = new Backend(awaitRun);
        var binding = new SessionBinding(_store, metadata);
        await using var session = new AgentSession(backend, host, binding);
        var context = metadata.CreateContext();
        var request = new TurnRequest("prompt", context, PermissionMode.AcceptEdits);

        var result = await session.RunTurnAsync(request, default);

        var reopened = new FileSessionStore(_root.FullName, ConsoleFileSystem.Instance);
        var opened = await reopened.OpenAsync(metadata.Id, default);
        var entries = await ReadAsync(reopened, opened.Id);
        var records = entries.Select(entry => entry.Record).ToArray();
        string[] expected = ["turn_started", "text", "tool_started", "tool_input", "approval_requested",
            "approval_settled", "tool_completed", "turn_finished"];
        CollectionAssert.AreEqual(expected, records.Select(record => record.Kind).ToArray());
        Assert.IsTrue(records.All(record => record.TurnId == result.TurnId));
        Assert.AreEqual("prompt", records[0].Prompt);
        Assert.AreEqual("AcceptEdits", records[0].Mode);
        Assert.AreEqual("Привет 🌍\n", records[1].Text);
        Assert.AreEqual("{ \"raw\": \"🌍\" }", records[2].ArgumentsJson);
        Assert.AreEqual(records[2].ArgumentsJson, records[3].ArgumentsJson);
        Assert.AreEqual(records[2].ArgumentsJson, records[4].ArgumentsJson);
        Assert.AreEqual(host.Decision.UpdatedArgumentsJson, records[5].UpdatedArgumentsJson);
        Assert.AreEqual("raw\nresult", records[6].Result);
        Assert.AreEqual(new FileInfo(History(metadata.Id)).Length, entries[^1].Position);
        Assert.AreEqual(9, host.Events.Count);
        var remaining = await ReadAsync(reopened, opened.Id, entries[5].Position);
        CollectionAssert.AreEqual(entries[6..], remaining);
    }

    [TestMethod]
    public async Task ReasoningPersistsPromptAcceptanceBeforeCancellation()
    {
        var metadata = await CreateAsync();
        using var cancellation = new CancellationTokenSource();
        var host = new Host();
        var backend = new Backend(async (sink, token) =>
        {
            var reasoning = new ReasoningDelta("private reasoning");
            await sink.PublishAsync(reasoning, token);
            cancellation.Cancel();
        });
        var binding = new SessionBinding(_store, metadata);
        await using var session = new AgentSession(backend, host, binding);
        var context = metadata.CreateContext();
        var request = new TurnRequest("prompt", context) { Input = new TurnInput() };

        var result = await session.RunTurnAsync(request, cancellation.Token);

        var entries = await ReadAsync(_store, metadata.Id);
        Assert.AreEqual(TurnStatus.Cancelled, result.Status);
        Assert.HasCount(3, entries);
        Assert.AreEqual(TurnInput.PendingNotice, entries[0].Record.Code);
        Assert.AreEqual(TurnInput.AcceptedNotice, entries[1].Record.Code);
        Assert.AreEqual(nameof(TurnStatus.Cancelled), entries[2].Record.Status);
        Assert.AreEqual(string.Empty, entries[1].Record.Text);
    }

    [TestMethod]
    [DataRow("partial-json")]
    [DataRow("partial-utf8")]
    [DataRow("valid-json")]
    public async Task InterruptedTailIsIgnoredThenOnlyTheTailIsReplaced(string type)
    {
        var metadata = await CreateAsync();
        var record = Text("retained 🌍");
        await _store.AppendAsync(metadata.Id, record, default);
        var path = History(metadata.Id);
        var original = await File.ReadAllBytesAsync(path);
        byte[] suffix = type switch
        {
            "partial-json" => "{\"version\":"u8.ToArray(),
            "partial-utf8" => [0x7b, 0xf0, 0x9f],
            _ => original[..^1]
        };
        byte[] interrupted = [.. original, .. suffix];
        await File.WriteAllBytesAsync(path, interrupted);

        var opened = await _store.OpenAsync(metadata.Id, default);
        var history = await ReadAsync(_store, opened.Id);
        Assert.AreEqual(record, history.Single().Record);
        var beforeRepair = await File.ReadAllBytesAsync(path);
        CollectionAssert.AreEqual(interrupted, beforeRepair);

        var next = Text("next");
        await _store.AppendAsync(opened.Id, next, default);
        var repaired = await File.ReadAllBytesAsync(path);
        CollectionAssert.AreEqual(original, repaired[..original.Length]);
        var finalHistory = await ReadAsync(_store, opened.Id);
        SessionRecord[] expected = [record, next];
        CollectionAssert.AreEqual(expected, finalHistory.Select(entry => entry.Record).ToArray());
    }

    [TestMethod]
    [DataRow("{broken}\n")]
    [DataRow("{\"version\":2,\"record\":{}}\n")]
    [DataRow("{\"version\":1,\"record\":{}}\n")]
    [DataRow("{\"version\":1,\"record\":{\"kind\":\"text\",\"turnId\":\"d238cdc2-e357-43ae-b23d-0c6dae3bc211\",\"text\":42}}\n")]
    [DataRow("{\"version\":1,\"record\":{\"kind\":\"text\",\"turnId\":\"d238cdc2-e357-43ae-b23d-0c6dae3bc211\",\"text\":\"text\",}}\n")]
    [DataRow("{\"version\":1,\"record\":{\"kind\":\"text\",\"turnId\":\"d238cdc2-e357-43ae-b23d-0c6dae3bc211\",\"text\":'text'}}\n")]
    public async Task CorruptionIsReportedOnlyWhenTheCompletedRecordIsReached(string invalid)
    {
        var metadata = await CreateAsync();
        var first = Text("valid");
        await _store.AppendAsync(metadata.Id, first, default);
        await File.AppendAllTextAsync(History(metadata.Id), invalid);
        var opened = await _store.OpenAsync(metadata.Id, default);

        await using var reader = _store.ReadHistoryAsync(opened.Id).GetAsyncEnumerator();
        Assert.IsTrue(await reader.MoveNextAsync());
        Assert.AreEqual(first, reader.Current.Record);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await reader.MoveNextAsync());
        var bytes = await File.ReadAllBytesAsync(History(metadata.Id));
        await _store.AppendAsync(metadata.Id, first, default);
        var appended = await File.ReadAllBytesAsync(History(metadata.Id));
        CollectionAssert.AreEqual(bytes, appended[..bytes.Length]);
    }

    [TestMethod]
    public async Task MetadataCapturesImmutableCapabilitiesAndRejectsUnknownVersion()
    {
        string[] tools = ["inspect"];
        string[] features = ["worktree"];
        var snapshot = new SessionCapabilitySnapshot(tools, features);
        var cwd = Path.Combine(_root.FullName, "worktree");
        var creation = new SessionCreateRequest(cwd, "reference", snapshot);
        var metadata = await _store.CreateAsync(creation, default);
        tools[0] = "mutated";
        features[0] = "mutated";

        var opened = await _store.OpenAsync(metadata.Id, default);
        Assert.AreEqual(metadata.Id, opened.Id);
        Assert.AreEqual(metadata.CreatedAt, opened.CreatedAt);
        Assert.AreEqual(TimeSpan.Zero, opened.CreatedAt.Offset);
        Assert.AreEqual(cwd, opened.WorkingDirectory);
        Assert.AreEqual("reference", opened.Backend);
        Assert.AreEqual("inspect", opened.Capabilities.Tools.Single());
        Assert.AreEqual("worktree", opened.Capabilities.Features.Single());
        Assert.AreEqual("inspect", metadata.Capabilities.Tools.Single());
        var path = Path.Combine(SessionPath(metadata.Id), "meta.json");
        var json = await File.ReadAllTextAsync(path);
        var future = json.Replace("\"version\":1", "\"version\":2", StringComparison.Ordinal);
        Assert.AreNotEqual(json, future);
        await File.WriteAllTextAsync(path, future);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await _store.OpenAsync(metadata.Id, default));
    }

    [TestMethod]
    public async Task CancelledStorageCallsLeaveHistoryUnchanged()
    {
        var metadata = await CreateAsync();
        var record = Text("text");
        await _store.AppendAsync(metadata.Id, record, default);
        using var cancellation = new CancellationTokenSource();
        await using var reader = _store.ReadHistoryAsync(metadata.Id, cancellationToken: cancellation.Token).GetAsyncEnumerator();
        Assert.IsTrue(await reader.MoveNextAsync());
        cancellation.Cancel();

        var token = cancellation.Token;
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await _store.AppendAsync(metadata.Id, record, token));
        var configuration = metadata.Configuration;
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await _store.CreateAsync(configuration, token));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await _store.OpenAsync(metadata.Id, token));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await reader.MoveNextAsync());
        var remaining = await ReadAsync(_store, metadata.Id);
        Assert.AreEqual(record, remaining.Single().Record);
    }

    [TestMethod]
    public async Task FailedTurnStoresOnlyAStableErrorCode()
    {
        var metadata = await CreateAsync();
        var backend = new Backend((_, _) => throw new AgentBackendException("backend_quota", "secret diagnostic"));
        var host = new Host();
        var binding = new SessionBinding(_store, metadata);
        await using var session = new AgentSession(backend, host, binding);
        var context = metadata.CreateContext();
        var request = new TurnRequest("attempt", context);

        var result = await session.RunTurnAsync(request, default);

        Assert.AreEqual("backend_quota", result.ErrorCode);
        var records = await ReadAsync(_store, metadata.Id);
        Assert.AreEqual("error", records[1].Record.Kind);
        Assert.AreEqual("backend_quota", records[1].Record.Code);
        Assert.AreEqual("Failed", records[2].Record.Status);
        var transcript = await File.ReadAllTextAsync(History(metadata.Id));
        Assert.IsFalse(transcript.Contains("secret diagnostic", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StorageFailureSurfacesEvenWhenTheBackendSwallowsIt(bool swallow)
    {
        var metadata = await CreateAsync();
        var storage = Substitute.For<ISessionStore>();
        var failure = new IOException("disk full");
        var failed = ValueTask.FromException(failure);
        storage.AppendAsync(metadata.Id, Arg.Is<SessionRecord>(record => record.Kind == "text"), default)
            .Returns(failed);
        var host = new Host();
        var backend = new Backend(async (sink, token) =>
        {
            try
            {
                var message = new TextDelta("failed append");
                await sink.PublishAsync(message, token);
            }
            catch (Exception) when (swallow)
            {
            }
        });
        var binding = new SessionBinding(storage, metadata);
        await using var session = new AgentSession(backend, host, binding);
        var context = metadata.CreateContext();
        var request = new TurnRequest("attempt", context);

        var error = await Assert.ThrowsExactlyAsync<SessionPersistenceException>(() => session.RunTurnAsync(request, default));

        Assert.AreSame(failure, error.InnerException);
        Assert.IsInstanceOfType<TurnStarted>(host.Events.Single());
        await storage.DidNotReceive().AppendAsync(metadata.Id, Arg.Is<SessionRecord>(record => record.Kind == "error"), default);
    }

    private ValueTask<SessionMetadata> CreateAsync()
    {
        var snapshot = new SessionCapabilitySnapshot([], []);
        var request = new SessionCreateRequest(_root.FullName, "reference", snapshot);
        return _store.CreateAsync(request, default);
    }

    private string SessionPath(Guid id) => Path.Combine(_root.FullName, ".parley", "sessions", id.ToString("D"));

    private string History(Guid id) => Path.Combine(SessionPath(id), "messages.jsonl");

    private static SessionRecord Text(string text) => new("text", Guid.NewGuid()) { Text = text };

    private static async Task<SessionHistoryEntry[]> ReadAsync(ISessionStore store, Guid id, long position = 0)
    {
        var entries = new List<SessionHistoryEntry>();
        await foreach (var entry in store.ReadHistoryAsync(id, position))
        {
            entries.Add(entry);
        }

        return entries.ToArray();
    }

    private sealed class Backend(Func<IAgentSink, CancellationToken, Task> execute) : IAgentBackend
    {
        public Task RunTurnAsync(TurnRequest request, IAgentSink sink, CancellationToken cancellationToken) =>
            execute(sink, cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Host : ISessionHost
    {
        public List<SessionEvent> Events { get; } = [];

        public ApprovalDecision Decision { get; } = new(true, "{\"approved\":true}");

        public ValueTask PublishAsync(SessionEvent message)
        {
            Events.Add(message);
            return ValueTask.CompletedTask;
        }

        public ValueTask<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Decision);
    }
}
