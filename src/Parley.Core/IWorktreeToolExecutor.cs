using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public interface IWorktreeToolExecutor : IBoundedToolExecutor
    {
        ValueTask<bool> VerifyWorktreeAsync(SessionMetadata session, CancellationToken cancellationToken);
    }
}
