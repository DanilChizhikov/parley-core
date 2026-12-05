using System;

namespace Parley.Core
{
    public sealed record ApprovalRequested(Guid TurnId, ToolCall Call) : SessionEvent(TurnId);
}
