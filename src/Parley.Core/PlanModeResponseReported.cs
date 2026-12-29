namespace Parley.Core
{
    public sealed record PlanModeResponseReported(string Text) : BackendEvent
    {
        public const string JournalCode = "plan_mode_response";
    }
}
