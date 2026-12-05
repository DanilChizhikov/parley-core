using System;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    internal static class TransientRetry
    {
        internal const int MaximumAttempts = 3;

        internal static Task BackoffAsync(int attempt, CancellationToken token)
        {
            var delay = TimeSpan.FromMilliseconds(100 * (1 << attempt));
            return Task.Delay(delay, token);
        }
    }
}
