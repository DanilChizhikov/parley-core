namespace Parley.Core
{
    public sealed record SessionBinding(ISessionStore Store, SessionMetadata Metadata);
}
