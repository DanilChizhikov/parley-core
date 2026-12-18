using System;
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

        /// <summary>How long a stopped turn may take to close after an interrupt before the process is stopped.</summary>
        public TimeSpan InterruptGrace { get; init; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Passes <c>--disable-slash-commands</c>. Turn it off so prompts like <c>/name args</c> run skills the CLI loads,
        /// for example from a <c>--plugin-dir</c> passed by the host.
        /// </summary>
        public bool DisableSlashCommands { get; init; } = true;
    }
}
