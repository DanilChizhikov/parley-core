using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using Parley.Core.Codex;

namespace Parley.Core.Tests;

[TestClass]
public sealed class CodexEmbeddedNativePermissionTests
{
    [TestMethod]
    [DataRow("workspace-write", "workspaceWrite", false)]
    [DataRow("read-only", "readOnly", false)]
    [DataRow("danger-full-access", "dangerFullAccess", true)]
    public async Task PreservesNativeNeverAndAvoidsTrustMutation(string configured, string active, bool narrowed)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var process = new CodexReplay();
        var sink = Substitute.For<IAgentSink>();
        var options = new CodexOptions { UseEmbeddedNativePermissions = true };
        await using var backend = new CodexBackend(process, options);
        var running = backend.RunTurnAsync(Request(), sink, token);
        var config = $$$$"""{"id":3,"result":{"config":{"sandbox_mode":"{{{{configured}}}}","approval_policy":"never"}}}""";
        await OpenThreadAsync(process, config, token);
        var response = $$$$"""{"id":4,"result":{"thread":{"id":"thread-example","cwd":{{{{JsonSerializer.Serialize(ProjectDirectory())}}}}},"sandbox":{"type":"{{{{active}}}}"},"approvalPolicy":"never"}}""";
        process.Send(response);
        var start = await ExpectAsync(process, "turn/start", token);
        var parameters = start["params"]!;
        Assert.AreEqual("never", parameters["approvalPolicy"]!.GetValue<string>());
        Assert.AreEqual("user", parameters["approvalsReviewer"]!.GetValue<string>());
        Assert.IsNull(parameters["cwd"]);
        if (narrowed)
        {
            var sandbox = parameters["sandboxPolicy"]!;
            Assert.AreEqual("workspaceWrite", sandbox["type"]!.GetValue<string>());
            Assert.AreEqual(ProjectDirectory(), sandbox["writableRoots"]![0]!.GetValue<string>());
            Assert.AreEqual(1, sandbox["writableRoots"]!.AsArray().Count);
            Assert.IsFalse(sandbox["networkAccess"]!.GetValue<bool>());
            Assert.IsTrue(sandbox["excludeTmpdirEnvVar"]!.GetValue<bool>());
            Assert.IsTrue(sandbox["excludeSlashTmp"]!.GetValue<bool>());
        }
        else
        {
            Assert.IsNull(parameters["sandboxPolicy"]);
        }

        process.Send("""{"id":5,"result":{"turn":{"id":"turn-example","status":"inProgress"}}}""");
        process.Send("""{"id":10,"method":"item/commandExecution/requestApproval","params":{"threadId":"thread-example","turnId":"turn-example","itemId":"cmd","command":"pwd"}}""");
        var denied = await process.ReceiveAsync(token);
        Assert.AreEqual("decline", denied["result"]!["decision"]!.GetValue<string>());
        process.Send("""{"method":"turn/completed","params":{"threadId":"thread-example","turn":{"id":"turn-example","status":"completed"}}}""");
        await running.WaitAsync(token);
        _ = sink.DidNotReceiveWithAnyArgs().RequestApprovalAsync(default!, default);
        Assert.IsTrue(process.Disposed);
    }

    [TestMethod]
    [DataRow("read-only", "workspaceWrite")]
    [DataRow("workspace-write", "externalSandbox")]
    [DataRow("unknown", "workspaceWrite")]
    public async Task RefusesUnknownAndWeakerNativeSandbox(string configured, string active)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var process = new CodexReplay();
        var sink = Substitute.For<IAgentSink>();
        var options = new CodexOptions { UseEmbeddedNativePermissions = true };
        await using var backend = new CodexBackend(process, options);
        var running = backend.RunTurnAsync(Request(), sink, token);
        var config = $$$$"""{"id":3,"result":{"config":{"sandbox_mode":"{{{{configured}}}}","approval_policy":"on-request"}}}""";
        await OpenThreadAsync(process, config, token);
        process.Send($$$$"""{"id":4,"result":{"thread":{"id":"thread-example","cwd":{{{{JsonSerializer.Serialize(ProjectDirectory())}}}}},"sandbox":{"type":"{{{{active}}}}"},"approvalPolicy":"on-request"}}""");
        var error = await Assert.ThrowsExactlyAsync<AgentBackendException>(() => running.WaitAsync(token));
        Assert.AreEqual("codex_embedded_native_policy_unsupported", error.Code);
        Assert.IsFalse(process.HasPendingRequest());
        Assert.IsTrue(process.Disposed);
    }

    [TestMethod]
    [DataRow("match", "absent")]
    [DataRow("absent", "match")]
    [DataRow("match", "match")]
    public async Task KeepsNativeOnRequestAndForwardsExplicitHumanApproval(string nested, string outer)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var process = new CodexReplay();
        var sink = Substitute.For<IAgentSink>();
        sink.RequestApprovalAsync(Arg.Any<ToolCall>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<ApprovalDecision>(new ApprovalDecision(true)));
        var options = new CodexOptions { UseEmbeddedNativePermissions = true };
        await using var backend = new CodexBackend(process, options);
        var running = backend.RunTurnAsync(Request(), sink, token);
        await OpenThreadAsync(process, """{"id":3,"result":{"config":{"sandbox_mode":"workspace-write","approval_policy":"on-request"}}}""", token);
        process.Send(ThreadResponse(nested, outer, "on-request"));
        var start = await ExpectAsync(process, "turn/start", token);
        Assert.AreEqual("on-request", start["params"]!["approvalPolicy"]!.GetValue<string>());
        Assert.IsNull(start["params"]!["sandboxPolicy"]);
        process.Send("""{"id":5,"result":{"turn":{"id":"turn-example","status":"inProgress"}}}""");
        process.Send("""{"id":10,"method":"item/commandExecution/requestApproval","params":{"threadId":"thread-example","turnId":"turn-example","itemId":"cmd","command":"pwd"}}""");
        var accepted = await process.ReceiveAsync(token);
        Assert.AreEqual("accept", accepted["result"]!["decision"]!.GetValue<string>());
        process.Send("""{"method":"turn/completed","params":{"threadId":"thread-example","turn":{"id":"turn-example","status":"completed"}}}""");
        await running.WaitAsync(token);
        _ = sink.Received(1).RequestApprovalAsync(Arg.Any<ToolCall>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    [DataRow("absent", "absent", "on-request")]
    [DataRow("match", "other", "on-request")]
    [DataRow("other", "match", "on-request")]
    [DataRow("null", "match", "on-request")]
    [DataRow("match", "null", "on-request")]
    [DataRow("match", "match", "absent")]
    [DataRow("match", "match", "null")]
    [DataRow("match", "match", "unknown")]
    public async Task RefusesUnverifiedEffectiveDirectoryOrApproval(string nested, string outer, string approval)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var process = new CodexReplay();
        var sink = Substitute.For<IAgentSink>();
        var options = new CodexOptions { UseEmbeddedNativePermissions = true };
        await using var backend = new CodexBackend(process, options);
        var running = backend.RunTurnAsync(Request(), sink, token);
        await OpenThreadAsync(process, """{"id":3,"result":{"config":{"sandbox_mode":"workspace-write","approval_policy":"on-request"}}}""", token);
        process.Send(ThreadResponse(nested, outer, approval));
        var error = await Assert.ThrowsExactlyAsync<AgentBackendException>(() => running.WaitAsync(token));
        Assert.AreEqual("codex_embedded_native_policy_unsupported", error.Code);
        Assert.IsFalse(process.HasPendingRequest());
        Assert.IsTrue(process.Disposed);
    }

    private static string ThreadResponse(string nested, string outer, string approval)
    {
        var thread = new JsonObject { ["id"] = "thread-example" };
        var result = new JsonObject
        {
            ["thread"] = thread,
            ["sandbox"] = new JsonObject { ["type"] = "workspaceWrite" }
        };
        AddDirectory(thread, nested);
        AddDirectory(result, outer);
        if (approval != "absent")
            result["approvalPolicy"] = approval == "null" ? null : approval;
        var response = new JsonObject { ["id"] = 4, ["result"] = result };
        return response.ToJsonString();
    }

    private static void AddDirectory(JsonObject location, string state)
    {
        if (state == "absent")
            return;
        location["cwd"] = state switch
        {
            "match" => ProjectDirectory(),
            "other" => ProjectDirectory() + "-other",
            _ => null
        };
    }

    [TestMethod]
    public async Task RefusesResumeBeforeStartingProcess()
    {
        var process = new CodexReplay();
        var sink = Substitute.For<IAgentSink>();
        var options = new CodexOptions { UseEmbeddedNativePermissions = true };
        await using var backend = new CodexBackend(process, options);
        var context = new SessionContext(Guid.NewGuid(), ProjectDirectory(), "existing");
        var request = new TurnRequest("example", context);
        var error = await Assert.ThrowsExactlyAsync<AgentBackendException>(
            () => backend.RunTurnAsync(request, sink, CancellationToken.None));
        Assert.AreEqual("codex_embedded_request_unsupported", error.Code);
        Assert.IsNull(process.Request);
    }

    private static async Task OpenThreadAsync(CodexReplay process, string config, CancellationToken token)
    {
        await ExpectAsync(process, "initialize", token);
        process.Send("""{"id":1,"result":{}}""");
        await ExpectAsync(process, "initialized", token);
        await ExpectAsync(process, "account/read", token);
        process.Send("""{"id":2,"result":{"requiresOpenaiAuth":false}}""");
        var read = await ExpectAsync(process, "config/read", token);
        Assert.AreEqual(ProjectDirectory(), read["params"]!["cwd"]!.GetValue<string>());
        Assert.IsFalse(read["params"]!["includeLayers"]!.GetValue<bool>());
        process.Send(config);
        var start = await ExpectAsync(process, "thread/start", token);
        Assert.AreEqual(0, start["params"]!.AsObject().Count);
        CollectionAssert.AreEqual(new[] { "app-server", "-c", "approvals_reviewer=\"user\"" },
            process.Request!.Arguments.ToArray());
    }

    private static async Task<JsonObject> ExpectAsync(CodexReplay process, string method, CancellationToken token)
    {
        var message = await process.ReceiveAsync(token);
        Assert.AreEqual(method, message["method"]!.GetValue<string>());
        return message;
    }

    private static TurnRequest Request() => new("example", new SessionContext(Guid.NewGuid(), ProjectDirectory()));

    private static string ProjectDirectory() => Path.Combine(Path.GetPathRoot(Environment.CurrentDirectory)!, "embedded-project");
}
