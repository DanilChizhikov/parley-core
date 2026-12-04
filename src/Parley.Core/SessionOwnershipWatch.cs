using System;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    internal sealed class SessionOwnershipWatch : IAsyncDisposable
    {
        private static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(200);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _watch;

        public SessionOwnershipWatch(SessionAccess access, CancellationTokenSource turn)
        {
            _watch = WatchAsync(access, turn, _stop.Token);
        }

        public async ValueTask DisposeAsync()
        {
            using (_stop)
            {
                _stop.Cancel();
                await _watch.ConfigureAwait(false);
            }
        }

        private static async Task WatchAsync(SessionAccess access, CancellationTokenSource turn, CancellationToken stop)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(CheckInterval, stop).ConfigureAwait(false);
                    await access.EnsureWritableAsync(stop).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            catch
            {
                try
                {
                    turn.Cancel();
                }
                catch (AggregateException)
                {
                }

                throw;
            }
        }
    }
}
