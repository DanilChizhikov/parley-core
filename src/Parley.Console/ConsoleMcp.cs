using Parley.Core;
using Parley.Core.Mcp;

namespace Parley.ConsoleHost;

internal static class ConsoleMcp
{
    internal static async Task<McpHub?> ActivateAsync(
        ConsoleMcpRequest request, HttpMessageInvoker http, CancellationToken token)
    {
        var options = request.Options;
        if (!options.EnableMcp)
        {
            if (options.GlobalMcpConfiguration is not null)
            {
                throw new ArgumentException("A global MCP configuration requires --mcp.");
            }

            return null;
        }

        if (options.Mode is not (PermissionMode.Manual or PermissionMode.AcceptEdits) || request.Backend == "reference")
        {
            throw new AgentBackendException("mcp_activation_denied", "The backend or session mode does not allow MCP activation.");
        }

        var files = ConsoleFileSystem.Instance;
        var boundary = new ToolPathBoundary(files);
        try
        {
            boundary.CanonicalDirectory(request.WorkingDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new AgentBackendException("tool_working_directory_invalid", "MCP activation requires a valid working directory without links.");
        }

        var paths = new McpConfigurationPaths(request.ProjectRoot, Environment.CurrentDirectory)
        {
            GlobalConfiguration = options.GlobalMcpConfiguration
        };
        var configuration = await McpConfiguration.LoadAsync(files, paths, token);
        var processes = new ConsoleProcessRunner();
        var secrets = OsSecretStore.Create(processes);
        var transports = new McpTransportFactory(processes, http);
        var environmentNames = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var activation = new McpActivation(request.WorkingDirectory, secrets, transports)
        {
            Mode = options.Mode,
            EnvironmentVariableComparer = environmentNames,
            Status = new StatusWriter()
        };
        return await McpHub.ActivateAsync(configuration, activation, token);
    }

    internal static HttpMessageInvoker CreateHttpInvoker()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        return new HttpMessageInvoker(handler);
    }

    private sealed class StatusWriter : IProgress<McpServerStatus>
    {
        public void Report(McpServerStatus status)
        {
            var detail = status.Code is null ? string.Empty : $" ({status.Code})";
            Console.Error.WriteLine($"MCP {status.Name}: {status.State}{detail}.");
        }
    }
}

internal sealed record ConsoleMcpRequest(
    string ProjectRoot, string WorkingDirectory, string Backend, ConsoleSessionOptions Options);
