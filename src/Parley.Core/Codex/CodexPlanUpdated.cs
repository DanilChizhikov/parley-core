using System.Collections.Generic;

namespace Parley.Core.Codex
{
    public sealed record CodexPlanUpdated(IReadOnlyList<CodexPlanStep> Steps, string? Explanation = null) : BackendEvent;
}
