namespace Parley.Core
{
    public sealed record BackendSessionStarted(string BackendSessionId) : BackendEvent
    {
        internal string? GovernedSnapshot { get; init; }
    }
}
