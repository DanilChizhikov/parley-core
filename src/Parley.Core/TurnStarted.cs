using System;

namespace Parley.Core
{
    public sealed record TurnStarted(Guid TurnId, SessionContext Session) : SessionEvent(TurnId);
}
