using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.Core.PersonalDot;

namespace Parley.Core.Tests.PersonalDot;

[TestClass]
public sealed class DotWorkspaceTests
{
    [TestMethod]
    public async Task AcceptedReceiptIsNotAReplyAndOnlyExactEventCommitsCursor()
    {
        var fixture = new Fixture();
        var request = fixture.Request();
        var workspace = fixture.Workspace;
        var accepted = await workspace.SendAsync(request, default);
        Assert.AreEqual(DotDeliveryState.RelayAccepted, accepted.Current!.State);
        Assert.AreEqual(0, accepted.Events.Count);
        var cursor = accepted.Cursor;
        fixture.Relay.Events = new DotEventPage(cursor, [fixture.Event(request, 1, DotEventKind.Progress), fixture.Event(request, 2, DotEventKind.Reply)]);
        var replied = await workspace.RefreshAsync(new DotPoll(fixture.Connection, cursor), default);
        Assert.AreEqual(DotDeliveryState.ReplyReceived, replied.Current!.State);
        Assert.AreEqual(2L, replied.Cursor.Sequence);
        Assert.AreEqual(2, replied.Events.Count);
        Assert.AreEqual(replied, fixture.Store.State);
        var next = await workspace.SendAsync(fixture.Request(), default);
        Assert.AreEqual(2, next.Attempts.Count);
        Assert.AreEqual(2L, next.Cursor.Sequence);
    }

    [TestMethod]
    public async Task UncertainDeliveryRemainsDurableAcrossRestartWithoutRetryAndCanReceiveActualReply()
    {
        var fixture = new Fixture();
        var request = fixture.Request();
        fixture.Relay.FailSend = true;
        await Fails(DotRelayFailure.Uncertain, () => fixture.Workspace.SendAsync(request, default).AsTask());
        Assert.AreEqual(DotDeliveryState.Uncertain, fixture.Store.State.Current!.State);
        Assert.IsNull(fixture.Store.State.Current.Receipt);
        Assert.AreEqual(1, fixture.Relay.Sends);
        var restarted = new DotWorkspace(fixture.Store, fixture.Relay);
        await Fails(DotRelayFailure.Busy, () => restarted.SendAsync(request, default).AsTask());
        await Fails(DotRelayFailure.Busy, () => restarted.SendAsync(fixture.Request(), default).AsTask());
        Assert.AreEqual(1, fixture.Relay.Sends);
        fixture.Relay.Events = new DotEventPage(fixture.Store.State.Cursor, [fixture.Event(request, 1, DotEventKind.Reply)]);
        var replied = await restarted.RefreshAsync(new DotPoll(fixture.Connection, fixture.Store.State.Cursor), default);
        Assert.AreEqual(DotDeliveryState.ReplyReceived, replied.Current!.State);
        Assert.IsNull(replied.Current.Receipt);
    }

    [TestMethod]
    public async Task CancellationAndReceiptCommitConflictNeverRepeatAReservedSend()
    {
        var fixture = new Fixture();
        var request = fixture.Request();
        using var cancel = new CancellationTokenSource();
        fixture.Relay.OnSend = () => cancel.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => fixture.Workspace.SendAsync(request, cancel.Token).AsTask());
        Assert.AreEqual(DotDeliveryState.Uncertain, fixture.Store.State.Current!.State);
        Assert.AreEqual(1, fixture.Relay.Sends);
        var other = new Fixture();
        other.Relay.OnSend = () => other.Store.RejectNext = true;
        await Fails(DotRelayFailure.Uncertain, () => other.Workspace.SendAsync(other.Request(), default).AsTask());
        Assert.AreEqual(DotDeliveryState.Uncertain, other.Store.State.Current!.State);
        Assert.AreEqual(1, other.Relay.Sends);
    }

    [TestMethod]
    public async Task StateMismatchCannotSendAndFailedReservationDoesNotInvokeTransport()
    {
        var fixture = new Fixture();
        var request = fixture.Request();
        var stale = request with { Connection = fixture.Connection with { RelayEndpoint = new Uri("https://other.invalid/v1/") } };
        await Fails(DotRelayFailure.AuthorityLost, () => fixture.Workspace.SendAsync(stale, default).AsTask());
        var changedHeader = request with { Connection = fixture.Connection with { BearerHeaderName = "Fixture-Authorization" } };
        await Fails(DotRelayFailure.AuthorityLost, () => fixture.Workspace.SendAsync(changedHeader, default).AsTask());
        fixture.Store.RejectNext = true;
        await Fails(DotRelayFailure.Conflict, () => fixture.Workspace.SendAsync(request, default).AsTask());
        Assert.AreEqual(0, fixture.Relay.Sends);
        Assert.AreEqual(0, fixture.Store.State.Attempts.Count);
    }

    [TestMethod]
    public async Task WholeEventPageFailsAtomicallyOnGapWrongAttemptDuplicateOrAfterReply()
    {
        var fixture = new Fixture();
        var request = fixture.Request();
        var accepted = await fixture.Workspace.SendAsync(request, default);
        var first = fixture.Event(request, 1, DotEventKind.Progress);
        var second = fixture.Event(request, 2, DotEventKind.Reply);
        DotEvent[][] invalid =
        [
            [first, second with { Sequence = 3 }],
            [first, second with { Identity = fixture.Request().Request.Identity }],
            [first, second with { EventId = first.EventId }],
            [first with { Kind = DotEventKind.Reply }, second]
        ];
        for (var i = 0; i < invalid.Length; i++)
        {
            fixture.Relay.Events = new DotEventPage(accepted.Cursor, invalid[i]);
            await Fails(DotRelayFailure.InvalidResponse, () => fixture.Workspace.RefreshAsync(new DotPoll(fixture.Connection, accepted.Cursor), default).AsTask());
            Assert.AreSame(accepted, fixture.Store.State);
        }
        fixture.Relay.Events = new DotEventPage(accepted.Cursor, [first, second]);
        fixture.Store.RejectNext = true;
        await Fails(DotRelayFailure.Conflict, () => fixture.Workspace.RefreshAsync(new DotPoll(fixture.Connection, accepted.Cursor), default).AsTask());
        Assert.AreSame(accepted, fixture.Store.State);
        var saved = await fixture.Workspace.RefreshAsync(new DotPoll(fixture.Connection, accepted.Cursor), default);
        Assert.AreEqual(2L, saved.Cursor.Sequence);
        await Fails(DotRelayFailure.Conflict, () => fixture.Workspace.RefreshAsync(new DotPoll(fixture.Connection, accepted.Cursor), default).AsTask());
    }

    [TestMethod]
    public async Task ConcurrentSendInOneConversationDoesNotBlockDifferentConversation()
    {
        var first = new Fixture();
        var second = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Relay.WaitSend = async () => { entered.TrySetResult(); await proceed.Task; };
        var pending = first.Workspace.SendAsync(first.Request(), default).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var competing = first.Workspace.SendAsync(first.Request(), default).AsTask();
        try
        {
            var other = await second.Workspace.SendAsync(second.Request(), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(DotDeliveryState.RelayAccepted, other.Current!.State);
            Assert.AreEqual(1, first.Relay.Sends);
            Assert.IsFalse(competing.IsCompleted);
        }
        finally { proceed.TrySetResult(); }
        await pending;
        await Fails(DotRelayFailure.Busy, () => competing);
        Assert.AreEqual(1, first.Relay.Sends);
    }

    [TestMethod]
    public async Task ReportGraphUsesOnlyExactBoundedEvidenceAndDefensiveCopies()
    {
        var fixture = new Fixture();
        var request = fixture.Request();
        var accepted = await fixture.Workspace.SendAsync(request, default);
        var root = Guid.NewGuid();
        var child = Guid.NewGuid();
        var list = new[] { new DotTaskNode(root, null, "Reported parent", DotTaskStatus.Running), new DotTaskNode(child, root, "Reported child", DotTaskStatus.Completed) };
        var report = new DotTaskReport(list);
        list[1] = list[1] with { ParentId = child };
        fixture.Relay.Events = new DotEventPage(accepted.Cursor, [new DotEvent(request.Request.Identity, Guid.NewGuid(), 1) { Kind = DotEventKind.Report, Report = new DotTaskReport(list) }]);
        await Fails(DotRelayFailure.InvalidResponse, () => fixture.Workspace.RefreshAsync(new DotPoll(fixture.Connection, accepted.Cursor), default).AsTask());
        Assert.AreSame(accepted, fixture.Store.State);
        fixture.Relay.Events = new DotEventPage(accepted.Cursor, [new DotEvent(request.Request.Identity, Guid.NewGuid(), 1) { Kind = DotEventKind.Report, Report = report }]);
        var state = await fixture.Workspace.RefreshAsync(new DotPoll(fixture.Connection, accepted.Cursor), default);
        Assert.AreEqual(root, state.Events[0].Report!.Nodes[1].ParentId);
        Assert.AreEqual(DotDeliveryState.RelayAccepted, state.Current!.State);
    }

    [TestMethod]
    public async Task CapacityCanArchiveExactActivePrefixThenIngestProgressAndTerminalWithoutReplay()
    {
        var fixture = new Fixture();
        var request = fixture.Request();
        var state = await fixture.Workspace.SendAsync(request, default);
        var original = new List<DotEvent>();
        for (var start = 1; start <= 255; start += 32)
        {
            var items = new List<DotEvent>();
            for (var i = start; i <= 255 && i < start + 32; i++) items.Add(fixture.Event(request, i, DotEventKind.Progress));
            original.AddRange(items);
            fixture.Relay.Events = new DotEventPage(state.Cursor, items);
            state = await fixture.Workspace.RefreshAsync(new DotPoll(fixture.Connection, state.Cursor), default);
        }
        Assert.AreEqual(255L, state.Cursor.Sequence);
        var cursor = state.Cursor;
        var progress = fixture.Event(request, 256, DotEventKind.Progress);
        var reply = fixture.Event(request, 257, DotEventKind.Reply);
        fixture.Relay.Events = new DotEventPage(cursor, [progress, reply]);
        await Fails(DotRelayFailure.Capacity, () => fixture.Workspace.RefreshAsync(new DotPoll(fixture.Connection, cursor), default).AsTask());
        Assert.AreSame(state, fixture.Store.State);
        var archive = new DotArchiveRequest(new DotPoll(fixture.Connection, cursor), 200);
        fixture.Store.RejectNext = true;
        await Fails(DotRelayFailure.Conflict, () => fixture.Workspace.ArchiveAsync(archive, default).AsTask());
        Assert.AreSame(state, fixture.Store.State);
        Assert.AreEqual(0, fixture.Store.Archived.Count);
        var compact = await fixture.Workspace.ArchiveAsync(archive, default);
        Assert.AreEqual(200, fixture.Store.Archived.Count);
        CollectionAssert.AreEqual(original.GetRange(0, 200).ToArray(), fixture.Store.Archived.ToArray());
        Assert.AreEqual(cursor, compact.Cursor);
        Assert.AreEqual(200L, compact.ArchivedThrough);
        Assert.AreEqual(DotDeliveryState.RelayAccepted, compact.Current!.State);
        Assert.AreEqual(1, fixture.Relay.Sends);
        fixture.Relay.Events = new DotEventPage(cursor, [progress with { EventId = original[0].EventId }, reply]);
        await Fails(DotRelayFailure.InvalidResponse, () => fixture.Workspace.RefreshAsync(new DotPoll(fixture.Connection, cursor), default).AsTask());
        Assert.AreSame(compact, fixture.Store.State);
        fixture.Relay.Events = new DotEventPage(cursor, [progress, reply]);
        var finished = await fixture.Workspace.RefreshAsync(new DotPoll(fixture.Connection, cursor), default);
        Assert.AreEqual(257L, finished.Cursor.Sequence);
        Assert.AreEqual(DotDeliveryState.ReplyReceived, finished.Current!.State);
        Assert.AreEqual(reply, finished.Current.Reply);
        var archivedReply = await fixture.Workspace.ArchiveAsync(new DotArchiveRequest(new DotPoll(fixture.Connection, finished.Cursor), 257), default);
        Assert.AreEqual(0, archivedReply.Events.Count);
        Assert.AreEqual(reply, archivedReply.Current!.Reply);
        Assert.AreEqual(257, fixture.Store.Archived.Count);
        var next = await fixture.Workspace.SendAsync(fixture.Request(), default);
        Assert.AreEqual(2, next.Attempts.Count);
        Assert.AreEqual(257L, next.Cursor.Sequence);
        Assert.AreEqual(2, fixture.Relay.Sends);
    }

    private static async Task Fails(DotRelayFailure expected, Func<Task> operation)
    {
        var error = await Assert.ThrowsExactlyAsync<DotRelayException>(operation);
        Assert.AreEqual(expected, error.Failure);
    }

    private sealed class Fixture
    {
        public Fixture()
        {
            Scope = new DotScope(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            Connection = new DotConnection(Scope.ConnectionRevision, new Uri("https://relay.invalid/v1/"), "test-ref");
            Store = new Store(DotWorkspaceState.Create(Scope, Connection));
            Workspace = new DotWorkspace(Store, Relay);
        }
        public DotScope Scope { get; }
        public DotConnection Connection { get; }
        public Relay Relay { get; } = new();
        public Store Store { get; }
        public DotWorkspace Workspace { get; }
        public DotSubmission Request() => new(Connection, new DotRequest(new DotIdentity(Scope, Guid.NewGuid(), Guid.NewGuid()), "Synthetic request"));
        public DotEvent Event(DotSubmission request, long seq, DotEventKind kind) => new(request.Request.Identity, Guid.NewGuid(), seq) { Kind = kind, Text = "Reported evidence" };
    }

    private sealed class Store(DotWorkspaceState initial) : IDotWorkspaceStore
    {
        private readonly SemaphoreSlim _gate = new(1);
        public DotWorkspaceState State { get; private set; } = initial;
        public bool RejectNext { get; set; }
        public List<DotEvent> Archived { get; } = [];
        public async ValueTask<IDotWorkspaceLease> OpenAsync(DotScope scope, CancellationToken token)
        {
            await _gate.WaitAsync(token);
            return new Lease(this);
        }
        private sealed class Lease(Store owner) : IDotWorkspaceLease
        {
            public ValueTask<DotWorkspaceState> ReadAsync(CancellationToken token) => ValueTask.FromResult(owner.State);
            public ValueTask<bool> CompareExchangeAsync(DotWorkspaceChange change, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (owner.RejectNext || owner.State.Revision != change.ExpectedRevision)
                {
                    owner.RejectNext = false;
                    return ValueTask.FromResult(false);
                }
                owner.State = change.Next;
                return ValueTask.FromResult(true);
            }
            public ValueTask<bool> ContainsArchivedEventAsync(Guid eventId, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                return ValueTask.FromResult(owner.Archived.Exists(item => item.EventId == eventId));
            }
            public ValueTask<bool> ArchiveAsync(DotWorkspaceArchive archive, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (owner.RejectNext || owner.State.Revision != archive.Change.ExpectedRevision)
                {
                    owner.RejectNext = false;
                    return ValueTask.FromResult(false);
                }
                owner.Archived.AddRange(archive.Prefix);
                owner.State = archive.Change.Next;
                return ValueTask.FromResult(true);
            }
            public ValueTask DisposeAsync() { owner._gate.Release(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class Relay : IDotRelayTransport
    {
        public int Sends { get; private set; }
        public bool FailSend { get; set; }
        public Action? OnSend { get; set; }
        public Func<Task>? WaitSend { get; set; }
        public DotEventPage? Events { get; set; }
        public async ValueTask<DotDeliveryReceipt> EnqueueAsync(DotSubmission submission, CancellationToken token)
        {
            Sends++;
            OnSend?.Invoke();
            if (WaitSend is { } wait) await wait();
            if (FailSend) throw new InvalidOperationException("untrusted diagnostic");
            return new(submission.Request.Identity, Guid.NewGuid());
        }
        public ValueTask<DotEventPage> ReadEventsAsync(DotPoll poll, CancellationToken token) => ValueTask.FromResult(Events ?? new DotEventPage(poll.Cursor, []));
    }
}
