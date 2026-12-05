using System;
using System.Collections.Generic;

namespace Parley.Core
{
    public sealed record TurnRequest(string Prompt, SessionContext Session, PermissionMode Mode = PermissionMode.Manual)
    {
        public TurnExecutionOptions Execution { get; init; } = new();

        public SessionToolPolicy? ToolPolicy { get; init; }

        public IReadOnlyList<TurnImage> Images { get; init; } = Array.Empty<TurnImage>();
    }
}
