using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    internal static class ClaudeRateLimits
    {
        internal static PlanLimitsReported? ReadUsage(JObject? response)
        {
            if ((bool?)response?["rate_limits_available"] == false)
            {
                return new PlanLimitsReported(null, null, Unavailable: true);
            }

            var limits = response?["rate_limits"] as JObject;
            var session = ReadWindow(limits?["five_hour"] as JObject, sdkEvent: false);
            var weekly = ReadWindow(limits?["seven_day"] as JObject, sdkEvent: false);
            return session is null && weekly is null ? null : new PlanLimitsReported(session, weekly);
        }

        internal static PlanLimitsReported? ReadEvent(JObject? info)
        {
            var windows = info?["unifiedWindows"] as JObject;
            var session = ReadWindow(windows?["five_hour"] as JObject, sdkEvent: true);
            var weekly = ReadWindow(windows?["seven_day"] as JObject, sdkEvent: true);
            switch ((string?)info?["rateLimitType"])
            {
                case "five_hour":
                    session ??= ReadWindow(info, sdkEvent: true);
                    break;
                case "seven_day":
                    weekly ??= ReadWindow(info, sdkEvent: true);
                    break;
            }

            return session is null && weekly is null ? null : new PlanLimitsReported(session, weekly);
        }

        private static PlanLimitWindow? ReadWindow(JObject? data, bool sdkEvent)
        {
            var used = (double?)data?["utilization"];
            var resets = data?[sdkEvent ? "resetsAt" : "resets_at"];
            return PlanLimitWindow.Read(sdkEvent ? used * 100 : used, resets);
        }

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
