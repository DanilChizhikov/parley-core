using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public interface ISessionHost
    {
        ValueTask PublishAsync(SessionEvent message);

        ValueTask<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken);
    }
}
