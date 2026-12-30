using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.PersonalDot
{
    public interface IDotWorkspaceStore
    {
        ValueTask<IDotWorkspaceLease> OpenAsync(DotScope scope, CancellationToken cancellationToken);
    }

    public interface IDotWorkspaceLease : IAsyncDisposable
    {
        ValueTask<DotWorkspaceState> ReadAsync(CancellationToken cancellationToken);
        ValueTask<bool> CompareExchangeAsync(DotWorkspaceChange change, CancellationToken cancellationToken);
        ValueTask<bool> ContainsArchivedEventAsync(Guid eventId, CancellationToken cancellationToken);
        ValueTask<bool> ArchiveAsync(DotWorkspaceArchive archive, CancellationToken cancellationToken);
    }

    public sealed record DotWorkspaceChange(Guid ExpectedRevision, DotWorkspaceState Next);

    public sealed class DotWorkspaceArchive
    {
        public DotWorkspaceArchive(DotWorkspaceChange change, IReadOnlyList<DotEvent> prefix)
        {
            Change = change;
            Prefix = DotBounds.Copy(prefix, DotBounds.MaxEvents);
        }

        public DotWorkspaceChange Change { get; }
        public IReadOnlyList<DotEvent> Prefix { get; }
    }
}
