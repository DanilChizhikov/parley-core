using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed class ConsoleSessionTools : IToolProvider, IBoundedToolExecutor
{
    internal const string DescribeSession = "describe_session";
    internal const string AskUser = "ask_user";

    public IReadOnlyList<ToolDefinition> Tools { get; } =
    [
        new(DescribeSession, "Describe the current Parley session.",
            """{"type":"object","properties":{},"additionalProperties":false}""") { Effect = ToolEffect.Read },
        new(AskUser, "Ask the user one question.",
            """{"type":"object","properties":{"question":{"type":"string"}},"required":["question"],"additionalProperties":false}""")
            { Effect = ToolEffect.UserInput }
    ];

    public bool ValidateArguments(ToolCall call)
    {
        var arguments = JObject.Parse(call.ArgumentsJson);
        return call.Name switch
        {
            DescribeSession => arguments.Count == 0,
            AskUser => arguments.Count == 1 && arguments["question"] is JValue { Value: string { Length: > 0 and <= 4096 } },
            _ => false
        };
    }

    public ValueTask<ToolCompleted> ExecuteAsync(BoundedToolInvocation invocation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = invocation.Call.Name == AskUser
            ? invocation.ApprovalMessage ?? "No answer provided."
            : JsonConvert.SerializeObject(invocation.Session);
        var result = new ToolCompleted(invocation.Call.Id, payload);
        return ValueTask.FromResult(result);
    }
}
