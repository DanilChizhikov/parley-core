using System.IO;

namespace Parley.Core
{
    public sealed record FileOpenRequest(string Path, FileMode Mode, FileAccess Access);
}
