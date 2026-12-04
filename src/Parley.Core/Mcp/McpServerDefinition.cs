using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Mcp
{
    internal sealed record McpServerDefinition(string? Command, Uri? Endpoint, IReadOnlyList<string> Arguments)
    {
        internal JObject? Variables { get; init; }

        internal static McpServerDefinition Parse(JToken value)
        {
            if (value is not JObject definition)
            {
                throw Invalid();
            }

            var transport = String(definition["transport"]);
            var stdio = transport == "stdio";
            if (!stdio && transport != "http")
            {
                throw Invalid();
            }

            foreach (var field in definition)
            {
                if (field.Key != "transport" &&
                    !(stdio ? field.Key is "command" or "args" or "env" : field.Key is "url" or "headers"))
                {
                    throw Invalid();
                }
            }

            var variables = definition[stdio ? "env" : "headers"];
            if (variables is not null && variables is not JObject)
            {
                throw Invalid();
            }

            var args = new List<string>();
            if (definition["args"] is JArray array)
            {
                for (var i = 0; i < array.Count; i++)
                {
                    args.Add(String(array[i]));
                }
            }
            else if (definition["args"] is not null)
            {
                throw Invalid();
            }

            if (stdio)
            {
                var command = String(definition["command"]);
                if (string.IsNullOrWhiteSpace(command))
                {
                    throw Invalid();
                }

                return new McpServerDefinition(command, null, args) { Variables = variables as JObject };
            }

            var url = String(definition["url"]);
            if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https") ||
                endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
            {
                throw Invalid();
            }

            return new McpServerDefinition(null, endpoint, args) { Variables = variables as JObject };
        }

        internal async Task<McpLaunch> ResolveAsync(ISecretStore store, string cwd, CancellationToken token)
        {
            var ignoreCase = Endpoint is not null || RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            var comparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var values = new Dictionary<string, string>(comparer);
            var secrets = new List<string>();
            if (Variables is not null)
            {
                foreach (var entry in Variables)
                {
                    if (string.IsNullOrWhiteSpace(entry.Key) || entry.Key.IndexOf('\0') >= 0 || entry.Key.IndexOf('=') >= 0 ||
                        (Endpoint is not null && IsManagedHeader(entry.Key)))
                    {
                        throw Invalid();
                    }

                    var value = entry.Value;
                    string resolved;
                    if (value is JObject reference && reference.Count == 1)
                    {
                        var key = String(reference["secretRef"]);
                        if (string.IsNullOrWhiteSpace(key))
                        {
                            throw Invalid();
                        }

                        resolved = await store.GetAsync(key, token).ConfigureAwait(false) ?? string.Empty;
                        if (resolved.Length == 0)
                        {
                            throw new AgentBackendException("mcp_secret_unavailable", "An MCP credential is unavailable.");
                        }

                        secrets.Add(resolved);
                        if (Endpoint is not null && entry.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) &&
                            System.Net.Http.Headers.AuthenticationHeaderValue.TryParse(resolved, out var authorization) &&
                            !string.IsNullOrWhiteSpace(authorization.Parameter) &&
                            (authorization.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
                                authorization.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)))
                        {
                            secrets.Add(authorization.Parameter);
                        }
                    }
                    else
                    {
                        if (IsCredentialName(entry.Key))
                        {
                            throw Invalid();
                        }

                        resolved = String(value);
                    }

                    if (!values.TryAdd(entry.Key, resolved))
                    {
                        throw Invalid();
                    }
                }
            }

            if (Endpoint is { IsLoopback: false, Scheme: "http" } && secrets.Count != 0)
            {
                throw Invalid();
            }

            ProcessRequest? process = null;
            if (Command is not null)
            {
                var request = new ProcessRequest(Command, Arguments, cwd);
                var environment = new Dictionary<string, string?>(comparer);
                foreach (var entry in values)
                {
                    environment.Add(entry.Key, entry.Value);
                }

                process = request.WithEnvironment(environment);
            }

            return new McpLaunch(process, Endpoint, values) { Secrets = secrets };
        }

        private static bool IsManagedHeader(string name) =>
            name.Equals("Accept", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Mcp-Session-Id", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Mcp-Protocol-Version", StringComparison.OrdinalIgnoreCase);

        private static bool IsCredentialName(string name)
        {
            var normalized = name.Replace("-", "").Replace("_", "");
            return normalized.IndexOf("authorization", StringComparison.OrdinalIgnoreCase) >= 0 ||
                normalized.IndexOf("apikey", StringComparison.OrdinalIgnoreCase) >= 0 ||
                normalized.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0 ||
                normalized.IndexOf("secret", StringComparison.OrdinalIgnoreCase) >= 0 ||
                normalized.IndexOf("token", StringComparison.OrdinalIgnoreCase) >= 0 ||
                normalized.IndexOf("cookie", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string String(JToken? token) =>
            token is JValue { Value: string value } && value.IndexOf('\0') < 0 ? value : throw Invalid();

        private static AgentBackendException Invalid() =>
            new("mcp_server_configuration_invalid", "An MCP server definition is invalid.");
    }
}
