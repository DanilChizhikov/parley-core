using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.OpenAi
{
    public sealed class OpenAiCompatibleBackend : IAgentBackend
    {
        private const int MaximumPlanResponseLength = 256_000;
        private const string CompactPrompt = "Summarize our conversation for future reference. Include the goal, decisions, files touched, current state and open tasks. Reply with the summary only.";
        private readonly OpenAiCompatibleOptions _options;
        private readonly OpenAiChatClient _client;
        private readonly ISecretStore? _secrets;
        private readonly IOpenAiToolExecutor? _executor;
        private readonly OpenAiHistory _history = new();
        private readonly object _gate = new();
        private Guid? _sessionId;
        private bool _running;
        private bool _loadedHistory;
        private bool _disposed;

        public OpenAiCompatibleBackend(
            OpenAiCompatibleOptions options,
            HttpClient client,
            ISecretStore? secrets = null,
            IOpenAiToolExecutor? tools = null)
        {
            if (options is null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            if (client is null)
            {
                throw new ArgumentNullException(nameof(client));
            }

            ValidateOptions(options);
            _options = options;
            _client = new OpenAiChatClient(client, options.Endpoint);
            _secrets = secrets;
            _executor = tools;
        }

        public async Task RunTurnAsync(TurnRequest request, IAgentSink sink, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var legacy = request.ToolPolicy?.UseLegacyPermissionModes == true &&
                request.Mode is PermissionMode.BypassPermissions or PermissionMode.DontAsk;
            if (request.Mode is not (PermissionMode.Manual or PermissionMode.AcceptEdits or PermissionMode.Plan) && !legacy)
            {
                throw new AgentBackendException("openai_permission_mode", "The requested permission mode is unavailable.");
            }

            if (request.ToolPolicy is { } policy)
            {
                await policy.ValidateTurnAsync(request, cancellationToken).ConfigureAwait(false);
            }

            BeginTurn(request.Session.Id);
            try
            {
                if (!_loadedHistory)
                {
                    var history = sink is TurnSink { IsPersistent: true } bound
                        ? bound.ReadHistoryAsync(cancellationToken)
                        : request.ToolPolicy?.Access.ReadHistoryAsync(cancellationToken: cancellationToken);
                    if (history is not null)
                    {
                        await _history.RestoreAsync(history, cancellationToken).ConfigureAwait(false);
                    }

                    _loadedHistory = true;
                }

                var secret = await ResolveSecretAsync(cancellationToken).ConfigureAwait(false);
                if (request.Images.Count == 0 && request.Prompt.Trim() == "/compact")
                {
                    await CompactAsync(sink, secret, cancellationToken).ConfigureAwait(false);
                    return;
                }

                var tools = new OpenAiTools(_executor, request.ToolPolicy, request.Mode);
                var turn = (Request: request, Sink: sink, Tools: tools, Secret: secret);
                await RunRoundsAsync(turn, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    _running = false;
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (_gate)
            {
                _disposed = true;
            }

            return default;
        }

        private static void ValidateOptions(OpenAiCompatibleOptions options)
        {
            var endpoint = options.Endpoint;
            if (endpoint is null || !endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https")
                || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
            {
                throw new ArgumentException("An absolute HTTP API endpoint without user info, query or fragment is required.", nameof(options));
            }

            if (string.IsNullOrWhiteSpace(options.Model) || options.SystemPrompt is null || options.MaxRounds < 1
                || options.MaxTokens < 1 || options.ContextWindow < 1 || double.IsNaN(options.Temperature)
                || double.IsInfinity(options.Temperature)
                || (options.SecretReference is not null && string.IsNullOrWhiteSpace(options.SecretReference)))
            {
                throw new ArgumentException("The API model or turn options are invalid.", nameof(options));
            }
        }

        private void BeginTurn(Guid sessionId)
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(OpenAiCompatibleBackend));
                }

                if (_running || (_sessionId.HasValue && _sessionId != sessionId))
                {
                    throw new InvalidOperationException("Use one OpenAI-compatible backend per session and run one turn at a time.");
                }

                _running = true;
                _sessionId = sessionId;
            }
        }

        private async ValueTask<string?> ResolveSecretAsync(CancellationToken cancellationToken)
        {
            var reference = _options.SecretReference;
            if (reference is null)
            {
                return null;
            }

            string? secret;
            try
            {
                secret = _secrets is null ? null : await _secrets.GetAsync(reference, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new AgentBackendException("openai_secret_unavailable", "The API credential could not be resolved.");
            }

            if (string.IsNullOrWhiteSpace(secret) || secret.IndexOf('\r') >= 0 || secret.IndexOf('\n') >= 0)
            {
                throw new AgentBackendException("openai_secret_unavailable", "The API credential could not be resolved.");
            }

            return secret;
        }

        private async Task RunRoundsAsync(
            (TurnRequest Request, IAgentSink Sink, OpenAiTools Tools, string? Secret) turn,
            CancellationToken cancellationToken)
        {
            var initialCount = _history.Groups.Count;
            var user = CreateUserMessage(turn.Request);
            _history.Add(user);
            try
            {
                var system = _options.TextToolCalls
                    ? turn.Tools.WithTextProtocol(_options.SystemPrompt)
                    : _options.SystemPrompt;
                if (turn.Request.Mode == PermissionMode.Plan)
                {
                    system += turn.Request.ToolPolicy is null
                        ? "\n\nPlan mode is active. Provide a plan without calling tools."
                        : "\n\nPlan mode is active. Use only read or user input tools.";
                }

                var definitions = _options.TextToolCalls ? null : turn.Tools.Definitions;
                for (var i = 0; i < _options.MaxRounds; i++)
                {
                    var request = (System: system, Tools: definitions, TextTools: _options.TextToolCalls, turn.Secret);
                    var round = await ReadRoundAsync(request, turn.Sink, cancellationToken).ConfigureAwait(false);
                    var proposedPlan = turn.Request.Mode == PermissionMode.Plan && round.Calls.Count == 0
                        ? PlanResponse(round.Text) : null;
                    await FinishRoundAsync(round, (turn.Request, turn.Sink, turn.Tools, proposedPlan), cancellationToken)
                        .ConfigureAwait(false);
                    if (round.Calls.Count == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (proposedPlan is not null)
                        {
                            await turn.Sink.PublishAsync(new PlanModeResponseReported(proposedPlan), cancellationToken).ConfigureAwait(false);
                        }

                        return;
                    }
                }

                throw new AgentBackendException("openai_round_limit", "The API tool loop reached the configured round limit.");
            }
            catch
            {
                if (_history.Groups.Count == initialCount + 1)
                {
                    _history.Groups.RemoveAt(initialCount);
                }

                throw;
            }
        }

        private static string? PlanResponse(string text) =>
            text.Length <= MaximumPlanResponseLength && !string.IsNullOrWhiteSpace(text) ? text : null;

        private JObject CreateUserMessage(TurnRequest request)
        {
            if (request.Images.Count == 0)
            {
                return OpenAiHistory.Message("user", request.Prompt);
            }

            if (!_options.Vision)
            {
                var prompt = $"{request.Prompt}\n\n[{request.Images.Count} image attachment(s) omitted: vision is off.]";
                return OpenAiHistory.Message("user", prompt);
            }

            var text = new JObject { ["type"] = "text", ["text"] = request.Prompt };
            var parts = new JArray(text);
            for (var i = 0; i < request.Images.Count; i++)
            {
                var source = new JObject { ["url"] = request.Images[i].ToDataUrl() };
                var part = new JObject { ["type"] = "image_url", ["image_url"] = source };
                parts.Add(part);
            }

            return new JObject { ["role"] = "user", ["content"] = parts };
        }

        private async Task CompactAsync(IAgentSink sink, string? secret, CancellationToken cancellationToken)
        {
            var history = _history.Groups;
            if (history.Count == 0)
            {
                var empty = new BackendNotice("openai_compact_empty", "There is no conversation to compact.");
                await sink.PublishAsync(empty, cancellationToken).ConfigureAwait(false);
                return;
            }

            var count = history.Count;
            _history.Add("user", CompactPrompt);
            OpenAiRound summary;
            try
            {
                var request = (System: _options.SystemPrompt, Tools: (JArray?)null, TextTools: false, Secret: secret);
                summary = await ReadRoundAsync(request, sink, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                history.RemoveAt(count);
            }

            if (string.IsNullOrWhiteSpace(summary.Text) || summary.Calls.Count != 0)
            {
                throw new AgentBackendException("openai_compact_failed", "The API did not return a conversation summary.");
            }

            history.Clear();
            var groups = OpenAiHistory.SummaryGroups(summary.Text);
            _history.Groups.AddRange(groups);
            var compacted = new BackendNotice("openai_compacted", "Conversation compacted.");
            await sink.PublishAsync(compacted, cancellationToken).ConfigureAwait(false);
        }

        private async Task<OpenAiRound> ReadRoundAsync(
            (string System, JArray? Tools, bool TextTools, string? Secret) request,
            IAgentSink sink,
            CancellationToken cancellationToken)
        {
            var window = Math.Max(2048, _options.ContextWindow);
            var maxTokens = Math.Clamp(_options.MaxTokens, 256, window / 2);
            var limits = (Window: window, MaxTokens: maxTokens);
            var (messages, estimatedTokens) = _history.Fit(request.System, request.Tools, limits);
            var body = new JObject
            {
                ["model"] = _options.Model,
                ["messages"] = messages,
                ["stream"] = true,
                ["stream_options"] = new JObject { ["include_usage"] = true },
                ["temperature"] = _options.Temperature,
                ["max_tokens"] = maxTokens
            };
            if (request.Tools is not null)
            {
                body["tools"] = request.Tools;
            }

            var query = (Body: body, request.TextTools, request.Secret);
            var round = await StreamRoundAsync(query, sink, cancellationToken).ConfigureAwait(false);

            if (!round.HasChoice)
            {
                throw new AgentBackendException("openai_invalid_stream", "The API returned no completion choices.");
            }

            round.Complete();
            await PublishAsync(round, sink, cancellationToken).ConfigureAwait(false);
            var estimatedContext = new ContextUsageReported(estimatedTokens, window);
            await sink.PublishAsync(estimatedContext, cancellationToken).ConfigureAwait(false);
            if (round.HasUsage)
            {
                var usage = new UsageReported(round.PromptTokens, round.CompletionTokens)
                {
                    CacheReadTokens = round.CachedTokens,
                    InputIncludesCachedTokens = round.CachedTokens > 0,
                    ReasoningTokens = round.ReasoningTokens
                };
                await sink.PublishAsync(usage, cancellationToken).ConfigureAwait(false);
                var messageChars = messages.ToString(Formatting.None).Length;
                var toolChars = request.Tools?.ToString(Formatting.None).Length ?? 0;
                _history.Calibrate(messageChars + toolChars, round.PromptTokens);
            }

            return round;
        }

        private async Task<OpenAiRound> StreamRoundAsync(
            (JObject Body, bool TextTools, string? Secret) query,
            IAgentSink sink, CancellationToken cancellationToken)
        {
            var maximumAttempts = sink is TurnSink ? TransientRetry.MaximumAttempts : 1;
            for (var attempt = 0; ; attempt++)
            {
                var round = new OpenAiRound(query.TextTools);
                var stream = _client.StreamAsync(query.Body, query.Secret, cancellationToken);
                var emitted = false;
                try
                {
                    await foreach (var chunk in stream.ConfigureAwait(false))
                    {
                        round.Feed(chunk);
                        emitted |= round.Events.Count != 0;
                        await PublishAsync(round, sink, cancellationToken).ConfigureAwait(false);
                    }

                    return round;
                }
                catch (Exception error) when (!emitted && !cancellationToken.IsCancellationRequested &&
                    attempt + 1 < maximumAttempts && IsTransient(error))
                {
                    await TransientRetry.BackoffAsync(attempt, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new AgentBackendException("openai_transport", "The API connection failed.");
                }
                catch (Exception error) when (error is JsonException or FormatException or InvalidCastException or OverflowException)
                {
                    throw new AgentBackendException("openai_invalid_stream", "The API returned an invalid completion stream.");
                }
            }
        }

        private static bool IsTransient(Exception error) =>
            error is IOException or HttpRequestException or AgentBackendException { IsTransient: true };

        private static async ValueTask PublishAsync(OpenAiRound round, IAgentSink sink, CancellationToken cancellationToken)
        {
            for (var i = 0; i < round.Events.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = round.Events[i];
                await sink.PublishAsync(item, cancellationToken).ConfigureAwait(false);
            }

            round.Events.Clear();
        }

        private async Task FinishRoundAsync(
            OpenAiRound round,
            (TurnRequest Request, IAgentSink Sink, OpenAiTools Tools, string? PlanResponse) context,
            CancellationToken cancellationToken)
        {
            var assistant = OpenAiHistory.Message("assistant", round.AssistantText);
            if (round.NativeCallCount > 0)
            {
                var native = new JArray();
                for (var i = 0; i < round.NativeCallCount; i++)
                {
                    var call = round.Calls[i];
                    var arguments = string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson;
                    var function = new JObject { ["name"] = call.Name, ["arguments"] = arguments };
                    var invocation = new JObject { ["id"] = call.Id, ["type"] = "function", ["function"] = function };
                    native.Add(invocation);
                }

                assistant["tool_calls"] = native;
            }

            var group = new List<JObject> { assistant };
            var textResponses = new StringBuilder();
            var processed = 0;
            try
            {
                for (; processed < round.Calls.Count;)
                {
                    var call = round.Calls[processed];
                    var result = await context.Tools.ExecuteAsync(call, (context.Request, context.Sink), cancellationToken)
                        .ConfigureAwait(false);
                    AddResult((group, textResponses), (call, result.Result, processed < round.NativeCallCount));
                    processed++;
                    if (context.Request.ToolPolicy is null)
                    {
                        await context.Sink.PublishAsync(result, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                if (processed > 0 || cancellationToken.IsCancellationRequested)
                {
                    for (; processed < round.Calls.Count; processed++)
                    {
                        var call = round.Calls[processed];
                        AddResult((group, textResponses), (call, "Tool execution did not complete.", processed < round.NativeCallCount));
                    }
                }

                if (processed == round.Calls.Count)
                {
                    if (textResponses.Length > 0)
                    {
                        var text = textResponses.ToString().TrimEnd();
                        var message = OpenAiHistory.Message("user", text);
                        group.Add(message);
                    }

                    _history.Groups.Add(group);
                }
            }

            if (context.Sink is TurnSink { IsPersistent: true } bound)
            {
                var messages = new JArray(group);
                var serialized = messages.ToString(Formatting.None);
                await bound.CommitOpenAiRoundAsync(serialized, context.PlanResponse, cancellationToken).ConfigureAwait(false);
            }
        }

        private static void AddResult(
            (List<JObject> Group, StringBuilder Text) history, (ToolCall Call, string Result, bool Native) tool)
        {
            if (tool.Native)
            {
                var message = OpenAiHistory.Message("tool", tool.Result);
                message["tool_call_id"] = tool.Call.Id;
                history.Group.Add(message);
                return;
            }

            var name = SecurityElement.Escape(tool.Call.Name);
            history.Text.Append("<tool_response name=\"").Append(name).AppendLine("\">").AppendLine(tool.Result)
                .AppendLine("</tool_response>");
        }
    }
}
