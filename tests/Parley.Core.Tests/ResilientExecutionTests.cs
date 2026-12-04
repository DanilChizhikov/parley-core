using System.Net;
using System.Text;
using System.Threading.Channels;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.ConsoleHost;
using Parley.Core.OpenAi;

namespace Parley.Core.Tests;

[TestClass]
public sealed class ResilientExecutionTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);
    private static readonly TurnExecutionOptions FastHeartbeat = new()
    {
        StallAfter = TimeSpan.FromMilliseconds(40),
        HeartbeatInterval = TimeSpan.FromMilliseconds(5)
    };

    [TestMethod]
    public async Task StallRecoversWhenTheBackendReportsActivity()
    {
        using var guard = new CancellationTokenSource(TestTimeout);
        var proceed = Signal();
        var backend = new Backend(async (sink, token) =>
        {
            await proceed.Task.WaitAsync(token);
            var control = (ITurnControlSignals)sink;
            await control.ReportHeartbeatAsync(token);
        });
        var host = new Host();
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), ".");
        var request = new TurnRequest("prompt", context) { Execution = FastHeartbeat };

        var turn = session.RunTurnAsync(request, guard.Token);
        await host.WaitForAsync<TurnStarted>(guard.Token);
        var stalled = await host.WaitForAsync<TurnLivenessChanged>(guard.Token);
        Assert.AreEqual(TurnLiveness.Stalled, stalled.State);
        proceed.SetResult();

        var running = await host.WaitForAsync<TurnLivenessChanged>(guard.Token);
        Assert.AreEqual(TurnLiveness.Running, running.State);
        Assert.AreEqual(TurnStatus.Completed, (await turn.WaitAsync(guard.Token)).Status);
    }

    [TestMethod]
    public async Task WaitingForApprovalDoesNotStallAndForceStopSettlesIt()
    {
        using var guard = new CancellationTokenSource(TestTimeout);
        var call = new ToolCall("test", "read", "{}");
        var host = new Host { WaitForApproval = true };
        var forceObserved = Signal();
        var backend = new Backend(async (sink, token) =>
        {
            var control = (ITurnControlSignals)sink;
            using var force = control.ForceStop.Register(() => forceObserved.TrySetResult());
            await sink.RequestApprovalAsync(call, token);
        });
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), ".");
        var request = new TurnRequest("prompt", context) { Execution = FastHeartbeat };

        var turn = session.RunTurnAsync(request, guard.Token);
        await host.WaitForAsync<TurnStarted>(guard.Token);
        await host.WaitForAsync<ApprovalRequested>(guard.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(150), guard.Token);
        Assert.IsFalse(host.Events.Reader.TryRead(out _));
        Assert.IsTrue(session.ForceStopTurn());

        await forceObserved.Task.WaitAsync(guard.Token);
        var settled = await host.WaitForAsync<ApprovalSettled>(guard.Token);
        Assert.AreEqual(ApprovalOutcome.Cancelled, settled.Outcome);
        Assert.AreEqual(TurnStatus.Cancelled, (await turn.WaitAsync(guard.Token)).Status);
    }

    [TestMethod]
    public async Task DeadlineHoldsTheGateUntilTheBackendHasStoppedAndPersistsErrorBeforeFinish()
    {
        using var guard = new CancellationTokenSource(TestTimeout);
        var cancellationObserved = Signal();
        var cleanup = Signal();
        var backend = new Backend(async (_, token) =>
        {
            using var cancelled = token.Register(() => cancellationObserved.TrySetResult());
            await cleanup.Task.WaitAsync(guard.Token);
        });
        var host = new Host();
        var root = Directory.CreateTempSubdirectory("parley-deadline-");
        try
        {
            var store = new FileSessionStore(root.FullName, ConsoleFileSystem.Instance);
            var snapshot = new SessionCapabilitySnapshot([], []);
            var create = new SessionCreateRequest(root.FullName, "test", snapshot);
            var metadata = await store.CreateAsync(create, guard.Token);
            var binding = new SessionBinding(store, metadata);
            await using var session = new AgentSession(backend, host, binding);
            var execution = new TurnExecutionOptions { Deadline = TimeSpan.FromMilliseconds(100) };
            var context = metadata.CreateContext();
            var request = new TurnRequest("prompt", context) { Execution = execution };

            var turn = session.RunTurnAsync(request, guard.Token);
            await cancellationObserved.Task.WaitAsync(guard.Token);
            try
            {
                Assert.IsFalse(turn.IsCompleted);
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => session.RunTurnAsync(request, guard.Token));
            }
            finally
            {
                cleanup.TrySetResult();
            }

            var finished = await turn.WaitAsync(guard.Token);
            Assert.AreEqual(TurnStatus.TimedOut, finished.Status);
            var history = new List<SessionRecord>();
            await foreach (var entry in store.ReadHistoryAsync(metadata.Id, cancellationToken: guard.Token))
            {
                history.Add(entry.Record);
            }

            CollectionAssert.AreEqual(new[] { "turn_started", "error", "turn_finished" },
                history.Select(record => record.Kind).ToArray());
            Assert.AreEqual("turn_deadline_exceeded", history[1].Code);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [TestMethod]
    public async Task TakeoverDoesNotStartTheReplacementWhileOldBackendCleanupIsPending()
    {
        using var guard = new CancellationTokenSource(TestTimeout);
        var root = Directory.CreateTempSubdirectory("parley-takeover-");
        try
        {
            var store = new FileSessionStore(root.FullName, ConsoleFileSystem.Instance);
            var snapshot = new SessionCapabilitySnapshot([], []);
            var create = new SessionCreateRequest(root.FullName, "test", snapshot);
            var metadata = await store.CreateAsync(create, guard.Token);
            var locks = new OperatingSystemSessionFileLocks();
            var project = new ProjectSessionStore(store, locks);
            await using var owner = await project.AcquireAsync(metadata.Id, guard.Token);
            var entered = Signal();
            var cancelled = Signal();
            var cleanup = Signal();
            var oldBackend = new Backend(async (_, token) =>
            {
                using var observed = token.Register(() => cancelled.TrySetResult());
                entered.SetResult();
                await cleanup.Task.WaitAsync(guard.Token);
            });
            var oldBinding = owner.CreateBinding();
            var oldHost = new Host();
            await using var oldSession = new AgentSession(oldBackend, oldHost, oldBinding);
            var context = metadata.CreateContext();
            var request = new TurnRequest("prompt", context);
            var oldTurn = oldSession.RunTurnAsync(request, guard.Token);
            await entered.Task.WaitAsync(guard.Token);
            var lease = owner.ActiveLease!;
            await using var replacement = await project.TakeoverAsync(lease, guard.Token);
            await cancelled.Task.WaitAsync(guard.Token);

            var newHost = new Host();
            var newBackend = new Backend((_, _) => Task.CompletedTask);
            var newBinding = replacement.CreateBinding();
            await using var newSession = new AgentSession(newBackend, newHost, newBinding);
            var newTurn = newSession.RunTurnAsync(request, guard.Token);
            try
            {
                Assert.IsFalse(newTurn.IsCompleted);
                Assert.IsFalse(newHost.Events.Reader.TryRead(out _));
            }
            finally
            {
                cleanup.TrySetResult();
            }

            await Assert.ThrowsExactlyAsync<SessionOwnershipException>(() => oldTurn);
            Assert.AreEqual(TurnStatus.Completed, (await newTurn.WaitAsync(guard.Token)).Status);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [TestMethod]
    public async Task TakeoverDeadlineExpiresWhileOldBackendCleanupIsPending()
    {
        using var guard = new CancellationTokenSource(TestTimeout);
        var root = Directory.CreateTempSubdirectory("parley-takeover-deadline-");
        try
        {
            var store = new FileSessionStore(root.FullName, ConsoleFileSystem.Instance);
            var snapshot = new SessionCapabilitySnapshot([], []);
            var create = new SessionCreateRequest(root.FullName, "test", snapshot);
            var metadata = await store.CreateAsync(create, guard.Token);
            var locks = new OperatingSystemSessionFileLocks();
            var project = new ProjectSessionStore(store, locks);
            await using var owner = await project.AcquireAsync(metadata.Id, guard.Token);
            var entered = Signal();
            var cancelled = Signal();
            var cleanup = Signal();
            var oldBackend = new Backend(async (_, token) =>
            {
                using var observed = token.Register(() => cancelled.TrySetResult());
                entered.SetResult();
                await cleanup.Task.WaitAsync(guard.Token);
            });
            var oldBinding = owner.CreateBinding();
            var oldHost = new Host();
            await using var oldSession = new AgentSession(oldBackend, oldHost, oldBinding);
            var context = metadata.CreateContext();
            var request = new TurnRequest("prompt", context);
            var oldTurn = oldSession.RunTurnAsync(request, guard.Token);
            await entered.Task.WaitAsync(guard.Token);
            var lease = owner.ActiveLease!;
            await using var replacement = await project.TakeoverAsync(lease, guard.Token);
            await cancelled.Task.WaitAsync(guard.Token);

            var newHost = new Host();
            var backendStarted = Signal();
            var newBackend = new Backend((_, _) =>
            {
                backendStarted.SetResult();
                return Task.CompletedTask;
            });
            var newBinding = replacement.CreateBinding();
            await using var newSession = new AgentSession(newBackend, newHost, newBinding);
            var execution = new TurnExecutionOptions { Deadline = TimeSpan.FromMilliseconds(100) };
            var timedRequest = request with { Execution = execution };

            try
            {
                var newTurn = newSession.RunTurnAsync(timedRequest, guard.Token);
                var result = await newTurn.WaitAsync(guard.Token);
                Assert.AreEqual(TurnStatus.TimedOut, result.Status);
                Assert.AreEqual("turn_deadline_exceeded", result.ErrorCode);
                Assert.AreEqual(result, await newHost.WaitForAsync<TurnFinished>(guard.Token));
                Assert.IsFalse(newHost.Events.Reader.TryRead(out _));
                Assert.IsFalse(backendStarted.Task.IsCompleted);
                Assert.IsFalse(oldTurn.IsCompleted);

                await foreach (var entry in store.ReadHistoryAsync(metadata.Id, cancellationToken: guard.Token))
                {
                    Assert.AreNotEqual(result.TurnId, entry.Record.TurnId);
                }
            }
            finally
            {
                cleanup.TrySetResult();
            }

            await Assert.ThrowsExactlyAsync<SessionOwnershipException>(() => oldTurn);
            var next = await newSession.RunTurnAsync(request, guard.Token);
            Assert.AreEqual(TurnStatus.Completed, next.Status);
            Assert.IsTrue(backendStarted.Task.IsCompleted);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [TestMethod]
    [DataRow(ToolEffect.Read, 2)]
    [DataRow(ToolEffect.Edit, 1)]
    [DataRow(ToolEffect.Process, 1)]
    [DataRow(ToolEffect.Opaque, 1)]
    public async Task ReadRetriesTransientFailureWithoutRepeatingApproval(ToolEffect effect, int expectedCalls)
    {
        using var guard = new CancellationTokenSource(TestTimeout);
        var root = Directory.CreateTempSubdirectory("parley-retry-");
        try
        {
            var store = new FileSessionStore(root.FullName, ConsoleFileSystem.Instance);
            var snapshot = new SessionCapabilitySnapshot(["inspect"], []);
            var create = new SessionCreateRequest(root.FullName, "test", snapshot);
            var metadata = await store.CreateAsync(create, guard.Token);
            var locks = new OperatingSystemSessionFileLocks();
            var project = new ProjectSessionStore(store, locks);
            await using var owner = await project.AcquireAsync(metadata.Id, guard.Token);
            var runtime = new RetryTool(effect);
            var registry = new ToolRegistry(runtime);
            var policy = new SessionToolPolicy(owner, registry, runtime);
            var sink = new ApprovingSink();
            var call = new ToolCall("test", "inspect", "{}");

            var result = await policy.DispatchAsync(call, (PermissionMode.Manual, sink), guard.Token);

            Assert.AreEqual(expectedCalls, runtime.Attempts);
            Assert.AreEqual(1, sink.Approvals);
            Assert.AreEqual(effect != ToolEffect.Read, result.IsError);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [TestMethod]
    [DataRow(HttpStatusCode.ServiceUnavailable, TurnStatus.Completed, 2)]
    [DataRow(HttpStatusCode.TooManyRequests, TurnStatus.RateLimited, 1)]
    public async Task ModelRetriesTransientStatusButReturnsRateLimit(HttpStatusCode initial, TurnStatus expected, int count)
    {
        using var guard = new CancellationTokenSource(TestTimeout);
        using var handler = new ResponseSequence(initial);
        using var client = new HttpClient(handler);
        var endpoint = new Uri("https://example.invalid/v1");
        var options = new OpenAiCompatibleOptions(endpoint, "test");
        var backend = new OpenAiCompatibleBackend(options, client);
        var host = new Host();
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), ".");
        var request = new TurnRequest("prompt", context);

        var result = await session.RunTurnAsync(request, guard.Token);

        Assert.AreEqual(expected, result.Status);
        Assert.AreEqual(count, handler.Requests);
    }

    [TestMethod]
    public async Task ModelDoesNotRetryAfterPublishingAnyPartOfTheRound()
    {
        using var guard = new CancellationTokenSource(TestTimeout);
        using var handler = new InterruptedResponse();
        using var client = new HttpClient(handler);
        var endpoint = new Uri("https://example.invalid/v1");
        var options = new OpenAiCompatibleOptions(endpoint, "test");
        var backend = new OpenAiCompatibleBackend(options, client);
        var host = new Host();
        await using var session = new AgentSession(backend, host);
        var context = new SessionContext(Guid.NewGuid(), ".");
        var request = new TurnRequest("prompt", context);

        var result = await session.RunTurnAsync(request, guard.Token);

        Assert.AreEqual(TurnStatus.Failed, result.Status);
        Assert.AreEqual("openai_transport", result.ErrorCode);
        Assert.AreEqual(1, handler.Requests);
        await host.WaitForAsync<TurnStarted>(guard.Token);
        var received = await host.WaitForAsync<BackendEventReceived>(guard.Token);
        Assert.AreEqual(new TextDelta("partial"), received.Event);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Backend(Func<IAgentSink, CancellationToken, Task> run) : IAgentBackend
    {
        public Task RunTurnAsync(TurnRequest request, IAgentSink sink, CancellationToken token) => run(sink, token);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Host : ISessionHost
    {
        internal Channel<SessionEvent> Events { get; } = Channel.CreateUnbounded<SessionEvent>();
        internal bool WaitForApproval { get; init; }

        public ValueTask PublishAsync(SessionEvent message) => Events.Writer.WriteAsync(message);

        public async ValueTask<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken token)
        {
            if (WaitForApproval)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            return new ApprovalDecision(true);
        }

        internal async Task<T> WaitForAsync<T>(CancellationToken token) where T : SessionEvent
        {
            var message = await Events.Reader.ReadAsync(token);
            Assert.IsInstanceOfType<T>(message);
            return (T)message;
        }
    }

    private sealed class RetryTool(ToolEffect effect) : IToolProvider, IBoundedToolExecutor
    {
        public IReadOnlyList<ToolDefinition> Tools { get; } =
            [new("inspect", "Inspect.", "{}") { Effect = effect }];

        internal int Attempts { get; private set; }

        public bool ValidateArguments(ToolCall call) => true;

        public ValueTask<ToolCompleted> ExecuteAsync(BoundedToolInvocation invocation, CancellationToken token)
        {
            if (++Attempts == 1)
            {
                throw new TransientToolException("Temporary failure.");
            }

            var response = new ToolCompleted(invocation.Call.Id, "ok");
            return ValueTask.FromResult(response);
        }
    }

    private sealed class ApprovingSink : IAgentSink
    {
        internal int Approvals { get; private set; }

        public ValueTask PublishAsync(BackendEvent message, CancellationToken token) => ValueTask.CompletedTask;

        public ValueTask<ApprovalDecision> RequestApprovalAsync(ToolCall call, CancellationToken token)
        {
            Approvals++;
            var approval = new ApprovalDecision(true);
            return ValueTask.FromResult(approval);
        }
    }

    private sealed class InterruptedResponse : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            var stream = new PartialResponseStream();
            var content = new StreamContent(stream);
            var mediaType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            content.Headers.ContentType = mediaType;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            return Task.FromResult(response);
        }
    }

    private sealed class PartialResponseStream() : MemoryStream(Prefix())
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position == Length)
            {
                throw new IOException("The connection closed.");
            }

            return base.ReadAsync(buffer, token);
        }

        private static byte[] Prefix() =>
            Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n");
    }

    private sealed class ResponseSequence(HttpStatusCode initial) : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var status = ++Requests == 1 ? initial : HttpStatusCode.OK;
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent("""{"choices":[{"delta":{"content":"complete"},"finish_reason":"stop"}]}""")
            };
            return Task.FromResult(response);
        }
    }
}
