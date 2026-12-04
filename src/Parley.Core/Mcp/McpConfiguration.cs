using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Mcp
{
    public sealed class McpConfiguration
    {
        internal IReadOnlyDictionary<string, JToken> Servers { get; }

        public IReadOnlyList<string> ServerNames { get; }

        private McpConfiguration(IReadOnlyDictionary<string, JToken> servers)
        {
            Servers = servers;
            var names = servers.Keys.ToArray();
            ServerNames = Array.AsReadOnly(names);
        }

        public static async Task<McpConfiguration> LoadAsync(
            IFileSystem files, McpConfigurationPaths paths, CancellationToken cancellationToken)
        {
            var root = files.GetFullPath(paths.ProjectRoot, paths.BaseDirectory);
            var relativePath = Path.Combine(".parley", "mcp.json");
            var project = files.GetFullPath(relativePath, root);
            var servers = new SortedDictionary<string, JToken>(StringComparer.Ordinal);
            if (paths.GlobalConfiguration is { } global)
            {
                var path = files.GetFullPath(global, paths.BaseDirectory);
                await MergeAsync(files, (path, servers), cancellationToken).ConfigureAwait(false);
            }

            await MergeAsync(files, (project, servers), cancellationToken).ConfigureAwait(false);
            return new McpConfiguration(servers);
        }

        private static async Task MergeAsync(
            IFileSystem files, (string Path, IDictionary<string, JToken> Servers) target, CancellationToken token)
        {
            var request = new FileOpenRequest(target.Path, FileMode.Open, FileAccess.Read);
            try
            {
                using var stream = await files.OpenAsync(request, token).ConfigureAwait(false);
                using var reader = new McpTextReader(stream);
                var json = await reader.ReadToEndAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var configuration = ToolJson.ParseObject(json);
                if (configuration.Count != 1 || configuration["mcpServers"] is not JObject servers)
                {
                    throw new JsonReaderException();
                }

                foreach (var server in servers)
                {
                    if (!ToolRegistry.IsToolName(server.Key))
                    {
                        throw new JsonReaderException();
                    }

                    target.Servers[server.Key] = server.Value ?? JValue.CreateNull();
                }
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or AgentBackendException)
            {
                throw new AgentBackendException("mcp_configuration_invalid", "An MCP configuration could not be read.");
            }
        }
    }

    public sealed record McpConfigurationPaths(string ProjectRoot, string BaseDirectory)
    {
        public string? GlobalConfiguration { get; init; }
    }
}
