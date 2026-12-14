using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Parley.Core
{
    public sealed record ToolPlan(string? Markdown, IReadOnlyList<ToolPlanItem>? Items, string? Explanation)
    {
        public static ToolPlan? Parse(string? json)
        {
            var input = ToolJson.TryParseObject(json);
            if (input is null)
            {
                return null;
            }

            if (ToolJson.Text(input["plan"]) is string markdown)
            {
                return new ToolPlan(markdown, null, null);
            }

            if ((input["todos"] ?? input["plan"]) is not JArray todos)
            {
                return null;
            }

            var items = new List<ToolPlanItem>();
            for (var i = 0; i < todos.Count; i++)
            {
                if (todos[i] is not JObject item)
                {
                    continue;
                }

                var text = ToolJson.Text(item["content"] ?? item["step"]);
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                var status = ToolJson.Text(item["status"]);
                var active = ToolJson.Text(item["activeForm"]);
                var step = new ToolPlanItem(text!, status, active) { Id = ToolJson.Text(item["id"]) };
                items.Add(step);
            }

            var result = items.AsReadOnly();
            var explanation = ToolJson.Text(input["explanation"]);
            return new ToolPlan(null, result, explanation);
        }
    }
}
