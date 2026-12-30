using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.PersonalDot
{
    public sealed class DotWorkspace
    {
        private readonly IDotWorkspaceStore _store;
        private readonly IDotRelayTransport _relay;

        public DotWorkspace(IDotWorkspaceStore store, IDotRelayTransport relay)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _relay = relay ?? throw new ArgumentNullException(nameof(relay));
        }

        public async ValueTask<DotWorkspaceState> SendAsync(DotSubmission submission, CancellationToken cancellationToken)
        {
            DotBounds.Require(submission is not null);
            DotBounds.Request(submission!.Request);
            var identity = submission.Request.Identity;
            DotBounds.Connection(submission.Connection, identity.Scope);
            cancellationToken.ThrowIfCancellationRequested();
            await using var lease = await _store.OpenAsync(identity.Scope, cancellationToken).ConfigureAwait(false);
            var state = await ReadAuthorizedAsync(lease, new DotPoll(submission.Connection, new DotCursor(identity.Scope, 0)), cancellationToken).ConfigureAwait(false);
            if (state.Current is { State: not DotDeliveryState.ReplyReceived })
                throw new DotRelayException(DotRelayFailure.Busy);
            if (state.Attempts.Count >= DotBounds.MaxAttempts || state.Events.Count >= DotBounds.MaxEvents)
                throw new DotRelayException(DotRelayFailure.Capacity);
            for (var i = 0; i < state.Attempts.Count; i++)
            {
                var previous = state.Attempts[i].Request.Identity;
                if (previous.RequestId == identity.RequestId || previous.AttemptId == identity.AttemptId)
                    throw new DotRelayException(DotRelayFailure.Conflict);
            }
            var attempts = new List<DotAttempt>(state.Attempts) { new(submission.Request, null, DotDeliveryState.Uncertain) };
            var reserved = Next(state, attempts, state.Events);
            await CommitAsync(lease, new DotWorkspaceChange(state.Revision, reserved), cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var receipt = await _relay.EnqueueAsync(submission, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                DotBounds.Receipt(receipt, identity);
                attempts[attempts.Count - 1] = new DotAttempt(submission.Request, receipt, DotDeliveryState.RelayAccepted);
                var accepted = Next(reserved, attempts, reserved.Events);
                await CommitAsync(lease, new DotWorkspaceChange(reserved.Revision, accepted), cancellationToken).ConfigureAwait(false);
                return accepted;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                throw new DotRelayException(DotRelayFailure.Uncertain);
            }
        }

        public async ValueTask<DotWorkspaceState> RefreshAsync(DotPoll poll, CancellationToken cancellationToken)
        {
            DotBounds.Require(poll is not null);
            DotBounds.Cursor(poll!.Cursor);
            DotBounds.Connection(poll.Connection, poll.Cursor.Scope);
            cancellationToken.ThrowIfCancellationRequested();
            await using var lease = await _store.OpenAsync(poll.Cursor.Scope, cancellationToken).ConfigureAwait(false);
            var state = await ReadAuthorizedAsync(lease, poll, cancellationToken).ConfigureAwait(false);
            if (state.Cursor != poll.Cursor)
                throw new DotRelayException(DotRelayFailure.Conflict);
            if (state.Current is not { } attempt || attempt.State == DotDeliveryState.ReplyReceived)
                return state;
            cancellationToken.ThrowIfCancellationRequested();
            var page = await _relay.ReadEventsAsync(poll, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (page is null || page.After != state.Cursor)
                throw new DotRelayException(DotRelayFailure.InvalidResponse);
            if (page.Events.Count == 0)
                return state;
            if (page.Events.Count > DotBounds.MaxEvents - state.Events.Count)
                throw new DotRelayException(DotRelayFailure.Capacity);
            var next = Ingest(state, page, attempt);
            for (var i = 0; i < page.Events.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await lease.ContainsArchivedEventAsync(page.Events[i].EventId, cancellationToken).ConfigureAwait(false))
                    throw new DotRelayException(DotRelayFailure.InvalidResponse);
            }
            cancellationToken.ThrowIfCancellationRequested();
            await CommitAsync(lease, new DotWorkspaceChange(state.Revision, next), cancellationToken).ConfigureAwait(false);
            return next;
        }

        public async ValueTask<DotWorkspaceState> ArchiveAsync(DotArchiveRequest request, CancellationToken cancellationToken)
        {
            if (request is null || request.Current is null)
                throw new DotRelayException(DotRelayFailure.InvalidInput);
            var poll = request.Current;
            DotBounds.Cursor(poll.Cursor);
            DotBounds.Connection(poll.Connection, poll.Cursor.Scope);
            cancellationToken.ThrowIfCancellationRequested();
            await using var lease = await _store.OpenAsync(poll.Cursor.Scope, cancellationToken).ConfigureAwait(false);
            var state = await ReadAuthorizedAsync(lease, poll, cancellationToken).ConfigureAwait(false);
            if (state.Cursor != poll.Cursor)
                throw new DotRelayException(DotRelayFailure.Conflict);
            if (request.ThroughSequence <= state.ArchivedThrough || request.ThroughSequence > state.Cursor.Sequence)
                throw new DotRelayException(DotRelayFailure.InvalidInput);
            var count = (int)(request.ThroughSequence - state.ArchivedThrough);
            var prefix = new List<DotEvent>(count);
            var suffix = new List<DotEvent>(state.Events.Count - count);
            for (var i = 0; i < state.Events.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (i < count ? prefix : suffix).Add(state.Events[i]);
            }
            var descriptor = state.Descriptor with { Revision = Guid.NewGuid(), ArchivedThrough = request.ThroughSequence };
            var next = new DotWorkspaceState(descriptor, state.Attempts, suffix);
            var archive = new DotWorkspaceArchive(new DotWorkspaceChange(state.Revision, next), prefix);
            cancellationToken.ThrowIfCancellationRequested();
            if (!await lease.ArchiveAsync(archive, cancellationToken).ConfigureAwait(false))
                throw new DotRelayException(DotRelayFailure.Conflict);
            cancellationToken.ThrowIfCancellationRequested();
            return next;
        }

        private static DotWorkspaceState Ingest(DotWorkspaceState state, DotEventPage page, DotAttempt attempt)
        {
            var events = new List<DotEvent>(state.Events);
            var attempts = new List<DotAttempt>(state.Attempts);
            var identity = attempt.Request.Identity;
            DotEvent? reply = null;
            for (var i = 0; i < page.Events.Count; i++)
            {
                var item = page.Events[i];
                if (reply is not null || item.Identity != identity || state.Cursor.Sequence > long.MaxValue - i - 1 ||
                    item.Sequence != state.Cursor.Sequence + i + 1)
                    throw new DotRelayException(DotRelayFailure.InvalidResponse);
                events.Add(item);
                if (item.Kind == DotEventKind.Reply) reply = item;
            }
            if (reply is not null)
                attempts[attempts.Count - 1] = attempt with { State = DotDeliveryState.ReplyReceived, Reply = reply };
            try { return Next(state, attempts, events); }
            catch (DotRelayException) { throw new DotRelayException(DotRelayFailure.InvalidResponse); }
        }

        private static DotWorkspaceState Next(DotWorkspaceState state, IReadOnlyList<DotAttempt> attempts, IReadOnlyList<DotEvent> events) =>
            new(state.Descriptor with { Revision = Guid.NewGuid() }, attempts, events);

        private static async ValueTask<DotWorkspaceState> ReadAuthorizedAsync(IDotWorkspaceLease lease, DotPoll poll, CancellationToken token)
        {
            var state = await lease.ReadAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (state is null || state.Scope != poll.Cursor.Scope || state.Connection != poll.Connection)
                throw new DotRelayException(DotRelayFailure.AuthorityLost);
            return state;
        }

        private static async ValueTask CommitAsync(IDotWorkspaceLease lease, DotWorkspaceChange change, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!await lease.CompareExchangeAsync(change, token).ConfigureAwait(false))
                throw new DotRelayException(DotRelayFailure.Conflict);
            token.ThrowIfCancellationRequested();
        }
    }
}
