using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.OpenAi
{
    internal sealed class OpenAiTools
    {
        private readonly IOpenAiToolExecutor? _executor;
        private readonly Dictionary<string, OpenAiToolDescriptor> _byName = new(StringComparer.Ordinal);
        private readonly JArray _definitions = new();

        public OpenAiTools(IOpenAiToolExecutor? executor, SessionToolPolicy? policy, PermissionMode mode)
        {
            _executor = executor;
            var tools = policy is null
                ? mode == PermissionMode.Plan ? null : executor?.Tools
                : Describe(policy.AdvertisedTools(mode));
            if (tools is null)
            {
                return;
            }

            for (var i = 0; i < tools.Count; i++)
            {
                var descriptor = tools[i];
                var name = descriptor.Name;
                var parameters = ParseObject(descriptor.ParametersJson);
                if (!ToolRegistry.IsToolName(name) || parameters is null || !_byName.TryAdd(name, descriptor))
                {
                    throw new AgentBackendException("openai_tool_config", "The API tool definitions are invalid.");
                }

                var function = new JObject
                {
                    ["name"] = name,
                    ["description"] = descriptor.Description,
                    ["parameters"] = parameters
                };
                var definition = new JObject { ["type"] = "function", ["function"] = function };
                _definitions.Add(definition);
            }
        }

        public JArray? Definitions => _definitions.Count == 0 ? null : _definitions;

        public string WithTextProtocol(string systemPrompt)
        {
            if (_byName.Count == 0)
            {
                return systemPrompt;
            }

            var prompt = new StringBuilder(systemPrompt);
            prompt.AppendLine().AppendLine();
            prompt.AppendLine("Call tools with one <tool_call> block per call, as in this example:");
            prompt.AppendLine("<tool_call>{\"name\":\"ToolName\",\"arguments\":{\"param\":\"value\"}}</tool_call>");
            prompt.AppendLine("Results arrive in <tool_response name=\"ToolName\">...</tool_response> blocks.");
            foreach (var tool in _byName.Values)
            {
                prompt.Append("- ").Append(tool.Name).Append(": ").Append(tool.Description)
                    .Append(" Parameters: ").AppendLine(tool.ParametersJson);
            }

            return prompt.ToString();
        }

        public async ValueTask<ToolCompleted> ExecuteAsync(
            ToolCall call, (TurnRequest Request, IAgentSink Sink) context, CancellationToken cancellationToken)
        {
            if (context.Request.ToolPolicy is { } policy)
            {
                return await policy.DispatchAsync(call, (context.Request.Mode, context.Sink), cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var started = new ToolStarted(call);
            await context.Sink.PublishAsync(started, cancellationToken).ConfigureAwait(false);
            if (context.Request.Mode == PermissionMode.Plan)
            {
                return new ToolCompleted(call.Id, "Tool execution is disabled in Plan mode.", true);
            }

            if (_executor is null || !_byName.ContainsKey(call.Name))
            {
                return new ToolCompleted(call.Id, "Unknown tool.", true);
            }

            var original = string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson;
            if (ParseObject(original) is null)
            {
                return new ToolCompleted(call.Id, "Tool arguments must be a JSON object.", true);
            }

            var normalizedCall = call with { ArgumentsJson = original };
            var decision = await context.Sink.RequestApprovalAsync(normalizedCall, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!decision.Allowed)
            {
                return new ToolCompleted(call.Id, "The user denied this tool call.", true);
            }

            var arguments = decision.UpdatedArgumentsJson ?? original;
            if (ParseObject(arguments) is null)
            {
                return new ToolCompleted(call.Id, "Approved tool arguments must be a JSON object.", true);
            }

            var approvedCall = call with { ArgumentsJson = arguments };
            try
            {
                var completed = await _executor.ExecuteAsync(approvedCall, context.Request.Session, cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return completed with { CallId = call.Id };
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return new ToolCompleted(call.Id, "Tool execution failed.", true);
            }
        }

        private static JObject? ParseObject(string json)
        {
            try
            {
                return OpenAiJson.ParseObject(json);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static IReadOnlyList<OpenAiToolDescriptor> Describe(IReadOnlyList<ToolDefinition> tools)
        {
            var descriptors = new OpenAiToolDescriptor[tools.Count];
            for (var i = 0; i < tools.Count; i++)
            {
                var tool = tools[i];
                descriptors[i] = new OpenAiToolDescriptor(tool.Name, tool.Description, tool.ParametersJson);
            }

            return descriptors;
        }
    }
}
