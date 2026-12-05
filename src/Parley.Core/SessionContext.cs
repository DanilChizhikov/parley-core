using System;

namespace Parley.Core
{
    public sealed record SessionContext(Guid Id, string WorkingDirectory, string? BackendSessionId = null)
    {
        public string? ForkBackendSessionId { get; init; }
    }
}
