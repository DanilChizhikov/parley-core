using System.Collections.Generic;

namespace Parley.Core
{
    public interface IToolProvider
    {
        IReadOnlyList<ToolDefinition> Tools { get; }
    }

    public enum ToolEffect : byte
    {
        Opaque,
        Read,
        Edit,
        Process,
        UserInput
    }

    public sealed record ToolDefinition(string Name, string Description, string ParametersJson)
    {
        public ToolEffect Effect { get; init; }

        public bool RequiresUnityGrant { get; init; }

        public IReadOnlyList<string> PathArguments { get; init; } = System.Array.Empty<string>();
    }
}
