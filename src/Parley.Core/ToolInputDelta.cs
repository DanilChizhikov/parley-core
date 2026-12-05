namespace Parley.Core
{
    public sealed record ToolInputDelta(string CallId, string PartialJson) : BackendEvent;
}
