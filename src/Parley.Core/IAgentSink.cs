using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public interface IAgentSink
    {
        ValueTask PublishAsync(BackendEvent message, CancellationToken cancellationToken);

        ValueTask<ApprovalDecision> RequestApprovalAsync(ToolCall call, CancellationToken cancellationToken);
    }
}
