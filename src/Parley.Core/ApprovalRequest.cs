using System;

namespace Parley.Core
{
    public sealed record ApprovalRequest(Guid TurnId, ToolCall Call);
}
