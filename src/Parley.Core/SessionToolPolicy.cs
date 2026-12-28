using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace Parley.Core
{
    public sealed class SessionToolPolicy
    {
        public const string WorktreeCapability = "worktree";

        private readonly SessionAccess _access;
        private readonly IBoundedToolExecutor _executor;

        public ToolRegistry Registry { get; }

        public bool UnityGranted { get; init; }

        public DiagnosticToolGrant? DiagnosticGrant { get; init; }

        public bool UseLegacyPermissionModes { get; init; }

        internal SessionAccess Access => _access;

        internal ToolPathBoundary Paths { get; }

        public SessionToolPolicy(SessionAccess access, ToolRegistry registry, IBoundedToolExecutor executor)
        {
            _access = access ?? throw new ArgumentNullException(nameof(access));
            Paths = new ToolPathBoundary(access.FileSystem);
            Registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        }

        internal bool Owns(SessionAccess? access) => ReferenceEquals(_access, access);

        internal async ValueTask ValidateTurnAsync(TurnRequest request, CancellationToken cancellationToken)
        {
            if (request.Session.Id != _access.Metadata.Id ||
                !string.Equals(request.Session.WorkingDirectory, _access.Metadata.WorkingDirectory, StringComparison.Ordinal))
            {
                throw new AgentBackendException("tool_session_mismatch", "The policy belongs to another session or working directory.");
            }

            try
            {
                Paths.CanonicalDirectory(request.Session.WorkingDirectory);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new AgentBackendException("tool_working_directory_invalid", "The tool policy requires a valid working directory without links.");
            }

            await EnsureAvailableAsync(request.Mode, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask EnsureAvailableAsync(PermissionMode mode, CancellationToken cancellationToken)
        {
            await _access.EnsureWritableAsync(cancellationToken).ConfigureAwait(false);
            switch (mode)
            {
                case PermissionMode.Manual:
                case PermissionMode.AcceptEdits:
                case PermissionMode.Plan:
                    return;
                case PermissionMode.Auto or PermissionMode.BypassPermissions or PermissionMode.DontAsk when UseLegacyPermissionModes:
                    return;
                case PermissionMode.FullAuto:
                    if (_executor is IWorktreeToolExecutor worktree && HasWorktreeCapability() &&
                        await worktree.VerifyWorktreeAsync(_access.Metadata, cancellationToken).ConfigureAwait(false))
                    {
                        await _access.EnsureWritableAsync(cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    break;
            }

            throw new AgentBackendException("tool_mode_unavailable", "This tool permission mode requires a verified worktree runtime.");
        }

        public IReadOnlyList<ToolDefinition> AdvertisedTools(PermissionMode mode)
        {
            var definitions = Registry.Tools;
            var available = new List<ToolDefinition>(definitions.Count);
            for (var i = 0; i < definitions.Count; i++)
            {
                var tool = definitions[i];
                if ((mode != PermissionMode.Plan && tool.Effect != ToolEffect.Diagnostic) || IsAllowed(tool, mode))
                {
                    available.Add(tool);
                }
            }

            return available.AsReadOnly();
        }

        public IReadOnlyList<ToolDefinition> ThreadTools()
        {
            var definitions = Registry.Tools;
            var available = new List<ToolDefinition>(definitions.Count);
            for (var i = 0; i < definitions.Count; i++)
            {
                var tool = definitions[i];
                if (tool.Effect != ToolEffect.Diagnostic || IsAllowed(tool, PermissionMode.Manual))
                {
                    available.Add(tool);
                }
            }

            return available.AsReadOnly();
        }

        public async ValueTask<ToolCompleted> DispatchAsync(
            ToolCall call, (PermissionMode Mode, IAgentSink Sink) turn, CancellationToken cancellationToken)
        {
            await EnsureAvailableAsync(turn.Mode, cancellationToken).ConfigureAwait(false);
            var started = new ToolStarted(call);
            await turn.Sink.PublishAsync(started, cancellationToken).ConfigureAwait(false);
            var result = await InvokeAsync(call, turn, cancellationToken).ConfigureAwait(false);
            await turn.Sink.PublishAsync(result, cancellationToken).ConfigureAwait(false);
            return result;
        }

        private async ValueTask<ToolCompleted> InvokeAsync(
            ToolCall call, (PermissionMode Mode, IAgentSink Sink) turn, CancellationToken cancellationToken)
        {
            if (!Registry.TryFind(call.Name, out var tool) || tool is null)
            {
                return Failure(call, "Unknown tool.");
            }

            if (!IsAllowed(tool, turn.Mode))
            {
                return Failure(call, "The session policy denied this tool call.");
            }

            if (Prepare(tool, call) is null)
            {
                return Failure(call, "Invalid tool arguments or paths outside the working directory.");
            }

            var approved = call;
            string? approvalMessage = null;
            if (RequiresApproval(turn.Mode, tool.Effect))
            {
                var decision = await turn.Sink.RequestApprovalAsync(call, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!decision.Allowed)
                {
                    return Failure(call, "The host denied this tool call.");
                }

                approvalMessage = decision.Message;
                approved = call with { ArgumentsJson = decision.UpdatedArgumentsJson ?? call.ArgumentsJson };
            }

            var execution = (Tool: tool, Original: call, Approved: approved, Message: approvalMessage, turn.Mode, Caller: cancellationToken);
            var deadline = (turn.Sink as TurnSink)?.ToolDeadline ?? Timeout.InfiniteTimeSpan;
            if (deadline == Timeout.InfiniteTimeSpan)
            {
                return await ExecuteAsync(execution, cancellationToken).ConfigureAwait(false);
            }

            using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            operation.CancelAfter(deadline);
            try
            {
                return await ExecuteAsync(execution, operation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (operation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return Failure(call, "Tool execution timed out.");
            }
        }

        private async ValueTask<ToolCompleted> ExecuteAsync(
            (ToolDefinition Tool, ToolCall Original, ToolCall Approved, string? Message, PermissionMode Mode, CancellationToken Caller) execution,
            CancellationToken cancellationToken)
        {
            for (var attempt = 0; ; attempt++)
            {
                await EnsureAvailableAsync(execution.Mode, cancellationToken).ConfigureAwait(false);
                var retry = execution.Tool.Effect == ToolEffect.Read && attempt + 1 < TransientRetry.MaximumAttempts;
                try
                {
                    return await ExecuteAttemptAsync(execution, retry, cancellationToken).ConfigureAwait(false);
                }
                catch (TransientToolException) when (retry && !cancellationToken.IsCancellationRequested && !execution.Caller.IsCancellationRequested)
                {
                    await TransientRetry.BackoffAsync(attempt, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private async ValueTask<ToolCompleted> ExecuteAttemptAsync(
            (ToolDefinition Tool, ToolCall Original, ToolCall Approved, string? Message, PermissionMode Mode, CancellationToken Caller) execution,
            bool retry, CancellationToken cancellationToken)
        {
            if (!IsAllowed(execution.Tool, execution.Mode))
            {
                return Failure(execution.Original, "The session policy denied this tool call.");
            }

            var invocation = Prepare(execution.Tool, execution.Original);
            if (invocation is not null && execution.Approved.ArgumentsJson != execution.Original.ArgumentsJson)
            {
                invocation = Prepare(execution.Tool, execution.Approved);
            }

            if (invocation is null)
            {
                return Failure(execution.Original, "Invalid approved arguments or paths outside the working directory.");
            }

            invocation = invocation with
            {
                ApprovalMessage = execution.Message, Mode = execution.Mode, CallerCancellationToken = execution.Caller
            };
            if (execution.Tool.Effect == ToolEffect.Diagnostic)
            {
                if (DiagnosticGrant is null || !await _access.AuthorizeDiagnosticAsync(
                        (DiagnosticGrant, Registry, execution.Tool.Name, execution.Caller), cancellationToken).ConfigureAwait(false) ||
                    !DiagnosticGrant.Allows(_access, Registry, execution.Tool.Name))
                {
                    return Failure(execution.Original, "The session policy denied this tool call.");
                }
            }
            else
            {
                await _access.EnsureWritableAsync(cancellationToken).ConfigureAwait(false);
                if (!IsAllowed(execution.Tool, execution.Mode))
                {
                    return Failure(execution.Original, "The session policy denied this tool call.");
                }
            }

            execution.Caller.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var result = await _executor.ExecuteAsync(invocation, cancellationToken).ConfigureAwait(false);
                execution.Caller.ThrowIfCancellationRequested();
                cancellationToken.ThrowIfCancellationRequested();
                return result with { CallId = execution.Original.Id };
            }
            catch (Exception error) when (!execution.Caller.IsCancellationRequested && !cancellationToken.IsCancellationRequested &&
                (!retry || error is not TransientToolException))
            {
                return Failure(execution.Original, "Tool execution failed.");
            }
        }

        private BoundedToolInvocation? Prepare(ToolDefinition tool, ToolCall call)
        {
            try
            {
                var arguments = ToolJson.ParseObject(call.ArgumentsJson);
                var session = _access.Metadata.CreateContext();
                var paths = Paths.Resolve(session.WorkingDirectory, tool.PathArguments, arguments);
                return _executor.ValidateArguments(call) ? new BoundedToolInvocation(call, session, paths) : null;
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return null;
            }
        }

        private bool HasWorktreeCapability()
        {
            var features = _access.Metadata.Capabilities.Features;
            for (var i = 0; i < features.Count; i++)
            {
                if (features[i] == WorktreeCapability)
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsAllowed(ToolDefinition tool, PermissionMode mode)
        {
            if (tool.RequiresUnityGrant && !UnityGranted)
            {
                return false;
            }

            if (tool.Effect == ToolEffect.Diagnostic)
            {
                return mode != PermissionMode.DontAsk && DiagnosticGrant?.Allows(_access, Registry, tool.Name) == true;
            }

            if (mode == PermissionMode.Plan)
            {
                return !tool.RequiresUnityGrant && tool.Effect is ToolEffect.Read or ToolEffect.UserInput;
            }

            return mode != PermissionMode.DontAsk || tool.Effect == ToolEffect.Read;
        }

        private bool RequiresApproval(PermissionMode mode, ToolEffect effect) =>
            effect is ToolEffect.UserInput or ToolEffect.Diagnostic ||
            (mode == PermissionMode.Manual && (!UseLegacyPermissionModes || effect != ToolEffect.Read)) ||
            (mode == PermissionMode.Auto && effect != ToolEffect.Read) ||
            (mode == PermissionMode.AcceptEdits && effect is not (ToolEffect.Read or ToolEffect.Edit));

        private static ToolCompleted Failure(ToolCall call, string message) => new(call.Id, message, true);
    }
}
