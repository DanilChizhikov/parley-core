using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.ConsoleHost;
using Parley.Core.Codex;

namespace Parley.Core.Tests;

[TestClass]
public sealed class GovernedCodexOciTests
{
    [TestMethod]
    [TestCategory("CodexOciContract")]
    public async Task IsolatedAppServerUsesOnlyHostToolsAndReapsItsContainer()
    {
        if (Environment.GetEnvironmentVariable("PARLEY_CODEX_OCI_CONTRACT") != "1")
        {
            Assert.Inconclusive("Set PARLEY_CODEX_OCI_CONTRACT=1 with a local Linux Docker engine.");
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var token = deadline.Token;
        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var name = $"parley-oci-contract-{Guid.NewGuid():N}";
        var stateRoot = Path.Combine(userHome, name);
        try
        {
            await using var stored = await ToolPolicyReplaySession.CreateAsync("codex");
            using var server = StartEndpoint();
            var endpoint = new Uri(server.Prefixes.Single() + "v1/");
            var fixture = new Fixture(stored, server, endpoint, stateRoot);
            var canary = Path.Combine(stored.Owner.Metadata.WorkingDirectory, "host-only-canary");
            await File.WriteAllTextAsync(canary, "host workspace", token);

            var first = await RunTurnAsync(fixture, true, token);
            await stored.ReopenAsync();
            var abandoned = await CreateAbandonedContainerAsync(fixture, token);
            try
            {
                var second = await RunTurnAsync(fixture, false, token);
                Assert.AreEqual(first.ThreadId, second.ThreadId);
                Assert.AreNotEqual(first.ContainerId, second.ContainerId);
                Assert.AreNotEqual(abandoned, second.ContainerId);
                await AssertReapedAsync(abandoned, token);
            }
            finally
            {
                await RemoveContainerIfPresentAsync(abandoned, token);
            }
            Assert.AreEqual("host workspace", await File.ReadAllTextAsync(canary, token));

            await stored.ReopenAsync();
            await ForceStopAsync(fixture, token);
        }
        finally
        {
            if (Directory.Exists(stateRoot))
            {
                Directory.Delete(stateRoot, recursive: true);
            }
        }
    }

    private static async Task<(string? ThreadId, string ContainerId)> RunTurnAsync(
        Fixture fixture, bool probe, CancellationToken token)
    {
        var runner = CreateRunner(fixture);
        var options = new CodexOptions("codex");
        var backend = new CodexBackend(runner, options);
        var host = new Host();
        var binding = fixture.Stored.Owner.CreateBinding();
        await using var session = new AgentSession(backend, host, binding);
        var turn = fixture.Stored.Turn("test", ToolEffect.Read, PermissionMode.AcceptEdits);
        var run = session.RunTurnAsync(turn, token);
        var request = await ReadRequestAsync(fixture.Server, run, token);
        var toolNames = request.Body["tools"]!.AsArray().Select(tool => (string?)tool?["name"]).ToArray();
        CollectionAssert.AreEqual(new[] { "test" }, toolNames);
        var container = await FindContainerAsync(fixture, token);
        if (probe)
        {
            await CheckContainerAsync(container, token);
            var disabled = new[] { "exec_command", "write_stdin", "apply_patch", "view_image", "request_permissions", "list_mcp_resources" };
            for (var i = 0; i < disabled.Length; i++)
            {
                var tool = disabled[i];
                var forgedCall = CreateCall(i, tool);
                await RespondAsync(request.Context, forgedCall, token);
                request = await ReadRequestAsync(fixture.Server, run, token);
                var output = FindOutput(request.Body, i);
                StringAssert.Contains(output, "unsupported");
            }
        }

        var authorized = probe ? 10 : 20;
        var call = CreateCall(authorized, "test");
        await RespondAsync(request.Context, call, token);
        var followup = await ReadRequestAsync(fixture.Server, run, token);
        var result = FindOutput(followup.Body, authorized);
        StringAssert.Contains(result, "governed-result");
        var message = JsonNode.Parse("""
            {"id":"msg_contract","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"done","annotations":[]}]}
            """)!;
        await RespondAsync(followup.Context, message, token);
        var finished = await run;
        Assert.AreEqual(TurnStatus.Completed, finished.Status, finished.ErrorCode);
        Assert.AreEqual(1, host.Executions);
        Assert.IsFalse(string.IsNullOrWhiteSpace(host.ThreadId));
        await AssertReapedAsync(container, token);
        return (host.ThreadId, container);
    }

    private static async Task ForceStopAsync(Fixture fixture, CancellationToken token)
    {
        var runner = CreateRunner(fixture);
        var options = new CodexOptions("codex");
        var backend = new CodexBackend(runner, options);
        var host = new Host();
        var binding = fixture.Stored.Owner.CreateBinding();
        await using var session = new AgentSession(backend, host, binding);
        var turn = fixture.Stored.Turn("test", ToolEffect.Read, PermissionMode.Plan);
        var run = session.RunTurnAsync(turn, token);
        var pending = await ReadRequestAsync(fixture.Server, run, token);
        using var response = pending.Context.Response;
        var container = await FindContainerAsync(fixture, token);
        Assert.IsTrue(session.ForceStopTurn());
        var finished = await run;
        Assert.AreEqual(TurnStatus.Cancelled, finished.Status, finished.ErrorCode);
        await AssertReapedAsync(container, token);
    }

    private static async Task<string> CreateAbandonedContainerAsync(Fixture fixture, CancellationToken token)
    {
        var name = ContainerName(fixture);
        var sessionId = fixture.Stored.Owner.Metadata.Id.ToString("N");
        var receipt = Path.Combine(fixture.StateRoot, sessionId, "image.id");
        var raw = await File.ReadAllTextAsync(receipt, token);
        var image = raw.Trim();
        string[] args = ["create", "--network", "none", "--name", name, "--label", "io.parley.codex.runtime=" + name, image];
        return await DockerAsync(args, token);
    }

    private static async Task RemoveContainerIfPresentAsync(string container, CancellationToken token)
    {
        string[] list = ["ps", "--all", "--no-trunc", "--quiet", "--filter", "id=" + container];
        var found = await DockerAsync(list, token);
        if (found == container)
        {
            string[] remove = ["container", "rm", "--force", container];
            await DockerAsync(remove, token);
        }
    }

    private static string ContainerName(Fixture fixture)
    {
        var sessionId = fixture.Stored.Owner.Metadata.Id.ToString("N");
        var home = Path.Combine(fixture.StateRoot, sessionId, "codex");
        var bytes = Encoding.UTF8.GetBytes(home);
        var hash = System.Security.Cryptography.SHA256.HashData(bytes);
        return "parley-codex-" + Convert.ToHexStringLower(hash);
    }

    private static Task<string> FindContainerAsync(Fixture fixture, CancellationToken token)
    {
        var name = ContainerName(fixture);
        string[] args = ["ps", "--no-trunc", "--quiet", "--filter", "name=^/" + name + "$"];
        return DockerAsync(args, token);
    }

    private static async Task CheckContainerAsync(string container, CancellationToken token)
    {
        Assert.AreEqual(64, container.Length);
        const string script = """
            import os, pathlib, socket
            assert os.getuid() != 0
            assert not pathlib.Path('host-only-canary').exists()
            assert not os.access('.', os.W_OK)
            assert not pathlib.Path('/var/run/docker.sock').exists()
            assert not any(key.endswith('_API_KEY') for key in os.environ)
            assert not pathlib.Path(os.environ['CODEX_HOME'], 'auth.json').exists()
            assert len(pathlib.Path('/proc/net/route').read_text().splitlines()) == 1
            try:
                with socket.create_connection(('192.0.2.1', 443), timeout=1):
                    pass
            except OSError:
                print('isolated')
            else:
                raise AssertionError('unexpected egress')
            """;
        string[] args = ["exec", container, "/usr/local/bin/python3", "-I", "-c", script];
        var result = await DockerAsync(args, token);
        Assert.AreEqual("isolated", result);
    }

    private static async Task AssertReapedAsync(string container, CancellationToken token)
    {
        string[] args = ["ps", "--all", "--no-trunc", "--quiet", "--filter", "id=" + container];
        var result = await DockerAsync(args, token);
        Assert.AreEqual(string.Empty, result);
    }

    private static async Task<string> DockerAsync(string[] args, CancellationToken token)
    {
        var info = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        var socket = Environment.GetEnvironmentVariable(GovernedDocker.SocketVariable);
        if (socket is not null)
        {
            info.ArgumentList.Add("--host");
            info.ArgumentList.Add("unix://" + socket);
        }

        for (var i = 0; i < args.Length; i++)
        {
            info.ArgumentList.Add(args[i]);
        }

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync(token);
        var error = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        Assert.AreEqual(0, process.ExitCode, await error);
        var result = await output;
        return result.Trim();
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
        Assert.IsNull(context.Request.Headers["Authorization"]);
        var body = await JsonNode.ParseAsync(context.Request.InputStream, cancellationToken: token);
        return (context, body!.AsObject());
    }

    private static JsonObject CreateCall(int index, string name) => new()
    {
        ["id"] = $"fc_contract{index}",
        ["type"] = "function_call",
        ["call_id"] = $"call_{index}",
        ["name"] = name,
        ["arguments"] = "{}",
        ["status"] = "completed"
    };

    private static string FindOutput(JsonObject body, int index)
    {
        var item = body["input"]!.AsArray().Single(node =>
            (string?)node?["type"] == "function_call_output" && (string?)node?["call_id"] == $"call_{index}");
        return item!["output"]!.ToJsonString();
    }

    internal static async Task RespondAsync(HttpListenerContext context, JsonNode item, CancellationToken token)
    {
        using var response = context.Response;
        response.ContentType = "text/event-stream";
        var body = new JsonObject { ["id"] = "resp_contract" };
        var created = new JsonObject { ["type"] = "response.created", ["response"] = body };
        var added = new JsonObject { ["type"] = "response.output_item.done", ["output_index"] = 0, ["item"] = item };
        var finished = new JsonObject { ["type"] = "response.completed", ["response"] = body.DeepClone() };
        var events = $"data: {created.ToJsonString()}\n\ndata: {added.ToJsonString()}\n\ndata: {finished.ToJsonString()}\n\n";
        var payload = Encoding.UTF8.GetBytes(events);
        await response.OutputStream.WriteAsync(payload, token);
    }

    private static GovernedCodexRunner CreateRunner(Fixture fixture)
    {
        var store = new NoSecrets();
        return new GovernedCodexRunner((fixture.Endpoint, null, fixture.StateRoot), store);
    }

    private sealed record Fixture(ToolPolicyReplaySession Stored, HttpListener Server, Uri Endpoint, string StateRoot);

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
            throw new AssertFailedException("The OCI fixture sends registered read tools only.");
    }

    private sealed class NoSecrets : ISecretStore
    {
        public ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken) => throw new AssertFailedException();
        public ValueTask SetAsync(string key, string value, CancellationToken cancellationToken) => throw new AssertFailedException();
        public ValueTask DeleteAsync(string key, CancellationToken cancellationToken) => throw new AssertFailedException();
    }
}
