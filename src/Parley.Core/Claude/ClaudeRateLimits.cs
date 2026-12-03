using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    internal static class ClaudeRateLimits
    {
        internal static BackendNotice? Parse(JObject? info)
        {
            if (info is null)
            {
                return null;
            }

            var windows = new List<string>();
            if (info["unifiedWindows"] is JObject unified)
            {
                AddWindow(windows, "five_hour", unified["five_hour"] as JObject);
                AddWindow(windows, "seven_day", unified["seven_day"] as JObject);
            }

            var type = (string?)info["rateLimitType"];
            if (windows.Count == 0 && type is "five_hour" or "seven_day")
            {
                AddWindow(windows, type, info);
            }

            var status = (string?)info["status"];
            if (status is "rejected" or "allowed_warning")
            {
                windows.Add(status);
            }

            if (windows.Count == 0)
            {
                return null;
            }

            var detail = string.Join(", ", windows);
            return new BackendNotice("claude_rate_limit", $"Claude rate limit: {detail}.");
        }

        private static void AddWindow(List<string> windows, string name, JObject? data)
        {
            var utilization = (double?)data?["utilization"];
            if (utilization is not >= 0 || double.IsInfinity(utilization.Value))
            {
                return;
            }

            var percentage = utilization.Value.ToString("P0", CultureInfo.InvariantCulture);
            windows.Add($"{name} {percentage}");
        }
    }
}
