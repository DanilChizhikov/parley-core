using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Parley.ConsoleHost;
using Parley.Core.Mcp;

namespace Parley.Core.Tests;

[TestClass]
public sealed class McpStdioTests
{
    [TestMethod]
    public async Task StdioCorrelatesOutOfOrderRepliesCancelsAndReapsTheServer()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The stdio fixture requires a Unix Python launcher.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("parley-mcp-stdio-");
        try
        {
            var cwd = directory.CreateSubdirectory("work tree").FullName;
            var script = Path.Combine(directory.FullName, "server fixture.py");
            await File.WriteAllTextAsync(script, Fixture, token);
            var configuration = CreateConfiguration(script);
            var loaded = await McpTests.LoadAsync(configuration, null, token);
            var secrets = McpTests.SecretStore("unused");
            using var http = McpTransportFactory.CreateHttpInvoker();
            var processes = new ConsoleProcessRunner();
            var factory = new McpTransportFactory(processes, http);
            var activation = new McpActivation(cwd, secrets, factory);

            using var callCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            await using (var hub = await McpHub.ActivateAsync(loaded, activation, token))
            {
                Assert.AreEqual(McpServerState.Ready, hub.Statuses.Single().State);
                var pidFile = Path.Combine(cwd, "server.pid");
                var pid = int.Parse(await File.ReadAllTextAsync(pidFile, token));
                using var process = Process.GetProcessById(pid);
                var one = InvokeAsync(hub, (cwd, "one"), token);
                var two = InvokeAsync(hub, (cwd, "two"), token);
                StringAssert.Contains((await one).Result, "one");
                StringAssert.Contains((await two).Result, "two");

                var cancelled = InvokeAsync(hub, (cwd, "cancel"), callCancellation.Token);
                var marker = Path.Combine(cwd, "received");
                await WaitForFileAsync(marker, token);
                callCancellation.Cancel();
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => cancelled);
                var notified = Path.Combine(cwd, "cancelled");
                await WaitForFileAsync(notified, token);
                Assert.AreEqual(await File.ReadAllTextAsync(marker, token), await File.ReadAllTextAsync(notified, token));

                await hub.DisposeAsync();
                await process.WaitForExitAsync(token);
                Assert.IsTrue(process.HasExited);
                Assert.AreEqual(McpServerState.Closed, hub.Statuses.Single().State);
            }

            Assert.IsTrue(File.Exists(Path.Combine(cwd, "shutdown")));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private static Task<ToolCompleted> InvokeAsync(McpHub hub, (string Cwd, string Value) target, CancellationToken token)
    {
        var arguments = new JObject { ["value"] = target.Value };
        var json = arguments.ToString(Formatting.None);
        var call = new ToolCall(target.Value, hub.Tools.Single().Name, json);
        var session = new SessionContext(Guid.NewGuid(), target.Cwd);
        var invocation = new BoundedToolInvocation(call, session, new Dictionary<string, IReadOnlyList<string>>());
        return hub.ExecuteAsync(invocation, token).AsTask();
    }

    private static string CreateConfiguration(string script)
    {
        var server = new JObject
        {
            ["transport"] = "stdio",
            ["command"] = "/usr/bin/env",
            ["args"] = new JArray("python3", "-u", script, "space and \"quote\"")
        };
        var document = new JObject { ["mcpServers"] = new JObject { ["fixture"] = server } };
        return document.ToString(Formatting.None);
    }

    private static async Task WaitForFileAsync(string path, CancellationToken token)
    {
        while (!File.Exists(path))
        {
            await Task.Delay(10, token);
        }
    }

    private const string Fixture = """
        import json
        import os
        import pathlib
        import sys

        assert sys.argv[1:] == ['space and "quote"']
        pathlib.Path("server.pid").write_text(str(os.getpid()))
        sys.stderr.write("ignore diagnostic output\n")

        def result(id, value):
            print(json.dumps({"jsonrpc": "2.0", "id": id, "result": value}))

        pending = []
        for line in sys.stdin:
            message = json.loads(line)
            method = message["method"]
            if method == "initialize":
                result(message["id"], {
                    "protocolVersion": "2025-11-25",
                    "capabilities": {"tools": {}},
                    "serverInfo": {"name": "fixture", "version": "0"},
                })
            elif method == "tools/list":
                result(message["id"], {"tools": [{"name": "call", "inputSchema": {"type": "object"}}]})
            elif method == "tools/call":
                value = message["params"]["arguments"]["value"]
                if value == "cancel":
                    pathlib.Path("received.tmp").write_text(str(message["id"]))
                    pathlib.Path("received.tmp").rename("received")
                else:
                    pending.append((message["id"], value))
                    if len(pending) == 2:
                        for id, text in reversed(pending):
                            result(id, {"content": [{"type": "text", "text": text}]})
            elif method == "notifications/cancelled":
                pathlib.Path("cancelled.tmp").write_text(str(message["params"]["requestId"]))
                pathlib.Path("cancelled.tmp").rename("cancelled")
        pathlib.Path("shutdown").touch()
        """;
}
