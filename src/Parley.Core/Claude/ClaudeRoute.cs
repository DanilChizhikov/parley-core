using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    /// <summary>The stream of CLI messages delivered to one Parley turn.</summary>
    internal sealed class ClaudeRoute
    {
        private readonly object _gate = new object();
        private readonly Queue<JObject> _messages = new Queue<JObject>();
        private readonly SemaphoreSlim _available = new SemaphoreSlim(0);
        private ExceptionDispatchInfo? _failure;

        internal ClaudeRoute(bool continuation)
        {
            Continuation = continuation;
        }

        internal bool Continuation { get; }

        internal void Post(JObject message)
        {
            lock (_gate)
            {
                _messages.Enqueue(message);
            }

            _available.Release();
        }

        internal void Fail(Exception error)
        {
            lock (_gate)
            {
                _failure ??= ExceptionDispatchInfo.Capture(error);
            }

            _available.Release();
        }

        /// <summary>Removes the messages the turn did not read, such as the start of the CLI's next turn.</summary>
        internal List<JObject> TakeRemaining()
        {
            lock (_gate)
            {
                var remaining = new List<JObject>(_messages);
                _messages.Clear();
                return remaining;
            }
        }

        /// <summary>Reads the next message, or returns null when <paramref name="wait"/> passes first.</summary>
        internal async Task<JObject?> ReadAsync(TimeSpan wait, CancellationToken token)
        {
            while (true)
            {
                lock (_gate)
                {
                    if (_messages.Count > 0)
                    {
                        return _messages.Dequeue();
                    }

                    _failure?.Throw();
                }

                if (!await _available.WaitAsync(wait, token).ConfigureAwait(false))
                {
                    return null;
                }
            }
        }

        internal Task<JObject?> ReadAsync(CancellationToken token) => ReadAsync(Timeout.InfiniteTimeSpan, token);
    }
}
