using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Mcp
{
    internal static class McpWire
    {
        internal const int MaxMessageCharacters = 4 * 1024 * 1024;

        internal static JObject Message(string method, JObject? parameters)
        {
            var message = new JObject { ["jsonrpc"] = "2.0", ["method"] = method };
            if (parameters is not null)
            {
                message["params"] = parameters;
            }

            return message;
        }

        internal static JObject Parse(string json)
        {
            if (json.Length > MaxMessageCharacters)
            {
                throw ProtocolError();
            }

            try
            {
                var message = ToolJson.ParseObject(json);
                if (message["jsonrpc"] is not JValue { Value: "2.0" })
                {
                    throw ProtocolError();
                }

                return message;
            }
            catch (JsonException)
            {
                throw ProtocolError();
            }
        }

        internal static JObject? Reply(JObject message)
        {
            if (message["method"] is not JValue { Value: string method } ||
                message["id"] is not { Type: JTokenType.String or JTokenType.Integer } id)
            {
                return null;
            }

            return method == "ping"
                ? new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JObject() }
                : new JObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = id,
                    ["error"] = new JObject { ["code"] = -32601, ["message"] = "Unsupported request." }
                };
        }

        internal static bool MatchesResponse(JObject message, long id) =>
            message["jsonrpc"] is JValue { Value: "2.0" } && message["method"] is null &&
            JToken.DeepEquals(message["id"], new JValue(id));

        internal static AgentBackendException ProtocolError() =>
            new("mcp_protocol_error", "An MCP server returned an invalid protocol message.");

        internal static AgentBackendException Closed() =>
            new("mcp_transport_closed", "The MCP connection closed.");

        internal static async Task<T> WaitAsync<T>(Task<T> read, CancellationToken token)
        {
            if (!read.IsCompleted && token.CanBeCanceled)
            {
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = token.Register(() => cancelled.TrySetResult(true));
                var finished = await Task.WhenAny(read, cancelled.Task).ConfigureAwait(false);
                if (finished != read)
                {
                    _ = ObserveAsync(read);
                    throw new OperationCanceledException(token);
                }
            }

            return await read.ConfigureAwait(false);
        }

        internal static async Task ObserveAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }
}
