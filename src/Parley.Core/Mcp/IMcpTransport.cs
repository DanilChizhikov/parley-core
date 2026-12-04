using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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

    public interface IMcpTransportFactory
    {
        ValueTask<IMcpTransport> ConnectAsync(McpLaunch launch, CancellationToken cancellationToken);
    }

    public sealed class McpLaunch
    {
        public ProcessRequest? Process { get; }

        public Uri? Endpoint { get; }

        public IReadOnlyDictionary<string, string> Headers { get; }

        internal IReadOnlyList<string> Secrets { get; init; } = Array.Empty<string>();

        internal McpLaunch(ProcessRequest? process, Uri? endpoint, IReadOnlyDictionary<string, string> headers)
        {
            Process = process;
            Endpoint = endpoint;
            var values = process is null
                ? new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>();
            Headers = new ReadOnlyDictionary<string, string>(values);
        }
    }
}
