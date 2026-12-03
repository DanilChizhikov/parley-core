using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Codex
{
    public sealed class CodexBackend : IAgentBackend
    {
        private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(30);
        private readonly CodexOptions _options;
        private readonly CodexProcess _process;
        private SessionContext? _previous;
        private bool _disposed;

        public CodexBackend(IProcessRunner runner, CodexOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _process = new CodexProcess(runner, options);
        }

        public async Task RunTurnAsync(TurnRequest request, IAgentSink sink, CancellationToken cancellationToken)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(CodexBackend));
            }

            if (request.Mode is not (PermissionMode.Manual or PermissionMode.AcceptEdits or PermissionMode.Plan))
            {
                throw new AgentBackendException("codex_permission_mode_unsupported", "Codex cannot use this permission mode.");
            }

            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startup.CancelAfter(StartupTimeout);
            var startupScope = new StartupScope(startup.Token, cancellationToken);
            var rpc = await OpenAsync(request.Session.WorkingDirectory, startupScope).ConfigureAwait(false);
            await using (rpc.ConfigureAwait(false))
            {
                var response = await PrepareThreadAsync(rpc, request, startupScope).ConfigureAwait(false);
                var thread = response["thread"] as JObject;
                var threadId = (string?)thread?["id"];
                if (string.IsNullOrWhiteSpace(threadId))
                {
                    throw new AgentBackendException("codex_protocol_error", "Codex returned an invalid thread identifier.");
                }

                startup.CancelAfter(Timeout.Infinite);
                _previous = request.Session with { BackendSessionId = threadId };
                var started = new BackendSessionStarted(threadId!);
                await sink.PublishAsync(started, cancellationToken).ConfigureAwait(false);
                var model = _options.Model ?? (string?)response["model"];
                var parameters = TurnParameters(request, threadId!, model);
                var turn = new CodexTurn(rpc, sink);
                await turn.RunAsync(parameters, request.Mode, cancellationToken).ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_options.ApiKey is not null)
            {
                await _options.ApiKey.Home.DisposeAsync().ConfigureAwait(false);
            }
        }

        private async Task<CodexRpc> OpenAsync(string directory, StartupScope scope)
        {
            try
            {
                return await _process.OpenAsync(directory, scope.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (scope.TimedOut)
            {
                throw StartupTimedOut();
            }
        }

        private async Task<JObject> PrepareThreadAsync(CodexRpc rpc, TurnRequest request, StartupScope scope)
        {
            try
            {
                return await InitializeAsync(rpc, request, scope.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (scope.TimedOut)
            {
                throw StartupTimedOut();
            }
        }

        private async Task<JObject> InitializeAsync(CodexRpc rpc, TurnRequest request, CancellationToken token)
        {
            var initialize = new JObject
            {
                ["clientInfo"] = new JObject { ["name"] = "parley", ["title"] = "Parley", ["version"] = "0.1.0" },
                ["capabilities"] = new JObject { ["experimentalApi"] = true }
            };
            var initialization = new RpcRequest("initialize", initialize, "codex_initialize_failed");
            await RequestAsync(rpc, initialization, token).ConfigureAwait(false);
            var initialized = new JObject { ["method"] = "initialized" };
            await rpc.SendAsync(initialized, token).ConfigureAwait(false);
            await CheckAccountAsync(rpc, token).ConfigureAwait(false);

            var threadId = ResumeThread(request.Session);
            var mode = request.Mode;
            var parameters = new JObject
            {
                ["cwd"] = request.Session.WorkingDirectory,
                ["approvalPolicy"] = ApprovalPolicy(mode),
                ["approvalsReviewer"] = "user",
                ["sandbox"] = mode == PermissionMode.AcceptEdits ? "workspace-write" : "read-only"
            };
            if (!string.IsNullOrWhiteSpace(_options.Model))
            {
                parameters["model"] = _options.Model;
            }

            if (threadId is not null)
            {
                parameters["threadId"] = threadId;
                parameters["excludeTurns"] = true;
            }

            var thread = threadId is null
                ? new RpcRequest("thread/start", parameters, "codex_thread_start_failed")
                : new RpcRequest("thread/resume", parameters, "codex_resume_failed");
            return await RequestAsync(rpc, thread, token).ConfigureAwait(false);
        }

        private async Task CheckAccountAsync(CodexRpc rpc, CancellationToken token)
        {
            if (_options.ApiKey is CodexApiKey profile)
            {
                var key = await profile.Store.GetAsync(profile.SecretName, token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(key))
                {
                    throw new AgentBackendException("codex_auth_required", "The Codex API key is unavailable.");
                }

                var login = new JObject { ["type"] = "apiKey", ["apiKey"] = key.Trim() };
                var authentication = new RpcRequest("account/login/start", login, "codex_auth_failed");
                try
                {
                    await RequestAsync(rpc, authentication, token).ConfigureAwait(false);
                }
                finally
                {
                    login.Remove("apiKey");
                }

                return;
            }

            var read = new JObject { ["refreshToken"] = false };
            var account = new RpcRequest("account/read", read, "codex_auth_failed");
            var response = await RequestAsync(rpc, account, token).ConfigureAwait(false);
            if (response["account"] is not JObject && (bool?)response["requiresOpenaiAuth"] == true)
            {
                throw new AgentBackendException("codex_auth_required", "Sign in with the Codex CLI.");
            }
        }

        private string? ResumeThread(SessionContext context)
        {
            if (!string.IsNullOrWhiteSpace(context.BackendSessionId))
            {
                return context.BackendSessionId;
            }

            return _previous?.Id == context.Id && _previous.WorkingDirectory == context.WorkingDirectory
                ? _previous.BackendSessionId
                : null;
        }

        private static JObject TurnParameters(TurnRequest request, string threadId, string? model)
        {
            var mode = request.Mode;
            var text = new JObject { ["type"] = "text", ["text"] = request.Prompt, ["text_elements"] = new JArray() };
            var sandbox = new JObject { ["type"] = "readOnly", ["networkAccess"] = false };
            if (mode == PermissionMode.AcceptEdits)
            {
                sandbox["type"] = "workspaceWrite";
                sandbox["writableRoots"] = new JArray();
                sandbox["excludeTmpdirEnvVar"] = true;
                sandbox["excludeSlashTmp"] = true;
            }

            var parameters = new JObject
            {
                ["threadId"] = threadId,
                ["input"] = new JArray(text),
                ["approvalPolicy"] = ApprovalPolicy(mode),
                ["approvalsReviewer"] = "user",
                ["sandboxPolicy"] = sandbox
            };
            if (mode == PermissionMode.Plan)
            {
                if (string.IsNullOrWhiteSpace(model))
                {
                    throw new AgentBackendException("codex_plan_model_unavailable", "Codex did not resolve a model for plan mode.");
                }

                var settings = new JObject { ["model"] = model, ["reasoning_effort"] = null, ["developer_instructions"] = null };
                parameters["collaborationMode"] = new JObject { ["mode"] = "plan", ["settings"] = settings };
            }

            return parameters;
        }

        private static string ApprovalPolicy(PermissionMode mode)
        {
            return mode == PermissionMode.Plan ? "never" : "on-request";
        }

        private static AgentBackendException StartupTimedOut()
        {
            return new AgentBackendException("codex_startup_timeout", "Codex startup timed out.");
        }

        private static async Task<JObject> RequestAsync(CodexRpc rpc, RpcRequest request, CancellationToken token)
        {
            var id = await rpc.SendRequestAsync(request.Method, request.Parameters, token).ConfigureAwait(false);
            while (true)
            {
                var message = await rpc.ReadAsync(token).ConfigureAwait(false);
                if (CodexRpc.MatchesResponse(message, id))
                {
                    return CodexRpc.Result(message, request.FailureCode);
                }

                var requestId = CodexRpc.Id(message);
                if (requestId is not null && message["method"] is not null)
                {
                    await rpc.SendErrorAsync(requestId, -32601, token).ConfigureAwait(false);
                }
            }
        }

        private sealed record RpcRequest(string Method, JObject Parameters, string FailureCode);

        private sealed record StartupScope(CancellationToken Token, CancellationToken Caller)
        {
            public bool TimedOut => Token.IsCancellationRequested && !Caller.IsCancellationRequested;
        }
    }
}
