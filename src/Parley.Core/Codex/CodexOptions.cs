using System;
using System.Collections.Generic;

namespace Parley.Core.Codex
{
    public sealed record CodexOptions(string Executable = "codex", string? Model = null, CodexApiKey? ApiKey = null)
    {
        public string? ReasoningEffort { get; init; }

        public string? DeveloperInstructions { get; init; }

        public string? ThreadDeveloperInstructions { get; init; }

        public string? NativeHome { get; init; }

        public IReadOnlyList<string> AdditionalWritableRoots { get; init; } = Array.Empty<string>();

        public bool UseNativeToolPolicy { get; init; }

        public bool UseEmbeddedNativePermissions { get; init; }
    }
}
