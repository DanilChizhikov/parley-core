namespace Parley.Core
{
    public sealed record BackendSessionStarted(string BackendSessionId) : BackendEvent
    {
        public bool IsPending { get; internal init; }

        internal string? GovernedSnapshot { get; init; }
    }
}
