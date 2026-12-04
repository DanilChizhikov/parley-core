using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.ConsoleHost;

namespace Parley.Core.Tests;

[TestClass]
public sealed class McpConsoleSmokeTests
{
    private const string ToolDescription = "Look up a smoke test catalog entry";
    private const string ResultText = "catalog entry found";
    private const string ClaudeReplay = """
        #!/usr/bin/env python3
        import json
        import sys

        def read():
            return json.loads(sys.stdin.readline())

        def emit(message):
            print(json.dumps(message), flush=True)

        def mcp(method, request_id, params):
            emit({"type": "control_request", "request_id": str(request_id), "request": {
                "subtype": "mcp_message", "server_name": "parley", "message": {
                    "jsonrpc": "2.0", "id": request_id, "method": method, "params": params
                }
            }})
            return read()["response"]["response"]["mcp_response"]["result"]

        startup = read()
        emit({"type": "control_response", "response": {"request_id": startup["request_id"], "subtype": "success"}})
        read()
        tools = mcp("tools/list", 1, {})["tools"]
        tool = next(item for item in tools if "Look up a smoke test catalog entry" in item["description"])
        if not tool["name"].startswith("parley_mcp_"):
            sys.exit(1)
        result = mcp("tools/call", 2, {"name": tool["name"], "arguments": {"entry": "smoke"}})
        if result["isError"] or "catalog entry found" not in result["content"][0]["text"]:
            sys.exit(2)
        emit({"type": "result", "subtype": "success", "session_id": "claude-mcp-test", "result": "catalog reply"})
        """;

    [TestMethod]
    public async Task OpenAiPersistedSessionDiscoversMcpAndRequiresApproval()
    {
        var timeout = TimeSpan.FromSeconds(30);
        using var deadline = new CancellationTokenSource(timeout);
        var token = deadline.Token;
        using var listener = StartListener();
        var replay = new ConsoleReplay(listener);
        var serving = replay.ServeAsync(token);
        var directory = Directory.CreateTempSubdirectory("parley-mcp-cli-");
        try
        {
            var root = directory.FullName;
            var origin = listener.Prefixes.Single();
            var endpoint = origin + "v1";
            await WriteConfigurationAsync(root, origin, token);

            var create = new[] { "session", "create", root, root, "--backend", "openai", "--endpoint", endpoint,
                "--model", "test", "--mcp", "--interactive", "--", "decline catalog lookup" };
            var denied = await RunConsoleAsync(create, "n", token);
            AssertSucceeded(denied);
            StringAssert.Contains(denied.Error, "MCP catalog: Ready.");
            StringAssert.Contains(denied.Output, "Approval requested for parley_mcp_");
            Assert.AreEqual(0, replay.Invocations.Count);
            var deniedRequests = replay.ModelRequests.ToArray();
            Assert.AreEqual(2, deniedRequests.Length);
            var deniedResult = ReadToolResult(deniedRequests[1]);
            StringAssert.Contains(deniedResult, "The host denied this tool call.");

            var id = ReadSessionId(denied.Output);
            var reopen = new[] { "session", "run", root, id, "--endpoint", endpoint, "--model", "test",
                "--mcp", "--interactive", "--", "approve catalog lookup" };
            var allowed = await RunConsoleAsync(reopen, "y", token);
            AssertSucceeded(allowed);
            StringAssert.Contains(allowed.Output, "Approval requested for parley_mcp_");
            var invocations = replay.Invocations.ToArray();
            Assert.AreEqual(1, invocations.Length);
            var invocation = invocations[0];
            Assert.AreEqual("lookup", (string?)invocation["name"]);
            Assert.AreEqual("smoke", (string?)invocation["arguments"]?["entry"]);
            var allowedRequests = replay.ModelRequests.ToArray();
            Assert.AreEqual(4, allowedRequests.Length);
            var allowedResult = ReadToolResult(allowedRequests[3]);
            StringAssert.Contains(allowedResult, ResultText);

            var historyCommand = new[] { "session", "history", root, id };
            var history = await RunConsoleAsync(historyCommand, null, token);
            AssertSucceeded(history);
            StringAssert.Contains(history.Output, "\"status\":\"Denied\"");
            StringAssert.Contains(history.Output, "\"status\":\"Allowed\"");
            StringAssert.Contains(history.Output, ResultText);

            var planCommand = new[] { "session", "run", root, id, "--endpoint", endpoint, "--model", "test",
                "--mcp", "--mode", "plan", "--", "plan catalog lookup" };
            var plan = await RunConsoleAsync(planCommand, null, token);
            Assert.AreEqual(1, plan.ExitCode, plan.Output + plan.Error);
            StringAssert.Contains(plan.Error, "mcp_activation_denied");
            var expectedMcpRequests = new[] { "initialize", "notifications/initialized", "tools/list",
                "initialize", "notifications/initialized", "tools/list", "tools/call" };
            var mcpRequests = replay.McpRequests.ToArray();
            CollectionAssert.AreEqual(expectedMcpRequests, mcpRequests);
            Assert.AreEqual(4, replay.ModelRequests.Count);
        }
        finally
        {
            await CleanUpAsync(deadline, serving, directory);
        }
    }

    [TestMethod]
    public async Task ClaudeSdkAdvertisesAndCallsDynamicMcpTool()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The Claude replay requires an executable Python script.");
            return;
        }

        var timeout = TimeSpan.FromSeconds(30);
        using var deadline = new CancellationTokenSource(timeout);
        var token = deadline.Token;
        using var listener = StartListener();
        var replay = new ConsoleReplay(listener);
        var serving = replay.ServeAsync(token);
        var directory = Directory.CreateTempSubdirectory("parley-claude-mcp-cli-");
        try
        {
            var root = directory.FullName;
            var origin = listener.Prefixes.Single();
            await WriteConfigurationAsync(root, origin, token);
            var cli = Path.Combine(root, "claude-replay");
            await File.WriteAllTextAsync(cli, ClaudeReplay, token);
            File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var create = new[] { "session", "create", root, root, "--backend", "claude", "--cli", cli,
                "--mcp", "--interactive", "--", "approve catalog lookup" };
            var result = await RunConsoleAsync(create, "y", token);
            AssertSucceeded(result);
            StringAssert.Contains(result.Output, "Approval requested for parley_mcp_");
            Assert.AreEqual(1, replay.Invocations.Count);
            var id = ReadSessionId(result.Output);
            var historyCommand = new[] { "session", "history", root, id };
            var history = await RunConsoleAsync(historyCommand, null, token);
            AssertSucceeded(history);
            StringAssert.Contains(history.Output, "\"status\":\"Allowed\"");
            StringAssert.Contains(history.Output, ResultText);
        }
        finally
        {
            await CleanUpAsync(deadline, serving, directory);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CreateDoesNotContactMcpBeforeAdmission(bool linkedDirectory)
    {
        if (linkedDirectory && OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The linked-directory fixture requires Unix symlinks.");
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var listener = StartListener();
        var replay = new ConsoleReplay(listener);
        var serving = replay.ServeAsync(token);
        var directory = Directory.CreateTempSubdirectory("parley-mcp-admission-");
        try
        {
            var root = directory.FullName;
            var origin = listener.Prefixes.Single();
            await WriteConfigurationAsync(root, origin, token);
            var store = new FileSessionStore(root, ConsoleFileSystem.Instance);
            var capabilities = new SessionCapabilitySnapshot([], []);
            var configuration = new SessionCreateRequest(root, "reference", capabilities);
            var metadata = await store.CreateAsync(configuration, token);
            var locks = new OperatingSystemSessionFileLocks();
            var project = new ProjectSessionStore(store, locks);
            await using var owner = linkedDirectory ? null : await project.AcquireAsync(metadata.Id, token);
            var cwd = root;
            if (linkedDirectory)
            {
                var link = Path.Combine(root, "link");
                Directory.CreateSymbolicLink(link, root);
                cwd = link;
            }

            var endpoint = origin + "v1";
            var create = new[] { "session", "create", root, cwd, "--backend", "openai", "--endpoint", endpoint,
                "--model", "test", "--mcp", "--", "never start MCP" };
            var result = await RunConsoleAsync(create, null, token);

            Assert.AreEqual(1, result.ExitCode, result.Output + result.Error);
            var reason = linkedDirectory ? "tool_working_directory_invalid" : "Read-only.";
            StringAssert.Contains(result.Error, reason);
            Assert.AreEqual(0, replay.McpRequests.Count);
            Assert.AreEqual(0, replay.ModelRequests.Count);
            var sessions = Path.Combine(root, ".parley", "sessions");
            Assert.AreEqual(1, Directory.GetDirectories(sessions).Length);
        }
        finally
        {
            await CleanUpAsync(deadline, serving, directory);
        }
    }

    private static async Task WriteConfigurationAsync(string root, string origin, CancellationToken token)
    {
        var directory = Path.Combine(root, ".parley");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "mcp.json");
        var configuration = $$$$"""
            {"mcpServers":{"catalog":{"transport":"http","url":"{{{{origin}}}}mcp"}}}
            """;
        await File.WriteAllTextAsync(path, configuration, token);
    }

    private static async Task CleanUpAsync(CancellationTokenSource deadline, Task serving, DirectoryInfo directory)
    {
        await deadline.CancelAsync();
        try
        {
            await serving;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private static void AssertSucceeded(ConsoleResult result) =>
        Assert.AreEqual(0, result.ExitCode, result.Output + result.Error);

    private static string ReadSessionId(string output)
    {
        var line = output.Split('\n')[0].Trim();
        Assert.IsTrue(line.StartsWith("Session ", StringComparison.Ordinal), output);
        var id = Guid.Parse(line[8..]);
        return id.ToString("D");
    }

    private static string ReadToolResult(JsonNode request)
    {
        var messages = request["messages"]!.AsArray();
        var toolMessage = messages.Last(message => (string?)message?["role"] == "tool");
        return (string)toolMessage!["content"]!;
    }

    private static HttpListener StartListener()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var address = (IPEndPoint)reservation.LocalEndpoint;
        reservation.Stop();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{address.Port}/");
        listener.Start();
        return listener;
    }

    private static async Task<ConsoleResult> RunConsoleAsync(string[] arguments, string? input, CancellationToken token)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var cli = typeof(ReferenceHost).Assembly.Location;
        start.ArgumentList.Add(cli);
        for (var i = 0; i < arguments.Length; i++)
        {
            start.ArgumentList.Add(arguments[i]);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the console.");
        try
        {
            if (input is not null)
            {
                await process.StandardInput.WriteLineAsync(input);
            }

            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(token);
            var error = process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            var stdout = await output;
            var stderr = await error;
            return new ConsoleResult(process.ExitCode, stdout, stderr);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    private sealed record ConsoleResult(int ExitCode, string Output, string Error);

    private sealed class ConsoleReplay(HttpListener listener)
    {
        internal ConcurrentQueue<string> McpRequests { get; } = new();
        internal ConcurrentQueue<JsonNode> Invocations { get; } = new();
        internal ConcurrentQueue<JsonNode> ModelRequests { get; } = new();

        internal async Task ServeAsync(CancellationToken token)
        {
            while (true)
            {
                var pending = listener.GetContextAsync();
                var context = await pending.WaitAsync(token);
                using var response = context.Response;
                using var reader = new StreamReader(context.Request.InputStream);
                var payload = await reader.ReadToEndAsync(token);
                var request = JsonNode.Parse(payload)!;
                var data = context.Request.Url?.AbsolutePath switch
                {
                    "/mcp" => ReplyToMcp(request, response),
                    "/v1/chat/completions" => ReplyToModel(request, response),
                    var path => throw new InvalidOperationException($"Unexpected replay path '{path}'.")
                };
                var bytes = Encoding.UTF8.GetBytes(data);
                response.ContentLength64 = bytes.Length;
                await response.OutputStream.WriteAsync(bytes, token);
            }
        }

        private string ReplyToMcp(JsonNode request, HttpListenerResponse response)
        {
            var method = (string)request["method"]!;
            McpRequests.Enqueue(method);
            if (method == "notifications/initialized")
            {
                response.StatusCode = (int)HttpStatusCode.Accepted;
                return string.Empty;
            }

            var result = method switch
            {
                "initialize" => """
                    {"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"catalog","version":"1"}}
                    """,
                "tools/list" => $$$"""
                    {"tools":[{"name":"lookup","description":"{{{ToolDescription}}}","inputSchema":{"type":"object","properties":{"entry":{"type":"string"}},"required":["entry"]}}]}
                    """,
                "tools/call" => ReplyToTool(request),
                _ => throw new InvalidOperationException($"Unexpected MCP method '{method}'.")
            };
            response.ContentType = "application/json";
            var id = request["id"]!.ToJsonString();
            return $$"""{"jsonrpc":"2.0","id":{{id}},"result":{{result}}}""";
        }

        private string ReplyToTool(JsonNode request)
        {
            Invocations.Enqueue(request["params"]!);
            return $$"""{"content":[{"type":"text","text":"{{ResultText}}"}]}""";
        }

        private string ReplyToModel(JsonNode request, HttpListenerResponse response)
        {
            ModelRequests.Enqueue(request);
            var payload = ModelRequests.Count % 2 == 1
                ? CreateToolCall(request)
                : """{"choices":[{"delta":{"content":"reply"},"finish_reason":"stop"}]}""";
            response.ContentType = "text/event-stream";
            return $"data: {payload}\n\ndata: [DONE]\n\n";
        }

        private string CreateToolCall(JsonNode request)
        {
            var tools = request["tools"]!.AsArray();
            var tool = tools.Single(item => (string?)item?["function"]?["description"] is { } description &&
                description.Contains(ToolDescription, StringComparison.Ordinal));
            var name = (string)tool!["function"]!["name"]!;
            Assert.IsTrue(name.StartsWith("parley_mcp_", StringComparison.Ordinal), name);
            var id = $"catalog-{ModelRequests.Count}";
            return $$$"""
                {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"{{{id}}}","type":"function","function":{"name":"{{{name}}}","arguments":"{\"entry\":\"smoke\"}"}}]},"finish_reason":"tool_calls"}]}
                """;
        }
    }
}
