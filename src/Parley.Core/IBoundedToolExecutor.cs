using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public interface IBoundedToolExecutor
    {
        bool ValidateArguments(ToolCall call);

        ValueTask<ToolCompleted> ExecuteAsync(BoundedToolInvocation invocation, CancellationToken cancellationToken);
    }
}
