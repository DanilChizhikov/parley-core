using System;
using System.Collections.Generic;
using System.Linq;

namespace Parley.Core
{
    public sealed class SessionCapabilitySnapshot
    {
        public SessionCapabilitySnapshot(IEnumerable<string> tools, IEnumerable<string> features)
        {
            var toolNames = tools.ToArray();
            var featureNames = features.ToArray();
            if (Array.Exists(toolNames, string.IsNullOrWhiteSpace) || Array.Exists(featureNames, string.IsNullOrWhiteSpace))
            {
                throw new ArgumentException("Capability names cannot be empty.");
            }

            Tools = Array.AsReadOnly(toolNames);
            Features = Array.AsReadOnly(featureNames);
        }

        public IReadOnlyList<string> Tools { get; }

        public IReadOnlyList<string> Features { get; }
    }

    public sealed record SessionCreateRequest(
        string WorkingDirectory, string Backend, SessionCapabilitySnapshot Capabilities);

    public sealed record SessionMetadata(Guid Id, DateTimeOffset CreatedAt, SessionCreateRequest Configuration)
    {
        public string WorkingDirectory => Configuration.WorkingDirectory;

        public string Backend => Configuration.Backend;

        public SessionCapabilitySnapshot Capabilities => Configuration.Capabilities;

        public SessionContext CreateContext() => new(Id, WorkingDirectory);
    }
}
