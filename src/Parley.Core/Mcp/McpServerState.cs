namespace Parley.Core.Mcp
{
    public enum McpServerState : byte
    {
        None = 0,
        Connecting = 1,
        Ready = 2,
        Failed = 3,
        Closed = 4,
    }
}
