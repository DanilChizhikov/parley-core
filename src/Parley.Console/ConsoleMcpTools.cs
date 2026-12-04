using Parley.Core;
using Parley.Core.Mcp;

namespace Parley.ConsoleHost;

internal sealed class ConsoleMcpTools(ConsoleSessionTools builtIn, McpHub mcp) : IBoundedToolExecutor
{
    public bool ValidateArguments(ToolCall call) =>
        Select(call).ValidateArguments(call);

    public ValueTask<ToolCompleted> ExecuteAsync(BoundedToolInvocation invocation, CancellationToken cancellationToken) =>
        Select(invocation.Call).ExecuteAsync(invocation, cancellationToken);

    private IBoundedToolExecutor Select(ToolCall call) =>
        mcp.ValidateArguments(call) ? mcp : builtIn;
}
