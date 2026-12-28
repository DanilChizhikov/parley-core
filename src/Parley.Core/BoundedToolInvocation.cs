using System.Collections.Generic;
using System.Threading;

namespace Parley.Core
{
    public sealed record BoundedToolInvocation(
        ToolCall Call, SessionContext Session, IReadOnlyDictionary<string, IReadOnlyList<string>> Paths)
    {
        public PermissionMode Mode { get; internal init; }

        public string? ApprovalMessage { get; init; }

        public CancellationToken CallerCancellationToken { get; internal init; }
    }
}
