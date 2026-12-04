using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.ConsoleHost;

namespace Parley.Core.Tests;

[TestClass]
public sealed class McpCodexConsoleTests
{
    [TestMethod]
    [TestCategory("CodexOciContract")]
    public async Task CodexContainerInvokesMcpThroughApprovedHostDispatch()
    {
        if (Environment.GetEnvironmentVariable("PARLEY_CODEX_OCI_CONTRACT") != "1")
        {
            Assert.Inconclusive("Set PARLEY_CODEX_OCI_CONTRACT=1 with a local Linux Docker engine.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var token = timeout.Token;
        using var server = StartListener();
        var directory = Directory.CreateTempSubdirectory("parley-mcp-codex-");
        var root = directory.FullName;
        var configuration = directory.CreateSubdirectory(".parley");
        var address = server.Prefixes.Single();
        var state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".parley-codex-runtime-v1");
        string? stdout = null;
        try
        {
            var path = Path.Combine(configuration.FullName, "mcp.json");
            var file = $$$$"""{"mcpServers":{"catalog":{"transport":"http","url":"{{{{address}}}}mcp"}}}""";
            await File.WriteAllTextAsync(path, file, token);
            using var console = StartConsole(root, address);
            var exit = console.WaitForExitAsync(token);
            var output = console.StandardOutput.ReadToEndAsync(token);
            var errors = console.StandardError.ReadToEndAsync(token);
            try
            {
                await console.StandardInput.WriteLineAsync("y");
                console.StandardInput.Close();
                var methods = await ServeAsync(server, exit, token);
                await exit;
                stdout = await output;
                var stderr = await errors;
                Assert.AreEqual(0, console.ExitCode, stdout + stderr);
                StringAssert.Contains(stdout, "Approval requested for parley_mcp_");
                StringAssert.Contains(stdout, "catalog-result");
                CollectionAssert.AreEqual(new[] { "initialize", "notifications/initialized", "tools/list", "tools/call" }, methods);
            }
            finally
            {
                if (!console.HasExited)
                {
                    console.Kill(entireProcessTree: true);
                    await console.WaitForExitAsync();
                }

                if (output.IsCompletedSuccessfully)
                {
                    stdout ??= await output;
                }
            }
        }
        finally
        {
            directory.Delete(true);
            var firstLine = stdout?.Split('\n')[0].Trim();
            if (firstLine is not null && firstLine.StartsWith("Session ", StringComparison.Ordinal) &&
                Guid.TryParse(firstLine[8..], out var session))
            {
                var home = Path.Combine(state, session.ToString("N"));
                if (Directory.Exists(home))
                {
                    Directory.Delete(home, recursive: true);
                }
            }
        }
    }

    private static HttpListener StartListener()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var endpoint = (IPEndPoint)reservation.LocalEndpoint;
        reservation.Stop();
        var server = new HttpListener();
        server.Prefixes.Add($"http://127.0.0.1:{endpoint.Port}/");
        server.Start();
        return server;
    }

    private static Process StartConsole(string root, string address)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var assembly = typeof(ReferenceHost).Assembly.Location;
        string[] arguments = [assembly, "session", "create", root, root, "--backend", "codex",
            "--endpoint", address + "v1", "--mcp", "--interactive", "--timeout-seconds", "600", "--", "look up catalog"];
        for (var i = 0; i < arguments.Length; i++)
        {
            start.ArgumentList.Add(arguments[i]);
        }

        return Process.Start(start) ?? throw new InvalidOperationException("Could not start the console.");
    }

    private static async Task<string[]> ServeAsync(HttpListener server, Task exit, CancellationToken token)
    {
        var calls = new List<string>();
        var respondToModel = false;
        while (true)
        {
            var pending = server.GetContextAsync();
            var next = await Task.WhenAny(pending, exit);
            if (next != pending)
            {
                return calls.ToArray();
            }

            var context = await pending;
            using var response = context.Response;
            var body = await JsonNode.ParseAsync(context.Request.InputStream, cancellationToken: token);
            if (context.Request.Url?.AbsolutePath == "/mcp")
            {
                var method = (string)body!["method"]!;
                calls.Add(method);
                await RespondMcpAsync(context, (method, body["id"]), token);
                continue;
            }

            Assert.AreEqual("/v1/responses", context.Request.Url?.AbsolutePath);
            if (respondToModel)
            {
                var result = body!["input"]!.AsArray().Single(node => (string?)node?["call_id"] == "catalog_call" &&
                    (string?)node?["type"] == "function_call_output");
                StringAssert.Contains((string)result!["output"]!, "catalog-result");
                var message = JsonNode.Parse("""
                    {"id":"msg_catalog","type":"message","role":"assistant","status":"completed",
                    "content":[{"type":"output_text","text":"done","annotations":[]}]}
                    """)!;
                await GovernedCodexOciTests.RespondAsync(context, message, token);
                return calls.ToArray();
            }

            var tools = body!["tools"]!.AsArray();
            var catalog = tools.Single(node => ((string?)node?["name"])?.StartsWith("parley_mcp_", StringComparison.Ordinal) == true);
            var call = new JsonObject
            {
                ["id"] = "fc_catalog", ["type"] = "function_call", ["call_id"] = "catalog_call",
                ["name"] = (string)catalog!["name"]!, ["arguments"] = "{}", ["status"] = "completed"
            };
            await GovernedCodexOciTests.RespondAsync(context, call, token);
            respondToModel = true;
        }
    }

    private static async Task RespondMcpAsync(
        HttpListenerContext context, (string Method, JsonNode? Id) request, CancellationToken token)
    {
        var response = context.Response;
        if (request.Method == "notifications/initialized")
        {
            response.StatusCode = (int)HttpStatusCode.Accepted;
            return;
        }

        var result = request.Method switch
        {
            "initialize" => """
                {"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"fixture","version":"1"}}
                """,
            "tools/list" => """{"tools":[{"name":"catalog","inputSchema":{"type":"object","properties":{}}}]}""",
            "tools/call" => """{"content":[{"type":"text","text":"catalog-result"}]}""",
            _ => throw new InvalidOperationException("Unexpected MCP fixture request.")
        };
        var json = $$"""{"jsonrpc":"2.0","id":{{request.Id}},"result":{{result}}}""";
        response.ContentType = "application/json";
        var bytes = Encoding.UTF8.GetBytes(json);
        await response.OutputStream.WriteAsync(bytes, token);
    }
}
