using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.Mcp
{
    public sealed class McpHub : IToolProvider, IBoundedToolExecutor, IAsyncDisposable
    {
        public const string ToolNamePrefix = "parley_mcp_";

        private readonly Dictionary<string, McpTool> _tools;
        private readonly IReadOnlyList<ServerConnection> _connections;
        private readonly string _workingDirectory;
        private int _disposed;

        public IReadOnlyList<ToolDefinition> Tools { get; }

        public IReadOnlyList<McpServerStatus> Statuses =>
            _connections.Select(connection => connection.Status).ToArray();

        private McpHub(string workingDirectory, IReadOnlyList<ServerConnection> connections)
        {
            _workingDirectory = workingDirectory;
            _connections = connections;
            _tools = connections.SelectMany(connection => connection.Tools)
                .ToDictionary(tool => tool.Definition.Name, StringComparer.Ordinal);
            var definitions = _tools.Values.Select(tool => tool.Definition).ToArray();
            Tools = Array.AsReadOnly(definitions);
        }

        public static async Task<McpHub> ActivateAsync(
            McpConfiguration configuration, McpActivation activation, CancellationToken cancellationToken)
        {
            if (activation.Mode is not (PermissionMode.Manual or PermissionMode.AcceptEdits) ||
                string.IsNullOrWhiteSpace(activation.WorkingDirectory))
            {
                throw new AgentBackendException("mcp_activation_denied", "The session mode does not allow MCP activation.");
            }

            var starting = configuration.Servers.Select(server => ConnectAsync(server, activation, cancellationToken));
            var connections = await Task.WhenAll(starting).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new McpHub(activation.WorkingDirectory, connections);
            }
            catch
            {
                await DisposeAsync(connections).ConfigureAwait(false);
                throw;
            }
        }

        public bool ValidateArguments(ToolCall call) =>
            Volatile.Read(ref _disposed) == 0 && _tools.ContainsKey(call.Name);

        public ValueTask<ToolCompleted> ExecuteAsync(BoundedToolInvocation invocation, CancellationToken cancellationToken)
        {
            var call = invocation.Call;
            if (Volatile.Read(ref _disposed) == 0 &&
                invocation.Mode is PermissionMode.Manual or PermissionMode.AcceptEdits &&
                string.Equals(invocation.Session.WorkingDirectory, _workingDirectory, StringComparison.Ordinal) &&
                _tools.TryGetValue(call.Name, out var tool))
            {
                return tool.Client.CallAsync(tool, call, cancellationToken);
            }

            var result = new ToolCompleted(call.Id, "The MCP tool is unavailable in this session.", true);
            return new ValueTask<ToolCompleted>(result);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                await DisposeAsync(_connections).ConfigureAwait(false);
            }
        }

        private static async Task<ServerConnection> ConnectAsync(
            KeyValuePair<string, Newtonsoft.Json.Linq.JToken> server, McpActivation activation, CancellationToken token)
        {
            var connection = new ServerConnection(server.Key, activation.Status);
            connection.Report(McpServerState.Connecting);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                timeout.Token.ThrowIfCancellationRequested();
                var definition = McpServerDefinition.Parse(server.Value);
                var launch = await definition.ResolveAsync(activation, timeout.Token).ConfigureAwait(false);
                var transport = await activation.Transports.ConnectAsync(launch, timeout.Token).ConfigureAwait(false);
                var client = new McpClient(server.Key, transport, launch.Secrets);
                connection.Client = client;
                connection.Tools = await client.InitializeAsync(timeout.Token).ConfigureAwait(false);
                connection.Report(McpServerState.Ready);
                _ = connection.WatchAsync(client.Closed);
            }
            catch (Exception error)
            {
                var code = error is OperationCanceledException ? "mcp_connection_cancelled" : SafeCode(error);
                await connection.DisposeAsync(code).ConfigureAwait(false);
            }

            return connection;
        }

        private static string SafeCode(Exception error) =>
            error is AgentBackendException { Code: "mcp_server_configuration_invalid" or "mcp_secret_unavailable" or
                "mcp_protocol_error" or "mcp_request_rejected" or "mcp_http_error" or "mcp_transport_closed" } protocol
                ? protocol.Code : "mcp_connection_failed";

        private static Task DisposeAsync(IEnumerable<ServerConnection> connections)
        {
            var disposals = connections.Select(connection => connection.DisposeAsync());
            return Task.WhenAll(disposals);
        }

        private sealed class ServerConnection
        {
            private readonly string _name;
            private readonly IProgress<McpServerStatus>? _progress;
            private McpServerStatus _status;
            private int _disposed;

            internal McpClient? Client { get; set; }

            internal IReadOnlyList<McpTool> Tools { get; set; } = Array.Empty<McpTool>();

            internal McpServerStatus Status => Volatile.Read(ref _status);

            internal ServerConnection(string name, IProgress<McpServerStatus>? progress)
            {
                _name = name;
                _progress = progress;
                _status = new McpServerStatus(name, McpServerState.Connecting);
            }

            internal void Report(McpServerState state, string? code = null)
            {
                var status = new McpServerStatus(_name, state) { Code = code };
                Volatile.Write(ref _status, status);
                try
                {
                    _progress?.Report(status);
                }
                catch (Exception)
                {
                }
            }

            internal async Task WatchAsync(Task closed)
            {
                await McpWire.ObserveAsync(closed).ConfigureAwait(false);
                if (Volatile.Read(ref _disposed) == 0)
                {
                    Report(McpServerState.Closed, "mcp_transport_closed");
                }
            }

            internal async Task DisposeAsync(string? connectionFailure = null)
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                try
                {
                    if (Client is not null)
                    {
                        await Client.DisposeAsync().ConfigureAwait(false);
                    }
                }
                catch (Exception error)
                {
                    var code = error is AgentBackendException { Code: "mcp_shutdown_timeout" } ? "mcp_shutdown_timeout" : "mcp_shutdown_failed";
                    Report(McpServerState.Failed, code);
                    return;
                }

                if (connectionFailure is not null)
                {
                    Report(McpServerState.Failed, connectionFailure);
                }
                else if (Client is not null)
                {
                    Report(McpServerState.Closed);
                }
            }
        }
    }

    public sealed record McpActivation(string WorkingDirectory, ISecretStore Secrets, IMcpTransportFactory Transports)
    {
        public PermissionMode Mode { get; init; }

        public StringComparer EnvironmentVariableComparer { get; init; } = StringComparer.Ordinal;

        public IProgress<McpServerStatus>? Status { get; init; }
    }

    public enum McpServerState
    {
        Connecting,
        Ready,
        Failed,
        Closed
    }

    public sealed record McpServerStatus(string Name, McpServerState State)
    {
        public string? Code { get; init; }
    }
}
