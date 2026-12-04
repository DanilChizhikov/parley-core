using System;

namespace Parley.Core
{
    internal sealed record SessionAccessState(SessionMetadata Metadata, SessionLeaseInfo? ActiveLease, IDisposable? Owner);
}
