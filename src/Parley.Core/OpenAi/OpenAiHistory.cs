using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.OpenAi
{
    internal sealed class OpenAiHistory
    {
        private const int KeepRecentMessages = 6;
        private const string Elided = "[older tool output removed to save context]";
        private double _charsPerToken = 3.5;

        public List<List<JObject>> Groups { get; } = new();

        public static JObject Message(string role, string text)
        {
            return new JObject { ["role"] = role, ["content"] = text };
        }

        public void Add(string role, string text)
        {
            var message = Message(role, text);
            var group = new List<JObject> { message };
            Groups.Add(group);
        }

        public void Calibrate(int promptChars, long promptTokens)
        {
            if (promptChars > 0 && promptTokens > 0)
            {
                var estimate = (double)promptChars / promptTokens;
                _charsPerToken = Math.Clamp(estimate, 1.5, 6.0);
            }
        }

        public JArray Fit(string systemPrompt, JArray? tools, (int Window, int MaxTokens) limits)
        {
            var system = Message("system", systemPrompt);
            var fixedTokens = Tokens(system) + (int)((tools?.ToString(Formatting.None).Length ?? 0) / _charsPerToken);
            var available = limits.Window - limits.MaxTokens - fixedTokens - 256;
            var budget = Math.Max(1024, (int)(available * 0.9));
            var messageCount = 0;
            var estimate = 0;
            for (var i = 0; i < Groups.Count; i++)
            {
                var group = Groups[i];
                messageCount += group.Count;
                for (var j = 0; j < group.Count; j++)
                {
                    estimate += Tokens(group[j]);
                }
            }

            var protectedStart = messageCount - KeepRecentMessages;
            var result = new JArray { system };
            var position = 0;
            for (var i = 0; i < Groups.Count; i++)
            {
                var group = Groups[i];
                for (var j = 0; j < group.Count; j++, position++)
                {
                    var message = group[j];
                    if (estimate > budget && position < protectedStart && (string?)message["role"] == "tool")
                    {
                        var elided = (JObject)message.DeepClone();
                        elided["content"] = Elided;
                        var savings = Tokens(message) - Tokens(elided);
                        if (savings > 0)
                        {
                            estimate -= savings;
                            message = elided;
                        }
                    }

                    result.Add(message);
                }
            }

            var removed = 0;
            position = Groups.Count == 0 ? 0 : Groups[0].Count;
            for (var i = 1; i < Groups.Count && estimate > budget; i++)
            {
                var group = Groups[i];
                if (position + group.Count > protectedStart)
                {
                    break;
                }

                var index = 1 + position - removed;
                for (var j = 0; j < group.Count; j++)
                {
                    estimate -= Tokens(result[index]);
                    result.RemoveAt(index);
                }

                position += group.Count;
                removed += group.Count;
            }

            return result;
        }

        private int Tokens(JToken message)
        {
            return (int)(message.ToString(Formatting.None).Length / _charsPerToken);
        }
    }
}
