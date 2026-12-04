using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.Claude
{
    public interface IGovernedClaudeRunner : IProcessRunner
    {
        ValueTask<IRunningProcess> StartGovernedAsync(ProcessRequest request, CancellationToken cancellationToken);
    }
}
