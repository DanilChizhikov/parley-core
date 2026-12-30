using System;

namespace Parley.Core.PersonalDot
{
    public enum DotRelayFailure { InvalidInput, InvalidResponse, AuthorityLost, Conflict, Busy, Capacity, CredentialUnavailable, Transport, Uncertain }

    public sealed class DotRelayException : Exception
    {
        public DotRelayException(DotRelayFailure failure) : base(failure switch
        {
            DotRelayFailure.InvalidInput => "Invalid Dot request or configuration.",
            DotRelayFailure.InvalidResponse => "Invalid Dot relay response.",
            DotRelayFailure.AuthorityLost => "Dot conversation authority changed.",
            DotRelayFailure.Conflict => "Dot conversation state changed.",
            DotRelayFailure.Busy => "The Dot conversation has an unresolved request.",
            DotRelayFailure.Capacity => "The Dot conversation reached its storage limit.",
            DotRelayFailure.CredentialUnavailable => "The Dot relay credential is unavailable.",
            DotRelayFailure.Transport => "Dot relay transport failed.",
            _ => "Dot delivery is uncertain; do not automatically resend."
        }) => Failure = failure;

        public DotRelayFailure Failure { get; }
    }
}
