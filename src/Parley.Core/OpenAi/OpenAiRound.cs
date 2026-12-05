using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.OpenAi
{
    internal sealed class OpenAiRound
    {
        private readonly List<NativeCall> _native = new();
        private readonly List<ToolCall> _fallback = new();
        private readonly StringBuilder _text = new();
        private readonly StringBuilder _raw = new();
        private readonly StringBuilder _fallbackBody = new();
        private readonly bool _textTools;
        private readonly OpenAiTagSplitter _reasoning = new("<think>", "</think>");
        private readonly OpenAiTagSplitter _textCall = new("<tool_call>", "</tool_call>");

        public OpenAiRound(bool textTools)
        {
            _textTools = textTools;
        }

        public List<BackendEvent> Events { get; } = new();
        public List<ToolCall> Calls { get; } = new();
        public int NativeCallCount => _native.Count;
        public string Text => _text.ToString();
        public string AssistantText => _textTools ? _raw.ToString() : Text;
        public long PromptTokens { get; private set; }
        public long CompletionTokens { get; private set; }
        public long CachedTokens { get; private set; }
        public long ReasoningTokens { get; private set; }
        public bool HasUsage { get; private set; }
        public bool HasChoice { get; private set; }

        public void Feed(JObject chunk)
        {
            if (chunk["usage"] is JObject usage)
            {
                PromptTokens = (long?)usage["prompt_tokens"] ?? PromptTokens;
                CompletionTokens = (long?)usage["completion_tokens"] ?? CompletionTokens;
                CachedTokens = (long?)usage["prompt_tokens_details"]?["cached_tokens"] ?? CachedTokens;
                ReasoningTokens = (long?)usage["completion_tokens_details"]?["reasoning_tokens"] ?? ReasoningTokens;
                HasUsage = true;
            }

            var choice = OpenAiJson.GetPrimaryChoice(chunk);
            if (choice is null)
            {
                return;
            }

            if ((choice["delta"] ?? choice["message"]) is not JObject delta)
            {
                return;
            }

            HasChoice = true;
            var reasoning = ReadText(delta["reasoning_content"]) ?? ReadText(delta["reasoning"]);
            if (!string.IsNullOrEmpty(reasoning))
            {
                var reason = new ReasoningDelta(reasoning);
                Events.Add(reason);
            }

            var content = ReadText(delta["content"]);
            if (!string.IsNullOrEmpty(content))
            {
                _reasoning.Feed(content, Emit);
            }

            if (delta["tool_calls"] is JArray calls)
            {
                FeedNativeCalls(calls);
            }
        }

        public void Complete()
        {
            _reasoning.Flush(Emit);
            if (_textTools)
            {
                _textCall.Flush(EmitFallback, ReadUnfinishedFallback);
            }

            for (var i = 0; i < _native.Count; i++)
            {
                var native = _native[i];
                native.Id ??= NewCallId();
                PublishArguments(native);
                var arguments = native.Arguments.ToString();
                var call = new ToolCall(native.Id, native.Name, arguments);
                Calls.Add(call);
            }

            Calls.AddRange(_fallback);
        }

        private static string? ReadText(JToken? token)
        {
            return token?.Type == JTokenType.String ? (string?)token : null;
        }

        private static string NewCallId()
        {
            return "call_" + Guid.NewGuid().ToString("N");
        }

        private void FeedNativeCalls(JArray calls)
        {
            for (var i = 0; i < calls.Count; i++)
            {
                if (calls[i] is not JObject packet)
                {
                    continue;
                }

                var suppliedId = ReadText(packet["id"]);
                var id = string.IsNullOrEmpty(suppliedId) ? null : suppliedId;
                var index = (int?)packet["index"] ?? i;
                var call = GetNativeCall(index, id);
                if (packet["function"] is JObject function)
                {
                    call.Name = ReadText(function["name"]) ?? call.Name;
                    var arguments = function["arguments"];
                    if (arguments is not null && arguments.Type != JTokenType.Null)
                    {
                        var partial = ReadText(arguments) ?? arguments.ToString(Formatting.None);
                        call.Arguments.Append(partial);
                    }
                }

                PublishArguments(call);
            }
        }

        private NativeCall GetNativeCall(int index, string? id)
        {
            NativeCall? indexMatch = null;
            for (var i = 0; i < _native.Count; i++)
            {
                var call = _native[i];
                if (id is not null && id == call.Id)
                {
                    return call;
                }

                if (index == call.Index && (id is null || call.Id is null))
                {
                    indexMatch = call;
                }
            }

            if (indexMatch is not null)
            {
                indexMatch.Id ??= id;
                return indexMatch;
            }

            var created = new NativeCall(index) { Id = id };
            _native.Add(created);
            return created;
        }

        private void PublishArguments(NativeCall call)
        {
            if (call.Id is null || call.Arguments.Length == call.Published)
            {
                return;
            }

            var partial = call.Arguments.ToString(call.Published, call.Arguments.Length - call.Published);
            var input = new ToolInputDelta(call.Id, partial);
            Events.Add(input);
            call.Published = call.Arguments.Length;
        }

        private void Emit(bool inside, string piece)
        {
            if (inside)
            {
                var reason = new ReasoningDelta(piece);
                Events.Add(reason);
                return;
            }

            _raw.Append(piece);
            if (_textTools)
            {
                _textCall.Feed(piece, EmitFallback, ReadCompletedFallback);
                return;
            }

            EmitText(piece);
        }

        private void EmitText(string piece)
        {
            _text.Append(piece);
            var delta = new TextDelta(piece);
            Events.Add(delta);
        }

        private void EmitFallback(bool inside, string piece)
        {
            if (inside)
            {
                _fallbackBody.Append(piece);
                return;
            }

            EmitText(piece);
        }

        private void ReadCompletedFallback() => ReadFallback("</tool_call>");

        private void ReadUnfinishedFallback() => ReadFallback(string.Empty);

        private void ReadFallback(string closingTag)
        {
            var body = _fallbackBody.ToString();
            _fallbackBody.Clear();
            try
            {
                var packet = OpenAiJson.ParseObject(body);
                var parameters = packet["arguments"] ?? packet["parameters"];
                var arguments = ReadText(parameters) ?? parameters?.ToString(Formatting.None) ?? "{}";
                var name = ReadText(packet["name"]) ?? string.Empty;
                var id = NewCallId();
                var call = new ToolCall(id, name, arguments);
                var delta = new ToolInputDelta(id, arguments);
                _fallback.Add(call);
                Events.Add(delta);
            }
            catch (JsonException)
            {
                var original = "<tool_call>" + body + closingTag;
                EmitText(original);
            }
        }

        private sealed class NativeCall
        {
            public NativeCall(int index)
            {
                Index = index;
            }

            public int Index { get; }
            public string? Id { get; set; }
            public string Name { get; set; } = string.Empty;
            public StringBuilder Arguments { get; } = new();
            public int Published { get; set; }
        }
    }
}
