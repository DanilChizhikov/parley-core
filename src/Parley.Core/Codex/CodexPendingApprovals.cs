using System;
using System.Collections.Generic;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Codex
{
    internal sealed class CodexPendingApprovals : IDisposable
    {
        private readonly Dictionary<string, CancellationTokenSource> _pending = new(StringComparer.Ordinal);

        public CancellationToken Track(JToken id)
        {
            var key = CodexRpc.RequestKey(id);
            if (!_pending.TryGetValue(key, out var source))
            {
                source = new CancellationTokenSource();
                _pending.Add(key, source);
            }

            return source.Token;
        }

        public void Resolve(JToken id)
        {
            var key = CodexRpc.RequestKey(id);
            if (_pending.Remove(key, out var source))
            {
                using (source)
                {
                    source.Cancel();
                }
            }
        }

        public void Dispose()
        {
            foreach (var source in _pending.Values)
            {
                using (source)
                {
                    source.Cancel();
                }
            }

            _pending.Clear();
        }
    }
}
