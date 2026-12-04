using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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

        internal async Task RestoreAsync(SessionAccess access, CancellationToken token)
        {
            var restored = new List<List<JObject>>();
            var text = new StringBuilder();
            Guid? turn = null;
            string? prompt = null;
            await foreach (var entry in access.ReadHistoryAsync(cancellationToken: token).ConfigureAwait(false))
            {
                var record = entry.Record;
                if (record.Kind == "turn_started")
                {
                    turn = record.TurnId;
                    prompt = record.Prompt;
                    text.Clear();
                }
                else if (record.TurnId == turn && record.Kind == "text")
                {
                    text.Append(record.Text);
                }
                else if (record.TurnId == turn && record.Kind == "turn_finished" &&
                    record.Status == nameof(TurnStatus.Completed) && prompt is not null)
                {
                    var response = text.ToString();
                    if (prompt.Trim() == "/compact")
                    {
                        if (response.Length != 0)
                        {
                            restored.Clear();
                            var summary = SummaryGroups(response);
                            restored.AddRange(summary);
                        }
                    }
                    else
                    {
                        var user = Message("user", prompt);
                        var assistant = Message("assistant", response);
                        var group = new List<JObject> { user, assistant };
                        restored.Add(group);
                    }

                    turn = null;
                }
            }

            Groups.AddRange(restored);
        }

        internal static List<JObject>[] SummaryGroups(string summary)
        {
            var text = "Summary of our earlier conversation:\n\n" + summary;
            var user = Message("user", text);
            var assistant = Message("assistant", "Understood. I will continue from this summary.");
            return new[] { new List<JObject> { user }, new List<JObject> { assistant } };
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
