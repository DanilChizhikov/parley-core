namespace Parley.Core
{
    public sealed record ToolInputSnapshot(string CallId, string ArgumentsJson) : BackendEvent;
}
