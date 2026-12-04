using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.ConsoleHost;

namespace Parley.Core.Tests;

[TestClass]
public sealed class PersistedConsoleSmokeTests
{
    private const string OpenAiTool = """
        {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"inspect","type":"function","function":{"name":"describe_session","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}
        """;
    private const string OpenAiAnswer = """
        {"choices":[{"delta":{"content":"reply"},"finish_reason":"stop"}]}
        """;

    [TestMethod]
    public async Task ExplicitSkillReachesTheBackendAndResumeKeepsTheCreationSnapshot()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Safe console skill access requires macOS or Linux.");
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var server = StartListener();
        var serve = ServeOpenAiAsync(server, token);
        var directory = Directory.CreateTempSubdirectory("parley-skill-cli-");
        try
        {
            var root = directory.FullName;
            var cwd = Path.Combine(root, "worktree");
            var global = Path.Combine(root, "global");
            var projectSkill = Path.Combine(root, ".parley", "skills", "project");
            var globalSkill = Path.Combine(global, "default");
            Directory.CreateDirectory(projectSkill);
            Directory.CreateDirectory(globalSkill);
            Directory.CreateDirectory(cwd);
            var projectFile = Path.Combine(projectSkill, "SKILL.md");
            var globalFile = Path.Combine(globalSkill, "SKILL.md");
            const string header = "---\nname: inspect\ndescription: Inspect input\n---\n";
            const string projectText = header + "project instructions $ARGUMENTS";
            const string globalText = header + "global instructions";
            await File.WriteAllTextAsync(projectFile, projectText, token);
            await File.WriteAllTextAsync(globalFile, globalText, token);

            var endpoint = server.Prefixes.Single() + "v1";
            var create = new[] { "session", "create", root, cwd, "--backend", "openai", "--endpoint", endpoint,
                "--model", "test", "--skills-root", global, "--skill", "inspect", "--skill-args", "RAW:$ARGUMENTS",
                "--", "initial question" };
            var created = await RunConsoleAsync(create, null, token);
            Assert.AreEqual(0, created.ExitCode, created.Output + created.Error);
            var id = SessionId(created.Output);
            var run = new[] { "session", "run", root, id, "--endpoint", endpoint, "--model", "test", "--skill", "inspect",
                "--skill-args", "second", "--", "follow-up" };
            var resumed = await RunConsoleAsync(run, null, token);
            Assert.AreEqual(0, resumed.ExitCode, resumed.Output + resumed.Error);
            var requests = await serve.WaitAsync(token);
            StringAssert.Contains(requests[0], "project instructions RAW:$ARGUMENTS");
            StringAssert.Contains(requests[0], "initial question");
            Assert.IsFalse(requests[0].Contains("global instructions", StringComparison.Ordinal));
            StringAssert.Contains(requests[2], "project instructions second");
            StringAssert.Contains(requests[2], "follow-up");

            var metadataPath = Path.Combine(root, ".parley", "sessions", id, "meta.json");
            var metadata = await File.ReadAllTextAsync(metadataPath, token);
            StringAssert.Contains(metadata, "\"skill:inspect\"");
            StringAssert.Contains(metadata, "\"skill-content:inspect:");
            Assert.IsFalse(metadata.Contains("project instructions", StringComparison.Ordinal));
            Assert.IsFalse(metadata.Contains("RAW:", StringComparison.Ordinal));

            var changed = projectText + " changed";
            await File.WriteAllTextAsync(projectFile, changed, token);
            var changedResult = await RunConsoleAsync(run, null, token);
            Assert.AreEqual(1, changedResult.ExitCode, changedResult.Output + changedResult.Error);
            StringAssert.Contains(changedResult.Error, "skill_capability_mismatch");

            File.Delete(projectFile);
            var fallback = new[] { "session", "run", root, id, "--endpoint", endpoint, "--model", "test",
                "--skills-root", global, "--skill", "inspect", "--", "fallback" };
            var fallbackResult = await RunConsoleAsync(fallback, null, token);
            Assert.AreEqual(1, fallbackResult.ExitCode, fallbackResult.Output + fallbackResult.Error);
            StringAssert.Contains(fallbackResult.Error, "skill_capability_mismatch");
            var missingResult = await RunConsoleAsync(run, null, token);
            Assert.AreEqual(1, missingResult.ExitCode, missingResult.Output + missingResult.Error);
            StringAssert.Contains(missingResult.Error, "skill_unavailable");
            var afterResume = await File.ReadAllTextAsync(metadataPath, token);
            Assert.AreEqual(metadata, afterResume);
        }
        finally
        {
            server.Close();
            directory.Delete(true);
        }
    }

    [TestMethod]
    public async Task OpenAiPersistsApprovalsAndReopensWithPriorConversation()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var server = StartListener();
        var serve = ServeOpenAiAsync(server, token);
        var directory = Directory.CreateTempSubdirectory("parley-openai-cli-");
        try
        {
            var root = directory.FullName;
            var endpoint = server.Prefixes.Single() + "v1";
            var create = new[] { "session", "create", root, root, "--backend", "openai", "--endpoint", endpoint,
                "--model", "test", "--", "initial prompt" };
            var created = await RunConsoleAsync(create, null, token);
            Assert.AreEqual(0, created.ExitCode, created.Output + created.Error);
            var id = SessionId(created.Output);
            var reopen = new[] { "session", "run", root, id, "--endpoint", endpoint, "--model", "test",
                "--interactive", "--", "next prompt" };
            var resumed = await RunConsoleAsync(reopen, "y", token);
            Assert.AreEqual(0, resumed.ExitCode, resumed.Output + resumed.Error);

            var requests = await serve.WaitAsync(token);
            StringAssert.Contains(requests[1], "The host denied this tool call.");
            StringAssert.Contains(requests[2], "initial prompt");
            StringAssert.Contains(requests[2], "reply");
            StringAssert.Contains(requests[3], id);
            var historyCommand = new[] { "session", "history", root, id };
            var history = await RunConsoleAsync(historyCommand, null, token);
            Assert.AreEqual(0, history.ExitCode, history.Error);
            StringAssert.Contains(history.Output, "\"status\":\"Denied\"");
            StringAssert.Contains(history.Output, "\"status\":\"Allowed\"");
        }
        finally
        {
            server.Close();
            directory.Delete(true);
        }
    }

    [TestMethod]
    public async Task ClaudeReopensUsingCommittedNativeSessionId()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("parley-claude-cli-");
        try
        {
            var root = directory.FullName;
            var cli = Path.Combine(root, "claude-replay");
            await File.WriteAllTextAsync(cli, ClaudeReplay, token);
            File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var create = new[] { "session", "create", root, root, "--backend", "claude", "--cli", cli,
                "--interactive", "--", "first" };
            var created = await RunConsoleAsync(create, "y", token);
            Assert.AreEqual(0, created.ExitCode, created.Output + created.Error);
            var id = SessionId(created.Output);
            var run = new[] { "session", "run", root, id, "--cli", cli, "--", "next" };
            var resumed = await RunConsoleAsync(run, null, token);
            Assert.AreEqual(0, resumed.ExitCode, resumed.Output + resumed.Error);
            StringAssert.Contains(resumed.Output, "native-resumed");
            var historyCommand = new[] { "session", "history", root, id };
            var history = await RunConsoleAsync(historyCommand, null, token);
            Assert.AreEqual(0, history.ExitCode, history.Error);
            StringAssert.Contains(history.Output, "\"status\":\"Allowed\"");
            StringAssert.Contains(history.Output, "\"status\":\"Denied\"");
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    [TestCategory("CodexOciContract")]
    public async Task CodexReopensTheCommittedRolloutInAnotherConsoleProcess()
    {
        if (Environment.GetEnvironmentVariable("PARLEY_CODEX_OCI_CONTRACT") != "1")
        {
            Assert.Inconclusive("Set PARLEY_CODEX_OCI_CONTRACT=1 with a local Linux Docker engine.");
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var token = deadline.Token;
        using var server = StartListener();
        var model = ServeCodexAsync(server, token);
        var directory = Directory.CreateTempSubdirectory("parley-codex-cli-");
        string? id = null;
        try
        {
            var root = directory.FullName;
            var endpoint = server.Prefixes.Single() + "v1";
            var create = new[] { "session", "create", root, root, "--backend", "codex", "--endpoint", endpoint,
                "--mode", "plan", "--timeout-seconds", "600", "--", "first-request-canary" };
            var created = await RunConsoleAsync(create, null, token);
            id = SessionId(created.Output);
            Assert.AreEqual(0, created.ExitCode, created.Output + created.Error);
            var reopen = new[] { "session", "run", root, id, "--endpoint", endpoint, "--mode", "plan",
                "--", "second-request-canary" };
            var resumed = await RunConsoleAsync(reopen, null, token);
            Assert.AreEqual(0, resumed.ExitCode, resumed.Output + resumed.Error);
            var incoming = await model.WaitAsync(token);
            StringAssert.Contains(incoming, "first-request-canary");
            StringAssert.Contains(incoming, "second-request-canary");

            var history = new[] { "session", "history", root, id };
            var transcript = await RunConsoleAsync(history, null, token);
            Assert.AreEqual(0, transcript.ExitCode, transcript.Error);
            var lines = transcript.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var commits = lines.Select(line => JsonNode.Parse(line))
                .Where(record => (string?)record?["kind"] == "backend_session_started")
                .Select(record => (string?)record?["backendSessionId"])
                .ToArray();
            Assert.AreEqual(2, commits.Length);
            Assert.IsTrue(Guid.TryParse(commits[0], out _));
            Assert.AreEqual(commits[0], commits[1]);
        }
        finally
        {
            server.Close();
            directory.Delete(true);
            if (id is not null)
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var session = Guid.Parse(id).ToString("N");
                var state = Path.Combine(home, ".parley-codex-runtime-v1", session);
                if (Directory.Exists(state))
                {
                    Directory.Delete(state, true);
                }
            }
        }
    }

    private static async Task<string> ServeCodexAsync(HttpListener listener, CancellationToken token)
    {
        var incoming = string.Empty;
        for (var i = 0; i < 2; i++)
        {
            var context = await listener.GetContextAsync().WaitAsync(token);
            using var request = new StreamReader(context.Request.InputStream);
            incoming = await request.ReadToEndAsync(token);
            var answer = JsonNode.Parse("""
                {"id":"msg_console","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"done","annotations":[]}]}
                """)!;
            answer["id"] = $"msg_console_{i}";
            await GovernedCodexOciTests.RespondAsync(context, answer, token);
        }

        return incoming;
    }

    private static async Task<string[]> ServeOpenAiAsync(HttpListener listener, CancellationToken token)
    {
        var requests = new string[4];
        for (var i = 0; i < requests.Length; i++)
        {
            var context = await listener.GetContextAsync().WaitAsync(token);
            using var request = new StreamReader(context.Request.InputStream);
            requests[i] = await request.ReadToEndAsync(token);
            var payload = i % 2 == 0 ? OpenAiTool : OpenAiAnswer;
            var body = Encoding.UTF8.GetBytes($"data: {payload}\n\ndata: [DONE]\n\n");
            using var response = context.Response;
            response.ContentType = "text/event-stream";
            response.ContentLength64 = body.Length;
            await response.OutputStream.WriteAsync(body, token);
        }

        return requests;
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
        start.ArgumentList.Add(typeof(ReferenceHost).Assembly.Location);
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
            return new ConsoleResult(process.ExitCode, await output, await error);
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

    private static string SessionId(string output)
    {
        var line = output.Split('\n')[0].Trim();
        Assert.IsTrue(line.StartsWith("Session ", StringComparison.Ordinal), output);
        return Guid.Parse(line[8..]).ToString("D");
    }

    private sealed record ConsoleResult(int ExitCode, string Output, string Error);

    private const string ClaudeReplay = """
        #!/usr/bin/env python3
        import json
        import sys

        def read():
            return json.loads(sys.stdin.readline())

        def emit(message):
            print(json.dumps(message), flush=True)

        startup = read()
        emit({"type": "control_response", "response": {"request_id": startup["request_id"], "subtype": "success"}})
        user = read()
        prompt = user["message"]["content"][0]["text"]
        session_id = "claude-persisted-test"
        if prompt == "next" and "--resume=" + session_id not in sys.argv:
            sys.exit(1)
        emit({"type": "control_request", "request_id": "tool", "request": {
            "subtype": "mcp_message", "server_name": "parley", "message": {
                "jsonrpc": "2.0", "id": 1, "method": "tools/call",
                "params": {"name": "describe_session", "arguments": {}}
            }
        }})
        tool = read()
        result = tool["response"]["response"]["mcp_response"]["result"]
        if result["isError"] != (prompt == "next"):
            sys.exit(2)
        emit({"type": "result", "subtype": "success", "session_id": session_id,
              "result": "native-resumed" if prompt == "next" else "native-created"})
        """;
}
