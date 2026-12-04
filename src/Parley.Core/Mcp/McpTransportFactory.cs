using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.Mcp
{
    public sealed class McpTransportFactory : IMcpTransportFactory
    {
        private readonly IProcessRunner _processes;
        private readonly HttpMessageInvoker _http;

        public McpTransportFactory(IProcessRunner processes, HttpMessageInvoker http)
        {
            _processes = processes;
            _http = http;
        }

        public static HttpMessageInvoker CreateHttpInvoker()
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            return new HttpMessageInvoker(handler);
        }

        public async ValueTask<IMcpTransport> ConnectAsync(McpLaunch launch, CancellationToken cancellationToken)
        {
            if (launch.Process is { } request)
            {
                var process = await _processes.StartAsync(request, cancellationToken).ConfigureAwait(false);
                try
                {
                    return new McpStdioTransport(process);
                }
                catch
                {
                    await process.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }

            return new McpHttpTransport(_http, launch);
        }
    }
}
