using System;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public interface IAgentBackend : IAsyncDisposable
    {
        Task RunTurnAsync(TurnRequest request, IAgentSink sink, CancellationToken cancellationToken);
    }

    public interface IAgentSink
    {
        ValueTask PublishAsync(BackendEvent message, CancellationToken cancellationToken);

        ValueTask<ApprovalDecision> RequestApprovalAsync(ToolCall call, CancellationToken cancellationToken);
    }

    public sealed class AgentBackendException : Exception
    {
        public AgentBackendException(string code, string message) : base(message)
        {
            Code = code;
        }

        public string Code { get; }
    }

    public sealed record TurnRequest(string Prompt, SessionContext Session, PermissionMode Mode = PermissionMode.Manual);

    public sealed record SessionContext(Guid Id, string WorkingDirectory, string? BackendSessionId = null);

    public enum PermissionMode
    {
        Manual,
        AcceptEdits,
        Plan,
        FullAuto
    }

    public abstract record BackendEvent;

    public sealed record TextDelta(string Text) : BackendEvent;

    public sealed record ReasoningDelta(string Text) : BackendEvent;

    public sealed record BackendSessionStarted(string BackendSessionId) : BackendEvent;

    public sealed record ToolStarted(ToolCall Call) : BackendEvent;

    public sealed record ToolInputDelta(string CallId, string PartialJson) : BackendEvent;

    public sealed record ToolCompleted(string CallId, string Result, bool IsError = false) : BackendEvent;

    public sealed record UsageReported(long InputTokens, long OutputTokens) : BackendEvent;

    public sealed record BackendNotice(string Code, string Message) : BackendEvent;

    public sealed record ToolCall(string Id, string Name, string ArgumentsJson);

    public sealed record ApprovalDecision(bool Allowed, string? UpdatedArgumentsJson = null, string? Message = null);
}

namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit
    {
    }
}
