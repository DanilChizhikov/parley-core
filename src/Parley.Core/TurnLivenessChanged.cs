using System;

namespace Parley.Core
{
    public enum TurnLiveness : byte
    {
        Running,
        Stalled
    }

    public sealed record TurnLivenessChanged(Guid TurnId, TurnLiveness State) : SessionEvent(TurnId);
}
