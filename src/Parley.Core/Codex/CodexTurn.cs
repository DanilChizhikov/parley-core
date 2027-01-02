using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Codex
{
    internal sealed class CodexTurn
    {
        private const string DynamicTool = "item/tool/call";
        private const string PlanApprovalTool = "ExitPlanMode";
        private readonly HashSet<string> _toolCalls = new(StringComparer.Ordinal);
        private readonly HashSet<string> _toolRequests = new(StringComparer.Ordinal);
        private readonly CodexRpc _rpc;
        private readonly IAgentSink _sink;
        private readonly CodexEventMapper _mapper;
        private readonly SessionToolPolicy? _policy;
        private readonly bool _governed;
        private readonly CodexPendingApprovals _approvals = new();
        private readonly TaskCompletionSource<Exception> _dispatchFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task _dispatch = Task.CompletedTask;
        private string? _turnId;
        private string? _terminal;
        internal TurnRequest? Request { get; init; }
        internal bool NativeApprovalsDisabled { get; init; }
        private int _startId;
        private string? _failureCode;

        public CodexTurn(CodexRpc rpc, IAgentSink sink, (SessionToolPolicy? Policy, bool Governed) execution)
        {
            _rpc = rpc;
            _sink = sink;
            _policy = execution.Policy;
            _governed = execution.Governed;
            _mapper = new CodexEventMapper(sink);
        }

        public async Task RunAsync(JObject start, PermissionMode mode, CancellationToken token)
        {
            var threadId = (string)start["threadId"]!;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                _mapper.Interactive = !_governed && Request?.Input != null && mode != PermissionMode.DontAsk;
                _startId = await _rpc.SendRequestAsync("turn/start", start, token).ConfigureAwait(false);
                var scope = new DispatchScope(mode, lifetime.Token);
                var accepted = false;
                while (!accepted || _terminal is null)
                {
                    var read = _rpc.ReadAsync(token);
                    var completed = await Task.WhenAny(read, _dispatchFailure.Task).ConfigureAwait(false);
                    if (completed != read)
                    {
                        CodexAwait.Observe(read);
                        throw await _dispatchFailure.Task.ConfigureAwait(false);
                    }

                    var message = await read.ConfigureAwait(false);
                    if (CodexRpc.MatchesResponse(message, _startId))
                    {
                        var response = CodexRpc.Result(message, "codex_turn_start_failed");
                        SetTurnId(response["turn"] as JObject);
                        accepted = true;
                        if (!_governed && Request?.Input is { } input)
                        {
                            var notice = input.Accept();
                            _dispatch = PublishAfterAsync(_dispatch, notice, lifetime.Token);
                            if (_terminal == null)
                            {
                                input.Open(Request, (id, followUp) => SteerAsync((threadId, id), followUp, lifetime.Token));
                            }
                        }

                        continue;
                    }

                    if (message["method"] == null && message["id"]?.Type == JTokenType.String)
                    {
                        var delivered = message["error"] == null && (string?)message["result"]?["turnId"] == _turnId;
                        if (Request?.Input is { } active)
                        {
                            var reply = ((string?)message["id"], delivered);
                            _dispatch = active.ConfirmAsync(reply, _dispatch, (_sink, lifetime.Token));
                        }

                        continue;
                    }

                    var parameters = message["params"] as JObject ?? new JObject();
                    var method = (string?)message["method"];
                    var request = CodexRpc.Id(message);
                    var inScope = IsInScope(threadId, method, parameters);
                    if (request is not null && method is not null && (!SupportsRequest(method) || !inScope))
                    {
                        var code = SupportsRequest(method) ? -32602 : -32601;
                        await _rpc.SendErrorAsync(request, code, token).ConfigureAwait(false);
                        continue;
                    }

                    if (method is null || !inScope)
                    {
                        continue;
                    }

                    if (_sink is ITurnControlSignals signals)
                    {
                        await signals.ReportHeartbeatAsync(token).ConfigureAwait(false);
                    }

                    if (TrackTerminal(method, parameters))
                    {
                        continue;
                    }

                    if (_terminal is not null)
                    {
                        if (request is not null)
                        {
                            await _rpc.SendErrorAsync(request, -32602, token).ConfigureAwait(false);
                        }

                        continue;
                    }

                    if (method == "serverRequest/resolved")
                    {
                        var resolved = CodexRpc.ReadId(parameters["requestId"]);
                        if (resolved is not null)
                        {
                            _approvals.Resolve(resolved);
                        }

                        continue;
                    }

                    var approvalToken = request is null ? CancellationToken.None : _approvals.Track(request);
                    var dispatch = new DispatchMessage(method, message, parameters) { ApprovalToken = approvalToken };
                    _dispatch = DispatchAsync(_dispatch, dispatch, scope);
                }

                await CodexAwait.WithCancellationAsync(_dispatch, token).ConfigureAwait(false);
                if (_terminal != "completed")
                {
                    var code = _failureCode ?? (_terminal == "interrupted" ? "codex_turn_interrupted" : "codex_turn_failed");
                    throw new AgentBackendException(code, "Codex did not complete the turn.");
                }

                if (mode == PermissionMode.Plan && !_mapper.HasDeferredQuestions && !string.IsNullOrWhiteSpace(_mapper.PlanText))
                {
                    var arguments = new JObject { ["plan"] = _mapper.PlanText };
                    var json = arguments.ToString(Newtonsoft.Json.Formatting.None);
                    var id = Guid.NewGuid().ToString("N");
                    var approval = new ToolCall(id, PlanApprovalTool, json) { IsPlanReview = true };
                    var pending = _sink.RequestApprovalAsync(approval, token).AsTask();
                    await CodexAwait.WithCancellationAsync(pending, token).ConfigureAwait(false);
                }

                if (Request?.ReportFinalAnswer == true && !_mapper.HasDeferredQuestions && _mapper.FinalAnswer is string text)
                {
                    token.ThrowIfCancellationRequested();
                    var final = new FinalAnswerCompleted(text);
                    await _sink.PublishAsync(final, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                lifetime.Cancel();
                if (_startId != 0 && _terminal is null)
                {
                    await InterruptAsync(threadId).ConfigureAwait(false);
                }

                throw;
            }
            finally
            {
                lifetime.Cancel();
                Request?.Input?.Close();
                _approvals.Dispose();
                try
                {
                    await _dispatch.ConfigureAwait(false);
                }
                catch when (lifetime.IsCancellationRequested)
                {
                }
            }
        }
        private async Task SteerAsync((string Thread, string Id) target, TurnRequest request, CancellationToken token)
        {
            var input = CodexBackend.BuildInput(request);
            var parameters = new JObject { ["threadId"] = target.Thread, ["expectedTurnId"] = _turnId, ["input"] = input };
            var message = new JObject { ["method"] = "turn/steer", ["id"] = target.Id, ["params"] = parameters };
            await _rpc.SendAsync(message, token).ConfigureAwait(false);
        }

        private async Task PublishAfterAsync(Task previous, BackendNotice notice, CancellationToken token)
        {
            await previous.ConfigureAwait(false);
            await _sink.PublishAsync(notice, token).ConfigureAwait(false);
        }


        private bool IsInScope(string threadId, string? method, JObject parameters)
        {
            var messageThread = (string?)parameters["threadId"];
            if (messageThread != threadId)
            {
                return messageThread is null && method is "account/rateLimits/updated" or "warning" or "configWarning" or "deprecationNotice";
            }

            var turn = parameters["turn"] as JObject;
            var messageTurn = (string?)parameters["turnId"] ?? (string?)turn?["id"];
            if (messageTurn is null)
            {
                return method is not null && !SupportsRequest(method);
            }

            if (_turnId is null && method == "turn/started")
            {
                SetTurnId(turn);
            }

            return _turnId == messageTurn;
        }

        private bool SupportsRequest(string method) =>
            CodexApprovals.Supports(method) || (_policy is not null && method == DynamicTool);

        private void SetTurnId(JObject? turn)
        {
            var id = (string?)turn?["id"];
            if (string.IsNullOrWhiteSpace(id) || (_turnId is not null && _turnId != id))
            {
                throw new AgentBackendException("codex_protocol_error", "Codex returned an invalid turn identifier.");
            }

            _turnId = id;
        }

        private bool TrackTerminal(string method, JObject parameters)
        {
            if (method != "turn/completed")
            {
                return false;
            }

            var turn = parameters["turn"] as JObject;
            _terminal = (string?)turn?["status"] ?? "unknown";
            Request?.Input?.Close();
            _rpc.MarkTerminal();
            _approvals.Dispose();
            var error = turn?["error"] as JObject;
            var info = error?["codexErrorInfo"];
            var type = info?.Type == JTokenType.String ? (string?)info : (info as JObject)?.First?.Path;
            _failureCode = type switch
            {
                "unauthorized" => "codex_auth_required",
                "usageLimitExceeded" => "codex_rate_limited",
                "contextWindowExceeded" => "codex_context_limit",
                _ => null
            };
            return true;
        }

        private async Task DispatchAsync(Task previous, DispatchMessage dispatch, DispatchScope scope)
        {
            try
            {
                await previous.ConfigureAwait(false);
                scope.Token.ThrowIfCancellationRequested();
                if (CodexRpc.Id(dispatch.Message) is null)
                {
                    if (_policy is null || (string?)dispatch.Parameters["item"]?["type"] != "dynamicToolCall")
                    {
                        await _mapper.PublishAsync(dispatch.Method, dispatch.Parameters, scope.Token).ConfigureAwait(false);
                        if (Request?.ReportFinalAnswer == true && dispatch.Method == "item/completed" &&
                            _turnId is not null && dispatch.Parameters["turnId"]?.Type == JTokenType.String &&
                            (string?)dispatch.Parameters["turnId"] == _turnId)
                        {
                            var item = dispatch.Parameters["item"] as JObject;
                            _mapper.ObserveCompletedAnswer(item);
                        }
                    }

                    return;
                }

                await RespondToApprovalAsync(dispatch, scope).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _dispatchFailure.TrySetResult(exception);
                throw;
            }
        }

        private async Task RespondToApprovalAsync(DispatchMessage dispatch, DispatchScope scope)
        {
            using var approvalScope = CancellationTokenSource.CreateLinkedTokenSource(scope.Token, dispatch.ApprovalToken);
            var token = approvalScope.Token;
            if (dispatch.ApprovalToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                JObject response;
                if (dispatch.Method == DynamicTool)
                {
                    var turn = (scope.Mode, _sink);
                    response = await DispatchToolAsync(dispatch, turn, token).ConfigureAwait(false);
                }
                else
                {
                    var decision = await DecideAsync(dispatch, scope.Mode, token).ConfigureAwait(false);
                    response = CodexApprovals.Response(dispatch.Message, dispatch.Parameters, decision);
                }

                token.ThrowIfCancellationRequested();
                await _rpc.SendAsync(response, scope.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (dispatch.ApprovalToken.IsCancellationRequested && !scope.Token.IsCancellationRequested)
            {
            }
        }

        private async Task<JObject> DispatchToolAsync(
            DispatchMessage request, (PermissionMode Mode, IAgentSink Sink) turn, CancellationToken token)
        {
            var parameters = request.Parameters;
            var callId = parameters["callId"]?.Type == JTokenType.String ? (string?)parameters["callId"] : null;
            var name = parameters["tool"]?.Type == JTokenType.String ? (string?)parameters["tool"] : null;
            var requestId = CodexRpc.RequestKey(request.Message["id"]!);
            var valid = _toolRequests.Add(requestId) && !string.IsNullOrWhiteSpace(callId) && _toolCalls.Add(callId!) &&
                (parameters["namespace"] is null || parameters["namespace"]!.Type == JTokenType.Null) &&
                name is not null && ToolRegistry.IsToolName(name) && parameters["arguments"] is JObject;
            var result = new ToolCompleted(callId ?? string.Empty, "Invalid or repeated dynamic tool call.", true);
            if (valid)
            {
                var arguments = parameters["arguments"]!.ToString(Newtonsoft.Json.Formatting.None);
                var call = new ToolCall(callId!, name!, arguments);
                result = await _policy!.DispatchAsync(call, turn, token).ConfigureAwait(false);
            }

            var text = new JObject { ["type"] = "inputText", ["text"] = result.Result };
            var body = new JObject { ["success"] = !result.IsError, ["contentItems"] = new JArray(text) };
            return new JObject { ["id"] = request.Message["id"]!.DeepClone(), ["result"] = body };
        }

        private async Task<ApprovalDecision> DecideAsync(DispatchMessage dispatch, PermissionMode mode, CancellationToken token)
        {
            var decision = new ApprovalDecision(false);
            if (!NativeApprovalsDisabled && CodexApprovals.CanApprove(dispatch.Method, mode, _governed))
            {
                var itemId = (string?)dispatch.Parameters["itemId"];
                var item = _mapper.FindItem(itemId);
                var call = CodexApprovals.ToCall(dispatch.Message, dispatch.Parameters, item);
                var approval = _sink.RequestApprovalAsync(call, token).AsTask();
                await CodexAwait.WithCancellationAsync(approval, token).ConfigureAwait(false);
                decision = await approval.ConfigureAwait(false);
                if (_policy is not null && decision.Allowed)
                {
                    await _policy.EnsureAvailableAsync(mode, token).ConfigureAwait(false);
                }
            }

            return decision;
        }

        private async Task InterruptAsync(string threadId)
        {
            var forceStop = (_sink as ITurnControlSignals)?.ForceStop ?? CancellationToken.None;
            using var grace = CancellationTokenSource.CreateLinkedTokenSource(forceStop);
            grace.CancelAfter(TimeSpan.FromSeconds(2));
            var token = grace.Token;
            try
            {
                await IdentifyTurnAsync(threadId, token).ConfigureAwait(false);
                if (_turnId is null || _terminal is not null)
                {
                    return;
                }

                var parameters = new JObject { ["threadId"] = threadId, ["turnId"] = _turnId };
                var interrupt = await _rpc.SendRequestAsync("turn/interrupt", parameters, token).ConfigureAwait(false);
                while (_terminal is null)
                {
                    var message = await _rpc.ReadAsync(token).ConfigureAwait(false);
                    if (CodexRpc.MatchesResponse(message, interrupt) && message["error"] is not null)
                    {
                        return;
                    }

                    var method = (string?)message["method"];
                    var body = message["params"] as JObject;
                    if (method == "turn/completed" && body is not null && IsInScope(threadId, method, body))
                    {
                        TrackTerminal(method, body);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (AgentBackendException)
            {
            }
        }

        private async Task IdentifyTurnAsync(string threadId, CancellationToken token)
        {
            while (_turnId is null)
            {
                var message = await _rpc.ReadAsync(token).ConfigureAwait(false);
                if (CodexRpc.MatchesResponse(message, _startId))
                {
                    var result = CodexRpc.Result(message, "codex_turn_start_failed");
                    SetTurnId(result["turn"] as JObject);
                    return;
                }

                var method = (string?)message["method"];
                if (method == "turn/started" && message["params"] is JObject parameters)
                {
                    IsInScope(threadId, method, parameters);
                }
            }
        }

        private sealed record DispatchMessage(string Method, JObject Message, JObject Parameters)
        {
            public CancellationToken ApprovalToken { get; init; }
        }
        private sealed record DispatchScope(PermissionMode Mode, CancellationToken Token);
    }
}
