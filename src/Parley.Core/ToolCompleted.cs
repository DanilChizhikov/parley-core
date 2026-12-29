namespace Parley.Core
{
    public sealed record ToolCompleted(string CallId, string Result, bool IsError = false) : BackendEvent
    {
        public string? StructuredResultJson { get; init; }
    }
}
