using System;
using System.Threading;

namespace Parley.Core
{
    public sealed record TurnExecutionOptions
    {
        public TimeSpan Deadline { get; init; } = Timeout.InfiniteTimeSpan;

        public TimeSpan ToolDeadline { get; init; } = Timeout.InfiniteTimeSpan;

        public TimeSpan StallAfter { get; init; } = TimeSpan.FromSeconds(30);

        public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(1);

        internal void Validate()
        {
            ValidateDeadline(Deadline, nameof(Deadline));
            ValidateDeadline(ToolDeadline, nameof(ToolDeadline));

            if (StallAfter <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(StallAfter));
            }

            if (HeartbeatInterval <= TimeSpan.Zero || HeartbeatInterval.TotalMilliseconds > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(HeartbeatInterval));
            }
        }

        private static void ValidateDeadline(TimeSpan value, string name)
        {
            if (value != Timeout.InfiniteTimeSpan && (value <= TimeSpan.Zero || value.TotalMilliseconds > int.MaxValue))
            {
                throw new ArgumentOutOfRangeException(name);
            }
        }
    }
}
