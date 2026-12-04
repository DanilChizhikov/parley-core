namespace Parley.Core
{
    public sealed record TurnRequest(string Prompt, SessionContext Session, PermissionMode Mode = PermissionMode.Manual)
    {
        public TurnExecutionOptions Execution { get; init; } = new();

        public SessionToolPolicy? ToolPolicy { get; init; }
    }
}
