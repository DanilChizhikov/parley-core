using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.Claude
{
    public interface IClaudeInteractiveHost
    {
        Task<int> RunAsync(ProcessRequest request, CancellationToken cancellationToken);
    }
}
