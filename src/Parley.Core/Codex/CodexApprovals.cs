using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Codex
{
    internal static class CodexApprovals
    {
        private const string Command = "item/commandExecution/requestApproval";
        private const string Change = "item/fileChange/requestApproval";
        private const string Permissions = "item/permissions/requestApproval";
        private const string Input = "item/tool/requestUserInput";

        public static bool Supports(string method)
        {
            return method is Command or Change or Permissions or Input;
        }

        public static bool CanApprove(string method, PermissionMode mode, bool governed)
        {
            return (method == Input && mode != PermissionMode.DontAsk) ||
                (!governed && mode is PermissionMode.Manual or PermissionMode.AcceptEdits);
        }

        public static ToolCall ToCall(JObject message, JObject parameters, JObject? item)
        {
            var method = (string?)message["method"];
            var id = CodexRpc.RequestKey(message["id"]!);
            var name = method switch
            {
                Command => "Bash",
                Change => "ApplyPatch",
                Permissions => "RequestPermissions",
                _ => "AskUserQuestion"
            };

            var arguments = (JObject)parameters.DeepClone();
            if (method == Command && arguments["command"] is null)
            {
                arguments["command"] = item?["command"]?.DeepClone();
            }

            if (method == Change && arguments["changes"] is null)
            {
                arguments["changes"] = item?["changes"]?.DeepClone() ?? new JArray();
            }

            var json = arguments.ToString(Formatting.None);
            return new ToolCall(id, name, json);
        }

        public static JObject Response(JObject message, JObject parameters, ApprovalDecision decision)
        {
            var result = (string?)message["method"] switch
            {
                Permissions => GrantedPermissions(parameters, decision),
                Input => Answers(parameters, decision),
                _ => CommandDecision(parameters, decision)
            };

            return new JObject { ["id"] = message["id"]!.DeepClone(), ["result"] = result };
        }

        private static JObject CommandDecision(JObject parameters, ApprovalDecision decision)
        {
            var allowed = decision.Allowed && string.IsNullOrWhiteSpace(decision.UpdatedArgumentsJson);
            var choices = parameters["availableDecisions"] as JArray;
            var accepted = allowed && (choices is null || HasChoice(choices, "accept"));
            var declined = choices is null || HasChoice(choices, "decline");
            var value = accepted ? "accept" : declined ? "decline" : "cancel";
            return new JObject { ["decision"] = value };
        }

        private static bool HasChoice(JArray choices, string expected)
        {
            for (var i = 0; i < choices.Count; i++)
            {
                if (choices[i].Type == JTokenType.String && (string?)choices[i] == expected)
                {
                    return true;
                }
            }

            return false;
        }

        private static JObject GrantedPermissions(JObject parameters, ApprovalDecision decision)
        {
            var allowed = decision.Allowed && string.IsNullOrWhiteSpace(decision.UpdatedArgumentsJson);
            var granted = allowed ? parameters["permissions"]?.DeepClone() : null;
            return new JObject { ["permissions"] = granted ?? new JObject(), ["scope"] = "turn" };
        }

        private static JObject Answers(JObject parameters, ApprovalDecision decision)
        {
            var answers = new JObject();
            if (!decision.Allowed || parameters["questions"] is not JArray questions)
            {
                return new JObject { ["answers"] = answers };
            }

            JObject? input;
            try
            {
                input = string.IsNullOrWhiteSpace(decision.UpdatedArgumentsJson)
                    ? null
                    : JObject.Parse(decision.UpdatedArgumentsJson!);
            }
            catch (JsonException)
            {
                return new JObject { ["answers"] = answers };
            }

            var provided = input?["answers"] as JObject;
            var response = input?["response"]?.Type == JTokenType.String ? (string?)input["response"] : decision.Message;
            for (var i = 0; i < questions.Count; i++)
            {
                if (questions[i] is not JObject question || (string?)question["id"] is not string id)
                {
                    continue;
                }

                var label = (string?)question["question"] ?? id;
                var answer = provided?[id] ?? provided?[label];
                var values = AnswerValues(answer, response);
                answers[id] = new JObject { ["answers"] = values };
            }

            return new JObject { ["answers"] = answers };
        }

        private static JArray AnswerValues(JToken? answer, string? response)
        {
            var values = new JArray();
            if (answer is JArray array)
            {
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i].Type == JTokenType.String)
                    {
                        values.Add(array[i].DeepClone());
                    }
                }
            }
            else if (answer?.Type == JTokenType.String)
            {
                values.Add(answer.DeepClone());
            }
            else if (!string.IsNullOrWhiteSpace(response))
            {
                values.Add(response);
            }

            return values;
        }
    }
}
