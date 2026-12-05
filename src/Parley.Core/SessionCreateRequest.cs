namespace Parley.Core
{
    public sealed record SessionCreateRequest(
        string WorkingDirectory, string Backend, SessionCapabilitySnapshot Capabilities)
    {
        public bool UseSessionScopedLease { get; init; }
    }
}
