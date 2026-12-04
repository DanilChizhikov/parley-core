using System;

namespace Parley.Core
{
    public sealed record SessionLeaseInfo(Guid SessionId, Guid Generation);
}
