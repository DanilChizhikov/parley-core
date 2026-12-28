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

        internal IStorageFileSystem FileSystem => _project.FileSystem;

        public SessionMetadata Metadata { get; }

        public SessionLeaseInfo? ActiveLease { get; }

        public bool IsWritable => _owner is not null && _disposal is null && !_ownershipLost;

        internal SessionAccess(ProjectSessionStore project, ISessionStore store, SessionAccessState state)
        {
            _project = project;
            _store = store;
            _owner = state.Owner;
            Metadata = state.Metadata;
            ActiveLease = state.ActiveLease;
        }

        public SessionBinding CreateBinding()
        {
            var bound = new BoundSessionStore(_project, this);
            return new SessionBinding(bound, Metadata);
        }

        public ValueTask EnsureWritableAsync(CancellationToken cancellationToken = default) =>
            _project.EnsureWritableAsync(this, cancellationToken);

        public ValueTask<IDisposable> AcquireEffectAdmissionAsync(
            CancellationToken callerCancellationToken, CancellationToken cancellationToken = default) =>
            _project.AcquireEffectAdmissionAsync(this, callerCancellationToken, cancellationToken);

        internal ValueTask<bool> AuthorizeDiagnosticAsync(
            (DiagnosticToolGrant Grant, ToolRegistry Registry, string Name, CancellationToken Caller) admission,
            CancellationToken cancellationToken) =>
            _project.AuthorizeDiagnosticAsync(this, admission, cancellationToken);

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
                _disposal ??= _project.ReleaseAsync(this, ActiveLease, _owner);
                return new ValueTask(_disposal);
            }
        }

        internal ValueTask<IDisposable> LockTurnAsync(CancellationToken cancellationToken) =>
            _project.LockTurnAsync(Metadata, cancellationToken);

        internal void ThrowIfReadOnly()
        {
            if (!IsWritable)
            {
                throw new SessionOwnershipException();
            }
        }

        internal void Invalidate() => _ownershipLost = true;
    }
}
