using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.Mcp
{
    public interface IMcpTransportFactory
    {
        ValueTask<IMcpTransport> ConnectAsync(McpLaunch launch, CancellationToken cancellationToken);
    }
}
