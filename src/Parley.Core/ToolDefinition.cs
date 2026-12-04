using System.Collections.Generic;

namespace Parley.Core
{
    public sealed record ToolDefinition(string Name, string Description, string ParametersJson)
    {
        public ToolEffect Effect { get; init; }

        public bool RequiresUnityGrant { get; init; }

        public IReadOnlyList<string> PathArguments { get; init; } = System.Array.Empty<string>();
    }
}
