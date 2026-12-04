namespace Parley.Core
{
    public sealed record TurnRequest(string Prompt, SessionContext Session, PermissionMode Mode = PermissionMode.Manual)
    {
        public SessionToolPolicy? ToolPolicy { get; init; }
    }
}
