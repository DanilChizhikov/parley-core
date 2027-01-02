using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.Claude
{
    public interface IClaudeToolResultBridge : IClaudeToolBridge
    {
        ValueTask<ClaudeHostToolResult> InvokeWithResultAsync(ToolCall call, CancellationToken cancellationToken);
    }
}
