using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public interface ITurnControlSignals
    {
        CancellationToken ForceStop { get; }

        CancellationToken PauseRequested { get; }

        ValueTask ReportHeartbeatAsync(CancellationToken cancellationToken);
    }
}
