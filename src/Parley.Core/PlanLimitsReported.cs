namespace Parley.Core
{
    public sealed record PlanLimitsReported(PlanLimitWindow? Session, PlanLimitWindow? Weekly, bool Unavailable = false)
        : BackendEvent;
}
