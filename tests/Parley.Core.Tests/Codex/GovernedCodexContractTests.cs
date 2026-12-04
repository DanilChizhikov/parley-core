using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.ConsoleHost;
using Parley.Core.Codex;

namespace Parley.Core.Tests;

[TestClass]
public sealed class GovernedCodexContractTests
{
    [TestMethod]
    [TestCategory("CodexGovernedContract")]
    public async Task PinnedAppServerRetainsAndDispatchesDynamicToolsAcrossColdResume()
    {
        var executable = Environment.GetEnvironmentVariable("PARLEY_CODEX_CONTRACT_EXECUTABLE");
        if (string.IsNullOrWhiteSpace(executable))
        {
            Assert.Inconclusive("Set PARLEY_CODEX_CONTRACT_EXECUTABLE to the Codex CLI 0.169.1 binary.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = timeout.Token;
        await using var stored = await ToolPolicyReplaySession.CreateAsync("codex");
        using var server = StartEndpoint();
        var prefix = server.Prefixes.Single();
        var config = $"""
            model_provider = "contract"
            model = "contract-model"
            web_search = "disabled"

            [model_providers.contract]
            name = "contract"
            base_url = "{prefix}v1"
            wire_api = "responses"
            requires_openai_auth = false
            request_max_retries = 0
            stream_max_retries = 0
            """;
        var configPath = Path.Combine(stored.CodexHome, "config.toml");
        await File.WriteAllTextAsync(configPath, config, token);

        var options = new CodexOptions(executable!);
        var host = new Host();
        var runner = new ContractRunner(stored.CodexHome);
        var firstCatalog = await ExecuteTurnAsync((stored, options, runner, host), server, token);
        Assert.IsFalse(string.IsNullOrWhiteSpace(host.ThreadId));
        var firstThread = host.ThreadId;

        await stored.ReopenAsync();
        var secondCatalog = await ExecuteTurnAsync((stored, options, runner, host), server, token);
        Assert.IsTrue(JsonNode.DeepEquals(firstCatalog, secondCatalog));
        Assert.AreEqual(firstThread, host.ThreadId);
        Assert.AreEqual(2, runner.Processes);
        Assert.AreEqual(2, host.Executions);
    }

    private static HttpListener StartEndpoint()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var server = new HttpListener();
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        return server;
    }

    private static async Task<JsonArray> ExecuteTurnAsync(
        (ToolPolicyReplaySession Stored, CodexOptions Options, ContractRunner Runner, Host Host) scope,
        HttpListener endpoint, CancellationToken token)
    {
        var backend = new CodexBackend(scope.Runner, scope.Options);
        await using var session = new AgentSession(backend, scope.Host, scope.Stored.Owner.CreateBinding());
        var turn = scope.Stored.Turn("test", ToolEffect.Read, PermissionMode.AcceptEdits);
        var run = session.RunTurnAsync(turn, token);
        var first = await ReadRequestAsync(endpoint, run, token);
        var catalog = first.Body["tools"]!.AsArray();
        var declared = catalog.Single(tool => (string?)tool?["name"] == "test")!;
        Assert.AreEqual("function", (string?)declared["type"]);
        var callId = $"call_{scope.Runner.Processes}";
        var call = new JsonObject
        {
            ["id"] = "fc_contract",
            ["type"] = "function_call",
            ["call_id"] = callId,
            ["name"] = "test",
            ["arguments"] = "{}",
            ["status"] = "completed"
        };
        await RespondAsync(first.Context, call, token);
        var followup = await ReadRequestAsync(endpoint, run, token);
        var output = followup.Body["input"]!.AsArray()
            .Single(item => (string?)item?["type"] == "function_call_output" && (string?)item?["call_id"] == callId);
        StringAssert.Contains(output!["output"]!.ToJsonString(), "governed-result");
        var message = JsonNode.Parse("""
            {"id":"msg_contract","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"done","annotations":[]}]}
            """)!;
        await RespondAsync(followup.Context, message, token);
        var result = await run;
        Assert.AreEqual(TurnStatus.Completed, result.Status, result.ErrorCode);
        return catalog;
    }

    private static async Task<(HttpListenerContext Context, JsonObject Body)> ReadRequestAsync(
        HttpListener endpoint, Task<TurnFinished> turn, CancellationToken token)
    {
        var request = endpoint.GetContextAsync().WaitAsync(token);
        if (await Task.WhenAny(request, turn) == turn)
        {
            var ended = await turn;
            Assert.Fail($"Codex finished before the expected Responses request: {ended.Status} {ended.ErrorCode}");
        }

        var context = await request;
        Assert.AreEqual("POST", context.Request.HttpMethod);
        Assert.AreEqual("/v1/responses", context.Request.Url?.AbsolutePath);
        var body = await JsonNode.ParseAsync(context.Request.InputStream, cancellationToken: token);
        return (context, body!.AsObject());
    }

    private static async Task RespondAsync(HttpListenerContext context, JsonNode item, CancellationToken token)
    {
        using var response = context.Response;
        response.ContentType = "text/event-stream";
        var body = new JsonObject { ["id"] = "resp_contract" };
        var created = new JsonObject { ["type"] = "response.created", ["response"] = body };
        var completedItem = new JsonObject { ["type"] = "response.output_item.done", ["output_index"] = 0, ["item"] = item };
        var completed = new JsonObject { ["type"] = "response.completed", ["response"] = body.DeepClone() };
        var events = $"data: {created.ToJsonString()}\n\ndata: {completedItem.ToJsonString()}\n\ndata: {completed.ToJsonString()}\n\n";
        var payload = Encoding.UTF8.GetBytes(events);
        await response.OutputStream.WriteAsync(payload, token);
    }

    private sealed class ContractRunner(string home) : IGovernedCodexRunner
    {
        private readonly ConsoleProcessRunner _process = new();

        public int Processes { get; private set; }

        public ValueTask<string> GetProtectedHomeAsync(SessionMetadata session, CancellationToken cancellationToken) =>
            ValueTask.FromResult(home);

        public ValueTask<IRunningProcess> StartAsync(ProcessRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The contract must use its isolated runtime state.");

        public ValueTask<IRunningProcess> StartGovernedAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(home, request.Environment["CODEX_HOME"]);
            Processes++;
            var environment = new Dictionary<string, string?>(request.Environment)
            {
                ["OPENAI_API_KEY"] = null,
                ["CODEX_API_KEY"] = null,
                ["OPENAI_BASE_URL"] = null
            };
            var isolated = request.WithEnvironment(environment);
            return _process.StartAsync(isolated, cancellationToken);
        }
    }

    private sealed class Host : ISessionHost
    {
        public string? ThreadId { get; private set; }
        public int Executions { get; private set; }

        public ValueTask PublishAsync(SessionEvent message)
        {
            if (message is BackendEventReceived { Event: BackendSessionStarted started })
            {
                ThreadId = started.BackendSessionId;
            }

            if (message is BackendEventReceived { Event: ToolCompleted { Result: "governed-result", IsError: false } })
            {
                Executions++;
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            throw new AssertFailedException("The loopback fixture sends registered read tools only.");
    }
}
