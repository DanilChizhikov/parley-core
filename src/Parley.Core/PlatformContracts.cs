using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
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

    public interface IFileSystem
    {
        string GetFullPath(string path, string basePath);

        ValueTask<Stream> OpenAsync(FileOpenRequest request, CancellationToken cancellationToken);
    }

    public sealed record FileOpenRequest(string Path, FileMode Mode, FileAccess Access);

    public interface IProcessRunner
    {
        ValueTask<IRunningProcess> StartAsync(ProcessRequest request, CancellationToken cancellationToken);
    }

    public interface IRunningProcess : IAsyncDisposable
    {
        Stream StandardInput { get; }

        Stream StandardOutput { get; }

        Stream StandardError { get; }

        ValueTask<int> WaitForExitAsync(CancellationToken cancellationToken);

        ValueTask TerminateAsync(CancellationToken cancellationToken);
    }

    public sealed class ProcessRequest
    {
        public ProcessRequest(string fileName, IEnumerable<string> arguments, string workingDirectory)
        {
            FileName = fileName;
            Arguments = new List<string>(arguments).AsReadOnly();
            WorkingDirectory = workingDirectory;
        }

        public string FileName { get; }

        public IReadOnlyList<string> Arguments { get; }

        public string WorkingDirectory { get; }

        public IReadOnlyDictionary<string, string?> Environment { get; } =
            new ReadOnlyDictionary<string, string?>(new Dictionary<string, string?>());

        public ProcessRequest WithEnvironment(IEnumerable<KeyValuePair<string, string?>> environment)
        {
            var variables = new Dictionary<string, string?>();
            foreach (var pair in environment)
            {
                variables.Add(pair.Key, pair.Value);
            }

            return new ProcessRequest(this, variables);
        }

        private ProcessRequest(ProcessRequest request, Dictionary<string, string?> environment)
        {
            FileName = request.FileName;
            Arguments = request.Arguments;
            WorkingDirectory = request.WorkingDirectory;
            Environment = new ReadOnlyDictionary<string, string?>(environment);
        }
    }
}
