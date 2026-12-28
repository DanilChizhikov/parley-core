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
                if (active is not null && IsLive(_files, active))
                {
                    return (null, active);
                }
            }

            using var turn = await LockAsync(_files.TurnLockPath, token).ConfigureAwait(false);
            using var gate = await LockGateAsync(token).ConfigureAwait(false);
            var current = _files.Read();
            if (current is not null && IsLive(_files, current))
            {
                return (null, current);
            }

            try
            {
                var metadata = await create(token).ConfigureAwait(false);
                if (metadata.Configuration.UseSessionScopedLease)
                {
                    throw new InvalidOperationException("Create a session-scoped session before acquiring its lease.");
                }

                return (Acquire(metadata, _files, current), null);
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

        internal ValueTask<IDisposable> LockTurnAsync(SessionMetadata metadata, CancellationToken cancellationToken) =>
            LockAsync(LeaseFiles(metadata).TurnLockPath, cancellationToken);

        internal async ValueTask EnsureWritableAsync(SessionAccess access, CancellationToken cancellationToken)
        {
            access.ThrowIfReadOnly();
            var files = LeaseFiles(access.Metadata);
            using var gate = await LockAsync(files.GatePath, cancellationToken).ConfigureAwait(false);
            EnsureCurrentOwner(access, files);
        }

        internal async ValueTask<IDisposable> AcquireEffectAdmissionAsync(
            SessionAccess access, CancellationToken callerCancellationToken, CancellationToken cancellationToken)
        {
            access.ThrowIfReadOnly();
            var files = LeaseFiles(access.Metadata);
            var gate = await LockAsync(files.GatePath, cancellationToken, callerCancellationToken).ConfigureAwait(false);
            try
            {
                EnsureCurrentOwner(access, files);
                callerCancellationToken.ThrowIfCancellationRequested();
                cancellationToken.ThrowIfCancellationRequested();
                return gate;
            }
            catch
            {
                gate.Dispose();
                throw;
            }
        }

        internal async ValueTask<bool> AuthorizeDiagnosticAsync(
            SessionAccess access,
            (DiagnosticToolGrant Grant, ToolRegistry Registry, string Name, CancellationToken Caller) admission,
            CancellationToken cancellationToken)
        {
            access.ThrowIfReadOnly();
            var files = LeaseFiles(access.Metadata);
            using var gate = await LockAsync(files.GatePath, cancellationToken).ConfigureAwait(false);
            EnsureCurrentOwner(access, files);
            admission.Caller.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            return admission.Grant.Allows(access, admission.Registry, admission.Name);
        }

        internal async ValueTask AppendAsync(SessionAccess access, SessionRecord record, CancellationToken cancellationToken)
        {
            access.ThrowIfReadOnly();
            var files = LeaseFiles(access.Metadata);
            using var gate = await LockAsync(files.GatePath, cancellationToken).ConfigureAwait(false);
            EnsureCurrentOwner(access, files);
            await _store.AppendAsync(access.Metadata.Id, record, cancellationToken).ConfigureAwait(false);
        }

        internal async Task ReleaseAsync(SessionAccess access, SessionLeaseInfo lease, IDisposable owner)
        {
            var files = LeaseFiles(access.Metadata);
            IDisposable? gate = null;
            try
            {
                gate = await LockAsync(files.GatePath, CancellationToken.None).ConfigureAwait(false);
                if (files.Read() == lease)
                {
                    files.Clear(lease);
                }
            }
            finally
            {
                using (gate)
                {
                    owner.Dispose();
                    if (gate is not null)
                    {
                        var path = files.OwnerPath(lease);
                        FileSystem.DeleteFile(path);
                    }
                }
            }
        }

        private async ValueTask<SessionAccess> OpenAsync(
            Guid sessionId, SessionLeaseInfo? expected, CancellationToken cancellationToken)
        {
            var metadata = await _store.OpenAsync(sessionId, cancellationToken).ConfigureAwait(false);
            var files = LeaseFiles(metadata);
            FileSystem.CreateDirectory(files.DirectoryPath);
            using var gate = await LockAsync(files.GatePath, cancellationToken).ConfigureAwait(false);
            var current = files.Read();
            if (expected is not null && current != expected)
            {
                var reader = new SessionAccessState(metadata, current, null);
                return new SessionAccess(this, _store, reader);
            }

            if (current is not null && IsLive(files, current) && expected is null)
            {
                var reader = new SessionAccessState(metadata, current, null);
                return new SessionAccess(this, _store, reader);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return Acquire(metadata, files, current);
        }

        private SessionAccess Acquire(SessionMetadata metadata, ProjectSessionLeaseFiles files, SessionLeaseInfo? current)
        {
            var lease = new SessionLeaseInfo(metadata.Id, Guid.NewGuid());
            var path = files.OwnerPath(lease);
            var owner = _locks.TryAcquire(path) ?? throw new IOException("Could not lock a new session generation.");
            try
            {
                var state = new SessionAccessState(metadata, lease, owner);
                var access = new SessionAccess(this, _store, state);
                files.Publish(lease, current);
                return access;
            }
            catch
            {
                owner.Dispose();
                FileSystem.DeleteFile(path);
                throw;
            }
        }

        private bool IsLive(ProjectSessionLeaseFiles files, SessionLeaseInfo lease)
        {
            var path = files.OwnerPath(lease);
            var probe = _locks.TryAcquire(path);
            if (probe is null)
            {
                return true;
            }

            probe.Dispose();
            FileSystem.DeleteFile(path);
            return false;
        }

        private static void EnsureCurrentOwner(SessionAccess access, ProjectSessionLeaseFiles files)
        {
            access.ThrowIfReadOnly();
            if (files.Read() != access.ActiveLease)
            {
                access.Invalidate();
                throw new SessionOwnershipException();
            }
        }

        private ProjectSessionLeaseFiles LeaseFiles(SessionMetadata metadata) =>
            metadata.Configuration.UseSessionScopedLease ? _files.ForSession(metadata.Id) : _files;

        private ValueTask<IDisposable> LockGateAsync(CancellationToken cancellationToken) =>
            LockAsync(_files.GatePath, cancellationToken);

        private async ValueTask<IDisposable> LockAsync(
            string path, CancellationToken cancellationToken, CancellationToken callerCancellationToken = default)
        {
            while (true)
            {
                callerCancellationToken.ThrowIfCancellationRequested();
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
