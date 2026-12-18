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
        private readonly PermissionMode _mode;
        private readonly bool _nativeTools;
        private readonly bool _hasPolicy;
        private readonly SdkMcpBridge _bridge;
        private readonly ClaudeStreamMapper _mapper;
        private readonly Dictionary<string, PendingControl> _pending = new Dictionary<string, PendingControl>();
        private readonly ClaudeTurnBoundary _boundary;

        internal bool CanReplay { get; private set; } = true;

        private Task _mapped = Task.CompletedTask;
        private bool _rateLimited;
        private bool _authenticationFailed;

        internal ClaudeTurn((ClaudeTransport Transport, ClaudeRoute Route) stream, IAgentSink sink, ToolPolicy policy, string? promptId)
        {
            _transport = stream.Transport;
            _route = stream.Route;
            _sink = sink;
            _mode = policy.Mode;
            _nativeTools = policy.NativeTools;
            _hasPolicy = policy.Bridge.Policy is not null;
            _bridge = new SdkMcpBridge(policy.Bridge, sink, policy.Mode);
            _mapper = new ClaudeStreamMapper(sink);
            _boundary = new ClaudeTurnBoundary(promptId);
        }

        internal async Task<JObject> ReadAsync(CancellationToken token)
        {
            try
            {
                while (true)
                {
                    // A continuation opened only to answer a subagent's request ends once nothing is waiting on it.
                    // The subagent keeps running in the background; its later output is progress, not part of the turn.
                    var controlOnly = _route.Continuation && !_boundary.HasOutput;
                    if (controlOnly && AllControlsAnswered())
                    {
                        return ClaudeTurnBoundary.Synthetic;
                    }

                    var wait = controlOnly ? ControlOnlyIdle : Timeout.InfiniteTimeSpan;
                    var message = await _route.ReadAsync(wait, token).ConfigureAwait(false);
                    if (message is null)
                    {
                        continue;
                    }

                    if (_boundary.Ends(message))
                    {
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

                            return message;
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
                            // A result for a turn the CLI ran before taking this prompt, such as a task notification.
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
                await FinishAsync().ConfigureAwait(false);
            }
        }

        /// <summary>After an interrupt, reads until the CLI closes the turn. Returns false if it does not in time.</summary>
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
            var respond = new ControlRequest(id, request, _mapped);
            var pending = new PendingControl(cancellation);
            pending.Response = RespondAsync(respond, pending);
            _pending.Add(id, pending);
        }

        private async Task RespondAsync(ControlRequest control, PendingControl pending)
        {
            var token = pending.Cancellation.Token;
            try
            {
                JObject response;
                switch ((string?)control.Body["subtype"])
                {
                    case "can_use_tool" when _hasPolicy && (!_nativeTools || IsMcpTool(control.Body)):
                        var authorized = _bridge.IsGovernedMcpTool((string?)control.Body["tool_name"]);
                        var requestInput = control.Body["input"] as JObject ?? new JObject();
                        var forwarding = new ApprovalDecision(authorized);
                        var outcome = ClaudeWire.Permission(forwarding, requestInput);
                        response = ClaudeWire.Reply(control.Id, outcome);
                        break;
                    case "can_use_tool" when _mode == PermissionMode.DontAsk ||
                        (_mode == PermissionMode.Plan && (string?)control.Body["tool_name"] is not ("AskUserQuestion" or "ExitPlanMode")):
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
                        var approval = _mode == PermissionMode.BypassPermissions &&
                            name is not ("AskUserQuestion" or "EnterPlanMode" or "ExitPlanMode")
                            ? new ApprovalDecision(true)
                            : await _sink.RequestApprovalAsync(call, token).ConfigureAwait(false);
                        var permission = ClaudeWire.Permission(approval, input, name);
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
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // The process outlives the turn, so a request the CLI still waits on must get an answer.
                if (!pending.Withdrawn)
                {
                    await AnswerAbandonedAsync(control).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is not SessionPersistenceException)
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

        private async Task MapAfterAsync(Task previous, JObject message, CancellationToken token)
        {
            await previous.ConfigureAwait(false);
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

        private sealed record ControlRequest(string Id, JObject Body, Task After);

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
