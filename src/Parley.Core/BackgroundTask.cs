using System;

namespace Parley.Core
{
    /// <summary>A task the backend keeps running after its turn ended, such as a background subagent or shell command.</summary>
    public sealed record BackgroundTask(string TaskId, string Kind, string Description)
    {
        /// <summary>The tool call that launched the task, when the backend reports it.</summary>
        public string? ToolUseId { get; init; }

        /// <summary>The task that owns this one, for work started by a subagent.</summary>
        public string? ParentTaskId { get; init; }

        /// <summary>The latest progress line, such as the tool the subagent is running.</summary>
        public string? Activity { get; init; }

        public int? ToolUses { get; init; }

        public DateTimeOffset? StartedAt { get; init; }

        /// <summary>The final status (completed, failed, stopped) once the task ended.</summary>
        public string? Status { get; init; }

        /// <summary>The final summary once the task ended.</summary>
        public string? Summary { get; init; }
    }
}
