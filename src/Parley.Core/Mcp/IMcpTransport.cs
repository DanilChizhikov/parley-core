using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Mcp
{
    public interface IMcpTransport : IAsyncDisposable
    {
        Task Closed { get; }

        void UseProtocolVersion(string version);

        Task<JObject> RequestAsync(JObject message, CancellationToken cancellationToken);

        Task NotifyAsync(JObject message, CancellationToken cancellationToken);
    }
}
