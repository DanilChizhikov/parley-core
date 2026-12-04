using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public sealed record TurnProgress(string Stage, double? Fraction = null) : BackendEvent;

    public interface ITurnControlSignals
    {
        CancellationToken ForceStop { get; }

        CancellationToken PauseRequested { get; }

        ValueTask ReportHeartbeatAsync(CancellationToken cancellationToken);
    }
}
