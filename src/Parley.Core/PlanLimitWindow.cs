using System;
using System.Globalization;
using Newtonsoft.Json.Linq;

namespace Parley.Core
{
    public sealed record PlanLimitWindow(double UsedPercent, DateTimeOffset? ResetsAt)
    {
        public bool IsReset(DateTimeOffset now) => ResetsAt <= now;

        public double RemainingPercent(DateTimeOffset now)
        {
            if (IsReset(now))
            {
                return 100d;
            }

            return double.IsFinite(UsedPercent) ? Math.Clamp(100d - UsedPercent, 0d, 100d) : 0d;
        }

        internal static PlanLimitWindow? Read(double? usedPercent, JToken? reset)
        {
            if (usedPercent is not >= 0 || double.IsInfinity(usedPercent.Value))
            {
                return null;
            }

            return new PlanLimitWindow(usedPercent.Value, ReadReset(reset));
        }

        private static DateTimeOffset? ReadReset(JToken? token)
        {
            if (token is not JValue value)
            {
                return null;
            }

            if (value.Value is DateTimeOffset offset)
            {
                return offset;
            }

            if (value.Value is DateTime date)
            {
                return new DateTimeOffset(date);
            }

            var text = Convert.ToString(value.Value, CultureInfo.InvariantCulture);
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
            {
                return seconds > 0 && seconds < 253402300800
                    ? DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000))
                    : null;
            }

            return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var reset)
                ? reset : null;
        }
    }
}
