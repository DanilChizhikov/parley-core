using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;

namespace Parley.Core.Tests;

[TestClass]
public sealed class AgentSessionTests
{
    private static readonly SessionContext Context = new(Guid.NewGuid(), "/project");
    private static readonly TurnRequest Request = new("hello", Context);
    private static readonly ToolCall Call = new("one", "inspect", "{}");

    [TestMethod]
    public async Task StreamsInOrderAndReturnsHostDecisionBeforeCompleting()
    {
        var host = new RecordingHost();
        var backend = new TestBackend(async (sink, token) =>
        {
            var delta = new TextDelta("first");
            await sink.PublishAsync(delta, token);
            var decision = await sink.RequestApprovalAsync(Call, token);
            decision.Should().Be(host.Decision);
            var result = new ToolCompleted(Call.Id, "done");
            await sink.PublishAsync(result, token);
        });

        await using var session = new AgentSession(backend, host);
        var result = await session.RunTurnAsync(Request, CancellationToken.None);

        host.Events.Should().Equal(
            new TurnStarted(result.TurnId, Context),
            new BackendEventReceived(result.TurnId, new TextDelta("first")),
            new ApprovalRequested(result.TurnId, Call),
            new ApprovalSettled(result.TurnId, Call.Id, ApprovalOutcome.Allowed),
            new BackendEventReceived(result.TurnId, new ToolCompleted(Call.Id, "done")),
            new TurnFinished(result.TurnId, TurnStatus.Completed));
    }

    [TestMethod]
    public async Task CancellationSettlesOutstandingApprovalBeforeTerminalEvent()
    {
        var host = new RecordingHost { WaitForApproval = true };
        var backend = new TestBackend(async (sink, token) => await sink.RequestApprovalAsync(Call, token));
        await using var session = new AgentSession(backend, host);
        using var cancellation = new CancellationTokenSource();
        var turn = session.RunTurnAsync(Request, cancellation.Token);
        var timeout = TimeSpan.FromSeconds(5);
        await host.ApprovalStarted.Task.WaitAsync(timeout);

        cancellation.Cancel();
        var result = await turn.WaitAsync(timeout);
        host.PendingApproval.SetResult(host.Decision);

        host.Events.Should().Equal(
            new TurnStarted(result.TurnId, Context),
            new ApprovalRequested(result.TurnId, Call),
            new ApprovalSettled(result.TurnId, Call.Id, ApprovalOutcome.Cancelled),
            new TurnFinished(result.TurnId, TurnStatus.Cancelled));
    }

    [TestMethod]
    public async Task BackendFailureProducesOneTerminalEventWithoutLeakingExceptionDetails()
    {
        var host = new RecordingHost();
        var backend = Substitute.For<IAgentBackend>();
        var failure = new InvalidOperationException("internal details");
        var failedTurn = Task.FromException(failure);
        backend.RunTurnAsync(Request, Arg.Any<IAgentSink>(), Arg.Any<CancellationToken>()).Returns(failedTurn);
        await using var session = new AgentSession(backend, host);

        var result = await session.RunTurnAsync(Request, CancellationToken.None);

        host.Events.Should().Equal(
            new TurnStarted(result.TurnId, Context),
            new TurnFinished(result.TurnId, TurnStatus.Failed, "backend_failure"));
    }

    [TestMethod]
    public async Task ConcurrentTurnIsRejectedAndDisposalWaitsForBackendCleanup()
    {
        var host = new RecordingHost { WaitForApproval = true };
        var backend = new TestBackend(async (sink, token) => await sink.RequestApprovalAsync(Call, token));
        var session = new AgentSession(backend, host);
        var turn = session.RunTurnAsync(Request, CancellationToken.None);
        var timeout = TimeSpan.FromSeconds(5);
        await host.ApprovalStarted.Task.WaitAsync(timeout);

        var startAnotherTurn = () => session.RunTurnAsync(Request, CancellationToken.None);
        await startAnotherTurn.Should().ThrowAsync<InvalidOperationException>();

        var disposal = session.DisposeAsync().AsTask();
        await disposal.WaitAsync(timeout);
        await session.DisposeAsync();
        var result = await turn.WaitAsync(timeout);
        host.PendingApproval.SetResult(host.Decision);

        backend.DisposeCount.Should().Be(1);
        result.Status.Should().Be(TurnStatus.Cancelled);
        host.Events.OfType<TurnFinished>().Should().ContainSingle().Which.Should().Be(result);
        await startAnotherTurn.Should().ThrowAsync<ObjectDisposedException>();
    }

    [TestMethod]
    [DataRow("completed", TurnStatus.Completed)]
    [DataRow("disabled", TurnStatus.Completed)]
    [DataRow("cancelled", TurnStatus.Cancelled)]
    [DataRow("failed", TurnStatus.Failed)]
    public async Task FinalAnswerIsPublishedOnlyWithCompletedTurn(string scenario, TurnStatus status)
    {
        using var cancellation = new CancellationTokenSource();
        var backend = new TestBackend(async (sink, token) =>
        {
            var answer = new FinalAnswerCompleted("answer");
            await sink.PublishAsync(answer, token);
            if (scenario == "cancelled")
            {
                cancellation.Cancel();
            }
            else if (scenario == "failed")
            {
                throw new AgentBackendException("test_failure", "fixture failed");
            }
        });
        var host = new RecordingHost();
        await using var session = new AgentSession(backend, host);
        var request = Request with { ReportFinalAnswer = scenario != "disabled" };

        var result = await session.RunTurnAsync(request, cancellation.Token);

        result.Status.Should().Be(status);
        var answers = host.Events.OfType<BackendEventReceived>().Where(item => item.Event is FinalAnswerCompleted);
        if (scenario == "completed")
        {
            answers.Should().ContainSingle();
            host.Events[^2].Should().Be(new BackendEventReceived(result.TurnId, new FinalAnswerCompleted("answer")));
        }
        else
        {
            answers.Should().BeEmpty();
        }
        host.Events[^1].Should().Be(result);
    }

    private sealed class TestBackend(Func<IAgentSink, CancellationToken, Task> run) : IAgentBackend
    {
        public int DisposeCount { get; private set; }

        public Task RunTurnAsync(TurnRequest request, IAgentSink sink, CancellationToken cancellationToken)
        {
            return run(sink, cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingHost : ISessionHost
    {
        public List<SessionEvent> Events { get; } = [];

        public ApprovalDecision Decision { get; } = new(true, "{\"scope\":\"current\"}");

        public TaskCompletionSource ApprovalStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<ApprovalDecision> PendingApproval { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool WaitForApproval { get; init; }

        public ValueTask PublishAsync(SessionEvent message)
        {
            Events.Add(message);
            return ValueTask.CompletedTask;
        }

        public ValueTask<ApprovalDecision> RequestApprovalAsync(
            ApprovalRequest request,
            CancellationToken cancellationToken)
        {
            ApprovalStarted.TrySetResult();
            return WaitForApproval
                ? new ValueTask<ApprovalDecision>(PendingApproval.Task)
                : ValueTask.FromResult(Decision);
        }
    }
}
