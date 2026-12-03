using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Codex
{
    internal sealed class CodexTurn
    {
        private readonly CodexRpc _rpc;
        private readonly IAgentSink _sink;
        private readonly CodexEventMapper _mapper;
        private readonly TaskCompletionSource<Exception> _dispatchFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task _dispatch = Task.CompletedTask;
        private string? _turnId;
        private string? _terminal;
        private int _startId;
        private string? _failureCode;

        public CodexTurn(CodexRpc rpc, IAgentSink sink)
        {
            _rpc = rpc;
            _sink = sink;
            _mapper = new CodexEventMapper(sink);
        }

        public async Task RunAsync(JObject start, PermissionMode mode, CancellationToken token)
        {
            var threadId = (string)start["threadId"]!;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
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
                        continue;
                    }

                    var parameters = message["params"] as JObject ?? new JObject();
                    var method = (string?)message["method"];
                    var request = CodexRpc.Id(message);
                    var inScope = IsInScope(threadId, method, parameters);
                    if (request is not null && method is not null && (!CodexApprovals.Supports(method) || !inScope))
                    {
                        var code = CodexApprovals.Supports(method) ? -32602 : -32601;
                        await _rpc.SendErrorAsync(request, code, token).ConfigureAwait(false);
                        continue;
                    }

                    if (method is null || !inScope)
                    {
                        continue;
                    }

                    if (TrackTerminal(method, parameters))
                    {
                        continue;
                    }

                    var dispatch = new DispatchMessage(method, message, parameters);
                    _dispatch = DispatchAsync(_dispatch, dispatch, scope);
                }

                await CodexAwait.WithCancellationAsync(_dispatch, token).ConfigureAwait(false);
                if (_terminal != "completed")
                {
                    var code = _failureCode ?? (_terminal == "interrupted" ? "codex_turn_interrupted" : "codex_turn_failed");
                    throw new AgentBackendException(code, "Codex did not complete the turn.");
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
                CodexAwait.Observe(_dispatch);
            }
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
                return method is not null && !CodexApprovals.Supports(method);
            }

            if (_turnId is null && method == "turn/started")
            {
                SetTurnId(turn);
            }

            return _turnId == messageTurn;
        }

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
                    await _mapper.PublishAsync(dispatch.Method, dispatch.Parameters, scope.Token).ConfigureAwait(false);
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
            var decision = new ApprovalDecision(false);
            if (CodexApprovals.CanApprove(dispatch.Method, scope.Mode))
            {
                var itemId = (string?)dispatch.Parameters["itemId"];
                var item = _mapper.FindItem(itemId);
                var call = CodexApprovals.ToCall(dispatch.Message, dispatch.Parameters, item);
                var approval = _sink.RequestApprovalAsync(call, scope.Token).AsTask();
                await CodexAwait.WithCancellationAsync(approval, scope.Token).ConfigureAwait(false);
                decision = await approval.ConfigureAwait(false);
            }

            var response = CodexApprovals.Response(dispatch.Message, dispatch.Parameters, decision);
            await _rpc.SendAsync(response, scope.Token).ConfigureAwait(false);
        }

        private async Task InterruptAsync(string threadId)
        {
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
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

        private sealed record DispatchMessage(string Method, JObject Message, JObject Parameters);
        private sealed record DispatchScope(PermissionMode Mode, CancellationToken Token);
    }
}
