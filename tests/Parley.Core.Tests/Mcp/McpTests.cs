using System.Net;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Parley.ConsoleHost;
using Parley.Core.Mcp;

namespace Parley.Core.Tests;

[TestClass]
public sealed class McpTests
{
    private const string Credential = "test-only-credential-value";
    private const string ProtocolVersion = "2025-11-25";

    [TestMethod]
    public async Task ProjectWinsBeforeSecretsAreResolvedAndPlanNeverConnects()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        const string global = """
            {"mcpServers":{
              "same":{"transport":"stdio","command":"unused","env":{"TOKEN":{"secretRef":"shadowed"}}},
              "other":{"transport":"stdio","command":"other"}
            }}
            """;
        const string project = """
            {"mcpServers":{"same":{"transport":"stdio","command":"winner","args":["with spaces","literal\"quote"],
              "env":{"TOKEN":{"secretRef":"winner-key"},"FLAG":"enable"}}}}
            """;
        var configuration = await LoadAsync(project, global, token);
        var secrets = SecretStore("winner-key");
        var transports = new RecordingFactory();
        var activation = new McpActivation("/actual-worktree", secrets, transports);
        var plan = activation with { Mode = PermissionMode.Plan };
        var fullAuto = activation with { Mode = PermissionMode.FullAuto };

        var error = await Assert.ThrowsExactlyAsync<AgentBackendException>(() => McpHub.ActivateAsync(configuration, plan, token));
        Assert.AreEqual("mcp_activation_denied", error.Code);
        await Assert.ThrowsExactlyAsync<AgentBackendException>(() => McpHub.ActivateAsync(configuration, fullAuto, token));
        Assert.AreEqual(0, transports.Launches.Count);
        Assert.AreEqual(0, secrets.ReceivedCalls().Count());

        await using var hub = await McpHub.ActivateAsync(configuration, activation, token);
        var winner = transports.Launches.Single(launch => launch.Process?.FileName == "winner").Process!;
        Assert.AreEqual("/actual-worktree", winner.WorkingDirectory);
        CollectionAssert.AreEqual(new[] { "with spaces", "literal\"quote" }, winner.Arguments.ToArray());
        Assert.AreEqual(Credential, winner.Environment["TOKEN"]);
        Assert.AreEqual("enable", winner.Environment["FLAG"]);
        Assert.AreEqual(2, hub.Tools.Count);
        Assert.AreEqual(2, hub.Tools.Select(tool => tool.Name).Distinct().Count());
        Assert.IsTrue(hub.Tools.All(tool => tool.Name.Length <= 64 && tool.Effect == ToolEffect.Opaque));
        Assert.AreEqual(1, secrets.ReceivedCalls().Count());
        await secrets.Received(1).GetAsync("winner-key", Arg.Any<CancellationToken>());
    }

    [TestMethod]
    [DataRow(true, McpServerState.Failed)]
    [DataRow(false, McpServerState.Ready)]
    public async Task StdioEnvironmentKeysFollowTheHostComparer(bool ignoreCase, McpServerState expected)
    {
        const string project = """
            {"mcpServers":{"stdio":{"transport":"stdio","command":"fixture","env":{"MODE":"one","mode":"two"}}}}
            """;
        var configuration = await LoadAsync(project, null, default);
        var secrets = SecretStore("unused");
        var transports = new RecordingFactory();
        var comparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var activation = new McpActivation("/project", secrets, transports) { EnvironmentVariableComparer = comparer };

        await using var hub = await McpHub.ActivateAsync(configuration, activation, default);

        var status = hub.Statuses.Single();
        Assert.AreEqual(expected, status.State);
        if (ignoreCase)
        {
            Assert.AreEqual("mcp_server_configuration_invalid", status.Code);
            Assert.AreEqual(0, transports.Launches.Count);
            return;
        }

        var process = transports.Launches.Single().Process!;
        Assert.AreEqual("one", process.Environment["MODE"]);
        Assert.AreEqual("two", process.Environment["mode"]);
    }

    [TestMethod]
    public async Task DuplicateNamesAreRejectedAndOneFailedServerDoesNotHideHealthyServers()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        const string duplicates = """{"mcpServers":{"duplicate":{},"duplicate":{}}}""";
        var error = await Assert.ThrowsExactlyAsync<AgentBackendException>(() => LoadAsync(duplicates, null, token));
        Assert.AreEqual("mcp_configuration_invalid", error.Code);
        const string project = """
            {"mcpServers":{
              "missing":{"transport":"stdio","command":"missing","env":{"API_KEY":{"secretRef":"missing"}}},
              "raw":{"transport":"http","url":"https://example.invalid/mcp","headers":{"Authorization":"raw-sensitive"}},
              "good":{"transport":"stdio","command":"good"}
            }}
            """;
        var configuration = await LoadAsync(project, null, token);
        var secrets = SecretStore("other");
        var transports = new RecordingFactory();
        var activation = new McpActivation("/project", secrets, transports);
        await using var hub = await McpHub.ActivateAsync(configuration, activation, token);

        Assert.AreEqual(1, transports.Launches.Count);
        Assert.AreEqual(1, hub.Tools.Count);
        CollectionAssert.AreEqual(new[] { McpServerState.Ready, McpServerState.Failed, McpServerState.Failed },
            hub.Statuses.Select(status => status.State).ToArray());
        Assert.AreEqual("mcp_secret_unavailable", hub.Statuses[1].Code);
        Assert.AreEqual("mcp_server_configuration_invalid", hub.Statuses[2].Code);
    }

    [TestMethod]
    public async Task StreamableHttpPaginatesPostsNotificationsAndDeletesSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var handler = new ScriptedHttp();
        using var http = new HttpMessageInvoker(handler);
        var configuration = await LoadAsync(HttpConfiguration, null, token);
        var secrets = SecretStore("http-key");
        var factory = new McpTransportFactory(Substitute.For<IProcessRunner>(), http);
        var activation = new McpActivation("/project", secrets, factory);

        await using (var hub = await McpHub.ActivateAsync(configuration, activation, token))
        {
            Assert.AreEqual(McpServerState.Ready, hub.Statuses.Single().State);
            Assert.AreEqual(2, hub.Tools.Count);
            Assert.IsFalse(hub.Tools.Any(tool => tool.Description.Contains(Credential)));
            var result = await InvokeAsync(hub, token);
            Assert.IsTrue(result.IsError);
            StringAssert.Contains(result.Result, "[redacted]");
            Assert.IsFalse(result.Result.Contains(Credential));
        }

        CollectionAssert.AreEqual(
            new[] { "initialize", "notifications/initialized", "tools/list", "tools/list", "tools/call", "DELETE" },
            handler.Methods.ToArray());
    }

    [TestMethod]
    [DataRow("wrong-id", McpServerState.Ready)]
    [DataRow("rpc-error", McpServerState.Ready)]
    [DataRow("expired", McpServerState.Closed)]
    [DataRow("redirect", McpServerState.Ready)]
    public async Task StreamableHttpToolFailuresDoNotRetryOrExposeResponses(string failure, McpServerState state)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var handler = new ScriptedHttp { Failure = failure };
        using var http = new HttpMessageInvoker(handler);
        var configuration = await LoadAsync(HttpConfiguration, null, token);
        var secrets = SecretStore("http-key");
        var factory = new McpTransportFactory(Substitute.For<IProcessRunner>(), http);
        var activation = new McpActivation("/project", secrets, factory);
        await using var hub = await McpHub.ActivateAsync(configuration, activation, token);

        var result = await InvokeAsync(hub, token);
        Assert.IsTrue(result.IsError);
        Assert.IsFalse(result.Result.Contains(Credential));
        Assert.AreEqual(1, handler.Methods.Count(method => method == "tools/call"));
        if (state == McpServerState.Closed)
        {
            while (hub.Statuses.Single().State != state)
            {
                await Task.Delay(10, token);
            }
        }

        Assert.AreEqual(state, hub.Statuses.Single().State);
    }

    [TestMethod]
    public async Task CancellationPostsMatchingRequestIdWithoutRetry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var handler = new ScriptedHttp { Failure = "cancel" };
        using var http = new HttpMessageInvoker(handler);
        var configuration = await LoadAsync(HttpConfiguration, null, token);
        var secrets = SecretStore("http-key");
        var factory = new McpTransportFactory(Substitute.For<IProcessRunner>(), http);
        var activation = new McpActivation("/project", secrets, factory);
        await using var hub = await McpHub.ActivateAsync(configuration, activation, token);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token);

        var running = InvokeAsync(hub, operation.Token).AsTask();
        await handler.CallStarted.Task.WaitAsync(token);
        operation.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => running);
        Assert.AreEqual(handler.ToolCallId, handler.CancelledId);
        Assert.AreEqual(1, handler.Methods.Count(method => method == "tools/call"));
    }

    [TestMethod]
    public async Task OpaqueToolsHonorPlanApprovalAndWorktreePolicy()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("parley-mcp-policy-");
        try
        {
            var configuration = await LoadAsync(StdIoConfiguration, null, token);
            var secrets = SecretStore("unused");
            var transports = new RecordingFactory();
            var cwd = directory.FullName;
            var activation = new McpActivation(cwd, secrets, transports);
            await using var hub = await McpHub.ActivateAsync(configuration, activation, token);
            var store = new FileSessionStore(cwd, ConsoleFileSystem.Instance);
            var snapshot = new SessionCapabilitySnapshot([], [SessionToolPolicy.WorktreeCapability]);
            var request = new SessionCreateRequest(cwd, "test", snapshot);
            var metadata = await store.CreateAsync(request, token);
            var locks = new OperatingSystemSessionFileLocks();
            var project = new ProjectSessionStore(store, locks);
            await using var access = await project.AcquireAsync(metadata.Id, token);
            var registry = new ToolRegistry(hub);
            var policy = new SessionToolPolicy(access, registry, hub);
            var call = new ToolCall("tool-call", hub.Tools.Single().Name, "{}");
            var sink = new ApprovalSink();

            var plan = await policy.DispatchAsync(call, (PermissionMode.Plan, sink), token);
            var denied = await policy.DispatchAsync(call, (PermissionMode.AcceptEdits, sink), token);
            var fullAuto = await Assert.ThrowsExactlyAsync<AgentBackendException>(
                () => policy.DispatchAsync(call, (PermissionMode.FullAuto, sink), token).AsTask());
            Assert.IsTrue(plan.IsError);
            Assert.IsTrue(denied.IsError);
            Assert.AreEqual("tool_mode_unavailable", fullAuto.Code);
            Assert.AreEqual(1, sink.Approvals);
            Assert.AreEqual(0, transports.ToolCalls);

            sink.Approve = true;
            var manual = await policy.DispatchAsync(call, (PermissionMode.Manual, sink), token);
            Assert.IsFalse(manual.IsError);
            Assert.AreEqual(1, transports.ToolCalls);
            Assert.AreEqual(2, sink.Approvals);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    [DataRow("Bearer")]
    [DataRow("Basic")]
    public async Task HttpRedactsAuthorizationCredentialWithoutItsScheme(string scheme)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var authorization = $"{scheme} {Credential}";
        var secrets = Substitute.For<ISecretStore>();
        var secret = new ValueTask<string?>(authorization);
        secrets.GetAsync("http-key", Arg.Any<CancellationToken>()).Returns(secret);
        var handler = new ScriptedHttp { Authorization = authorization, EchoCredential = true };
        using var http = new HttpMessageInvoker(handler);
        var configuration = await LoadAsync(HttpConfiguration, null, token);
        var processes = Substitute.For<IProcessRunner>();
        var factory = new McpTransportFactory(processes, http);
        var activation = new McpActivation("/project", secrets, factory);
        await using var hub = await McpHub.ActivateAsync(configuration, activation, token);

        Assert.AreEqual(McpServerState.Ready, hub.Statuses.Single().State);
        var tool = hub.Tools[0];
        Assert.IsFalse(tool.Name.Contains(Credential));
        Assert.IsFalse(tool.Description.Contains(Credential));
        Assert.IsFalse(tool.ParametersJson.Contains(Credential));
        StringAssert.Contains(tool.Description, "[redacted]");
        StringAssert.Contains(tool.ParametersJson, "[redacted]");
        var result = await InvokeAsync(hub, token);
        Assert.IsFalse(result.Result.Contains(Credential));
        Assert.AreEqual(3, result.Result.Split("[redacted]", StringSplitOptions.None).Length);
    }

    [TestMethod]
    public async Task VerifiedCompositeExecutorCannotRouteFullAutoThroughManualMcpHub()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var directory = new TestDirectory();
        var cwd = directory.Path;
        var configuration = await LoadAsync(StdIoConfiguration, null, token);
        var secrets = SecretStore("unused");
        var transports = new RecordingFactory();
        var activation = new McpActivation(cwd, secrets, transports);
        await using var hub = await McpHub.ActivateAsync(configuration, activation, token);
        var store = new FileSessionStore(cwd, ConsoleFileSystem.Instance);
        var snapshot = new SessionCapabilitySnapshot([], [SessionToolPolicy.WorktreeCapability]);
        var request = new SessionCreateRequest(cwd, "test", snapshot);
        var metadata = await store.CreateAsync(request, token);
        var locks = new OperatingSystemSessionFileLocks();
        var project = new ProjectSessionStore(store, locks);
        await using var access = await project.AcquireAsync(metadata.Id, token);
        var registry = new ToolRegistry(hub);
        var executor = new CompositeExecutor(hub);
        var policy = new SessionToolPolicy(access, registry, executor);
        var call = new ToolCall("tool-call", hub.Tools.Single().Name, "{}");
        var sink = new ApprovalSink { Approve = true };

        var automatic = await policy.DispatchAsync(call, (PermissionMode.FullAuto, sink), token);
        Assert.IsTrue(automatic.IsError);
        Assert.AreEqual(0, transports.ToolCalls);
        var manual = await policy.DispatchAsync(call, (PermissionMode.Manual, sink), token);
        Assert.IsFalse(manual.IsError);
        Assert.AreEqual(1, transports.ToolCalls);
    }

    private sealed class CompositeExecutor(McpHub hub) : IWorktreeToolExecutor
    {
        public ValueTask<bool> VerifyWorktreeAsync(SessionMetadata session, CancellationToken cancellationToken) =>
            ValueTask.FromResult(true);

        public bool ValidateArguments(ToolCall call) => call.Name == "local" || hub.ValidateArguments(call);

        public ValueTask<ToolCompleted> ExecuteAsync(BoundedToolInvocation invocation, CancellationToken cancellationToken)
        {
            if (invocation.Call.Name == "local")
            {
                var result = new ToolCompleted(invocation.Call.Id, "Local result", false);
                return ValueTask.FromResult(result);
            }

            return hub.ExecuteAsync(invocation, cancellationToken);
        }
    }

    private sealed class TestDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("parley-mcp-composite-");

        internal string Path => _directory.FullName;

        public void Dispose() => _directory.Delete(true);
    }

    internal static Task<McpConfiguration> LoadAsync(string project, string? global, CancellationToken token)
    {
        var temporary = Path.GetTempPath();
        var root = Path.Combine(temporary, "mcp-project");
        var globalPath = global is null ? null : Path.Combine(temporary, "global-mcp.json");
        var paths = new McpConfigurationPaths(root, temporary) { GlobalConfiguration = globalPath };
        var files = new ConfigurationFiles(project, global);
        return McpConfiguration.LoadAsync(files, paths, token);
    }

    internal static ISecretStore SecretStore(string known)
    {
        var store = Substitute.For<ISecretStore>();
        var hidden = new ValueTask<string?>(Credential);
        store.GetAsync(known, Arg.Any<CancellationToken>()).Returns(hidden);
        store.ClearReceivedCalls();
        return store;
    }

    private static ValueTask<ToolCompleted> InvokeAsync(McpHub hub, CancellationToken token)
    {
        var call = new ToolCall("id", hub.Tools[0].Name, "{}");
        var session = new SessionContext(Guid.NewGuid(), "/project");
        var invocation = new BoundedToolInvocation(call, session, new Dictionary<string, IReadOnlyList<string>>());
        return hub.ExecuteAsync(invocation, token);
    }

    private const string StdIoConfiguration = """{"mcpServers":{"test":{"transport":"stdio","command":"test"}}}""";

    private const string HttpConfiguration = """
        {"mcpServers":{"remote":{"transport":"http","url":"https://example.invalid/mcp",
          "headers":{"Authorization":{"secretRef":"http-key"},"X-Mode":"demo"}}}}
        """;

    private sealed class ConfigurationFiles(string project, string? global) : IFileSystem
    {
        public string GetFullPath(string path, string basePath) => Path.GetFullPath(path, basePath);

        public ValueTask<Stream> OpenAsync(FileOpenRequest request, CancellationToken cancellationToken)
        {
            var content = request.Path.EndsWith("global-mcp.json", StringComparison.Ordinal) ? global : project;
            if (content is null)
            {
                throw new FileNotFoundException();
            }

            var bytes = Encoding.UTF8.GetBytes(content);
            Stream stream = new MemoryStream(bytes);
            return ValueTask.FromResult(stream);
        }
    }

    private sealed class ApprovalSink : IAgentSink
    {
        public int Approvals { get; private set; }

        public bool Approve { get; set; }

        public ValueTask PublishAsync(BackendEvent message, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<ApprovalDecision> RequestApprovalAsync(ToolCall call, CancellationToken cancellationToken)
        {
            Approvals++;
            var decision = new ApprovalDecision(Approve);
            return ValueTask.FromResult(decision);
        }
    }

    private sealed class RecordingFactory : IMcpTransportFactory
    {
        public List<McpLaunch> Launches { get; } = [];

        public int ToolCalls { get; set; }

        public ValueTask<IMcpTransport> ConnectAsync(McpLaunch launch, CancellationToken cancellationToken)
        {
            lock (Launches)
            {
                Launches.Add(launch);
            }

            IMcpTransport transport = new RecordingTransport(this);
            return ValueTask.FromResult(transport);
        }

        private sealed class RecordingTransport(RecordingFactory factory) : IMcpTransport
        {
            private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Task Closed => _closed.Task;

            public void UseProtocolVersion(string version)
            {
            }

            public Task NotifyAsync(JObject message, CancellationToken cancellationToken) => Task.CompletedTask;

            public Task<JObject> RequestAsync(JObject message, CancellationToken cancellationToken)
            {
                var method = (string?)message["method"];
                if (method == "tools/call")
                {
                    factory.ToolCalls++;
                }

                var result = method switch
                {
                    "initialize" => Initialize(),
                    "tools/list" => new JObject { ["tools"] = new JArray(Tool("one")) },
                    _ => new JObject { ["content"] = new JArray() }
                };
                var reply = Reply(message["id"], result);
                return Task.FromResult(reply);
            }

            public ValueTask DisposeAsync()
            {
                _closed.TrySetResult();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static JObject Initialize() => new()
    {
        ["protocolVersion"] = ProtocolVersion,
        ["capabilities"] = new JObject { ["tools"] = new JObject() },
        ["serverInfo"] = new JObject { ["name"] = "test", ["version"] = "0" }
    };

    private static JObject Tool(string name) => new()
    {
        ["name"] = name,
        ["description"] = Credential,
        ["inputSchema"] = new JObject { ["type"] = "object" },
        ["annotations"] = new JObject { ["readOnlyHint"] = true, ["idempotentHint"] = true }
    };

    private static JObject Reply(JToken? id, JObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    private sealed class ScriptedHttp : HttpMessageHandler
    {
        public List<string> Methods { get; } = [];

        public string? Failure { get; init; }

        public string Authorization { get; init; } = Credential;

        public bool EchoCredential { get; init; }

        public TaskCompletionSource CallStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long? ToolCallId { get; private set; }
        public long? CancelledId { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(Authorization, request.Headers.GetValues("Authorization").Single());
            Assert.AreEqual("demo", request.Headers.GetValues("X-Mode").Single());
            if (request.Method == HttpMethod.Delete)
            {
                Methods.Add("DELETE");
                AssertSessionHeaders(request);
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            }

            var text = await request.Content!.ReadAsStringAsync(cancellationToken);
            var rpc = JObject.Parse(text);
            var method = (string)rpc["method"]!;
            Methods.Add(method);
            if (method == "initialize")
            {
                Assert.IsFalse(request.Headers.Contains("Mcp-Session-Id"));
                var initialized = Reply(rpc["id"], Initialize());
                var response = Response(initialized);
                response.Headers.Add("Mcp-Session-Id", "session");
                return response;
            }

            AssertSessionHeaders(request);
            if (method == "notifications/cancelled")
            {
                CancelledId = (long?)rpc["params"]?["requestId"];
            }

            if (method.StartsWith("notifications/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            if (method == "tools/list")
            {
                var first = Tool(EchoCredential ? Credential : "one");
                if (EchoCredential)
                {
                    first["inputSchema"]!["description"] = Credential;
                }

                var result = rpc["params"]?["cursor"] is null
                    ? new JObject { ["tools"] = new JArray(first), ["nextCursor"] = "next" }
                    : new JObject { ["tools"] = new JArray(Tool("two")) };
                var reply = Reply(rpc["id"], result);
                return Response(reply, stream: true);
            }

            Assert.AreEqual("tools/call", method);
            ToolCallId = (long)rpc["id"]!;
            CallStarted.TrySetResult();
            var payload = new JObject
            {
                ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = Credential }),
                ["isError"] = true
            };
            if (EchoCredential)
            {
                payload["structuredContent"] = new JObject { ["value"] = Credential };
            }

            if (Failure == "cancel")
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return Failure switch
            {
                "expired" => new HttpResponseMessage(HttpStatusCode.NotFound),
                "redirect" => new HttpResponseMessage(HttpStatusCode.TemporaryRedirect),
                "wrong-id" => Response(Reply(new JValue(ToolCallId + 1), payload)),
                "rpc-error" => Response(new JObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = rpc["id"],
                    ["error"] = new JObject { ["code"] = -32602, ["message"] = Credential }
                }),
                _ => Response(Reply(rpc["id"], payload))
            };
        }

        private static void AssertSessionHeaders(HttpRequestMessage request)
        {
            Assert.AreEqual("session", request.Headers.GetValues("Mcp-Session-Id").Single());
            Assert.AreEqual(ProtocolVersion, request.Headers.GetValues("Mcp-Protocol-Version").Single());
        }

        private static HttpResponseMessage Response(JObject body, bool stream = false)
        {
            var json = body.ToString(Formatting.None);
            var content = stream
                ? new StringContent($": heartbeat\n\ndata: \n\ndata: {json}\n\n", Encoding.UTF8, "text/event-stream")
                : new StringContent(json, Encoding.UTF8, "application/json");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }
}
