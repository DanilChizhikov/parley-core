using System;
using System.Collections.Generic;

namespace Parley.Core
{
    public sealed record TurnRequest(string Prompt, SessionContext Session, PermissionMode Mode = PermissionMode.Manual)
    {
        public TurnExecutionOptions Execution { get; init; } = new();

        public SessionToolPolicy? ToolPolicy { get; init; }

        public IReadOnlyList<TurnImage> Images { get; init; } = Array.Empty<TurnImage>();

        /// <summary>
        /// Receive a turn the backend started on its own instead of sending a prompt.
        /// <see cref="Prompt"/> and <see cref="Images"/> are ignored. Only backends that implement
        /// <see cref="IBackgroundActivitySource"/> support it.
        /// </summary>
        public bool Continuation { get; init; }
    }
}
