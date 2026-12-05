using System;
using System.Collections.Generic;
using System.IO;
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
            Add(message);
        }

        internal void Add(JObject message)
        {
            var group = new List<JObject> { message };
            Groups.Add(group);
        }

        internal async Task RestoreAsync(IAsyncEnumerable<SessionHistoryEntry> history, CancellationToken token)
        {
            var restored = new List<List<JObject>>();
            var rounds = new List<List<JObject>>();
            var text = new StringBuilder();
            SessionRecord? start = null;
            await foreach (var entry in history.WithCancellation(token).ConfigureAwait(false))
            {
                var record = entry.Record;
                if (record.Kind == "turn_started")
                {
                    start = record;
                    text.Clear();
                    rounds.Clear();
                    continue;
                }

                if (start is null || start.TurnId != record.TurnId)
                {
                    continue;
                }

                switch (record.Kind)
                {
                    case "text":
                        text.Append(record.Text);
                        break;
                    case "openai_round":
                        var round = ReadRound(record.Result!);
                        rounds.Add(round);
                        break;
                    case "turn_finished":
                        if (record.Status == nameof(TurnStatus.Completed))
                        {
                            var response = text.ToString();
                            RestoreTurn(restored, start, (rounds, response));
                        }

                        start = null;
                        break;
                }
            }

            Groups.AddRange(restored);
        }

        private static void RestoreTurn(List<List<JObject>> history, SessionRecord start,
            (List<List<JObject>> Rounds, string Response) turn)
        {
            var prompt = start.Prompt!;
            if (start.ImageCount is null && prompt.Trim() == "/compact")
            {
                if (turn.Response.Length != 0)
                {
                    history.Clear();
                    var summary = SummaryGroups(turn.Response);
                    history.AddRange(summary);
                }

                return;
            }

            if (start.ImageCount is int count)
            {
                prompt += $"\n\n[{count} image attachment(s) unavailable after reopening the session.]";
            }

            var user = Message("user", prompt);
            if (turn.Rounds.Count == 0)
            {
                var assistant = Message("assistant", turn.Response);
                var legacy = new List<JObject> { user, assistant };
                history.Add(legacy);
                return;
            }

            var request = new List<JObject> { user };
            history.Add(request);
            history.AddRange(turn.Rounds);
        }

        private static List<JObject> ReadRound(string json)
        {
            JArray messages;
            try
            {
                messages = JArray.Parse(json);
            }
            catch (JsonException error)
            {
                throw new InvalidDataException("Invalid OpenAI history round.", error);
            }

            var round = new List<JObject>(messages.Count);
            for (var i = 0; i < messages.Count; i++)
            {
                if (messages[i] is not JObject message || message["content"]?.Type != JTokenType.String ||
                    (i == 0 ? (string?)message["role"] != "assistant" : (string?)message["role"] is not ("user" or "tool")))
                {
                    throw new InvalidDataException("Invalid OpenAI history message.");
                }

                round.Add(message);
            }

            return round.Count > 0 ? round : throw new InvalidDataException("Empty OpenAI history round.");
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

        public (JArray Messages, int EstimatedTokens) Fit(string systemPrompt, JArray? tools, (int Window, int MaxTokens) limits)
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

            return (result, fixedTokens + estimate);
        }

        private int Tokens(JToken message)
        {
            if (message is JObject item && item["content"] is JArray parts)
            {
                var tokens = 8;
                for (var i = 0; i < parts.Count; i++)
                {
                    var part = parts[i];
                    tokens += (string?)part["type"] == "image_url"
                        ? 512
                        : (int)(((string?)part["text"])?.Length / _charsPerToken ?? 0);
                }

                return tokens;
            }

            return (int)(message.ToString(Formatting.None).Length / _charsPerToken);
        }
    }
}
