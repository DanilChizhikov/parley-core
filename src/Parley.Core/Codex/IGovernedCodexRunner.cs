using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.Codex
{
    public interface IGovernedCodexRunner : IProcessRunner
    {
        ValueTask<string> GetProtectedHomeAsync(SessionMetadata session, CancellationToken cancellationToken);

        ValueTask<IRunningProcess> StartGovernedAsync(ProcessRequest request, CancellationToken cancellationToken);
    }
}
