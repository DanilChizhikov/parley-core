using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.Skills
{
    public interface ISkillFiles
    {
        IReadOnlyList<string> ListDirectories(string root);

        ValueTask<Stream> OpenReadAsync(string file, CancellationToken cancellationToken);
    }
}
