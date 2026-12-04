using System.Collections.Generic;

namespace Parley.Core
{
    public sealed record BoundedToolInvocation(
        ToolCall Call, SessionContext Session, IReadOnlyDictionary<string, IReadOnlyList<string>> Paths)
    {
        public string? ApprovalMessage { get; init; }
    }
}
