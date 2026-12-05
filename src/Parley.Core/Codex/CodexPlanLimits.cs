using Newtonsoft.Json.Linq;

namespace Parley.Core.Codex
{
    internal static class CodexPlanLimits
    {
        internal const string ReadMethod = "account/rateLimits/read";
        internal const string UpdatedNotification = "account/rateLimits/updated";

        internal static PlanLimitsReported? Parse(JObject? result)
        {
            var snapshot = result?["rateLimitsByLimitId"]?["codex"] as JObject ?? result?["rateLimits"] as JObject;
            var primary = ReadWindow(snapshot?["primary"] as JObject, true);
            var secondary = ReadWindow(snapshot?["secondary"] as JObject, false);
            var session = (primary.IsSession ? primary.Window : null) ?? (secondary.IsSession ? secondary.Window : null);
            var weekly = (primary.IsSession ? null : primary.Window) ?? (secondary.IsSession ? null : secondary.Window);
            return session is null && weekly is null ? null : new PlanLimitsReported(session, weekly);
        }

        private static (PlanLimitWindow? Window, bool IsSession) ReadWindow(JObject? value, bool primary)
        {
            var minutes = (long?)value?["windowDurationMins"];
            var isSession = minutes is > 0 ? minutes.Value <= 24 * 60 : primary;
            var used = (double?)value?["usedPercent"];
            var resets = value?["resetsAt"];
            return (PlanLimitWindow.Read(used, resets), isSession);
        }
    }
}
