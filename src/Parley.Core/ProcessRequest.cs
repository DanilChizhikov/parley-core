using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace Parley.Core
{
    public sealed class ProcessRequest
    {
        public string FileName { get; }

        public IReadOnlyList<string> Arguments { get; }

        public string WorkingDirectory { get; }

        public IReadOnlyDictionary<string, string?> Environment { get; } =
            new ReadOnlyDictionary<string, string?>(new Dictionary<string, string?>());

        public ProcessRequest(string fileName, IEnumerable<string> arguments, string workingDirectory)
        {
            FileName = fileName;
            Arguments = new List<string>(arguments).AsReadOnly();
            WorkingDirectory = workingDirectory;
        }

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
