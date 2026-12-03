using System;

namespace Parley.Core
{
    public sealed record ApprovalSettled(Guid TurnId, string CallId, ApprovalOutcome Outcome) : SessionEvent(TurnId);
}
