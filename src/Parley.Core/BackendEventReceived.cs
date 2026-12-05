using System;

namespace Parley.Core
{
    public sealed record BackendEventReceived(Guid TurnId, BackendEvent Event) : SessionEvent(TurnId);
}
