using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    internal static class ClaudeWire
    {
        internal static string Serialize(JToken message) => message.ToString(Formatting.None);

        internal static JObject UserMessage(TurnRequest request, string? sessionId, string? id = null)
        {
            var content = new JArray();
            for (var i = 0; i < request.Images.Count; i++)
            {
                var image = request.Images[i];
                var source = new JObject
                {
                    ["type"] = "base64",
                    ["media_type"] = image.MediaType,
                    ["data"] = Convert.ToBase64String(image.Data.Span)
                };
                var part = new JObject { ["type"] = "image", ["source"] = source };
                content.Add(part);
            }

            if (request.Prompt.Length != 0 || content.Count == 0)
            {
                var text = new JObject { ["type"] = "text", ["text"] = request.Prompt };
                content.Add(text);
            }

            return new JObject
            {
                ["type"] = "user",
                ["message"] = new JObject { ["role"] = "user", ["content"] = content },
                ["parent_tool_use_id"] = null,
                ["session_id"] = sessionId ?? string.Empty,
                ["uuid"] = id ?? Guid.NewGuid().ToString("D")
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

        internal static JObject Permission(ApprovalDecision decision, JObject original, string? tool = null)
        {
            if (!decision.Allowed)
            {
                return new JObject { ["behavior"] = "deny", ["message"] = decision.Message ?? "Tool access denied." };
            }

            JObject input;
            try
            {
                input = decision.UpdatedArgumentsJson is { } adjusted ? JObject.Parse(adjusted) : original;
                if (tool == "AskUserQuestion" && original["questions"] is JArray questions && input["answers"] is JObject answers)
                {
                    var mapped = new JObject();
                    for (var i = 0; i < questions.Count; i++)
                    {
                        if (questions[i] is not JObject question || (string?)question["question"] is not { } prompt)
                        {
                            continue;
                        }

                        var key = (string?)question["id"] ?? prompt;
                        if ((answers[key] ?? answers[prompt]) is { } answer)
                        {
                            mapped[prompt] = answer;
                        }
                    }

                    input["questions"] = questions;
                    input["answers"] = mapped;
                }
            }
            catch (JsonException)
            {
                return new JObject { ["behavior"] = "deny", ["message"] = "Invalid approved tool input." };
            }

            var response = new JObject { ["behavior"] = "allow", ["updatedInput"] = input };
            if (tool == "ExitPlanMode" && decision.ApprovedMode is PermissionMode.Manual or PermissionMode.AcceptEdits)
            {
                var mode = decision.ApprovedMode == PermissionMode.Manual ? "default" : "acceptEdits";
                var update = new JObject { ["type"] = "setMode", ["mode"] = mode, ["destination"] = "session" };
                response["updatedPermissions"] = new JArray(update);
            }

            return response;
        }
    }
}
