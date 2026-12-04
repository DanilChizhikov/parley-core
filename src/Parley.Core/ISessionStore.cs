using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public interface ISessionStore
    {
        ValueTask<SessionMetadata> CreateAsync(SessionCreateRequest request, CancellationToken cancellationToken);

        ValueTask<SessionMetadata> OpenAsync(Guid sessionId, CancellationToken cancellationToken);

        ValueTask AppendAsync(Guid sessionId, SessionRecord record, CancellationToken cancellationToken);

        IAsyncEnumerable<SessionHistoryEntry> ReadHistoryAsync(
            Guid sessionId, long position = 0, CancellationToken cancellationToken = default);
    }
}
