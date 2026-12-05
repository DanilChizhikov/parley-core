using System;

namespace Parley.Core
{
    public sealed record TurnFinished(Guid TurnId, TurnStatus Status, string? ErrorCode = null) : SessionEvent(TurnId);
}
