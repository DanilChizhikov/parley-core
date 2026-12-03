using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public interface IProcessRunner
    {
        ValueTask<IRunningProcess> StartAsync(ProcessRequest request, CancellationToken cancellationToken);
    }
}
