using System.Collections.Generic;

namespace Parley.Core
{
    public interface IToolProvider
    {
        IReadOnlyList<ToolDefinition> Tools { get; }
    }
}
