using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    internal sealed class SdkMcpBridge
    {
        private const string Server = "parley";
        private readonly IClaudeToolBridge? _host;
        private readonly IAgentSink? _sink;
        private readonly PermissionMode _mode;

        internal SdkMcpBridge(IClaudeToolBridge? host, IAgentSink? sink, PermissionMode mode)
        {
            _host = host;
            _sink = sink;
            _mode = mode;
        }

        internal static JObject Configuration(IClaudeToolBridge? host)
        {
            var servers = new JObject();
            if (host is not null)
            {
                servers[Server] = new JObject { ["type"] = "sdk", ["name"] = Server };
            }

            return new JObject { ["mcpServers"] = servers };
        }

        internal static async Task<JObject?> InitializeAsync(JObject envelope, IClaudeToolBridge? host, CancellationToken token)
        {
            if (envelope["request"] is not JObject request || (string?)request["subtype"] != "mcp_message" ||
                (string?)envelope["request_id"] is not { } id)
            {
                return null;
            }

            var bridge = new SdkMcpBridge(host, null, PermissionMode.Plan);
            var result = await bridge.HandleAsync(request, token).ConfigureAwait(false);
            return ClaudeWire.Reply(id, result);
        }

        internal async Task<JObject> HandleAsync(JObject request, CancellationToken token)
        {
            var raw = request["message"] as JObject;
            var id = raw?["id"];
            var response = new JObject { ["jsonrpc"] = "2.0" };
            if (id is null || id.Type == JTokenType.Null)
            {
                return new JObject { ["mcp_response"] = response };
            }

            response["id"] = id;
            var method = _host is not null && (string?)request["server_name"] == Server ? (string?)raw?["method"] : null;
            switch (method)
            {
                case "initialize":
                    response["result"] = new JObject
                    {
                        ["protocolVersion"] = (string?)raw?["params"]?["protocolVersion"] ?? "2025-06-18",
                        ["capabilities"] = new JObject { ["tools"] = new JObject() },
                        ["serverInfo"] = new JObject { ["name"] = Server, ["version"] = "0.1.0" }
                    };
                    break;
                case "ping":
                    response["result"] = new JObject();
                    break;
                case "tools/list":
                    var tools = DescribeTools(_host!);
                    response["result"] = new JObject { ["tools"] = tools };
                    break;
                case "tools/call" when raw is not null && raw["params"] is JObject parameters && _sink is not null:
                    response["result"] = await InvokeAsync(parameters, token).ConfigureAwait(false);
                    break;
                default:
                    response["error"] = new JObject { ["code"] = -32601, ["message"] = "Unknown host MCP method." };
                    break;
            }

            return new JObject { ["mcp_response"] = response };
        }

        private static JArray DescribeTools(IClaudeToolBridge host)
        {
            var tools = new JArray();
            for (var i = 0; i < host.Tools.Count; i++)
            {
                var tool = host.Tools[i];
                var schema = JObject.Parse(tool.InputSchemaJson);
                var definition = new JObject { ["name"] = tool.Name, ["description"] = tool.Description, ["inputSchema"] = schema };
                tools.Add(definition);
            }

            return tools;
        }

        private async Task<JObject> InvokeAsync(JObject parameters, CancellationToken token)
        {
            if (_mode == PermissionMode.Plan)
            {
                return Result("Host tools are disabled in Plan mode.", true);
            }

            var name = (string?)parameters["name"];
            if (name is null || !IsRegistered(name))
            {
                return Result("Unknown host tool.", true);
            }

            var input = parameters["arguments"] as JObject ?? new JObject();
            var id = Guid.NewGuid().ToString("N");
            var json = ClaudeWire.Serialize(input);
            var call = new ToolCall(id, name, json);
            var approval = await _sink!.RequestApprovalAsync(call, token).ConfigureAwait(false);
            if (!approval.Allowed)
            {
                return Result("Host tool access denied.", true);
            }

            token.ThrowIfCancellationRequested();
            if (approval.UpdatedArgumentsJson is { } adjusted)
            {
                var approved = JObject.Parse(adjusted);
                var approvedJson = ClaudeWire.Serialize(approved);
                call = call with { ArgumentsJson = approvedJson };
            }

            var result = await _host!.InvokeAsync(call, token).ConfigureAwait(false);
            return Result(result, false);
        }

        private bool IsRegistered(string name)
        {
            var tools = _host!.Tools;
            for (var i = 0; i < tools.Count; i++)
            {
                if (tools[i].Name == name)
                {
                    return true;
                }
            }

            return false;
        }

        private static JObject Result(string text, bool isError)
        {
            var block = new JObject { ["type"] = "text", ["text"] = text };
            var content = new JArray(block);
            return new JObject { ["content"] = content, ["isError"] = isError };
        }
    }
}
