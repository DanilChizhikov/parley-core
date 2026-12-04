using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace Parley.Core.Mcp
{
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
