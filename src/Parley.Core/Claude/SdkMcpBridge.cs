using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    internal sealed class SdkMcpBridge
    {
        private const string Server = "parley";
        private readonly Binding _binding;
        private readonly IAgentSink? _sink;
        internal PermissionMode Mode { get; set; }

        internal SdkMcpBridge(Binding binding, IAgentSink? sink, PermissionMode mode)
        {
            _binding = binding;
            _sink = sink;
            Mode = mode;
        }

        internal static JObject Configuration(Binding binding)
        {
            var servers = new JObject();
            if (binding.IsConfigured)
            {
                servers[Server] = new JObject { ["type"] = "sdk", ["name"] = Server };
            }

            return new JObject { ["mcpServers"] = servers };
        }

        internal static string Fingerprint(Binding binding) =>
            binding.IsConfigured ? ClaudeWire.Serialize(DescribeTools(binding, binding.Mode)) : string.Empty;

        internal static async Task<JObject?> InitializeAsync(JObject envelope, Binding binding, CancellationToken token)
        {
            if (envelope["request"] is not JObject request || (string?)request["subtype"] != "mcp_message" ||
                (string?)envelope["request_id"] is not { } id)
            {
                return null;
            }

            var bridge = new SdkMcpBridge(binding, null, binding.Mode);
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
            var method = _binding.IsConfigured && (string?)request["server_name"] == Server ? (string?)raw?["method"] : null;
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
                    var tools = DescribeTools(_binding, Mode);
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

        private static JArray DescribeTools(Binding binding, PermissionMode mode)
        {
            var tools = new JArray();
            if (binding.Policy is { } policy)
            {
                var governed = binding.StableCatalog ? policy.ThreadTools() : policy.AdvertisedTools(mode);
                for (var i = 0; i < governed.Count; i++)
                {
                    var tool = governed[i];
                    var schema = ToolJson.ParseObject(tool.ParametersJson);
                    var definition = new JObject { ["name"] = tool.Name, ["description"] = tool.Description, ["inputSchema"] = schema };
                    tools.Add(definition);
                }

                return tools;
            }

            if (mode == PermissionMode.Plan && !binding.StableCatalog)
            {
                return tools;
            }

            var legacy = binding.Host!.Tools;
            for (var i = 0; i < legacy.Count; i++)
            {
                var tool = legacy[i];
                var schema = JObject.Parse(tool.InputSchemaJson);
                var definition = new JObject { ["name"] = tool.Name, ["description"] = tool.Description, ["inputSchema"] = schema };
                tools.Add(definition);
            }

            return tools;
        }

        private async Task<JObject> InvokeAsync(JObject parameters, CancellationToken token)
        {
            if (_binding.Policy is { } policy)
            {
                return await InvokeGovernedAsync(parameters, policy, token).ConfigureAwait(false);
            }

            if (Mode == PermissionMode.Plan)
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

            if (_binding.Host is IClaudeToolResultBridge typed)
            {
                var outcome = await typed.InvokeWithResultAsync(call, token).ConfigureAwait(false);
                return Result(outcome.Text, outcome.IsError);
            }

            var result = await _binding.Host!.InvokeAsync(call, token).ConfigureAwait(false);
            return Result(result, false);
        }

        private async Task<JObject> InvokeGovernedAsync(JObject parameters, SessionToolPolicy policy, CancellationToken token)
        {
            if (parameters["name"]?.Type != JTokenType.String)
            {
                return Result("Unknown host tool.", true);
            }

            var name = (string)parameters["name"]!;
            var id = Guid.NewGuid().ToString("N");
            var input = parameters["arguments"];
            var arguments = input is null ? "{}" : ClaudeWire.Serialize(input);
            var call = new ToolCall(id, name, arguments);
            var turn = (Mode, Sink: _sink!);
            var completed = await policy.DispatchAsync(call, turn, token).ConfigureAwait(false);
            return Result(completed.Result, completed.IsError);
        }

        internal bool IsGovernedMcpTool(string? qualifiedName)
        {
            const string prefix = "mcp__" + Server + "__";
            if (_binding.Policy is not { } policy || qualifiedName is null ||
                !qualifiedName.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }

            var name = qualifiedName.Substring(prefix.Length);
            return policy.Registry.TryFind(name, out _);
        }

        private bool IsRegistered(string name)
        {
            var tools = _binding.Host!.Tools;
            for (var i = 0; i < tools.Count; i++)
            {
                if (tools[i].Name == name)
                {
                    return true;
                }
            }

            return false;
        }

        internal sealed record Binding(IClaudeToolBridge? Host, SessionToolPolicy? Policy, PermissionMode Mode = PermissionMode.Manual)
        {
            internal bool StableCatalog { get; init; }

            internal bool IsConfigured => Policy is null ? Host is not null : Policy.Registry.Tools.Count > 0;
        }

        private static JObject Result(string text, bool isError)
        {
            var block = new JObject { ["type"] = "text", ["text"] = text };
            var content = new JArray(block);
            return new JObject { ["content"] = content, ["isError"] = isError };
        }
    }
}
