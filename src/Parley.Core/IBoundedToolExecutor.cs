using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public sealed record BoundedToolInvocation(
        ToolCall Call, SessionContext Session, IReadOnlyDictionary<string, IReadOnlyList<string>> Paths)
    {
        public string? ApprovalMessage { get; init; }
    }

    public interface IBoundedToolExecutor
    {
        bool ValidateArguments(ToolCall call);

        ValueTask<ToolCompleted> ExecuteAsync(BoundedToolInvocation invocation, CancellationToken cancellationToken);
    }

    public interface IWorktreeToolExecutor : IBoundedToolExecutor
    {
        ValueTask<bool> VerifyWorktreeAsync(SessionMetadata session, CancellationToken cancellationToken);
    }
}
