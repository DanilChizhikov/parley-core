using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Parley.Core
{
    public sealed record ToolQuestion(string Id, string Prompt, IReadOnlyList<QuestionChoice> Choices)
    {
        public string? Header { get; init; }

        public bool Multiple { get; init; }

        public static IReadOnlyList<ToolQuestion> Parse(string? json)
        {
            var input = ToolJson.TryParseObject(json);
            if (ToolJson.Text(input?["question"]) is string prompt)
            {
                var empty = Array.Empty<QuestionChoice>();
                return new[] { new ToolQuestion("question", prompt, empty) };
            }

            if (input?["questions"] is not JArray questions)
            {
                return Array.Empty<ToolQuestion>();
            }

            var result = new List<ToolQuestion>();
            for (var i = 0; i < questions.Count; i++)
            {
                if (questions[i] is not JObject item || ToolJson.Text(item["question"]) is not string text)
                {
                    continue;
                }

                var id = ToolJson.Text(item["id"]) ?? text;
                var choices = ReadChoices(item["options"] as JArray);
                var question = new ToolQuestion(id, text, choices)
                {
                    Header = ToolJson.Text(item["header"]),
                    Multiple = item["multiSelect"] is JValue { Value: true }
                };
                result.Add(question);
            }

            return result.AsReadOnly();
        }

        private static IReadOnlyList<QuestionChoice> ReadChoices(JArray? options)
        {
            if (options is null)
            {
                return Array.Empty<QuestionChoice>();
            }

            var result = new List<QuestionChoice>();
            for (var i = 0; i < options.Count; i++)
            {
                if (options[i] is not JObject option || ToolJson.Text(option["label"]) is not { Length: > 0 } label)
                {
                    continue;
                }

                var description = ToolJson.Text(option["description"]);
                var preview = ToolJson.Text(option["preview"]);
                var choice = new QuestionChoice(label, description, preview);
                result.Add(choice);
            }

            return result.AsReadOnly();
        }
    }
}
