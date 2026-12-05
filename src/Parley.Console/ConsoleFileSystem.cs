using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed class ConsoleFileSystem : IStorageFileSystem
{
    public static ConsoleFileSystem Instance { get; } = new();

    public StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public string GetFullPath(string path) => Path.GetFullPath(path);

    public string GetFullPath(string path, string basePath) => Path.GetFullPath(path, basePath);

    public string NormalizeSystemAliases(string absolutePath)
    {
        if (OperatingSystem.IsMacOS() &&
            (IsAlias(absolutePath, "/tmp") || IsAlias(absolutePath, "/var") || IsAlias(absolutePath, "/etc")))
        {
            return "/private" + absolutePath;
        }

        return absolutePath;
    }

    public FileAttributes GetAttributes(string path) => File.GetAttributes(path);

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public void MoveDirectory(string source, string destination) => Directory.Move(source, destination);

    public void DeleteDirectoryTree(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    public string ReadAllText(string path) => File.ReadAllText(path);

    public void ReplaceFileAtomically(string path, ReadOnlyMemory<byte> content)
    {
        var temporary = path + ".pending";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(content.Span);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(path))
            {
                File.Replace(temporary, path, null);
            }
            else
            {
                File.Move(temporary, path);
            }
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public void DeleteFile(string path) => File.Delete(path);

    private static bool IsAlias(string path, string alias) =>
        path == alias || path.StartsWith(alias + "/", StringComparison.Ordinal);

    public ValueTask<Stream> OpenAsync(FileOpenRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Stream stream = new FileStream(request.Path, request.Mode, request.Access, request.Share, 8192, useAsync: true);
        return ValueTask.FromResult(stream);
    }
}
