using System;

namespace Parley.Core
{
    public sealed record SessionLeaseInfo(Guid SessionId, Guid Generation);

    public sealed class SessionOwnershipException : InvalidOperationException
    {
        internal SessionOwnershipException()
            : base("The session no longer has write ownership.")
        {
        }
    }
}
