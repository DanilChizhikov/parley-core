using System.Collections.Generic;

namespace Parley.Core.Claude
{
    public sealed record ClaudeOptions(string Executable)
    {
        public string? Model { get; init; }

        public string? Effort { get; init; }

        public bool ReportContextUsage { get; init; }

        public ClaudeAuthProfile? Authentication { get; init; }

        public IClaudeToolBridge? ToolBridge { get; init; }

        public string? ToolNames { get; init; }

        public bool UseNativeToolPolicy { get; init; }

        public IReadOnlyList<string>? RequestApprovalForTools { get; init; }
    }
}
