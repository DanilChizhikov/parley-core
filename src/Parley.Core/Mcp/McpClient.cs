using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Mcp
{
    internal sealed class McpClient : IAsyncDisposable
    {
        private const string ProtocolVersion = "2025-11-25";
        private readonly IMcpTransport _transport;
        private readonly IReadOnlyList<string> _secrets;
        private readonly string _name;
        private readonly CancellationTokenSource _lifetime = new();
        private long _requestId;

        internal Task Closed => _transport.Closed;

        internal McpClient(string name, IMcpTransport transport, IReadOnlyList<string> secrets)
        {
            _name = name;
            _transport = transport;
            _secrets = secrets.OrderByDescending(secret => secret.Length).ToArray();
        }

        internal async Task<IReadOnlyList<McpTool>> InitializeAsync(CancellationToken token)
        {
            var parameters = new JObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["capabilities"] = new JObject(),
                ["clientInfo"] = new JObject { ["name"] = "Parley", ["version"] = "1.0.0" }
            };
            var result = await RequestAsync("initialize", parameters, token).ConfigureAwait(false);
            var version = (string?)result["protocolVersion"];
            if (version is not (ProtocolVersion or "2025-06-18" or "2025-03-26" or "2024-11-05") ||
                result["capabilities"] is not JObject capabilities || result["serverInfo"] is not JObject)
            {
                throw McpWire.ProtocolError();
            }

            _transport.UseProtocolVersion(version);
            var initialized = McpWire.Message("notifications/initialized", null);
            await _transport.NotifyAsync(initialized, token).ConfigureAwait(false);
            return capabilities["tools"] is JObject
                ? await ListAsync(token).ConfigureAwait(false)
                : Array.Empty<McpTool>();
        }

        internal async ValueTask<ToolCompleted> CallAsync(McpTool tool, ToolCall call, CancellationToken token)
        {
            if (Closed.IsCompleted)
            {
                return new ToolCompleted(call.Id, "The MCP connection is closed.", true);
            }

            using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
            try
            {
                var arguments = ToolJson.ParseObject(call.ArgumentsJson);
                var parameters = new JObject { ["name"] = tool.RemoteName, ["arguments"] = arguments };
                var result = await RequestAsync("tools/call", parameters, operation.Token).ConfigureAwait(false);
                if (result["content"] is not JArray ||
                    (result["isError"] is { } error && error.Type != JTokenType.Boolean))
                {
                    throw McpWire.ProtocolError();
                }

                var isError = (bool?)result["isError"] ?? false;
                var output = Redact(result);
                var json = output.ToString(Formatting.None);
                return new ToolCompleted(call.Id, json, isError);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }
            catch (Exception)
            {
                return new ToolCompleted(call.Id, "The MCP tool call failed.", true);
            }
        }

        private async Task<IReadOnlyList<McpTool>> ListAsync(CancellationToken token)
        {
            var tools = new SortedDictionary<string, McpTool>(StringComparer.Ordinal);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            do
            {
                var parameters = cursor is null ? null : new JObject { ["cursor"] = cursor };
                var result = await RequestAsync("tools/list", parameters, token).ConfigureAwait(false);
                if (result["tools"] is not JArray entries)
                {
                    throw McpWire.ProtocolError();
                }

                for (var i = 0; i < entries.Count; i++)
                {
                    var tool = ReadTool(entries[i]);
                    if (!tools.TryAdd(tool.RemoteName, tool) || tools.Count > 4096)
                    {
                        throw McpWire.ProtocolError();
                    }
                }

                cursor = result["nextCursor"] switch
                {
                    null => null,
                    JValue { Value: string next } when cursors.Count < 128 && cursors.Add(next) => next,
                    _ => throw McpWire.ProtocolError()
                };
            } while (cursor is not null);

            return tools.Values.ToArray();
        }

        private McpTool ReadTool(JToken value)
        {
            if (value is not JObject item || item["name"] is not JValue { Value: string name } ||
                string.IsNullOrWhiteSpace(name) || item["inputSchema"] is not JObject schema ||
                schema["type"] is not JValue { Value: "object" })
            {
                throw McpWire.ProtocolError();
            }

            var alias = McpToolAlias.Create(_name, name);
            var description = item["description"] is JValue { Value: string text } ? text : string.Empty;
            var label = RedactText($"MCP tool {_name}/{name}. {description}");
            var sanitized = Redact(schema);
            var parameters = sanitized.ToString(Formatting.None);
            var definition = new ToolDefinition(alias, label, parameters) { Effect = ToolEffect.Opaque };
            return new McpTool(this, name, definition);
        }

        private async Task<JObject> RequestAsync(string method, JObject? parameters, CancellationToken token)
        {
            var id = Interlocked.Increment(ref _requestId);
            var request = McpWire.Message(method, parameters);
            request["id"] = id;
            JObject response;
            try
            {
                response = await _transport.RequestAsync(request, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (method != "initialize" && token.IsCancellationRequested)
            {
                await CancelAsync(id).ConfigureAwait(false);
                throw;
            }

            if (!McpWire.MatchesResponse(response, id))
            {
                throw McpWire.ProtocolError();
            }

            if (response["error"] is JObject && response["result"] is null)
            {
                throw new AgentBackendException("mcp_request_rejected", "The MCP server rejected a request.");
            }

            if (response["error"] is not null || response["result"] is not JObject result)
            {
                throw McpWire.ProtocolError();
            }

            return result;
        }

        private async Task CancelAsync(long id)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var parameters = new JObject { ["requestId"] = id };
            var message = McpWire.Message("notifications/cancelled", parameters);
            try
            {
                await _transport.NotifyAsync(message, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        private JToken Redact(JToken token)
        {
            if (_secrets.Count == 0)
            {
                return token;
            }

            switch (token)
            {
                case JObject obj:
                    var sanitized = new JObject();
                    foreach (var property in obj)
                    {
                        var key = RedactText(property.Key);
                        var value = property.Value ?? JValue.CreateNull();
                        sanitized[key] = Redact(value);
                    }

                    return sanitized;
                case JArray array:
                    var list = new JArray();
                    for (var i = 0; i < array.Count; i++)
                    {
                        var item = Redact(array[i]);
                        list.Add(item);
                    }

                    return list;
                case JValue { Value: string text }:
                    var safe = RedactText(text);
                    return new JValue(safe);
                default:
                    return token.DeepClone();
            }
        }

        private string RedactText(string text)
        {
            for (var i = 0; i < _secrets.Count; i++)
            {
                text = text.Replace(_secrets[i], "[redacted]");
            }

            return text;
        }

        public async ValueTask DisposeAsync()
        {
            _lifetime.Cancel();
            try
            {
                await _transport.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _lifetime.Dispose();
            }
        }
    }

    internal sealed record McpTool(McpClient Client, string RemoteName, ToolDefinition Definition);
}
