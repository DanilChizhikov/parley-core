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
        private readonly Dictionary<string, JObject> _completedAnswers = new();

        internal string? PlanText { get; private set; }

        internal bool Interactive { get; set; }

        internal bool HasDeferredQuestions { get; private set; }

        internal string? FinalAnswer => _hasAnswerQuestion || _ambiguousAnswer
            ? null : _hasPhase ? _finalText : _lastCompletedText;

        private JToken? _usageTotal;
        private string? _lastCompletedText;
        private string? _finalText;
        private bool _hasAnswerQuestion;
        private bool _hasPhase;
        private bool _ambiguousAnswer;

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
            if (method == "thread/tokenUsage/updated")
            {
                var usage = parameters["tokenUsage"] as JObject;
                await PublishUsageAsync(usage, token).ConfigureAwait(false);
                return;
            }

            if (Interactive && method == "item/completed" && parameters["item"] is JObject item &&
                (string?)item["type"] == "agentMessage" && (string?)item["id"] is { } id &&
                item["questions"] is JArray { Count: > 0 } questions)
            {
                var call = DeferredQuestion(id, questions);
                if (call != null)
                {
                    HasDeferredQuestions = true;
                    _items.Remove(id);
                    _textStreams.Remove(id);
                    await _sink.RequestApprovalAsync(call, token).ConfigureAwait(false);
                    return;
                }
            }

            if (HasDeferredQuestions && (method == "turn/plan/updated" || (string?)parameters["item"]?["type"] == "plan"))
            {
                if (method == "item/completed" && (string?)parameters["item"]?["id"] is { } planId && _items.Remove(planId))
                {
                    var completed = new ToolCompleted(planId, string.Empty);
                    await _sink.PublishAsync(completed, token).ConfigureAwait(false);
                }

                return;
            }

            BackendEvent? message = method switch
            {
                "item/agentMessage/delta" => Text(parameters),
                "item/reasoning/textDelta" or "item/reasoning/summaryTextDelta" =>
                    (string?)parameters["delta"] is string reasoning ? new ReasoningDelta(reasoning) : null,
                "item/started" => Start(parameters["item"] as JObject),
                "item/completed" => Complete(parameters["item"] as JObject),
                "turn/plan/updated" => PlanUpdated(parameters),
                "item/commandExecution/outputDelta" or "item/fileChange/outputDelta" => null,
                CodexPlanLimits.UpdatedNotification => CodexPlanLimits.Parse(parameters),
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

        internal void ObserveCompletedAnswer(JObject? item)
        {
            if (item is null || item["id"]?.Type != JTokenType.String || string.IsNullOrEmpty((string?)item["id"]))
            {
                return;
            }

            var id = (string)item["id"]!;
            var isAnswer = item["type"]?.Type == JTokenType.String && (string?)item["type"] == "agentMessage";
            var answer = new JObject { ["type"] = item["type"]?.DeepClone() };
            if (isAnswer)
            {
                answer["phase"] = item["phase"]?.DeepClone();
                answer["text"] = item["text"]?.DeepClone();
                answer["questions"] = item["questions"]?.DeepClone();
            }

            if (_completedAnswers.TryGetValue(id, out var previous))
            {
                var wasAnswer = previous["type"]?.Type == JTokenType.String && (string?)previous["type"] == "agentMessage";
                _ambiguousAnswer |= (isAnswer || wasAnswer) && !JToken.DeepEquals(previous, answer);
                return;
            }

            _completedAnswers.Add(id, answer);
            if (!isAnswer)
            {
                return;
            }

            if (item["questions"] is JArray { Count: > 0 })
            {
                _hasAnswerQuestion = true;
                return;
            }

            var text = item["text"]?.Type == JTokenType.String ? (string?)item["text"] : null;
            text = string.IsNullOrWhiteSpace(text) ? null : text;
            if (item["phase"]?.Type is null or JTokenType.Null)
            {
                _lastCompletedText = text;
                return;
            }

            _hasPhase = true;
            if (item["phase"]?.Type == JTokenType.String && (string?)item["phase"] == "final_answer")
            {
                _ambiguousAnswer |= text is null;
                _finalText = text;
            }
        }

        private static ToolCall? DeferredQuestion(string id, JArray source)
        {
            var questions = new JArray();
            for (var index = 0; index < source.Count; index++)
            {
                if (source[index] is not JObject entry || (string?)entry["title"] is not { Length: > 0 } title)
                {
                    continue;
                }

                var options = new JArray();
                if (entry["options"] is JArray choices)
                {
                    for (var i = 0; i < choices.Count; i++)
                    {
                        if (choices[i].Type == JTokenType.String)
                        {
                            options.Add(new JObject { ["label"] = (string?)choices[i] });
                        }
                    }
                }

                var key = (string?)entry["id"] ?? $"{id}:{index}";
                questions.Add(new JObject { ["id"] = key, ["question"] = title, ["options"] = options });
            }

            var json = new JObject { ["questions"] = questions }.ToString(Formatting.None);
            return questions.Count == 0 ? null : new ToolCall(id, "AskUserQuestion", json) { IsDeferredQuestion = true };
        }

        private TextDelta? Text(JObject parameters)
        {
            if ((string?)parameters["itemId"] is string id)
            {
                if (Interactive && FindItem(id)?["questions"] is JArray { Count: > 0 })
                {
                    return null;
                }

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

        private async Task PublishUsageAsync(JObject? usage, CancellationToken token)
        {
            if (usage?["last"] is not JObject last)
            {
                return;
            }

            var input = (long?)last["inputTokens"] ?? 0;
            var output = (long?)last["outputTokens"] ?? 0;
            var window = (long?)usage["modelContextWindow"] ?? 0;
            if (window > 0)
            {
                var used = (long?)last["totalTokens"] ?? input + output;
                var context = new ContextUsageReported(used, window);
                await _sink.PublishAsync(context, token).ConfigureAwait(false);
            }

            var total = usage["total"];
            if (total is not null && JToken.DeepEquals(total, _usageTotal))
            {
                return;
            }

            _usageTotal = total;
            var cached = (long?)last["cachedInputTokens"] ?? 0;
            var report = new UsageReported(input, output)
            {
                CacheReadTokens = cached,
                InputIncludesCachedTokens = cached > 0,
                ReasoningTokens = (long?)last["reasoningOutputTokens"] ?? 0
            };
            await _sink.PublishAsync(report, token).ConfigureAwait(false);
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
