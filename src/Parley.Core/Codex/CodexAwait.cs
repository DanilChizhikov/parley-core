using System;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.Codex
{
    internal static class CodexAwait
    {
        public static async Task WithCancellationAsync(Task operation, CancellationToken token)
        {
            if (!operation.IsCompleted)
            {
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = token.Register(() => cancelled.TrySetResult(true));
                var completed = await Task.WhenAny(operation, cancelled.Task).ConfigureAwait(false);
                if (completed != operation)
                {
                    Observe(operation);
                    token.ThrowIfCancellationRequested();
                }
            }

            await operation.ConfigureAwait(false);
        }

        public static void Observe(Task operation)
        {
            _ = operation.ContinueWith(
                completed => { _ = completed.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
