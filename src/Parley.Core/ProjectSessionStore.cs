using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public sealed class ProjectSessionStore
    {
        private static readonly TimeSpan GateRetryDelay = TimeSpan.FromMilliseconds(20);
        private readonly ProjectSessionLeaseFiles _files;
        private readonly ISessionStore _store;
        private readonly ISessionFileLocks _locks;

        internal IStorageFileSystem FileSystem { get; }

        public ProjectSessionStore(FileSessionStore store, ISessionFileLocks locks)
            : this(store.ProjectRoot, store, locks, store.FileSystem)
        {
        }

        public ProjectSessionStore(string projectRoot, ISessionStore store, ISessionFileLocks locks, IStorageFileSystem fileSystem)
        {
            FileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
            var root = fileSystem.GetFullPath(projectRoot);
            _files = new ProjectSessionLeaseFiles(root, fileSystem);
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _locks = locks ?? throw new ArgumentNullException(nameof(locks));
        }

        internal async ValueTask<(SessionAccess? Access, SessionLeaseInfo? Active)> CreateAsync(
            Func<CancellationToken, ValueTask<SessionMetadata>> create, Func<ValueTask> abort, CancellationToken token)
        {
            FileSystem.CreateDirectory(_files.DirectoryPath);
            using (await LockGateAsync(token).ConfigureAwait(false))
            {
                var active = _files.Read();
                if (active is not null && IsLive(active))
                {
                    return (null, active);
                }
            }

            using var turn = await LockTurnAsync(token).ConfigureAwait(false);
            using var gate = await LockGateAsync(token).ConfigureAwait(false);
            var current = _files.Read();
            if (current is not null && IsLive(current))
            {
                return (null, current);
            }

            try
            {
                var metadata = await create(token).ConfigureAwait(false);
                return (Acquire(metadata, current), null);
            }
            catch
            {
                await abort().ConfigureAwait(false);
                throw;
            }
        }

        public ValueTask<SessionAccess> AcquireAsync(Guid sessionId, CancellationToken cancellationToken) =>
            OpenAsync(sessionId, null, cancellationToken);

        public ValueTask<SessionAccess> TakeoverAsync(SessionLeaseInfo expected, CancellationToken cancellationToken)
        {
            if (expected is null)
            {
                throw new ArgumentNullException(nameof(expected));
            }

            return OpenAsync(expected.SessionId, expected, cancellationToken);
        }

        internal ValueTask<IDisposable> LockTurnAsync(CancellationToken cancellationToken) =>
            LockAsync(_files.TurnLockPath, cancellationToken);

        internal async ValueTask EnsureWritableAsync(SessionAccess access, CancellationToken cancellationToken)
        {
            access.ThrowIfReadOnly();
            using var gate = await LockGateAsync(cancellationToken).ConfigureAwait(false);
            EnsureCurrentOwner(access);
        }

        internal async ValueTask AppendAsync(SessionAccess access, SessionRecord record, CancellationToken cancellationToken)
        {
            access.ThrowIfReadOnly();
            using var gate = await LockGateAsync(cancellationToken).ConfigureAwait(false);
            EnsureCurrentOwner(access);
            await _store.AppendAsync(access.Metadata.Id, record, cancellationToken).ConfigureAwait(false);
        }

        internal async Task ReleaseAsync(SessionLeaseInfo lease, IDisposable owner)
        {
            IDisposable? gate = null;
            try
            {
                gate = await LockGateAsync(CancellationToken.None).ConfigureAwait(false);
                if (_files.Read() == lease)
                {
                    _files.Clear(lease);
                }
            }
            finally
            {
                using (gate)
                {
                    owner.Dispose();
                    if (gate is not null)
                    {
                        var path = _files.OwnerPath(lease);
                        FileSystem.DeleteFile(path);
                    }
                }
            }
        }

        private async ValueTask<SessionAccess> OpenAsync(
            Guid sessionId, SessionLeaseInfo? expected, CancellationToken cancellationToken)
        {
            var metadata = await _store.OpenAsync(sessionId, cancellationToken).ConfigureAwait(false);
            FileSystem.CreateDirectory(_files.DirectoryPath);
            using var gate = await LockGateAsync(cancellationToken).ConfigureAwait(false);
            var current = _files.Read();
            if (expected is not null && current != expected)
            {
                var reader = new SessionAccessState(metadata, current, null);
                return new SessionAccess(this, _store, reader);
            }

            if (current is not null && IsLive(current) && expected is null)
            {
                var reader = new SessionAccessState(metadata, current, null);
                return new SessionAccess(this, _store, reader);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return Acquire(metadata, current);
        }

        private SessionAccess Acquire(SessionMetadata metadata, SessionLeaseInfo? current)
        {
            var lease = new SessionLeaseInfo(metadata.Id, Guid.NewGuid());
            var path = _files.OwnerPath(lease);
            var owner = _locks.TryAcquire(path) ?? throw new IOException("Could not lock a new session generation.");
            try
            {
                var state = new SessionAccessState(metadata, lease, owner);
                var access = new SessionAccess(this, _store, state);
                _files.Publish(lease, current);
                return access;
            }
            catch
            {
                owner.Dispose();
                FileSystem.DeleteFile(path);
                throw;
            }
        }

        private bool IsLive(SessionLeaseInfo lease)
        {
            var path = _files.OwnerPath(lease);
            var probe = _locks.TryAcquire(path);
            if (probe is null)
            {
                return true;
            }

            probe.Dispose();
            FileSystem.DeleteFile(path);
            return false;
        }

        private void EnsureCurrentOwner(SessionAccess access)
        {
            access.ThrowIfReadOnly();
            if (_files.Read() != access.ActiveLease)
            {
                access.Invalidate();
                throw new SessionOwnershipException();
            }
        }

        private ValueTask<IDisposable> LockGateAsync(CancellationToken cancellationToken) =>
            LockAsync(_files.GatePath, cancellationToken);

        private async ValueTask<IDisposable> LockAsync(string path, CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var gate = _locks.TryAcquire(path);
                if (gate is not null)
                {
                    return gate;
                }

                await Task.Delay(GateRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
