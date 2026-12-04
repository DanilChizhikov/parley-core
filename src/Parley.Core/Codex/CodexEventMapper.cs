using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Codex
{
    internal sealed class CodexEventMapper
    {
        private readonly IAgentSink _sink;
        private readonly Dictionary<string, JObject> _items = new();
        private readonly HashSet<string> _textStreams = new();

        internal string? PlanText { get; private set; }

        private JToken? _usageTotal;

        public CodexEventMapper(IAgentSink sink)
        {
            _sink = sink;
        }

        public JObject? FindItem(string? itemId)
        {
            return itemId is not null && _items.TryGetValue(itemId, out var item) ? item : null;
        }

        public async Task PublishAsync(string method, JObject parameters, CancellationToken token)
        {
            BackendEvent? message = method switch
            {
                "item/agentMessage/delta" => Text(parameters),
                "item/reasoning/textDelta" or "item/reasoning/summaryTextDelta" =>
                    (string?)parameters["delta"] is string reasoning ? new ReasoningDelta(reasoning) : null,
                "item/started" => Start(parameters["item"] as JObject),
                "item/completed" => Complete(parameters["item"] as JObject),
                "turn/plan/updated" => PlanUpdated(parameters),
                "item/commandExecution/outputDelta" or "item/fileChange/outputDelta" => null,
                "thread/tokenUsage/updated" => Usage(parameters["tokenUsage"] as JObject),
                "account/rateLimits/updated" => RateLimits(parameters["rateLimits"] as JObject),
                "error" when (bool?)parameters["willRetry"] == true =>
                    new BackendNotice("codex_retry", "Codex is retrying a request."),
                "warning" or "configWarning" => new BackendNotice("codex_warning", "Codex reported a warning."),
                "deprecationNotice" => new BackendNotice("codex_deprecation", "Codex reported a deprecation."),
                "model/rerouted" => new BackendNotice("codex_model_rerouted", "Codex switched models."),
                _ => default(BackendEvent)
            };

            if (message is not null)
            {
                await _sink.PublishAsync(message, token).ConfigureAwait(false);
            }
        }

        private TextDelta? Text(JObject parameters)
        {
            if ((string?)parameters["itemId"] is string id)
            {
                _textStreams.Add(id);
            }

            return (string?)parameters["delta"] is string text ? new TextDelta(text) : null;
        }

        private BackendEvent? Start(JObject? item)
        {
            if (item is null || (string?)item["id"] is not string id)
            {
                return null;
            }

            _items[id] = item;
            var name = ToolName(item);
            if (name is null)
            {
                return null;
            }

            var arguments = ToolArguments(item);
            var json = arguments.ToString(Formatting.None);
            var tool = new ToolCall(id, name, json);
            return new ToolStarted(tool);
        }

        private BackendEvent? Complete(JObject? item)
        {
            if (item is null || (string?)item["id"] is not string id)
            {
                return null;
            }

            _items.Remove(id);
            var type = (string?)item["type"];
            if (type == "agentMessage")
            {
                var streamed = _textStreams.Remove(id);
                return !streamed && (string?)item["text"] is string text ? new TextDelta(text) : null;
            }

            if (type == "contextCompaction")
            {
                return new BackendNotice("codex_context_compacted", "Codex compacted the conversation.");
            }

            if (ToolName(item) is null)
            {
                return null;
            }

            var status = (string?)item["status"];
            var failed = status is "failed" or "declined" || (bool?)item["success"] == false ||
                ((int?)item["exitCode"] ?? 0) != 0;
            if (type == "plan" && !failed && item["text"]?.Type == JTokenType.String)
            {
                PlanText = (string?)item["text"];
            }

            var result = (string?)item["aggregatedOutput"] ?? (string?)item["text"] ??
                item["result"]?.ToString(Formatting.None) ?? status ?? string.Empty;
            return new ToolCompleted(id, result, failed);
        }

        private static CodexPlanUpdated? PlanUpdated(JObject parameters)
        {
            if (parameters["plan"] is not JArray plan)
            {
                return null;
            }

            var steps = new List<CodexPlanStep>(plan.Count);
            for (var i = 0; i < plan.Count; i++)
            {
                if (plan[i] is JObject step && step["step"]?.Type == JTokenType.String && step["status"]?.Type == JTokenType.String)
                {
                    var value = new CodexPlanStep((string)step["step"]!, (string)step["status"]!);
                    steps.Add(value);
                }
            }

            var explanation = parameters["explanation"]?.Type == JTokenType.String ? (string?)parameters["explanation"] : null;
            var snapshot = steps.AsReadOnly();
            return new CodexPlanUpdated(snapshot, explanation);
        }

        private UsageReported? Usage(JObject? usage)
        {
            if (usage?["last"] is not JObject last)
            {
                return null;
            }

            var total = usage["total"];
            if (total is not null && JToken.DeepEquals(total, _usageTotal))
            {
                return null;
            }

            _usageTotal = total;
            var input = (long?)last["inputTokens"] ?? 0;
            var output = (long?)last["outputTokens"] ?? 0;
            return new UsageReported(input, output);
        }

        private static BackendNotice? RateLimits(JObject? snapshot)
        {
            var primary = (double?)(snapshot?["primary"] as JObject)?["usedPercent"];
            var secondary = (double?)(snapshot?["secondary"] as JObject)?["usedPercent"];
            if (!primary.HasValue && !secondary.HasValue)
            {
                return null;
            }

            var detail = FormattableString.Invariant($"Primary used: {primary}%. Secondary used: {secondary}%.");
            return new BackendNotice("codex_rate_limits", detail);
        }

        private static string? ToolName(JObject item)
        {
            return (string?)item["type"] switch
            {
                "commandExecution" => "Bash",
                "fileChange" => "ApplyPatch",
                "mcpToolCall" => $"mcp__{(string?)item["server"]}__{(string?)item["tool"]}",
                "dynamicToolCall" => (string?)item["tool"],
                "webSearch" => "WebSearch",
                "imageView" => "ViewImage",
                "plan" => "Plan",
                _ => null
            };
        }

        private static JObject ToolArguments(JObject item)
        {
            return (string?)item["type"] switch
            {
                "commandExecution" => new JObject { ["command"] = (string?)item["command"], ["cwd"] = (string?)item["cwd"] },
                "fileChange" => new JObject { ["changes"] = item["changes"]?.DeepClone() ?? new JArray() },
                "mcpToolCall" or "dynamicToolCall" => item["arguments"] as JObject ?? new JObject(),
                "webSearch" => new JObject { ["query"] = (string?)item["query"] },
                "imageView" => new JObject { ["path"] = (string?)item["path"] },
                _ => new JObject()
            };
        }
    }
}
