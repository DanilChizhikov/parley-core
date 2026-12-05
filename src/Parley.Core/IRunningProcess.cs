using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public interface IRunningProcess : IAsyncDisposable
    {
        Stream StandardInput { get; }

        Stream StandardOutput { get; }

        Stream StandardError { get; }

        ValueTask<int> WaitForExitAsync(CancellationToken cancellationToken);

        ValueTask TerminateAsync(CancellationToken cancellationToken);
    }
}
