using System;

namespace Parley.Core
{
    public sealed record TurnStarted(Guid TurnId, SessionContext Session) : SessionEvent(TurnId)
    {
        /// <summary>The backend started this turn on its own; no user prompt was sent.</summary>
        public bool IsContinuation { get; init; }

        /// <summary>
        /// Code of the <see cref="BackendNotice"/> published right after a continuation turn starts. In stored history a
        /// continuation is a <c>turn_started</c> record with an empty prompt followed by a <c>notice</c> with this code.
        /// </summary>
        public const string ContinuationNotice = "turn_continuation";
    }
}
