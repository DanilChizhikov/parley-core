using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.Claude
{
    public interface IClaudeToolBridge
    {
        IReadOnlyList<ClaudeHostTool> Tools { get; }

        ValueTask<string> InvokeAsync(ToolCall call, CancellationToken cancellationToken);
    }
}
