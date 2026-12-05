using System;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public interface IAgentBackend : IAsyncDisposable
    {
        Task RunTurnAsync(TurnRequest request, IAgentSink sink, CancellationToken cancellationToken);
    }
}
