using System;

namespace Parley.Core
{
    public sealed record TurnLivenessChanged(Guid TurnId, TurnLiveness State) : SessionEvent(TurnId);
}
