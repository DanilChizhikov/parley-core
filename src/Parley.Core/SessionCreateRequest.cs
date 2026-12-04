namespace Parley.Core
{
    public sealed record SessionCreateRequest(
        string WorkingDirectory, string Backend, SessionCapabilitySnapshot Capabilities);
}
