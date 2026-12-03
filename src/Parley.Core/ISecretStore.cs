using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public interface ISecretStore
    {
        ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken);

        ValueTask SetAsync(string key, string value, CancellationToken cancellationToken);

        ValueTask DeleteAsync(string key, CancellationToken cancellationToken);
    }
}
