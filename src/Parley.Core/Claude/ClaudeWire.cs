using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    internal static class ClaudeWire
    {
        internal static string Serialize(JToken message) => message.ToString(Formatting.None);

        internal static JObject UserMessage(string prompt, string? sessionId)
        {
            var text = new JObject { ["type"] = "text", ["text"] = prompt };
            var content = new JArray(text);
            return new JObject
            {
                ["type"] = "user",
                ["message"] = new JObject { ["role"] = "user", ["content"] = content },
                ["parent_tool_use_id"] = null,
                ["session_id"] = sessionId ?? string.Empty
            };
        }

        internal static JObject Request(string id, JObject request) =>
            new JObject { ["type"] = "control_request", ["request_id"] = id, ["request"] = request };

        internal static JObject Reply(string id, JToken response) => new JObject
        {
            ["type"] = "control_response",
            ["response"] = new JObject { ["subtype"] = "success", ["request_id"] = id, ["response"] = response }
        };

        internal static JObject Error(string id) => new JObject
        {
            ["type"] = "control_response",
            ["response"] = new JObject
            {
                ["subtype"] = "error",
                ["request_id"] = id,
                ["error"] = "Unsupported or failed control request."
            }
        };

        internal static JObject Permission(ApprovalDecision decision, JObject original)
        {
            if (!decision.Allowed)
            {
                return new JObject { ["behavior"] = "deny", ["message"] = decision.Message ?? "Tool access denied." };
            }

            JObject input;
            try
            {
                input = decision.UpdatedArgumentsJson is { } adjusted ? JObject.Parse(adjusted) : original;
            }
            catch (JsonException)
            {
                return new JObject { ["behavior"] = "deny", ["message"] = "Invalid approved tool input." };
            }

            return new JObject { ["behavior"] = "allow", ["updatedInput"] = input };
        }
    }
}
