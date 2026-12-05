namespace Parley.Core
{
    public sealed record ToolStarted(ToolCall Call) : BackendEvent;
}
