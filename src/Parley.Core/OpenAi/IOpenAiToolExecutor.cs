using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.OpenAi
{
    public interface IOpenAiToolExecutor
    {
        IReadOnlyList<OpenAiToolDescriptor> Tools { get; }

        ValueTask<ToolCompleted> ExecuteAsync(ToolCall call, SessionContext session, CancellationToken cancellationToken);
    }
}
