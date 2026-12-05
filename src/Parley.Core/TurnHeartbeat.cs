using System;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    internal sealed class TurnHeartbeat : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _monitor;

        internal TurnHeartbeat(TurnSink sink, TurnExecutionOptions options)
        {
            _monitor = MonitorAsync(sink, options, _stop.Token);
        }

        private static async Task MonitorAsync(TurnSink sink, TurnExecutionOptions options, CancellationToken token)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(options.HeartbeatInterval, token).ConfigureAwait(false);
                    await sink.CheckLivenessAsync(options.StallAfter).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            using (_stop)
            {
                _stop.Cancel();
                await _monitor.ConfigureAwait(false);
            }
        }
    }
}
