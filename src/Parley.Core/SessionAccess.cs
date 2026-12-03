using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public sealed class SessionAccess : IAsyncDisposable
    {
        private readonly ProjectSessionStore _project;
        private readonly ISessionStore _store;
        private readonly IDisposable? _owner;
        private readonly object _disposalLock = new();
        private volatile Task? _disposal;
        private volatile bool _ownershipLost;

        internal SessionAccess(ProjectSessionStore project, ISessionStore store, State state)
        {
            _project = project;
            _store = store;
            _owner = state.Owner;
            Metadata = state.Metadata;
            ActiveLease = state.ActiveLease;
        }

        public SessionMetadata Metadata { get; }

        public SessionLeaseInfo? ActiveLease { get; }

        public bool IsWritable => _owner is not null && _disposal is null && !_ownershipLost;

        public SessionBinding CreateBinding()
        {
            var bound = new BoundSessionStore(this);
            return new SessionBinding(bound, Metadata);
        }

        public ValueTask EnsureWritableAsync(CancellationToken cancellationToken = default) =>
            _project.EnsureWritableAsync(this, cancellationToken);

        public IAsyncEnumerable<SessionHistoryEntry> ReadHistoryAsync(
            long position = 0, CancellationToken cancellationToken = default) =>
            _store.ReadHistoryAsync(Metadata.Id, position, cancellationToken);

        public ValueTask DisposeAsync()
        {
            if (_owner is null || ActiveLease is null)
            {
                return default;
            }

            lock (_disposalLock)
            {
                _disposal ??= _project.ReleaseAsync(ActiveLease, _owner);
                return new ValueTask(_disposal);
            }
        }

        internal void ThrowIfReadOnly()
        {
            if (!IsWritable)
            {
                throw new SessionOwnershipException();
            }
        }

        internal void Invalidate() => _ownershipLost = true;

        internal sealed record State(SessionMetadata Metadata, SessionLeaseInfo? ActiveLease, IDisposable? Owner);

        internal sealed class BoundSessionStore : ISessionStore
        {
            public BoundSessionStore(SessionAccess access)
            {
                Access = access;
            }

            public SessionAccess Access { get; }

            public ValueTask<SessionMetadata> CreateAsync(SessionCreateRequest request, CancellationToken cancellationToken) =>
                throw new NotSupportedException("The binding is scoped to an existing session.");

            public ValueTask<SessionMetadata> OpenAsync(Guid sessionId, CancellationToken cancellationToken)
            {
                EnsureSession(sessionId);
                cancellationToken.ThrowIfCancellationRequested();
                return new ValueTask<SessionMetadata>(Access.Metadata);
            }

            public ValueTask AppendAsync(Guid sessionId, SessionRecord record, CancellationToken cancellationToken)
            {
                EnsureSession(sessionId);
                return Access._project.AppendAsync(Access, record, cancellationToken);
            }

            public IAsyncEnumerable<SessionHistoryEntry> ReadHistoryAsync(
                Guid sessionId, long position = 0, CancellationToken cancellationToken = default)
            {
                EnsureSession(sessionId);
                return Access.ReadHistoryAsync(position, cancellationToken);
            }

            private void EnsureSession(Guid sessionId)
            {
                if (sessionId != Access.Metadata.Id)
                {
                    throw new ArgumentException("The binding is scoped to a different session.", nameof(sessionId));
                }
            }
        }
    }
}
