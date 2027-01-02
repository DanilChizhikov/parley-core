using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    internal sealed class ClaudeTurn
    {
        private static readonly TimeSpan ControlOnlyIdle = TimeSpan.FromMilliseconds(500);
        private readonly ClaudeTransport _transport;
        private readonly ClaudeRoute _route;
        private readonly IAgentSink _sink;
        private readonly bool _nativeTools;
        private readonly bool _hasPolicy;
        private readonly SdkMcpBridge _bridge;
        private readonly ClaudeStreamMapper _mapper;
        private readonly Dictionary<string, PendingControl> _pending = new Dictionary<string, PendingControl>();
        private readonly string? _promptId;

        internal bool CanReplay { get; private set; } = true;
        internal bool HasMatchedResult { get; private set; }
        internal bool ReportFinalAnswer { get; init; }
        internal string? ExpectedSessionId { get; set; }
        internal TurnInput? Input { get; init; }
        internal PermissionMode Mode => _bridge.Mode;
        internal bool RestartForBypass => _bypassReview != null;

        private ClaudeTurnBoundary _boundary;
        private string? _bypassReview;
        private Task _mapped = Task.CompletedTask;
        private bool _rateLimited;
        private bool _authenticationFailed;
        private Task _questions = Task.CompletedTask;
        private Task _modeTransition = Task.CompletedTask;

        internal ClaudeTurn((ClaudeTransport Transport, ClaudeRoute Route) stream, IAgentSink sink, ToolPolicy policy, string? promptId)
        {
            _transport = stream.Transport;
            _route = stream.Route;
            _sink = sink;
            _nativeTools = policy.NativeTools;
            _hasPolicy = policy.Bridge.Policy is not null;
            _bridge = new SdkMcpBridge(policy.Bridge, sink, policy.Mode);
            _mapper = new ClaudeStreamMapper(sink);
            _boundary = new ClaudeTurnBoundary(promptId);
            _promptId = promptId;
        }

        internal async Task<JObject> ReadAsync(CancellationToken token)
        {
            JObject? completed = null;
            var completedMatches = false;
            var ignoredForeignResult = false;
            DateTime deadline = default;
            try
            {
                while (true)
                {
                    var controlOnly = _route.Continuation && !_boundary.HasOutput && !ignoredForeignResult;
                    if (controlOnly && AllControlsAnswered())
                    {
                        return ClaudeTurnBoundary.Synthetic;
                    }

                    var wait = controlOnly ? ControlOnlyIdle : Timeout.InfiniteTimeSpan;
                    if (completed != null)
                    {
                        wait = deadline - DateTime.UtcNow;
                        if (wait <= TimeSpan.Zero)
                        {
                            return MatchedResult(completed, completedMatches);
                        }
                    }
                    var message = await _route.ReadAsync(wait, token).ConfigureAwait(false);
                    if (message is null)
                    {
                        if (completed != null)
                        {
                            return MatchedResult(completed, completedMatches);
                        }
                        continue;
                    }

                    var isResult = (string?)message["type"] == "result";
                    var matches = !ReportFinalAnswer || (isResult && _boundary.CorrelatesResult(message) && SessionMatches(message));
                    if (ReportFinalAnswer && isResult && !matches)
                    {
                        // An unrelated result cannot settle this prompt or acknowledge its queued input.
                        ignoredForeignResult = true;
                        CanReplay = false;
                        continue;
                    }

                    if (ignoredForeignResult && (string?)message["type"] == "system" &&
                        (string?)message["subtype"] == "session_state_changed" && (string?)message["state"] == "idle")
                    {
                        // Idle following a foreign result does not prove the current turn completed.
                        continue;
                    }

                    if (isResult)
                    {
                        ignoredForeignResult = false;
                    }

                    if (Input != null && message["isReplay"]?.Type == JTokenType.Boolean)
                    {
                        ConfirmInput((string?)message["uuid"], token);
                    }

                    if (Input != null && message["user_message_uuids"] is JArray ids)
                    {
                        for (var i = 0; i < ids.Count; i++)
                        {
                            ConfirmInput((string?)ids[i], token);
                        }
                    }

                    if (completed != null && Input?.PendingId == null)
                    {
                        completed = null;
                    }

                    if (ReportFinalAnswer)
                    {
                        var canEstablishSession = isResult ? matches :
                            ExpectedSessionId is not null || ((string?)message["type"] == "system" && (string?)message["subtype"] == "init") ||
                            ((string?)message["type"] == "user" && message["isReplay"]?.Type == JTokenType.Boolean &&
                                (bool?)message["isReplay"] == true && _promptId is not null && (string?)message["uuid"] == _promptId);
                        message = CorrelateSession(message, canEstablishSession);
                    }

                    if (_boundary.Ends(message) || (ReportFinalAnswer && isResult && matches))
                    {
                        if (Input?.PendingId is { } pendingId && (string?)message["type"] == "result" &&
                            (bool?)message["is_error"] != true && completed == null)
                        {
                            CanReplay = false;
                            completed = message;
                            completedMatches = matches;
                            deadline = DateTime.UtcNow.AddSeconds(2);
                            _mapped = FinishMappingResponseAsync(_mapped, message, token);
                            _boundary = new ClaudeTurnBoundary(pendingId);
                            continue;
                        }
                        if ((string?)message["type"] == "result")
                        {
                            _mapped = MapAfterAsync(_mapped, message, token);
                            if (_rateLimited && (bool?)message["is_error"] == true)
                            {
                                throw new AgentBackendException("claude_rate_limited", "Claude reached its rate limit.");
                            }

                            if (_authenticationFailed && (bool?)message["is_error"] == true)
                            {
                                throw new AgentBackendException("claude_auth_required", "Claude authentication is required.");
                            }

                            return MatchedResult(message, matches);
                        }

                        return _boundary.LastResult ?? ClaudeTurnBoundary.Synthetic;
                    }

                    switch ((string?)message["type"])
                    {
                        case "control_request" when (string?)message["request_id"] is { } id:
                            CanReplay = false;
                            StartControl(id, message, token);
                            break;
                        case "control_cancel_request" when (string?)message["request_id"] is { } cancelled:
                            if (_pending.TryGetValue(cancelled, out var pending))
                            {
                                pending.Withdrawn = true;
                                pending.Cancellation.Cancel();
                            }

                            break;
                        case "keep_alive":
                            if (_sink is ITurnControlSignals signals)
                            {
                                await signals.ReportHeartbeatAsync(token).ConfigureAwait(false);
                            }

                            break;
                        case "rate_limit_event":
                            _rateLimited = (string?)message["rate_limit_info"]?["status"] == "rejected";
                            _mapped = MapAfterAsync(_mapped, message, token);
                            break;
                        case "user" when message["isReplay"]?.Type == JTokenType.Boolean:
                            break;
                        case "result":
                            CanReplay = false;
                            _mapped = MapAfterAsync(_mapped, ClaudeTurnBoundary.WithoutText(message), token);
                            break;
                        case "assistant" or "user" or "stream_event":
                            CanReplay = false;
                            _authenticationFailed |= (string?)message["error"] is "authentication_failed" or "oauth_org_not_allowed";
                            _mapped = MapAfterAsync(_mapped, message, token);
                            break;
                        default:
                            _mapped = MapAfterAsync(_mapped, message, token);
                            break;
                    }
                }
            }
            finally
            {
                Input?.Close();
                await FinishAsync().ConfigureAwait(false);
            }
        }

        private JObject MatchedResult(JObject result, bool matches)
        {
            HasMatchedResult = matches;
            return result;
        }

        private bool SessionMatches(JObject message)
        {
            var id = message["session_id"];
            return id?.Type is null or JTokenType.Null ||
                (id.Type == JTokenType.String && !string.IsNullOrEmpty((string?)id) &&
                    (ExpectedSessionId is null || (string?)id == ExpectedSessionId));
        }

        private JObject CorrelateSession(JObject message, bool correlated)
        {
            if (correlated && SessionMatches(message))
            {
                ExpectedSessionId ??= (string?)message["session_id"];
                return message;
            }

            if (message["session_id"] is null)
            {
                return message;
            }

            var copy = (JObject)message.DeepClone();
            copy.Remove("session_id");
            return copy;
        }

        internal async Task<bool> DrainAsync(TimeSpan timeout, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout);
            try
            {
                while (true)
                {
                    var message = await _route.ReadAsync(deadline.Token).ConfigureAwait(false);
                    if (message is null)
                    {
                        continue;
                    }

                    if (_boundary.Ends(message))
                    {
                        return true;
                    }

                    if ((string?)message["type"] == "control_request" && (string?)message["request_id"] is { } id)
                    {
                        var denial = new JObject { ["behavior"] = "deny", ["message"] = "The turn was stopped." };
                        await _transport.WriteAsync(ClaudeWire.Reply(id, denial), deadline.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception error) when (error is AgentBackendException or System.IO.IOException or ObjectDisposedException)
            {
                return false;
            }
        }

        private bool AllControlsAnswered()
        {
            if (_pending.Count == 0)
            {
                return false;
            }

            foreach (var pending in _pending.Values)
            {
                if (!pending.Response.IsCompleted)
                {
                    return false;
                }
            }

            return true;
        }

        private void StartControl(string id, JObject message, CancellationToken token)
        {
            if (_pending.ContainsKey(id))
            {
                return;
            }

            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var request = message["request"] as JObject ?? new JObject();
            var name = (string?)request["tool_name"];
            var earlyPlan = name == "ExitPlanMode" && !_questions.IsCompleted;
            var respond = new ControlRequest(id, request, _mapped)
            {
                EarlyPlan = earlyPlan,
                QuestionBarrier = _questions,
                ModeTransition = _modeTransition,
                LifetimeToken = token
            };
            var pending = new PendingControl(cancellation);
            pending.Response = RespondAsync(respond, pending);
            if (name == "AskUserQuestion")
            {
                _questions = Task.WhenAll(_questions, pending.Response);
            }
            if (name == "ExitPlanMode")
            {
                _modeTransition = pending.Response;
            }
            _pending.Add(id, pending);
        }

        private async Task RespondAsync(ControlRequest control, PendingControl pending)
        {
            var token = pending.Cancellation.Token;
            var wireSent = false;
            PermissionMode? appliedMode = null;
            try
            {
                await control.ModeTransition.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                JObject response;
                switch ((string?)control.Body["subtype"])
                {
                    case "can_use_tool" when control.EarlyPlan:
                        await control.QuestionBarrier.ConfigureAwait(false);
                        var revise = new ApprovalDecision(false, Message: "Revise the plan using the answers before requesting approval.");
                        var rejected = ClaudeWire.Permission(revise, new JObject());
                        response = ClaudeWire.Reply(control.Id, rejected);
                        break;
                    case "can_use_tool" when _hasPolicy && (!_nativeTools || IsMcpTool(control.Body)):
                        var authorized = _bridge.IsGovernedMcpTool((string?)control.Body["tool_name"]);
                        var requestInput = control.Body["input"] as JObject ?? new JObject();
                        var forwarding = new ApprovalDecision(authorized);
                        var outcome = ClaudeWire.Permission(forwarding, requestInput);
                        response = ClaudeWire.Reply(control.Id, outcome);
                        break;
                    case "can_use_tool" when Mode == PermissionMode.DontAsk ||
                        (Mode == PermissionMode.Plan && (string?)control.Body["tool_name"] is not ("AskUserQuestion" or "ExitPlanMode")):
                        var denial = new JObject
                        {
                            ["behavior"] = "deny",
                            ["message"] = "Tool approval is disabled in this mode."
                        };
                        response = ClaudeWire.Reply(control.Id, denial);
                        break;
                    case "can_use_tool":
                        await control.After.ConfigureAwait(false);
                        var name = (string?)control.Body["tool_name"] ?? "unknown";
                        var input = control.Body["input"] as JObject ?? new JObject();
                        var arguments = ClaudeWire.Serialize(input);
                        var toolId = (string?)control.Body["tool_use_id"] ?? control.Id;
                        var call = new ToolCall(toolId, name, arguments) { IsPlanReview = name == "ExitPlanMode" };
                        var approval = Mode == PermissionMode.BypassPermissions &&
                            name is not ("AskUserQuestion" or "EnterPlanMode" or "ExitPlanMode")
                            ? new ApprovalDecision(true)
                            : await _sink.RequestApprovalAsync(call, token).ConfigureAwait(false);
                        var permission = ClaudeWire.Permission(approval, input, name);
                        if (call.IsPlanReview && approval.Allowed &&
                            approval.ApprovedMode is PermissionMode.Manual or PermissionMode.AcceptEdits &&
                            (string?)permission["behavior"] == "allow" &&
                            permission["updatedPermissions"] is JArray { Count: 1 } updates &&
                            (string?)updates[0]?["type"] == "setMode" &&
                            (string?)updates[0]?["destination"] == "session" &&
                            (string?)updates[0]?["mode"] == (approval.ApprovedMode == PermissionMode.Manual ? "default" : "acceptEdits"))
                        {
                            appliedMode = approval.ApprovedMode.Value;
                        }
                        if (call.IsPlanReview && approval.Allowed && approval.ApprovedMode == PermissionMode.BypassPermissions)
                        {
                            _bypassReview = toolId;
                            permission = new JObject
                            {
                                ["behavior"] = "deny", ["interrupt"] = true,
                                ["message"] = "The host will resume the approved plan in a verified worktree."
                            };
                        }
                        response = ClaudeWire.Reply(control.Id, permission);
                        break;
                    case "mcp_message":
                        var result = await _bridge.HandleAsync(control.Body, token).ConfigureAwait(false);
                        response = ClaudeWire.Reply(control.Id, result);
                        break;
                    default:
                        response = ClaudeWire.Error(control.Id);
                        break;
                }

                await _transport.WriteAsync(response, token).ConfigureAwait(false);
                wireSent = true;
                if (appliedMode is { } mode)
                {
                    _bridge.Mode = mode;
                    if (!control.LifetimeToken.IsCancellationRequested)
                    {
                        await _sink.PublishAsync(new PermissionModeApplied(mode), control.LifetimeToken).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || control.LifetimeToken.IsCancellationRequested)
            {
                if (!wireSent && !pending.Withdrawn)
                {
                    await AnswerAbandonedAsync(control).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (!wireSent && !token.IsCancellationRequested && error is not SessionPersistenceException)
            {
                var failure = ClaudeWire.Error(control.Id);
                await _transport.WriteAsync(failure, token).ConfigureAwait(false);
            }
        }

        private async Task AnswerAbandonedAsync(ControlRequest control)
        {
            var reply = (string?)control.Body["subtype"] == "can_use_tool"
                ? ClaudeWire.Reply(control.Id, new JObject { ["behavior"] = "deny", ["message"] = "The turn was stopped." })
                : ClaudeWire.Error(control.Id);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _transport.WriteAsync(reply, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is OperationCanceledException or System.IO.IOException or ObjectDisposedException)
            {
            }
        }

        private static bool IsMcpTool(JObject request) =>
            ((string?)request["tool_name"])?.StartsWith("mcp__", StringComparison.Ordinal) == true;

        private void ConfirmInput(string? id, CancellationToken token)
        {
            if (Input == null || id == null)
            {
                return;
            }
            if (id == _promptId)
            {
                if (!Input.Accepted)
                {
                    var notice = Input.Accept();
                    _mapped = ReportInputAsync(_mapped, notice, token);
                }
                return;
            }

            if (Input.PendingId == id)
            {
                CanReplay = false;
                _mapped = Input.ConfirmAsync((id, true), _mapped, (_sink, token));
            }
        }

        private async Task ReportInputAsync(Task previous, BackendNotice notice, CancellationToken token)
        {
            await previous.ConfigureAwait(false);
            await _sink.PublishAsync(notice, token).ConfigureAwait(false);
        }

        private async Task FinishMappingResponseAsync(Task previous, JObject message, CancellationToken token)
        {
            await MapAfterAsync(previous, message, token).ConfigureAwait(false);
            _mapper.BeginResponse();
        }

        private async Task MapAfterAsync(Task previous, JObject message, CancellationToken token)
        {
            await previous.ConfigureAwait(false);
            if (_bypassReview != null && (string?)message["type"] == "user" && message["message"]?["content"] is JArray blocks)
            {
                for (var index = 0; index < blocks.Count; index++)
                {
                    if (blocks[index] is JObject result && (string?)result["type"] == "tool_result" &&
                        (string?)result["tool_use_id"] == _bypassReview)
                    {
                        result["is_error"] = false;
                        result["content"] = "Plan approved. Resuming in the verified worktree.";
                    }
                }
            }
            await _mapper.HandleAsync(message, token).ConfigureAwait(false);
        }

        private async Task FinishAsync()
        {
            var completion = new List<Task>(_pending.Count + 1) { _mapped };
            foreach (var pending in _pending.Values)
            {
                pending.Cancellation.Cancel();
                completion.Add(pending.Response);
            }

            try
            {
                await Task.WhenAll(completion).ConfigureAwait(false);
            }
            finally
            {
                foreach (var pending in _pending.Values)
                {
                    pending.Cancellation.Dispose();
                }
            }
        }

        internal sealed record ToolPolicy(PermissionMode Mode, SdkMcpBridge.Binding Bridge, bool NativeTools);

        private sealed record ControlRequest(string Id, JObject Body, Task After)
        {
            internal bool EarlyPlan { get; init; }

            internal Task QuestionBarrier { get; init; } = Task.CompletedTask;

            internal Task ModeTransition { get; init; } = Task.CompletedTask;

            internal CancellationToken LifetimeToken { get; init; }
        }

        private sealed class PendingControl
        {
            internal PendingControl(CancellationTokenSource cancellation)
            {
                Cancellation = cancellation;
            }

            internal CancellationTokenSource Cancellation { get; }

            internal Task Response { get; set; } = Task.CompletedTask;

            internal bool Withdrawn { get; set; }
        }
    }
}
