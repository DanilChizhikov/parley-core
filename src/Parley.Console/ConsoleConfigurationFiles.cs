using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed class ConsoleConfigurationFiles : IFileSystem
{
    public string GetFullPath(string path, string basePath) => Path.GetFullPath(path, basePath);

    public ValueTask<Stream> OpenAsync(FileOpenRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Stream stream = new FileStream(request.Path, request.Mode, request.Access, FileShare.Read, 4096, useAsync: true);
        return ValueTask.FromResult(stream);
    }
}
