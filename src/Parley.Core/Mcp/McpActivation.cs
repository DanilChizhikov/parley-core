using System;

namespace Parley.Core.Mcp
{
    public sealed record McpActivation
    {
        public string WorkingDirectory { get; init; }

        public ISecretStore Secrets { get; init; }

        public IMcpTransportFactory Transports { get; init; }

        public PermissionMode Mode { get; init; }

        public StringComparer EnvironmentVariableComparer { get; init; } = StringComparer.Ordinal;

        public IProgress<McpServerStatus>? Status { get; init; }

        public McpActivation(string WorkingDirectory, ISecretStore Secrets, IMcpTransportFactory Transports)
        {
            this.WorkingDirectory = WorkingDirectory;
            this.Secrets = Secrets;
            this.Transports = Transports;
        }

        public void Deconstruct(out string WorkingDirectory, out ISecretStore Secrets, out IMcpTransportFactory Transports)
        {
            WorkingDirectory = this.WorkingDirectory;
            Secrets = this.Secrets;
            Transports = this.Transports;
        }
    }
}
