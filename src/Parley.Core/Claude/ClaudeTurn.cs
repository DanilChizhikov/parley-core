using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    internal sealed class ClaudeTurn
    {
        private readonly ClaudeTransport _transport;
        private readonly IAgentSink _sink;
        private readonly PermissionMode _mode;
        private readonly bool _nativeTools;
        private readonly bool _hasPolicy;
        private readonly SdkMcpBridge _bridge;
        private readonly ClaudeStreamMapper _mapper;
        private readonly Dictionary<string, PendingControl> _pending = new Dictionary<string, PendingControl>();

        internal bool CanReplay { get; private set; } = true;

        private Task _mapped = Task.CompletedTask;
        private bool _rateLimited;
        private bool _authenticationFailed;

        internal ClaudeTurn(ClaudeTransport transport, IAgentSink sink, ToolPolicy policy)
        {
            _transport = transport;
            _sink = sink;
            _mode = policy.Mode;
            _nativeTools = policy.NativeTools;
            _hasPolicy = policy.Bridge.Policy is not null;
            _bridge = new SdkMcpBridge(policy.Bridge, sink, policy.Mode);
            _mapper = new ClaudeStreamMapper(sink);
        }

        internal async Task<JObject> ReadAsync(CancellationToken token)
        {
            try
            {
                while (true)
                {
                    var message = await _transport.ReadAsync(token).ConfigureAwait(false);
                    switch ((string?)message["type"])
                    {
                        case "control_request" when (string?)message["request_id"] is { } id:
                            CanReplay = false;
                            StartControl(id, message, token);
                            break;
                        case "control_cancel_request" when (string?)message["request_id"] is { } cancelled:
                            if (_pending.TryGetValue(cancelled, out var pending))
                            {
                                pending.Cancellation.Cancel();
                            }

                            break;
                        case "result":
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
                        case "control_response":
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

        private void StartControl(string id, JObject message, CancellationToken token)
        {
            if (_pending.ContainsKey(id))
            {
                return;
            }

            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var request = message["request"] as JObject ?? new JObject();
            var respond = new ControlRequest(id, request, _mapped);
            var response = RespondAsync(respond, cancellation.Token);
            var pending = new PendingControl(cancellation, response);
            _pending.Add(id, pending);
        }

        private async Task RespondAsync(ControlRequest control, CancellationToken token)
        {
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
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is not SessionPersistenceException)
            {
                var failure = ClaudeWire.Error(control.Id);
                await _transport.WriteAsync(failure, token).ConfigureAwait(false);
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

        private sealed record PendingControl(CancellationTokenSource Cancellation, Task Response);
    }
}
