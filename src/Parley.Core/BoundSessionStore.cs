using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    internal sealed class BoundSessionStore : ISessionStore
    {
        private readonly ProjectSessionStore _project;

        public SessionAccess Access { get; }

        public BoundSessionStore(ProjectSessionStore project, SessionAccess access)
        {
            _project = project;
            Access = access;
        }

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
            return _project.AppendAsync(Access, record, cancellationToken);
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
