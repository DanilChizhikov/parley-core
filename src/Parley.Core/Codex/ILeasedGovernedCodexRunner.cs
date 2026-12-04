using System;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.Codex
{
    public interface ILeasedGovernedCodexRunner : IGovernedCodexRunner
    {
        ValueTask<IAsyncDisposable> AcquireRuntimeAsync(SessionMetadata session, CancellationToken cancellationToken);
    }
}
