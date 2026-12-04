using System;

namespace Parley.Core
{
    public sealed record SessionMetadata(Guid Id, DateTimeOffset CreatedAt, SessionCreateRequest Configuration)
    {
        public string WorkingDirectory => Configuration.WorkingDirectory;

        public string Backend => Configuration.Backend;

        public SessionCapabilitySnapshot Capabilities => Configuration.Capabilities;

        public SessionContext CreateContext() => new(Id, WorkingDirectory);
    }
}
