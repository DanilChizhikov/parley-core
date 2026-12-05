namespace Parley.Core.Mcp
{
    public sealed record McpServerStatus(string Name, McpServerState State)
    {
        public string? Code { get; init; }
    }
}
