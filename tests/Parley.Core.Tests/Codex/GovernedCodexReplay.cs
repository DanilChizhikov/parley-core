using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.Core.Codex;

namespace Parley.Core.Tests;

internal sealed class GovernedCodexReplay(
    CodexReplay process, ToolPolicyReplaySession stored, string threadId = GovernedCodexReplay.ThreadId) : IGovernedCodexRunner
{
    public const string ThreadId = "01a23efe-a777-7be3-9daf-a58ae1ae90ff";
    public string PathOnDisk => Path.Combine(stored.CodexHome, "sessions", $"rollout-2026-12-04T10-00-06-{threadId}.jsonl");

    public ValueTask<IRunningProcess> StartAsync(ProcessRequest request, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("A governed turn must use the governed runtime.");

    public ValueTask<string> GetProtectedHomeAsync(SessionMetadata session, CancellationToken cancellationToken) =>
        ValueTask.FromResult(stored.CodexHome);

    public ValueTask<IRunningProcess> StartGovernedAsync(ProcessRequest request, CancellationToken cancellationToken) =>
        process.StartAsync(request, cancellationToken);

    public string Line(int index)
    {
        var replay = CodexReplay.Load("governed");
        return replay[index].Replace("$THREAD", threadId, StringComparison.Ordinal)
            .Replace("$ROLLOUT", Escape(PathOnDisk), StringComparison.Ordinal)
            .Replace("$CWD", Escape(stored.Owner.Metadata.WorkingDirectory), StringComparison.Ordinal)
            .Replace("$HOME", Escape(stored.CodexHome), StringComparison.Ordinal);
    }

    public async Task<JsonObject> OpenAsync(bool resume, CancellationToken token)
    {
        await ExpectAsync("initialize", token);
        process.Send(Line(0));
        await ExpectAsync("initialized", token);
        await ExpectAsync("account/read", token);
        process.Send(Line(1));
        var request = await ExpectAsync(resume ? "thread/resume" : "thread/start", token);
        process.Send(Line(2));
        return request;
    }

    public async Task<JsonObject> ExpectAsync(string method, CancellationToken token)
    {
        var request = await process.ReceiveAsync(token);
        Assert.AreEqual(method, request["method"]!.GetValue<string>());
        return request;
    }

    public async Task PersistRolloutAsync(JsonNode tools)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathOnDisk)!);
        var payload = new JsonObject
        {
            ["id"] = threadId,
            ["cwd"] = stored.Owner.Metadata.WorkingDirectory,
            ["history_mode"] = "legacy",
            ["cli_version"] = "0.169.1",
            ["dynamic_tools"] = tools.DeepClone()
        };
        var record = new JsonObject { ["type"] = "session_meta", ["payload"] = payload };
        await File.WriteAllTextAsync(PathOnDisk, record.ToJsonString() + "\n");
    }

    private static string Escape(string value)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(value);
        return json[1..^1];
    }
}
