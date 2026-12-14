using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    public sealed class ClaudeCodeBackend : IAgentBackend
    {
        private readonly IProcessRunner _processRunner;
        private readonly ClaudeOptions _options;
        private readonly ISecretStore? _secrets;
        private ClaudeTransport? _transport;
        private SessionContext? _context;
        private PermissionMode _mode;
        private SessionToolPolicy? _policy;
        private string? _sessionId;

        public ClaudeCodeBackend(IProcessRunner processRunner, ClaudeOptions options, ISecretStore? secrets = null)
        {
            _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _secrets = secrets;
        }

        public async Task RunTurnAsync(TurnRequest request, IAgentSink sink, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fork = request.Session.ForkBackendSessionId;
            if (fork is not null && (string.IsNullOrWhiteSpace(fork) || request.Session.BackendSessionId is not null))
            {
                throw new AgentBackendException("claude_fork_invalid", "A fork requires a source conversation and a new session.");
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

            var bridge = new SdkMcpBridge.Binding(_options.ToolBridge, policy);
            var dispatched = false;
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    ClaudeTurn? turn = null;
                    dispatched = false;
                    try
                    {
                        if (!CanReuse(request))
                        {
                            var sameSession = IsSameSession(request.Session);
                            var resume = attempt == 0 ? request.Session.BackendSessionId ?? (sameSession ? _sessionId : null) : null;
                            await StopAsync().ConfigureAwait(false);
                            _sessionId = resume;
                            var launch = (mode, _sessionId);
                            _transport = await StartAsync(request, launch, cancellationToken).ConfigureAwait(false);
                            _context = request.Session;
                            _mode = request.Mode;
                            _policy = policy;
                            await InitializeAsync(_transport, bridge, cancellationToken).ConfigureAwait(false);
                        }

                        var transport = _transport!;
                        var user = ClaudeWire.UserMessage(request, _sessionId);
                        var toolPolicy = new ClaudeTurn.ToolPolicy(request.Mode, bridge, useNative);
                        turn = new ClaudeTurn(transport, sink, toolPolicy);
                        cancellationToken.ThrowIfCancellationRequested();
                        dispatched = true;
                        await transport.WriteAsync(user, cancellationToken).ConfigureAwait(false);
                        var result = await turn.ReadAsync(cancellationToken).ConfigureAwait(false);
                        _sessionId = (string?)result["session_id"] ?? _sessionId;
                        ThrowIfFailed(result);
                        if (_options.ReportContextUsage)
                        {
                            var details = new JObject { ["subtype"] = "get_context_usage", ["detail"] = "summary" };
                            var utilization = await ReadTelemetryAsync(transport, details, cancellationToken).ConfigureAwait(false);
                            if (utilization?["totalTokens"] is JValue { Value: long used } &&
                                utilization["maxTokens"] is JValue { Value: long window } && used >= 0 && window > 0)
                            {
                                var context = new ContextUsageReported(used, window);
                                await sink.PublishAsync(context, cancellationToken).ConfigureAwait(false);
                            }
                        }

                        return;
                    }
                    catch (AgentBackendException error) when (fork is null && error.Code == ClaudeMissingSession.Code && attempt == 0 &&
                        !cancellationToken.IsCancellationRequested && (turn?.CanReplay ?? true))
                    {
                        await StopAsync().ConfigureAwait(false);
                        _sessionId = null;
                        var notice = new BackendNotice(ClaudeMissingSession.Code,
                            "Claude no longer has this conversation. Starting a new one; prior messages remain in Parley history.");
                        await sink.PublishAsync(notice, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception error) when (cancellationToken.IsCancellationRequested && error is not SessionPersistenceException)
            {
                try
                {
                    if (dispatched && _transport is { } transport)
                    {
                        var forceStop = (sink as ITurnControlSignals)?.ForceStop ?? CancellationToken.None;
                        await transport.InterruptAsync(forceStop).ConfigureAwait(false);
                    }
                }
                finally
                {
                    await StopAsync().ConfigureAwait(false);
                }

                throw new OperationCanceledException(cancellationToken);
            }
            catch
            {
                await StopAsync().ConfigureAwait(false);
                throw;
            }
        }

        public async Task<BackendModelCatalog> ReadModelsAsync(string workingDirectory, CancellationToken cancellationToken)
        {
            var session = new SessionContext(Guid.NewGuid(), workingDirectory);
            var request = new TurnRequest(string.Empty, session);
            var launch = ("default", (string?)null);
            await using var transport = await StartAsync(request, launch, cancellationToken).ConfigureAwait(false);
            var bridge = new SdkMcpBridge.Binding(_options.ToolBridge, null);
            var response = await InitializeAsync(transport, bridge, cancellationToken).ConfigureAwait(false);
            var models = (response?["models"] as JArray)?.OfType<JObject>()
                .Where(model => !string.IsNullOrWhiteSpace((string?)model["value"]))
                .Select(model =>
                {
                    var id = (string)model["value"]!;
                    return new BackendModel(id, (string?)model["displayName"] ?? id, (string?)model["description"]);
                }).ToArray() ?? Array.Empty<BackendModel>();
            var efforts = new[] { "low", "medium", "high", "xhigh", "max" };
            return new BackendModelCatalog(models, efforts);
        }

        public async Task<PlanLimitsReported?> ReadPlanLimitsAsync(string workingDirectory, CancellationToken cancellationToken)
        {
            var session = new SessionContext(Guid.NewGuid(), workingDirectory);
            var request = new TurnRequest(string.Empty, session);
            var launch = ("default", (string?)null);
            await using var transport = await StartAsync(request, launch, cancellationToken).ConfigureAwait(false);
            var bridge = new SdkMcpBridge.Binding(_options.ToolBridge, null);
            await InitializeAsync(transport, bridge, cancellationToken).ConfigureAwait(false);
            var details = new JObject { ["subtype"] = "get_usage", ["skip_behaviors"] = true };
            var response = await ReadTelemetryAsync(transport, details, cancellationToken).ConfigureAwait(false);
            return ClaudeRateLimits.ReadUsage(response);
        }

        public ValueTask DisposeAsync() => StopAsync();

        private bool IsSameSession(SessionContext session) =>
            _context is { } previous && session.Id == previous.Id && session.WorkingDirectory == previous.WorkingDirectory;

        private bool UsesNativeTools(TurnRequest request) =>
            request.ToolPolicy is null ||
            (request.ToolPolicy.UseLegacyPermissionModes && request.Mode != PermissionMode.FullAuto) ||
            (_options.UseNativeToolPolicy && request.Mode is PermissionMode.Manual or PermissionMode.AcceptEdits or PermissionMode.Plan);

        private bool CanReuse(TurnRequest request) =>
            request.Session.ForkBackendSessionId is null && _transport is not null && request.Mode == _mode &&
            ReferenceEquals(request.ToolPolicy, _policy) && IsSameSession(request.Session) &&
            (request.Session.BackendSessionId is null || request.Session.BackendSessionId == _sessionId ||
                request.Session.BackendSessionId == _context?.BackendSessionId);

        private async Task<ClaudeTransport> StartAsync(
            TurnRequest turn, (string Mode, string? SessionId) launch, CancellationToken token)
        {
            var profile = _options.Authentication ?? new ClaudeAuthProfile();
            var auth = await ClaudeAuthentication.BuildAsync(profile, _secrets, token).ConfigureAwait(false);
            var arguments = BuildArguments(launch, auth.Settings, turn);
            var request = new ProcessRequest(_options.Executable, arguments, turn.Session.WorkingDirectory);
            request = request.WithEnvironment(auth.Variables);
            var running = turn.Mode == PermissionMode.FullAuto
                ? await ((IGovernedClaudeRunner)_processRunner).StartGovernedAsync(request, token).ConfigureAwait(false)
                : await _processRunner.StartAsync(request, token).ConfigureAwait(false);
            return new ClaudeTransport(running, turn.Session.ForkBackendSessionId ?? launch.SessionId);
        }

        private List<string> BuildArguments((string Mode, string? SessionId) launch, JObject settings, TurnRequest turn)
        {
            var policy = turn.ToolPolicy;
            var bridge = new SdkMcpBridge.Binding(_options.ToolBridge, policy);
            var config = SdkMcpBridge.Configuration(bridge);
            var json = ClaudeWire.Serialize(config);
            var arguments = new List<string>
            {
                "-p", "--input-format", "stream-json", "--output-format", "stream-json",
                "--verbose", "--include-partial-messages", "--permission-prompt-tool", "stdio",
                "--permission-mode", launch.Mode, "--setting-sources", "", "--strict-mcp-config", "--mcp-config", json,
                "--disable-slash-commands"
            };

            settings["disableAllHooks"] = true;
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
            var fork = turn.Session.ForkBackendSessionId;
            AddOption(arguments, "--resume", fork ?? launch.SessionId);
            if (fork is not null)
            {
                arguments.Add("--fork-session");
                arguments.Add($"--session-id={turn.Session.Id:D}");
            }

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

        private static void AddOption(List<string> arguments, string name, string? value)
        {
            if (value is not null)
            {
                arguments.Add($"{name}={value}");
            }
        }

        private async Task<JObject?> InitializeAsync(ClaudeTransport transport, SdkMcpBridge.Binding bridge, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            var body = new JObject { ["subtype"] = "initialize", ["hooks"] = null };
            try
            {
                var command = (body, bridge);
                var reply = await ReadControlAsync(transport, command, deadline.Token).ConfigureAwait(false);
                return (string?)reply["subtype"] == "success" ? reply["response"] as JObject
                    : throw new AgentBackendException("claude_initialize_failed", "Claude rejected initialization.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new AgentBackendException("claude_initialize_timeout", "Claude did not initialize before the deadline.");
            }
        }

        private static async Task<JObject?> ReadTelemetryAsync(ClaudeTransport transport, JObject body, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var command = (body, (SdkMcpBridge.Binding?)null);
                var reply = await ReadControlAsync(transport, command, deadline.Token).ConfigureAwait(false);
                return (string?)reply["subtype"] == "success" ? reply["response"] as JObject : null;
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is AgentBackendException or IOException or OperationCanceledException)
            {
                return null;
            }
        }

        private static async Task<JObject> ReadControlAsync(
            ClaudeTransport transport, (JObject Body, SdkMcpBridge.Binding? Bridge) control, CancellationToken token)
        {
            var id = Guid.NewGuid().ToString("N");
            var request = ClaudeWire.Request(id, control.Body);
            await transport.WriteAsync(request, token).ConfigureAwait(false);
            while (true)
            {
                var message = await transport.ReadAsync(token).ConfigureAwait(false);
                switch ((string?)message["type"])
                {
                    case "control_response" when message["response"] is JObject reply && (string?)reply["request_id"] == id:
                        return reply;
                    case "control_request" when (string?)message["request_id"] is { } controlId:
                        var bridgeReply = control.Bridge is { } bridge
                            ? await SdkMcpBridge.InitializeAsync(message, bridge, token).ConfigureAwait(false)
                            : null;
                        var response = bridgeReply ?? ClaudeWire.Error(controlId);
                        await transport.WriteAsync(response, token).ConfigureAwait(false);
                        break;
                }
            }
        }

        private async ValueTask StopAsync()
        {
            var transport = _transport;
            _transport = null;
            if (transport is not null)
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }
        }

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
    }
}
