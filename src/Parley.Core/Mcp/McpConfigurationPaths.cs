namespace Parley.Core.Mcp
{
    public sealed record McpConfigurationPaths(string ProjectRoot, string BaseDirectory)
    {
        public string? GlobalConfiguration { get; init; }
    }
}
