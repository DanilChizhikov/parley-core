using System;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public interface ISessionHost
    {
        ValueTask PublishAsync(SessionEvent message);

        ValueTask<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken);
    }

    public abstract record SessionEvent(Guid TurnId);

    public sealed record TurnStarted(Guid TurnId, SessionContext Session) : SessionEvent(TurnId);

    public sealed record BackendEventReceived(Guid TurnId, BackendEvent Event) : SessionEvent(TurnId);

    public sealed record ApprovalRequested(Guid TurnId, ToolCall Call) : SessionEvent(TurnId);

    public sealed record ApprovalSettled(Guid TurnId, string CallId, ApprovalOutcome Outcome) : SessionEvent(TurnId);

    public sealed record TurnFinished(Guid TurnId, TurnStatus Status, string? ErrorCode = null) : SessionEvent(TurnId);

    public enum ApprovalOutcome
    {
        Denied,
        Allowed,
        Cancelled,
        Failed
    }

    public enum TurnStatus
    {
        Completed,
        Cancelled,
        Failed
    }

    public sealed record ApprovalRequest(Guid TurnId, ToolCall Call);
}
