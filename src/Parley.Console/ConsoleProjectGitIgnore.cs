using System.Text;
using Parley.Core;

namespace Parley.ConsoleHost;

internal static class ConsoleProjectGitIgnore
{
    private const string Rule = "/.parley/";

    internal static async Task EnsureAsync(string projectRoot, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(projectRoot);
        if (!IsInWorkingTree(root))
        {
            return;
        }

        var path = Path.Combine(root, ".gitignore");
        var locks = new OperatingSystemSessionFileLocks();
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            Directory.CreateDirectory(root);
            while (true)
            {
                wait.Token.ThrowIfCancellationRequested();
                RequireRegularPath(path);
                using var handle = locks.TryAcquireFile(path);
                if (handle is not null)
                {
                    using var file = new FileStream(handle, FileAccess.ReadWrite);
                    AppendRule(file);
                    return;
                }

                await Task.Delay(20, wait.Token);
            }
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                                      error is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            throw new AgentBackendException("project_gitignore_unavailable", "Could not protect Parley sessions in .gitignore.");
        }
    }

    private static bool IsInWorkingTree(string root)
    {
        for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
        {
            var marker = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(marker) || File.Exists(marker))
            {
                return true;
            }
        }

        return false;
    }

    private static void RequireRegularPath(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                throw new IOException("The .gitignore path is not a regular file.");
            }
        }
        catch (FileNotFoundException)
        {
        }
    }

    private static void AppendRule(FileStream file)
    {
        if (!file.CanSeek)
        {
            throw new IOException("The .gitignore path is not a regular file.");
        }

        using var reader = new StreamReader(file, Encoding.UTF8, true, leaveOpen: true);
        var content = reader.ReadToEnd();
        if (reader.CurrentEncoding.CodePage != Encoding.UTF8.CodePage)
        {
            throw new IOException("The .gitignore encoding is unsupported.");
        }

        var lines = content.Split('\n');
        var ignored = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r', ' ');
            if (line is Rule or "/.parley" or ".parley/")
            {
                ignored = true;
            }
            else if (line is "!/.parley/" or "!/.parley" or "!.parley/" or "!.parley")
            {
                ignored = false;
            }
        }

        if (ignored)
        {
            return;
        }

        var newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var separator = content.Length == 0 || content.EndsWith('\n') ? string.Empty : newline;
        var bytes = Encoding.UTF8.GetBytes(separator + Rule + newline);
        file.Seek(0, SeekOrigin.End);
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }
}
