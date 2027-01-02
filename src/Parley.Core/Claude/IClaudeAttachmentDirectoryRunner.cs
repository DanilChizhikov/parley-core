using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.Claude
{
    public interface IClaudeAttachmentDirectoryRunner : IProcessRunner
    {
        ValueTask<IRunningProcess> StartWithAttachmentDirectoryAsync(
            ClaudeAttachmentProcessRequest request, CancellationToken cancellationToken);
    }
}
