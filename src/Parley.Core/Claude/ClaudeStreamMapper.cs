using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    internal sealed class ClaudeStreamMapper
    {
        private readonly IAgentSink _sink;
        private readonly Dictionary<string, string> _messages = new Dictionary<string, string>();
        private readonly Dictionary<BlockKey, StreamedBlock> _streamed = new Dictionary<BlockKey, StreamedBlock>();
        private readonly Dictionary<BlockKey, string> _toolIds = new Dictionary<BlockKey, string>();
        private const int MaximumTaskResultLength = 256_000;
        private readonly Dictionary<string, ToolObservation> _startedTools = new Dictionary<string, ToolObservation>();
        private bool _hasText;
        private string? _sessionId;

        internal ClaudeStreamMapper(IAgentSink sink)
        {
            _sink = sink;
        }

        internal void BeginResponse() => _hasText = false;

        internal async Task HandleAsync(JObject message, CancellationToken token)
        {
            var events = new List<BackendEvent>();
            var sessionId = (string?)message["session_id"];
            if (!string.IsNullOrEmpty(sessionId) && sessionId != _sessionId)
            {
                _sessionId = sessionId;
                var started = new BackendSessionStarted(sessionId!);
                events.Add(started);
            }

            switch ((string?)message["type"])
            {
                case "stream_event":
                    AddStreamEvents(message, events);
                    break;
                case "assistant":
                    AddAssistantEvents(message, events);
                    break;
                case "user":
                    AddToolResults(message, events);
                    break;
                case "result":
                    AddResult(message, events);
                    break;
                case "rate_limit_event":
                    var rateLimitInfo = message["rate_limit_info"] as JObject;
                    var limits = ClaudeRateLimits.ReadEvent(rateLimitInfo);
                    if (limits is not null)
                    {
                        events.Add(limits);
                    }

                    var notice = ClaudeRateLimits.Parse(rateLimitInfo);
                    if (notice is not null)
                    {
                        events.Add(notice);
                    }

                    break;
                case "auth_status" when (bool?)message["isAuthenticating"] == true:
                    var authentication = new BackendNotice("claude_authentication", "Claude authentication is in progress.");
                    events.Add(authentication);
                    break;
            }

            for (var i = 0; i < events.Count; i++)
            {
                await _sink.PublishAsync(events[i], token).ConfigureAwait(false);
            }
        }

        private void AddStreamEvents(JObject message, List<BackendEvent> events)
        {
            if (message["event"] is not JObject packet)
            {
                return;
            }

            var parent = (string?)message["parent_tool_use_id"] ?? string.Empty;
            var type = (string?)packet["type"];
            if (type == "message_start")
            {
                _messages[parent] = (string?)packet["message"]?["id"] ?? string.Empty;
                return;
            }

            _messages.TryGetValue(parent, out var id);
            var index = (int?)packet["index"] ?? 0;
            var key = new BlockKey(parent, id ?? string.Empty, index);
            if (type == "content_block_start" && packet["content_block"] is JObject block)
            {
                AddBlock(key, (block, false), events);
            }
            else if (type == "content_block_delta" && packet["delta"] is JObject delta)
            {
                AddDelta(key, delta, events);
            }
        }

        private void AddAssistantEvents(JObject message, List<BackendEvent> events)
        {
            var parent = (string?)message["parent_tool_use_id"] ?? string.Empty;
            if (message["message"] is JObject body && body["content"] is JArray blocks)
            {
                var id = (string?)body["id"] ?? string.Empty;
                for (var i = 0; i < blocks.Count; i++)
                {
                    if (blocks[i] is JObject block)
                    {
                        var key = new BlockKey(parent, id, i);
                        var type = (string?)block["type"];
                        if (type is "text" or "thinking")
                        {
                            var text = (string?)block[type];
                            if (text is null)
                            {
                                continue;
                            }

                            var reasoning = type == "thinking";
                            key = Streamed(key, reasoning, text);
                            var streamed = _streamed.TryGetValue(key, out var seen) ? seen.Text.Length : 0;
                            if (text.Length > streamed)
                            {
                                var suffix = text.Substring(streamed);
                                var content = new BlockText(suffix, reasoning);
                                AddText(key, content, events);
                            }
                        }
                        else
                        {
                            AddBlock(key, (block, true), events);
                        }
                    }
                }
            }

            if ((string?)message["error"] is "authentication_failed" or "oauth_org_not_allowed")
            {
                var notice = new BackendNotice("claude_auth_required", "Claude authentication is required.");
                events.Add(notice);
            }
        }

        private BlockKey Streamed(BlockKey position, bool reasoning, string text)
        {
            if (_streamed.TryGetValue(position, out var exact) && exact.IsReasoning == reasoning &&
                text.StartsWith(exact.Text.ToString(), StringComparison.Ordinal))
            {
                return position;
            }

            foreach (var pair in _streamed)
            {
                if (pair.Key.Parent != position.Parent || pair.Key.MessageId != position.MessageId || pair.Value.IsReasoning != reasoning)
                {
                    continue;
                }

                var streamed = pair.Value.Text.ToString();
                if (text.StartsWith(streamed, StringComparison.Ordinal) || streamed.StartsWith(text, StringComparison.Ordinal))
                {
                    return pair.Key;
                }
            }

            return _streamed.ContainsKey(position) ? position with { Index = -1 - position.Index } : position;
        }

        private void AddBlock(BlockKey key, (JObject Block, bool Authoritative) observed, List<BackendEvent> events)
        {
            var block = observed.Block;
            var type = (string?)block["type"];
            if (type is "text" or "thinking")
            {
                var text = new BlockText((string?)block[type], type == "thinking");
                AddText(key, text, events);
            }
            else if (type is "tool_use" or "server_tool_use" && (string?)block["id"] is { } id &&
                (string?)block["name"] is { } name)
            {
                var arguments = block["input"] as JObject;
                var authoritative = observed.Authoritative && arguments is not null;
                if (_startedTools.TryGetValue(id, out var prior))
                {
                    if (prior.Parent != key.Parent || prior.Name != name ||
                        prior.MessageId.Length != 0 && key.MessageId.Length != 0 && prior.MessageId != key.MessageId)
                    {
                        return;
                    }

                    if (prior.MessageId.Length == 0 && key.MessageId.Length != 0)
                    {
                        prior = prior with { MessageId = key.MessageId };
                        _startedTools[id] = prior;
                    }

                    if (!observed.Authoritative)
                    {
                        _toolIds[key] = id;
                    }

                    if (authoritative && !prior.Authoritative && arguments is not null)
                    {
                        _startedTools[id] = prior with { Authoritative = true };
                        events.Add(new ToolInputSnapshot(id, ClaudeWire.Serialize(arguments)));
                    }

                    return;
                }

                if (!observed.Authoritative)
                {
                    _toolIds[key] = id;
                }

                _startedTools.Add(id, new ToolObservation(key.Parent, key.MessageId, name, authoritative));
                var input = arguments is not null ? ClaudeWire.Serialize(arguments) : "{}";
                var call = new ToolCall(id, name, input);
                var started = new ToolStarted(call);
                events.Add(started);
            }
        }

        private void AddDelta(BlockKey key, JObject delta, List<BackendEvent> events)
        {
            switch ((string?)delta["type"])
            {
                case "text_delta":
                    var text = new BlockText((string?)delta["text"], false);
                    AddText(key, text, events);
                    break;
                case "thinking_delta":
                    var reasoning = new BlockText((string?)delta["thinking"], true);
                    AddText(key, reasoning, events);
                    break;
                case "input_json_delta" when _toolIds.TryGetValue(key, out var id) &&
                    _startedTools.TryGetValue(id, out var tool) && !tool.Authoritative &&
                    (string?)delta["partial_json"] is { } partial:
                    var input = new ToolInputDelta(id, partial);
                    events.Add(input);
                    break;
            }
        }

        private void AddText(BlockKey key, BlockText content, List<BackendEvent> events)
        {
            var text = content.Text;
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            if (!_streamed.TryGetValue(key, out var streamed))
            {
                streamed = new StreamedBlock(content.IsReasoning, new StringBuilder());
                _streamed[key] = streamed;
            }

            streamed.Text.Append(text);
            _hasText |= !content.IsReasoning && key.Parent.Length == 0;
            BackendEvent delta = content.IsReasoning ? new ReasoningDelta(text) : new TextDelta(text);
            events.Add(delta);
        }

        private void AddToolResults(JObject message, List<BackendEvent> events)
        {
            if (message["message"]?["content"] is not JArray blocks)
            {
                return;
            }

            var resultCount = 0;
            for (var i = 0; i < blocks.Count; i++)
            {
                if (blocks[i] is JObject item && (string?)item["type"] == "tool_result")
                {
                    resultCount++;
                }
            }

            var parent = (string?)message["parent_tool_use_id"] ?? string.Empty;
            var structured = resultCount == 1 && parent.Length == 0 ? message["tool_use_result"] : null;
            for (var i = 0; i < blocks.Count; i++)
            {
                if (blocks[i] is JObject block && (string?)block["type"] == "tool_result" &&
                    (string?)block["tool_use_id"] is { } id)
                {
                    var content = block["content"];
                    var text = content?.Type == JTokenType.String ? (string?)content ?? string.Empty
                        : content is null ? string.Empty : ClaudeWire.Serialize(content);
                    var isError = (bool?)block["is_error"] == true;
                    var completed = new ToolCompleted(id, text, isError)
                    {
                        StructuredResultJson = isError ? null : ReadTaskResult(id, structured)
                    };
                    events.Add(completed);
                }
            }
        }

        private string? ReadTaskResult(string id, JToken? structured)
        {
            if (structured is not (JObject or JArray) ||
                !_startedTools.TryGetValue(id, out var tool) || tool.Parent.Length != 0 ||
                tool.Name is not ("TaskCreate" or "TaskUpdate" or "TaskGet" or "TaskList" or "TodoWrite"))
            {
                return null;
            }

            var json = ClaudeWire.Serialize(structured);
            return json.Length <= MaximumTaskResultLength ? json : null;
        }

        private void AddResult(JObject message, List<BackendEvent> events)
        {
            if (!_hasText && (bool?)message["is_error"] != true &&
                message["result"]?.Type == JTokenType.String && (string?)message["result"] is { Length: > 0 } result)
            {
                var delta = new TextDelta(result);
                events.Add(delta);
            }

            if (message["usage"] is JObject usage)
            {
                var input = (long?)usage["input_tokens"] ?? 0;
                var output = (long?)usage["output_tokens"] ?? 0;
                var report = new UsageReported(input, output)
                {
                    CacheReadTokens = (long?)usage["cache_read_input_tokens"] ?? 0,
                    CacheWriteTokens = (long?)usage["cache_creation_input_tokens"] ?? 0,
                    ReasoningTokens = (long?)usage["output_tokens_details"]?["thinking_tokens"] ?? 0
                };
                events.Add(report);
            }
        }

        private sealed record ToolObservation(string Parent, string MessageId, string Name, bool Authoritative);

        private sealed record BlockKey(string Parent, string MessageId, int Index);

        private sealed record BlockText(string? Text, bool IsReasoning);

        private sealed record StreamedBlock(bool IsReasoning, StringBuilder Text);
    }
}
