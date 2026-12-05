using System.Collections.Generic;

namespace Parley.Core
{
    public sealed record BackendModelCatalog(IReadOnlyList<BackendModel> Models, IReadOnlyList<string> ReasoningEfforts);
}
