using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    public sealed class ClaudeCodeBackend : IAgentBackend, IBackgroundActivitySource
    {
        public const string PlanRestartNotice = "claude_plan_restart";

        private const int MaxSessionNameLength = 512;
        private const int MaxSystemPromptLength = 32_768;

        private static readonly Version UltracodeToggleVersion = new Version(2, 1, 284);
        private readonly IProcessRunner _processRunner;
        private readonly ClaudeOptions _options;
        private readonly ISecretStore? _secrets;
        private readonly object _hostGate = new object();
        private ClaudeConversation? _conversation;
        private IBackgroundActivityHost? _activityHost;
        private SessionContext? _context;
        private PermissionMode _mode;
        private Launch _launch;
        private string? _sessionId;
        private volatile bool _attachmentDrainUncertain;

        public ClaudeCodeBackend(IProcessRunner processRunner, ClaudeOptions options, ISecretStore? secrets = null)
        {
            _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            if (IsInvalidHostText(_options.SessionName, MaxSessionNameLength) ||
                _options.SessionName?.Any(char.IsControl) == true ||
                IsInvalidHostText(_options.AppendSystemPrompt, MaxSystemPromptLength))
            {
                throw new ArgumentException("Invalid Claude host session name or system prompt.", nameof(options));
            }
            _secrets = secrets;
        }

        public bool HasPendingTurn => _conversation?.HasPendingTurn == true;

        public IReadOnlyList<BackgroundTask> BackgroundTasks => _conversation?.BackgroundTasks ?? Array.Empty<BackgroundTask>();

        public bool IsRunning => _conversation?.IsAlive == true;

        public void AttachActivityHost(IBackgroundActivityHost? host)
        {
            lock (_hostGate)
            {
                _activityHost = host;
                if (_conversation is { } conversation)
                {
                    conversation.Host = host;
                }
            }
        }

        public async Task RunTurnAsync(TurnRequest request, IAgentSink sink, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureAttachmentDrainKnown();
            var fork = request.Session.ForkBackendSessionId;
            if (fork is not null && (string.IsNullOrWhiteSpace(fork) || request.Session.BackendSessionId is not null))
            {
                throw new AgentBackendException("claude_fork_invalid", "A fork requires a source conversation and a new session.");
            }

            if (_options.AttachmentDirectory is not null &&
                (_processRunner is not IClaudeAttachmentDirectoryRunner || request.Mode != PermissionMode.Manual ||
                    _options.UseNativeToolPolicy || request.ToolPolicy is not null || request.Continuation))
            {
                throw new AgentBackendException("claude_attachment_scope_unavailable",
                    "An attachment directory requires an owner-bound runner and a new Manual legacy turn.");
            }

            var policy = request.ToolPolicy;
            var useNative = UsesNativeTools(request);
            var mode = useNative ? ToNativeMode(request.Mode) : "default";
            if (request.Mode == PermissionMode.FullAuto && _processRunner is not IGovernedClaudeRunner)
            {
                throw new AgentBackendException("claude_governed_runtime_unavailable", "Claude requires a governed process runner.");
            }

            if (policy is not null)
            {
                await policy.ValidateTurnAsync(request, cancellationToken).ConfigureAwait(false);
            }

            var bridge = new SdkMcpBridge.Binding(_options.ToolBridge, policy, request.Mode) { StableCatalog = useNative };
            var toolPolicy = new ClaudeTurn.ToolPolicy(request.Mode, bridge, useNative);
            if (request.Continuation)
            {
                await ContinueAsync(request, sink, toolPolicy, cancellationToken).ConfigureAwait(false);
                return;
            }

            var launch = new Launch(useNative, SdkMcpBridge.Fingerprint(bridge), request.Mode == PermissionMode.BypassPermissions,
                request.Mode == PermissionMode.FullAuto);
            for (var attempt = 0; ; attempt++)
            {
                ClaudeTurn? turn = null;
                ClaudeRoute? route = null;
                var dispatched = false;
                var ready = false;
                try
                {
                    if (!await PrepareAsync(request, (launch, mode, attempt), bridge, cancellationToken).ConfigureAwait(false))
                    {
                        var sameSession = IsSameSession(request.Session);
                        var resume = attempt == 0 ? request.Session.BackendSessionId ?? (sameSession ? _sessionId : null) : null;
                        await StopAsync().ConfigureAwait(false);
                        _sessionId = resume;
                        var conversation = await StartAsync(request, (mode, _sessionId), launch, cancellationToken).ConfigureAwait(false);
                        _context = request.Session;
                        _mode = request.Mode;
                        _launch = launch;
                        conversation.IdleBinding = bridge;
                        await InitializeAsync(conversation, cancellationToken).ConfigureAwait(false);
                    }

                    ready = true;
                    var current = _conversation!;
                    current.IdleBinding = bridge;
                    var promptId = Guid.NewGuid().ToString("D");
                    var user = ClaudeWire.UserMessage(request, _sessionId, promptId);
                    route = current.OpenRoute(false);
                    turn = new ClaudeTurn((current.Transport, route), sink, toolPolicy, promptId)
                    {
                        Input = request.Input,
                        ReportFinalAnswer = request.ReportFinalAnswer,
                        ExpectedSessionId = fork is null ? _sessionId : request.Session.Id.ToString("D")
                    };
                    cancellationToken.ThrowIfCancellationRequested();
                    dispatched = true;
                    await current.Transport.WriteAsync(user, cancellationToken).ConfigureAwait(false);
                    if (useNative && request.Input is { } input)
                    {
                        input.Open(request, (id, followUp) =>
                        {
                            var message = ClaudeWire.UserMessage(followUp, _sessionId, id);
                            message["priority"] = "next";
                            return current.Transport.WriteAsync(message, cancellationToken);
                        });
                    }

                    var result = await turn.ReadAsync(cancellationToken).ConfigureAwait(false);
                    _mode = turn.Mode;
                    current.CloseRoute(route);
                    if (request.ReportFinalAnswer)
                    {
                        _sessionId = turn.ExpectedSessionId;
                    }
                    var reportFinal = request.ReportFinalAnswer && turn.HasMatchedResult;
                    var completion = (current, result, turn.RestartForBypass, reportFinal);
                    await CompleteAsync(completion, sink, cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (AgentBackendException error) when (_options.AllowMissingSessionFallback && fork is null &&
                    error.Code == ClaudeMissingSession.Code && attempt == 0 &&
                    !cancellationToken.IsCancellationRequested && (turn?.CanReplay ?? true))
                {
                    await StopAsync().ConfigureAwait(false);
                    _sessionId = null;
                    var notice = new BackendNotice(ClaudeMissingSession.Code,
                        "Claude no longer has this conversation. Starting a new one; prior messages remain in Parley history.");
                    await sink.PublishAsync(notice, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (cancellationToken.IsCancellationRequested && error is not SessionPersistenceException)
                {
                    if (!ready)
                    {
                        await StopAsync().ConfigureAwait(false);
                    }
                    else if (!dispatched)
                    {
                        if (route is not null)
                        {
                            _conversation?.CloseRoute(route);
                        }
                    }
                    else
                    {
                        await StopTurnAsync((turn, route), sink).ConfigureAwait(false);
                    }

                    throw new OperationCanceledException(cancellationToken);
                }
                catch (AgentBackendException error) when (route is not null && turn?.RestartForBypass != true && KeepsProcess(error))
                {
                    _conversation?.CloseRoute(route);
                    throw;
                }
                catch
                {
                    await StopAsync().ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    if (_options.AttachmentDirectory is not null)
                    {
                        await StopAsync().ConfigureAwait(false);
                    }
                }
            }
        }

        private async Task ContinueAsync(TurnRequest request, IAgentSink sink, ClaudeTurn.ToolPolicy toolPolicy, CancellationToken token)
        {
            if (_conversation is not { IsAlive: true } conversation || !conversation.HasPendingTurn || !IsSameSession(request.Session))
            {
                return;
            }

            conversation.IdleBinding = toolPolicy.Bridge;
            var route = conversation.OpenRoute(true);
            var turn = new ClaudeTurn((conversation.Transport, route), sink, toolPolicy, null)
            {
                ReportFinalAnswer = request.ReportFinalAnswer,
                ExpectedSessionId = _sessionId
            };
            try
            {
                var result = await turn.ReadAsync(token).ConfigureAwait(false);
                _mode = turn.Mode;
                conversation.CloseRoute(route);
                if (request.ReportFinalAnswer)
                {
                    _sessionId = turn.ExpectedSessionId;
                }
                var reportFinal = request.ReportFinalAnswer && turn.HasMatchedResult;
                var completion = (conversation, result, turn.RestartForBypass, reportFinal);
                await CompleteAsync(completion, sink, token).ConfigureAwait(false);
            }
            catch (Exception error) when (token.IsCancellationRequested && error is not SessionPersistenceException)
            {
                await StopTurnAsync((turn, route), sink).ConfigureAwait(false);
                throw new OperationCanceledException(token);
            }
            catch (AgentBackendException error) when (!turn.RestartForBypass && KeepsProcess(error))
            {
                conversation.CloseRoute(route);
                throw;
            }
            catch
            {
                await StopAsync().ConfigureAwait(false);
                throw;
            }
        }

        private async Task CompleteAsync((ClaudeConversation Conversation, JObject Result, bool Restart, bool ReportFinal) completion,
            IAgentSink sink, CancellationToken token)
        {
            var result = completion.Result;
            _sessionId = (string?)result["session_id"] ?? _sessionId;
            if (completion.Restart)
            {
                await StopAsync().ConfigureAwait(false);
                if (ReferenceEquals(result, ClaudeTurnBoundary.Synthetic))
                {
                    throw new AgentBackendException("claude_turn_failed", "Claude did not confirm the end of the planning turn.");
                }
            }

            ThrowIfFailed(result);
            if (completion.Restart)
            {
                var notice = new BackendNotice(PlanRestartNotice, string.Empty);
                await sink.PublishAsync(notice, token).ConfigureAwait(false);
                return;
            }

            if (_options.ReportContextUsage)
            {
                var details = new JObject { ["subtype"] = "get_context_usage", ["detail"] = "summary" };
                var utilization = await ReadTelemetryAsync(completion.Conversation, details, token).ConfigureAwait(false);
                if (utilization?["totalTokens"] is JValue { Value: long used } &&
                    utilization["maxTokens"] is JValue { Value: long window } && used >= 0 && window > 0)
                {
                    var context = new ContextUsageReported(used, window);
                    await sink.PublishAsync(context, token).ConfigureAwait(false);
                }
            }

            if (completion.ReportFinal && (string?)result["subtype"] == "success" &&
                result["is_error"]?.Type == JTokenType.Boolean && (bool?)result["is_error"] == false &&
                result["result"]?.Type == JTokenType.String && (string?)result["result"] is string text)
            {
                token.ThrowIfCancellationRequested();
                var final = new FinalAnswerCompleted(text);
                await sink.PublishAsync(final, token).ConfigureAwait(false);
            }
        }

        private async Task StopTurnAsync((ClaudeTurn? Turn, ClaudeRoute? Route) stop, IAgentSink sink)
        {
            var conversation = _conversation;
            var forceStop = (sink as ITurnControlSignals)?.ForceStop ?? CancellationToken.None;
            try
            {
                if (conversation is { IsAlive: true } && stop.Turn is { } turn && stop.Route is { } route &&
                    !forceStop.IsCancellationRequested)
                {
                    await conversation.Transport.InterruptAsync(forceStop).ConfigureAwait(false);
                    if (await turn.DrainAsync(_options.InterruptGrace, forceStop).ConfigureAwait(false))
                    {
                        conversation.CloseRoute(route);
                        return;
                    }
                }
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException)
            {
            }

            await StopAsync().ConfigureAwait(false);
        }

        private async Task<bool> PrepareAsync(
            TurnRequest request, (Launch Launch, string Mode, int Attempt) plan, SdkMcpBridge.Binding bridge, CancellationToken token)
        {
            if (!CanReuse(request, plan.Launch))
            {
                return false;
            }

            if (request.Mode == _mode || !plan.Launch.NativeTools)
            {
                _mode = request.Mode;
                return true;
            }

            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                var body = new JObject { ["subtype"] = "set_permission_mode", ["mode"] = plan.Mode };
                var reply = await _conversation!.RequestAsync(body, deadline.Token).ConfigureAwait(false);
                if ((string?)reply["subtype"] == "success")
                {
                    _mode = request.Mode;
                    return true;
                }
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is not SessionPersistenceException)
            {
            }

            return false;
        }

        private static bool KeepsProcess(AgentBackendException error) =>
            error.Code is "claude_rate_limited" or "claude_turn_failed";

        public async Task<BackendModelCatalog> ReadModelsAsync(string workingDirectory, CancellationToken cancellationToken)
        {
            var session = new SessionContext(Guid.NewGuid(), workingDirectory);
            var request = new TurnRequest(string.Empty, session);
            var bridge = new SdkMcpBridge.Binding(_options.ToolBridge, null);
            await using var conversation = await StartDetachedAsync(request, bridge, cancellationToken).ConfigureAwait(false);
            var response = await InitializeAsync(conversation, cancellationToken).ConfigureAwait(false);
            var version = (string?)response?["claude_code_version"];
            var workflowsDisabled = Environment.GetEnvironmentVariable("CLAUDE_CODE_DISABLE_WORKFLOWS");
            var hasToggle = Version.TryParse(version, out var cli) && cli >= UltracodeToggleVersion &&
                workflowsDisabled != "1" && !string.Equals(workflowsDisabled, "true", StringComparison.OrdinalIgnoreCase);
            var models = (response?["models"] as JArray)?.OfType<JObject>()
                .Where(model => !string.IsNullOrWhiteSpace((string?)model["value"]))
                .Select(model =>
                {
                    var id = (string)model["value"]!;
                    var entry = new BackendModel(id, (string?)model["displayName"] ?? id, (string?)model["description"]);
                    if ((bool?)model["supportsEffort"] == false)
                    {
                        return entry with { ReasoningEfforts = Array.Empty<string>() };
                    }

                    if (model["supportedEffortLevels"] is not JArray levels)
                    {
                        return entry;
                    }

                    var supported = levels.Values<string>().OfType<string>().Where(level => level != "ultracode").Distinct().ToArray();
                    return entry with
                    {
                        ReasoningEfforts = supported,
                        SupportsUltracode = hasToggle && supported.Contains("xhigh")
                    };
                }).ToArray() ?? Array.Empty<BackendModel>();
            var efforts = new[] { "low", "medium", "high", "xhigh", "max" };
            return new BackendModelCatalog(models, efforts);
        }

        public async Task<PlanLimitsReported?> ReadPlanLimitsAsync(string workingDirectory, CancellationToken cancellationToken)
        {
            var session = new SessionContext(Guid.NewGuid(), workingDirectory);
            var request = new TurnRequest(string.Empty, session);
            var bridge = new SdkMcpBridge.Binding(_options.ToolBridge, null);
            await using var conversation = await StartDetachedAsync(request, bridge, cancellationToken).ConfigureAwait(false);
            await InitializeAsync(conversation, cancellationToken).ConfigureAwait(false);
            var details = new JObject { ["subtype"] = "get_usage", ["skip_behaviors"] = true };
            var response = await ReadTelemetryAsync(conversation, details, cancellationToken).ConfigureAwait(false);
            return ClaudeRateLimits.ReadUsage(response);
        }

        public ValueTask DisposeAsync() => StopAsync();

        private bool IsSameSession(SessionContext session) =>
            _context is { } previous && session.Id == previous.Id && session.WorkingDirectory == previous.WorkingDirectory;

        private bool UsesNativeTools(TurnRequest request) =>
            request.ToolPolicy is null ||
            (request.ToolPolicy.UseLegacyPermissionModes && request.Mode != PermissionMode.FullAuto) ||
            (_options.UseNativeToolPolicy && request.Mode is PermissionMode.Manual or PermissionMode.AcceptEdits or PermissionMode.Plan);

        private bool CanReuse(TurnRequest request, Launch launch) =>
            _options.AttachmentDirectory is null && request.Session.ForkBackendSessionId is null && _conversation is { IsAlive: true } && IsSameSession(request.Session) &&
            (request.Session.BackendSessionId is null || request.Session.BackendSessionId == _sessionId ||
                request.Session.BackendSessionId == _context?.BackendSessionId) &&
            launch.NativeTools == _launch.NativeTools && launch.Tools == _launch.Tools && launch.Governed == _launch.Governed &&
            (!launch.AllowsBypass || _launch.AllowsBypass);

        private async Task<ClaudeConversation> StartAsync(
            TurnRequest turn, (string Mode, string? SessionId) launch, Launch flags, CancellationToken token)
        {
            var transport = await StartTransportAsync(turn, (launch.Mode, launch.SessionId, _options.AttachmentDirectory), token)
                .ConfigureAwait(false);
            var conversation = new ClaudeConversation(transport);
            lock (_hostGate)
            {
                _conversation = conversation;
                conversation.Host = _activityHost;
            }

            conversation.Start();
            return conversation;
        }

        private async Task<ClaudeConversation> StartDetachedAsync(TurnRequest turn, SdkMcpBridge.Binding bridge, CancellationToken token)
        {
            var transport = await StartTransportAsync(turn, ("default", null, null), token).ConfigureAwait(false);
            var conversation = new ClaudeConversation(transport) { IdleBinding = bridge };
            conversation.Start();
            return conversation;
        }

        private async Task<ClaudeTransport> StartTransportAsync(
            TurnRequest turn, (string Mode, string? SessionId, ClaudeAttachmentDirectory? Attachment) launch, CancellationToken token)
        {
            EnsureAttachmentDrainKnown();
            var profile = _options.Authentication ?? new ClaudeAuthProfile();
            var auth = await ClaudeAuthentication.BuildAsync(profile, _secrets, token).ConfigureAwait(false);
            var arguments = BuildArguments(launch, auth.Settings, turn);
            var request = new ProcessRequest(_options.Executable, arguments, turn.Session.WorkingDirectory);
            var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var pair in auth.Variables)
            {
                environment[pair.Key] = pair.Value;
            }

            environment["CLAUDE_CODE_EMIT_SESSION_STATE_EVENTS"] = "1";
            if (_options.DisableBackgroundTasks)
            {
                environment["CLAUDE_CODE_DISABLE_BACKGROUND_TASKS"] = "1";
            }
            if (_options.DisableCron)
            {
                environment["CLAUDE_CODE_DISABLE_CRON"] = "1";
            }
            request = request.WithEnvironment(environment);
            IRunningProcess running;
            if (launch.Attachment is { } attachment)
            {
                var admission = new ClaudeAttachmentProcessRequest(request, turn.Session, attachment);
                running = await ((IClaudeAttachmentDirectoryRunner)_processRunner)
                    .StartWithAttachmentDirectoryAsync(admission, token).ConfigureAwait(false);
            }
            else
            {
                running = turn.Mode == PermissionMode.FullAuto
                    ? await ((IGovernedClaudeRunner)_processRunner).StartGovernedAsync(request, token).ConfigureAwait(false)
                    : await _processRunner.StartAsync(request, token).ConfigureAwait(false);
            }
            return new ClaudeTransport(running, turn.Session.ForkBackendSessionId ?? launch.SessionId);
        }

        private List<string> BuildArguments((string Mode, string? SessionId, ClaudeAttachmentDirectory? Attachment) launch,
            JObject settings, TurnRequest turn)
        {
            var policy = turn.ToolPolicy;
            var native = UsesNativeTools(turn);
            var bridge = new SdkMcpBridge.Binding(_options.ToolBridge, policy, turn.Mode) { StableCatalog = native };
            var config = SdkMcpBridge.Configuration(bridge);
            var json = ClaudeWire.Serialize(config);
            var arguments = new List<string>
            {
                "-p", "--input-format", "stream-json", "--output-format", "stream-json",
                "--verbose", "--include-partial-messages", "--replay-user-messages", "--permission-prompt-tool", "stdio",
                "--permission-mode", launch.Mode, "--setting-sources", "", "--strict-mcp-config", "--mcp-config", json
            };
            if (_options.DisableSlashCommands)
            {
                arguments.Add("--disable-slash-commands");
            }


            settings["disableAllHooks"] = true;
            if (_options.Ultracode is { } ultracode)
            {
                settings["ultracode"] = ultracode;
            }
            if (policy is null && _options.RequestApprovalForTools is { Count: > 0 } tools)
            {
                var ask = new JArray();
                for (var i = 0; i < tools.Count; i++)
                {
                    ask.Add(tools[i]);
                }

                settings["permissions"] = new JObject { ["ask"] = ask };
            }

            var settingsJson = ClaudeWire.Serialize(settings);
            AddOption(arguments, "--settings", settingsJson);
            AddOption(arguments, "--add-dir", launch.Attachment?.Path);
            var fork = turn.Session.ForkBackendSessionId;
            AddOption(arguments, "--resume", fork ?? launch.SessionId);
            if (fork is not null)
            {
                arguments.Add("--fork-session");
                arguments.Add($"--session-id={turn.Session.Id:D}");
            }

            AddOption(arguments, "--name", _options.SessionName);
            AddOption(arguments, "--append-system-prompt", _options.AppendSystemPrompt);
            AddOption(arguments, "--model", _options.Model);
            AddOption(arguments, "--effort", _options.Effort);
            var toolNames = UsesNativeTools(turn) ? _options.ToolNames : string.Empty;
            AddOption(arguments, "--tools", toolNames);
            if (turn.Mode == PermissionMode.BypassPermissions)
            {
                arguments.Add("--allow-dangerously-skip-permissions");
            }

            return arguments;
        }

        private static bool IsInvalidHostText(string? value, int maxLength) =>
            value is not null && (string.IsNullOrWhiteSpace(value) || value.Length > maxLength || value.IndexOf('\0') >= 0);

        private static void AddOption(List<string> arguments, string name, string? value)
        {
            if (value is not null)
            {
                arguments.Add($"{name}={value}");
            }
        }

        private static async Task<JObject?> InitializeAsync(ClaudeConversation conversation, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            var body = new JObject { ["subtype"] = "initialize", ["hooks"] = null };
            try
            {
                var reply = await conversation.RequestAsync(body, deadline.Token).ConfigureAwait(false);
                return (string?)reply["subtype"] == "success" ? reply["response"] as JObject
                    : throw new AgentBackendException("claude_initialize_failed", "Claude rejected initialization.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new AgentBackendException("claude_initialize_timeout", "Claude did not initialize before the deadline.");
            }
        }

        private static async Task<JObject?> ReadTelemetryAsync(ClaudeConversation conversation, JObject body, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var reply = await conversation.RequestAsync(body, deadline.Token).ConfigureAwait(false);
                return (string?)reply["subtype"] == "success" ? reply["response"] as JObject : null;
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is AgentBackendException or IOException or OperationCanceledException or ObjectDisposedException)
            {
                return null;
            }
        }

        private async ValueTask StopAsync()
        {
            ClaudeConversation? conversation;
            var attachment = _options.AttachmentDirectory is not null;
            lock (_hostGate)
            {
                conversation = _conversation;
                if (conversation is null)
                {
                    EnsureAttachmentDrainKnown();
                    return;
                }

                if (attachment)
                {
                    _attachmentDrainUncertain = true;
                }
                _conversation = null;
            }

            try
            {
                await conversation.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception) when (attachment)
            {
                throw AttachmentDrainUnconfirmed();
            }

            if (attachment)
            {
                _attachmentDrainUncertain = false;
            }
        }

        private void EnsureAttachmentDrainKnown()
        {
            if (_attachmentDrainUncertain)
            {
                throw AttachmentDrainUnconfirmed();
            }
        }

        private static AgentBackendException AttachmentDrainUnconfirmed() =>
            new AgentBackendException("claude_attachment_drain_unconfirmed",
                "The owner-bound attachment process did not confirm its drain. Further launches are refused.");

        private static string ToNativeMode(PermissionMode mode) => mode switch
        {
            PermissionMode.Manual => "default",
            PermissionMode.AcceptEdits => "acceptEdits",
            PermissionMode.Plan => "plan",
            PermissionMode.Auto => "auto",
            PermissionMode.DontAsk => "dontAsk",
            PermissionMode.BypassPermissions => "bypassPermissions",
            _ => throw new AgentBackendException("unsupported_permission_mode", "This Claude permission mode is unavailable.")
        };

        private static void ThrowIfFailed(JObject result)
        {
            if (result["error"] is JValue { Value: "rate_limit" } || (string?)result["subtype"] == "error_rate_limit")
            {
                throw new AgentBackendException("claude_rate_limited", "Claude reached its rate limit.");
            }

            if ((bool?)result["is_error"] == true || ((string?)result["subtype"])?.StartsWith("error", StringComparison.Ordinal) == true)
            {
                throw new AgentBackendException("claude_turn_failed", "Claude reported an unsuccessful result.");
            }
        }

        private readonly struct Launch
        {
            internal Launch(bool nativeTools, string tools, bool allowsBypass, bool governed)
            {
                NativeTools = nativeTools;
                Tools = tools;
                AllowsBypass = allowsBypass;
                Governed = governed;
            }

            internal bool NativeTools { get; }

            internal string Tools { get; }

            internal bool AllowsBypass { get; }

            internal bool Governed { get; }
        }
    }
}
