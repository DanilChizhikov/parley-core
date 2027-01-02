using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Codex
{
    public sealed class CodexBackend : IAgentBackend
    {
        public const string GovernedCapability = CodexGovernance.Capability;
        public const string NativeToolPolicyCapability = "codex-native-tool-policy-v1";

        private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(30);
        private readonly CodexOptions _options;
        private readonly CodexProcess _process;
        private SessionContext? _previous;
        private Guid? _planSession;
        private bool _disposed;
        private int _embeddedTurnStarted;

        public CodexBackend(IProcessRunner runner, CodexOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            if (options.AdditionalWritableRoots.Count > 0)
                _options = options with { AdditionalWritableRoots = options.AdditionalWritableRoots.ToArray() };
            _process = new CodexProcess(runner, _options);
        }

        public async Task RunTurnAsync(TurnRequest request, IAgentSink sink, CancellationToken cancellationToken)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(CodexBackend));
            }

            RequireFreshEmbeddedNativeTurn(request);
            var policy = request.ToolPolicy;
            var nativePolicy = _options.UseNativeToolPolicy;
            var legacy = nativePolicy && policy?.UseLegacyPermissionModes == true &&
                request.Mode is PermissionMode.DontAsk or PermissionMode.BypassPermissions;
            if (request.Mode is not (PermissionMode.Manual or PermissionMode.AcceptEdits or PermissionMode.Plan) &&
                !legacy && (request.Mode != PermissionMode.FullAuto || policy is null || nativePolicy))
            {
                throw new AgentBackendException("codex_permission_mode_unsupported", "Codex cannot use this permission mode.");
            }

            if (nativePolicy)
            {
                if (policy is null || sink is not TurnSink { IsPersistent: true } ||
                    !HasNativeToolPolicy(policy.Access.Metadata) || CodexGovernance.IsMarked(policy.Access.Metadata))
                {
                    throw new AgentBackendException("codex_native_policy_required", "Use the native policy with its leased Codex session.");
                }

                await policy.ValidateTurnAsync(request, cancellationToken).ConfigureAwait(false);
            }

            var folders = WritableRoots(request);
            var fork = request.Session.ForkBackendSessionId;
            if (fork is not null && (string.IsNullOrWhiteSpace(fork) || request.Session.BackendSessionId is not null ||
                (policy is not null && !nativePolicy) || _previous?.Id == request.Session.Id))
            {
                throw new AgentBackendException("codex_fork_invalid", "A native fork requires a source thread and a new session.");
            }

            var runner = policy is null || nativePolicy ? null : RequireGovernedRunner(sink);
            await using var runtime = policy is not null && runner is ILeasedGovernedCodexRunner leased
                ? await AcquireRuntimeAsync(leased, request, cancellationToken).ConfigureAwait(false)
                : null;
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startup.CancelAfter(StartupTimeout);
            var startupScope = new StartupScope(startup.Token, cancellationToken);
            var governance = runner is null ? null : await GovernAsync(request, runner, startupScope).ConfigureAwait(false);
            var process = (request.Session.WorkingDirectory, governance?.Home);
            var rpc = await OpenAsync(process, startupScope).ConfigureAwait(false);
            await using (rpc.ConfigureAwait(false))
            {
                var prepared = await PrepareThreadAsync(rpc, (request, governance), startupScope).ConfigureAwait(false);
                var response = prepared.Response;
                var thread = response["thread"] as JObject;
                var threadId = (string?)thread?["id"];
                if (string.IsNullOrWhiteSpace(threadId))
                {
                    throw new AgentBackendException("codex_protocol_error", "Codex returned an invalid thread identifier.");
                }

                if (fork is not null && string.Equals(threadId, fork, StringComparison.Ordinal))
                {
                    throw new AgentBackendException("codex_fork_failed", "Codex returned the source thread for a fork.");
                }

                BackendSessionStarted started;
                if (governance is null)
                {
                    _previous = request.Session with { BackendSessionId = threadId };
                    started = new BackendSessionStarted(threadId!);
                }
                else
                {
                    try
                    {
                        started = await governance.VerifyThreadAsync(response, startup.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (startupScope.TimedOut)
                    {
                        throw StartupTimedOut();
                    }
                }

                startup.CancelAfter(Timeout.Infinite);
                await sink.PublishAsync(started, cancellationToken).ConfigureAwait(false);
                if (policy is not null)
                {
                    await policy.EnsureAvailableAsync(request.Mode, cancellationToken).ConfigureAwait(false);
                }

                var model = _options.Model ?? (string?)response["model"];
                var parameters = prepared.EmbeddedPolicy is { } embedded
                    ? embedded.TurnParameters(threadId!, BuildInput(request))
                    : TurnParameters(request, (threadId!, model, governance is not null), folders);
                if (started.IsPending)
                {
                    var persistentSink = (TurnSink)sink;
                    await persistentSink.CommitBackendSessionAsync(started, cancellationToken).ConfigureAwait(false);
                    await policy!.Access.EnsureWritableAsync(cancellationToken).ConfigureAwait(false);
                }

                var execution = (policy, governance is not null);
                var turn = new CodexTurn(rpc, sink, execution)
                {
                    Request = request,
                    NativeApprovalsDisabled = prepared.EmbeddedPolicy?.ApprovalsDisabled == true
                };
                _planSession = request.Mode == PermissionMode.Plan ? request.Session.Id : null;
                await turn.RunAsync(parameters, request.Mode, cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task<BackendModelCatalog> ReadModelsAsync(string workingDirectory, CancellationToken cancellationToken)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(StartupTimeout);
            await using var rpc = await _process.OpenAsync((workingDirectory, null), deadline.Token).ConfigureAwait(false);
            await InitializeConnectionAsync(rpc, null, deadline.Token).ConfigureAwait(false);
            var models = new List<BackendModel>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var efforts = new List<string>();
            string? cursor = null;
            for (var page = 0; page < 20; page++)
            {
                var parameters = new JObject();
                if (cursor is not null)
                {
                    parameters["cursor"] = cursor;
                }

                var request = new RpcRequest("model/list", parameters, "codex_models_unavailable");
                var result = await RequestAsync(rpc, request, deadline.Token).ConfigureAwait(false);
                AddModels(result["data"] as JArray, (models, seen, efforts));
                cursor = (string?)result["nextCursor"];
                if (string.IsNullOrEmpty(cursor))
                {
                    break;
                }
            }

            return new BackendModelCatalog(models, efforts);
        }

        public async Task<PlanLimitsReported?> ReadPlanLimitsAsync(string workingDirectory, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_options.ApiKey is not null)
            {
                return new PlanLimitsReported(null, null, Unavailable: true);
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(StartupTimeout);
            await using var rpc = await _process.OpenAsync((workingDirectory, null), deadline.Token).ConfigureAwait(false);
            await InitializeConnectionAsync(rpc, null, deadline.Token).ConfigureAwait(false);
            var parameters = new JObject();
            var request = new RpcRequest(CodexPlanLimits.ReadMethod, parameters, "codex_plan_limits_unavailable");
            var response = await RequestAsync(rpc, request, deadline.Token).ConfigureAwait(false);
            return CodexPlanLimits.Parse(response);
        }

        private static void AddModels(JArray? items,
            (List<BackendModel> Models, HashSet<string> Seen, List<string> Efforts) catalog)
        {
            if (items is null)
            {
                return;
            }

            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] is not JObject item || (bool?)item["hidden"] == true ||
                    (string?)item["model"] is not { Length: > 0 } id || !catalog.Seen.Add(id))
                {
                    continue;
                }

                var model = new BackendModel(id, (string?)item["displayName"] ?? id, (string?)item["description"]);
                var supported = new List<string>();
                if (item["supportedReasoningEfforts"] is JArray efforts)
                {
                    for (var j = 0; j < efforts.Count; j++)
                    {
                        if ((string?)efforts[j]["reasoningEffort"] is { Length: > 0 } effort)
                        {
                            if (effort == "persistent")
                            {
                                model = model with { SupportsPersistent = true };
                                continue;
                            }

                            supported.Add(effort);
                            if (!catalog.Efforts.Contains(effort))
                            {
                                catalog.Efforts.Add(effort);
                            }
                        }
                    }
                }

                catalog.Models.Add(model with { ReasoningEfforts = item["supportedReasoningEfforts"] is JArray ? supported : null });
            }
        }

        internal static bool HasNativeToolPolicy(SessionMetadata metadata) =>
            metadata.Capabilities.Features.Contains(NativeToolPolicyCapability, StringComparer.Ordinal);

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

        private static async ValueTask<IAsyncDisposable> AcquireRuntimeAsync(
            ILeasedGovernedCodexRunner runner, TurnRequest request, CancellationToken token)
        {
            var policy = request.ToolPolicy!;
            await policy.ValidateTurnAsync(request, token).ConfigureAwait(false);
            var metadata = policy.Access.Metadata;
            if (!CodexGovernance.IsMarked(metadata))
            {
                throw new AgentBackendException("codex_governed_marker_required", "Create a session with the governed Codex capability.");
            }

            return await runner.AcquireRuntimeAsync(metadata, token).ConfigureAwait(false);
        }

        private IGovernedCodexRunner RequireGovernedRunner(IAgentSink sink)
        {
            var runner = _process.GovernedRunner;
            if (runner is null)
            {
                throw new AgentBackendException("codex_governed_runtime_unavailable", "Codex requires a governed process runner.");
            }

            if (sink is not TurnSink { IsPersistent: true })
            {
                throw new AgentBackendException("codex_governed_session_unavailable", "Codex requires a leased session journal.");
            }

            return runner;
        }

        private async Task<CodexGovernance> GovernAsync(
            TurnRequest request, IGovernedCodexRunner runner, StartupScope scope)
        {
            try
            {
                var token = scope.Token;
                await request.ToolPolicy!.ValidateTurnAsync(request, token).ConfigureAwait(false);
                var governance = await CodexGovernance.OpenAsync(request, runner, token).ConfigureAwait(false);
                if (_options.ApiKey is { } apiKey)
                {
                    var paths = request.ToolPolicy.Paths;
                    var temporaryHome = paths.CanonicalDirectory(apiKey.Home.DirectoryPath);
                    if (paths.IsWithin(temporaryHome, governance.Home) || paths.IsWithin(governance.Home, temporaryHome))
                    {
                        throw new AgentBackendException("codex_governed_state_invalid", "Codex credentials require a separate temporary home.");
                    }
                }

                return governance;
            }
            catch (OperationCanceledException) when (scope.TimedOut)
            {
                throw StartupTimedOut();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                throw new AgentBackendException("codex_governed_state_invalid", "Codex could not verify its protected state directory.");
            }
        }

        private async Task<CodexRpc> OpenAsync((string Directory, string? ProtectedHome) process, StartupScope scope)
        {
            try
            {
                return await _process.OpenAsync(process, scope.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (scope.TimedOut)
            {
                throw StartupTimedOut();
            }
        }

        private async Task<PreparedThread> PrepareThreadAsync(CodexRpc rpc, (TurnRequest Request, CodexGovernance? Governance) turn, StartupScope scope)
        {
            try
            {
                if (_options.UseEmbeddedNativePermissions)
                {
                    return await InitializeEmbeddedNativeAsync(rpc, turn.Request, scope.Token).ConfigureAwait(false);
                }

                var response = await InitializeAsync(rpc, turn, scope.Token).ConfigureAwait(false);
                return new PreparedThread(response, null);
            }
            catch (OperationCanceledException) when (scope.TimedOut)
            {
                throw StartupTimedOut();
            }
        }

        private void RequireFreshEmbeddedNativeTurn(TurnRequest request)
        {
            if (!_options.UseEmbeddedNativePermissions)
                return;

            var directory = request.Session.WorkingDirectory;
            if (request.Mode != PermissionMode.Manual || request.ToolPolicy is not null ||
                _options.UseNativeToolPolicy || _options.ApiKey is not null ||
                _options.AdditionalWritableRoots.Count != 0 || _options.Model is not null ||
                _options.ReasoningEffort is not null || _options.DeveloperInstructions is not null ||
                _options.ThreadDeveloperInstructions is not null || request.Continuation ||
                request.Session.BackendSessionId is not null || request.Session.ForkBackendSessionId is not null ||
                _previous is not null || request.Input is not null || !Path.IsPathFullyQualified(directory) ||
                string.Equals(Path.GetPathRoot(directory), directory, StringComparison.Ordinal) ||
                !string.Equals(Path.GetFullPath(directory), directory, StringComparison.Ordinal))
            {
                throw new AgentBackendException("codex_embedded_request_unsupported",
                    "Embedded Codex requires a fresh native session with one absolute project directory and no permission overrides.");
            }

            if (Interlocked.Exchange(ref _embeddedTurnStarted, 1) != 0)
                throw new AgentBackendException("codex_embedded_request_unsupported", "Embedded Codex requires a new backend for each turn.");
        }

        private async Task<PreparedThread> InitializeEmbeddedNativeAsync(
            CodexRpc rpc, TurnRequest request, CancellationToken token)
        {
            await InitializeConnectionAsync(rpc, null, token).ConfigureAwait(false);
            var directory = request.Session.WorkingDirectory;
            var configParameters = new JObject { ["includeLayers"] = false, ["cwd"] = directory };
            var configRequest = new RpcRequest("config/read", configParameters, "codex_embedded_config_read_failed");
            var config = await RequestAsync(rpc, configRequest, token).ConfigureAwait(false);
            var threadParameters = new JObject();
            var start = new RpcRequest("thread/start", threadParameters, "codex_thread_start_failed");
            var response = await RequestAsync(rpc, start, token).ConfigureAwait(false);
            var policy = CodexEmbeddedNativePolicy.Select(config, response, directory);
            return new PreparedThread(response, policy);
        }

        private async Task<JObject> InitializeAsync(CodexRpc rpc, (TurnRequest Request, CodexGovernance? Governance) turn, CancellationToken token)
        {
            await InitializeConnectionAsync(rpc, turn.Governance, token).ConfigureAwait(false);

            var request = turn.Request;
            var governed = turn.Governance is not null;
            var fork = request.Session.ForkBackendSessionId;
            var threadId = governed ? turn.Governance!.ThreadId : fork ?? ResumeThread(request.Session);
            var mode = request.Mode;
            var directory = governed && _process.GovernedRunner is ILeasedGovernedCodexRunner
                ? request.ToolPolicy!.Paths.CanonicalDirectory(request.Session.WorkingDirectory)
                : request.Session.WorkingDirectory;
            var parameters = new JObject
            {
                ["cwd"] = directory,
                ["approvalPolicy"] = ApprovalPolicy(mode, governed),
                ["approvalsReviewer"] = "user",
                ["sandbox"] = SandboxMode(mode, governed)
            };
            if (!string.IsNullOrWhiteSpace(_options.Model))
            {
                parameters["model"] = _options.Model;
            }

            if (!governed && (_options.ThreadDeveloperInstructions ?? _options.DeveloperInstructions) is { } instructions)
            {
                parameters["developerInstructions"] = instructions;
            }

            if (threadId is not null)
            {
                parameters["threadId"] = threadId;
                parameters["excludeTurns"] = true;
            }
            else if (turn.Governance is { } governance)
            {
                parameters["ephemeral"] = false;
                parameters["historyMode"] = "legacy";
                parameters["environments"] = new JArray();
                parameters["dynamicTools"] = governance.DynamicTools.DeepClone();
            }
            else if (_options.UseNativeToolPolicy)
            {
                var tools = request.ToolPolicy!.ThreadTools().Select(CodexGovernance.DeclareTool);
                parameters["dynamicTools"] = new JArray(tools);
            }

            var thread = (threadId, fork) switch
            {
                (null, _) => new RpcRequest("thread/start", parameters, "codex_thread_start_failed"),
                (_, null) => new RpcRequest("thread/resume", parameters, "codex_resume_failed"),
                _ => new RpcRequest("thread/fork", parameters, "codex_fork_failed")
            };
            return await RequestAsync(rpc, thread, token).ConfigureAwait(false);
        }

        private async Task InitializeConnectionAsync(CodexRpc rpc, CodexGovernance? governance, CancellationToken token)
        {
            var initialize = new JObject
            {
                ["clientInfo"] = new JObject { ["name"] = "parley", ["title"] = "Parley", ["version"] = "0.1.0" },
                ["capabilities"] = new JObject { ["experimentalApi"] = true }
            };
            var initialization = new RpcRequest("initialize", initialize, "codex_initialize_failed");
            var result = await RequestAsync(rpc, initialization, token).ConfigureAwait(false);
            governance?.VerifyInitialization(result);
            var initialized = new JObject { ["method"] = "initialized" };
            await rpc.SendAsync(initialized, token).ConfigureAwait(false);
            await CheckAccountAsync(rpc, token).ConfigureAwait(false);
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

        private JArray? WritableRoots(TurnRequest request)
        {
            var folders = _options.AdditionalWritableRoots;
            if (!_options.UseNativeToolPolicy || request.Mode != PermissionMode.AcceptEdits || folders.Count == 0)
                return null;

            var policy = request.ToolPolicy!;
            var roots = new JArray();
            var comparer = policy.Access.FileSystem.PathComparison == StringComparison.OrdinalIgnoreCase
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var seen = new HashSet<string>(comparer);
            try
            {
                var primary = policy.Paths.CanonicalDirectory(request.Session.WorkingDirectory);
                seen.Add(primary);
                for (var index = 0; index < folders.Count; index++)
                {
                    var path = policy.Paths.CanonicalDirectory(folders[index]);
                    if (path == Path.GetPathRoot(path))
                        throw new ArgumentException("A workspace folder cannot be a filesystem root.");
                    if (seen.Add(path))
                        roots.Add(path);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new AgentBackendException("codex_workspace_folder_invalid", "Select existing absolute workspace folders without links.");
            }

            return roots;
        }

        private JObject TurnParameters(TurnRequest request, (string ThreadId, string? Model, bool Governed) thread, JArray? folders)
        {
            var mode = request.Mode;
            var governed = thread.Governed;
            var input = BuildInput(request);
            var sandbox = new JObject { ["type"] = "readOnly", ["networkAccess"] = false };
            if (!governed && mode == PermissionMode.AcceptEdits)
            {
                sandbox["type"] = "workspaceWrite";
                sandbox["writableRoots"] = folders ?? new JArray();
                sandbox["excludeTmpdirEnvVar"] = true;
                sandbox["excludeSlashTmp"] = true;
            }
            else if (!governed && mode == PermissionMode.BypassPermissions)
            {
                sandbox = new JObject { ["type"] = "dangerFullAccess" };
            }

            var parameters = new JObject
            {
                ["threadId"] = thread.ThreadId,
                ["input"] = input,
                ["approvalPolicy"] = ApprovalPolicy(mode, governed),
                ["approvalsReviewer"] = "user",
                ["sandboxPolicy"] = sandbox
            };
            if (governed)
            {
                parameters["environments"] = new JArray();
            }

            if (!string.IsNullOrWhiteSpace(_options.ReasoningEffort))
            {
                parameters["effort"] = _options.ReasoningEffort;
            }

            if (mode == PermissionMode.Plan || _planSession == request.Session.Id)
            {
                if (string.IsNullOrWhiteSpace(thread.Model))
                {
                    throw new AgentBackendException("codex_plan_model_unavailable", "Codex did not resolve a model for plan mode.");
                }

                var settings = new JObject
                {
                    ["model"] = thread.Model,
                    ["reasoning_effort"] = _options.ReasoningEffort,
                    ["developer_instructions"] = governed ? null : _options.DeveloperInstructions
                };
                var collaboration = mode == PermissionMode.Plan ? "plan" : "default";
                parameters["collaborationMode"] = new JObject { ["mode"] = collaboration, ["settings"] = settings };
            }

            return parameters;
        }

        internal static JArray BuildInput(TurnRequest request)
        {
            var input = new JArray();
            if (request.Prompt.Length != 0 || request.Images.Count == 0)
            {
                var text = new JObject { ["type"] = "text", ["text"] = request.Prompt, ["text_elements"] = new JArray() };
                input.Add(text);
            }

            for (var i = 0; i < request.Images.Count; i++)
            {
                var image = new JObject { ["type"] = "image", ["url"] = request.Images[i].ToDataUrl() };
                input.Add(image);
            }

            return input;
        }

        private static string ApprovalPolicy(PermissionMode mode, bool governed)
        {
            return governed || mode is PermissionMode.Plan or PermissionMode.DontAsk or PermissionMode.BypassPermissions
                ? "never" : "on-request";
        }

        private static string SandboxMode(PermissionMode mode, bool governed) => (mode, governed) switch
        {
            (PermissionMode.AcceptEdits, false) => "workspace-write",
            (PermissionMode.BypassPermissions, false) => "danger-full-access",
            _ => "read-only"
        };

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

        private sealed record PreparedThread(JObject Response, CodexEmbeddedNativePolicy? EmbeddedPolicy);

        private sealed record RpcRequest(string Method, JObject Parameters, string FailureCode);

        private sealed record StartupScope(CancellationToken Token, CancellationToken Caller)
        {
            public bool TimedOut => Token.IsCancellationRequested && !Caller.IsCancellationRequested;
        }
    }
}
