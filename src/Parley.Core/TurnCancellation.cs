using System;
using System.Threading;

namespace Parley.Core
{
    internal sealed class TurnCancellation : IDisposable
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly CancellationTokenSource _force = new();
        private bool _disposed;

        internal CancellationToken Stop => _stop.Token;

        internal CancellationToken Force => _force.Token;

        internal bool Request(bool force)
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }

                try
                {
                    if (force)
                    {
                        _force.Cancel();
                    }
                }
                finally
                {
                    _stop.Cancel();
                }

                return true;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                _force.Dispose();
                _stop.Dispose();
            }
        }
    }
}
