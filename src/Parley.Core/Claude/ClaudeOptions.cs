using System;
using System.Collections.Generic;

namespace Parley.Core.Claude
{
    public sealed record ClaudeOptions(string Executable)
    {
        public string? Model { get; init; }

        public string? Effort { get; init; }

        public bool? Ultracode { get; init; }

        public bool ReportContextUsage { get; init; }

        public ClaudeAuthProfile? Authentication { get; init; }

        public IClaudeToolBridge? ToolBridge { get; init; }

        public string? ToolNames { get; init; }

        public ClaudeAttachmentDirectory? AttachmentDirectory { get; init; }

        public bool UseNativeToolPolicy { get; init; }

        public IReadOnlyList<string>? RequestApprovalForTools { get; init; }

        public TimeSpan InterruptGrace { get; init; } = TimeSpan.FromSeconds(5);

        public bool DisableSlashCommands { get; init; } = true;

        public bool AllowMissingSessionFallback { get; init; } = true;

        public string? SessionName { get; init; }

        public string? AppendSystemPrompt { get; init; }

        public bool DisableBackgroundTasks { get; init; }

        public bool DisableCron { get; init; }
    }
}
