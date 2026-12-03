using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public interface IFileSystem
    {
        string GetFullPath(string path, string basePath);

        ValueTask<Stream> OpenAsync(FileOpenRequest request, CancellationToken cancellationToken);
    }
}
