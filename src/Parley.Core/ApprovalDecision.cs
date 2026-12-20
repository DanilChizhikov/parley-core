namespace Parley.Core
{
    public sealed record ApprovalDecision(bool Allowed, string? UpdatedArgumentsJson = null, string? Message = null)
    {
        public PermissionMode? ApprovedMode { get; init; }
    }
}
