using System;
using System.Net;
using System.IO;
using System.Collections.Generic;
using Newtonsoft.Json;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using Parley.Core.PersonalDot;

namespace Parley.Core.Tests.PersonalDot;

[TestClass]
public sealed class DotHttpsRelayTests
{
    [TestMethod]
    public async Task ActualRequestAndReadUseOnlyExactHttpsEndpointAndCredentialHeader()
    {
        var fixture = new Fixture();
        var request = fixture.Submission.Request;
        var received = 0;
        using var handler = new Handler(async (message, token) =>
        {
            received++;
            Assert.AreEqual(HttpMethod.Post, message.Method);
            Assert.AreEqual("Bearer", message.Headers.Authorization!.Scheme);
            Assert.AreEqual("synthetic-token", message.Headers.Authorization.Parameter);
            Assert.AreEqual("application/json", message.Content!.Headers.ContentType!.MediaType);
            var text = await message.Content.ReadAsStringAsync(token);
            Assert.IsFalse(text.Contains("synthetic-token", StringComparison.Ordinal));
            Assert.IsFalse(text.Contains("credential-reference", StringComparison.Ordinal));
            var body = JObject.Parse(text);
            if (received == 1)
            {
                Assert.AreEqual("https://relay.invalid/custom/v1/requests", message.RequestUri!.AbsoluteUri);
                Assert.AreEqual(request.Prompt, (string?)body["prompt"]);
                Assert.AreEqual(request.Identity.AttemptId.ToString("D"), (string?)body["identity"]!["attemptId"]);
                return Response(message, fixture.Receipt());
            }
            Assert.AreEqual("https://relay.invalid/custom/v1/events/read", message.RequestUri!.AbsoluteUri);
            Assert.AreEqual(0L, (long)body["after"]!);
            return Response(message, fixture.Page(fixture.Reply(1)));
        });
        using var invoker = new HttpMessageInvoker(handler, false);
        using var transport = new DotHttpsRelayTransport(invoker, fixture.Secrets);
        var receipt = await transport.EnqueueAsync(fixture.Submission, default);
        Assert.AreEqual(request.Identity, receipt.Identity);
        var page = await transport.ReadEventsAsync(new DotPoll(fixture.Submission.Connection, fixture.Cursor), default);
        Assert.HasCount(1, page.Events);
        Assert.AreEqual(DotEventKind.Reply, page.Events[0].Kind);
        Assert.AreEqual("Exact reported text", page.Events[0].Text);
        Assert.AreEqual(2, received);
        Assert.AreEqual(2, fixture.Secrets.Reads);
    }

    [TestMethod]
    public async Task ConfiguredCustomBearerHeaderIsExclusiveAndBoundToExactHttpsRoutes()
    {
        var fixture = new Fixture();
        const string header = "Fixture-Relay-Authorization";
        var connection = fixture.Submission.Connection with { BearerHeaderName = header };
        using var handler = new Handler(async (message, token) =>
        {
            Assert.IsNull(message.Headers.Authorization);
            Assert.IsTrue(message.Headers.TryGetValues(header, out var values));
            CollectionAssert.AreEqual(new[] { "Bearer synthetic-token" }, System.Linq.Enumerable.ToArray(values!));
            Assert.AreEqual("relay.invalid", message.RequestUri!.Host);
            var body = await message.Content!.ReadAsStringAsync(token);
            Assert.IsFalse(body.Contains("synthetic-token", StringComparison.Ordinal));
            Assert.IsFalse(body.Contains(header, StringComparison.Ordinal));
            return Response(message, message.RequestUri.AbsolutePath.EndsWith("/requests", StringComparison.Ordinal) ? fixture.Receipt() : fixture.Page(fixture.Reply(1)));
        });
        using var invoker = new HttpMessageInvoker(handler, false);
        using var relay = new DotHttpsRelayTransport(invoker, fixture.Secrets);
        var receipt = await relay.EnqueueAsync(fixture.Submission with { Connection = connection }, default);
        Assert.AreEqual(fixture.Submission.Request.Identity, receipt.Identity);
        var page = await relay.ReadEventsAsync(new DotPoll(connection, fixture.Cursor), default);
        Assert.HasCount(1, page.Events);
        Assert.AreEqual(2, handler.Calls);
        Assert.AreEqual(2, fixture.Secrets.Reads);
    }

    [TestMethod]
    public async Task InvalidCustomBearerHeaderFailsBeforeVaultOrWireAndOldJsonDefaultsStandard()
    {
        var fixture = new Fixture();
        var wire = JObject.FromObject(fixture.Submission.Connection);
        wire.Remove(nameof(DotConnection.BearerHeaderName));
        var restored = wire.ToObject<DotConnection>();
        Assert.AreEqual("Authorization", restored!.BearerHeaderName);
        Assert.AreEqual(fixture.Submission.Connection, restored);
        using var handler = new Handler((message, _) => Task.FromResult(Response(message, fixture.Receipt())));
        using var invoker = new HttpMessageInvoker(handler, false);
        using var transport = new DotHttpsRelayTransport(invoker, fixture.Secrets);
        string[] invalid = ["Proxy-Authorization", "HOST", "Cookie", "X Authorization", "X\r\n-Authorization", "é-Authorization", "-Authorization", new string('x', 64) + "-Authorization"];
        for (var i = 0; i < invalid.Length; i++)
        {
            var connection = fixture.Submission.Connection with { BearerHeaderName = invalid[i] };
            await Failure(DotRelayFailure.InvalidInput, () => transport.EnqueueAsync(fixture.Submission with { Connection = connection }, default).AsTask());
            await Failure(DotRelayFailure.InvalidInput, () => transport.ReadEventsAsync(new DotPoll(connection, fixture.Cursor), default).AsTask());
        }
        Assert.AreEqual(0, fixture.Secrets.Reads);
        Assert.AreEqual(0, handler.Calls);
    }

    [TestMethod]
    public async Task RejectsUnsafeEndpointCredentialAndRedirectWithoutSendingAgain()
    {
        var fixture = new Fixture();
        using var handler = new Handler((message, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
        {
            RequestMessage = message,
            Headers = { Location = new Uri("https://foreign.invalid/secret") }
        }));
        using var invoker = new HttpMessageInvoker(handler, false);
        using var transport = new DotHttpsRelayTransport(invoker, fixture.Secrets);
        await Failure(DotRelayFailure.InvalidInput, () => transport.EnqueueAsync(fixture.Submission with
        {
            Connection = fixture.Submission.Connection with { RelayEndpoint = new Uri("http://relay.invalid/v1/") }
        }, default).AsTask());
        await Failure(DotRelayFailure.InvalidInput, () => transport.EnqueueAsync(fixture.Submission with
        {
            Connection = fixture.Submission.Connection with { RelayEndpoint = new Uri("https://user:password@relay.invalid/v1/") }
        }, default).AsTask());
        Assert.AreEqual(0, handler.Calls);
        fixture.Secrets.Value = "bad\r\nsecret";
        await Failure(DotRelayFailure.CredentialUnavailable, () => transport.EnqueueAsync(fixture.Submission, default).AsTask());
        Assert.AreEqual(0, handler.Calls);
        fixture.Secrets.Value = "synthetic-token";
        await Failure(DotRelayFailure.Transport, () => transport.EnqueueAsync(fixture.Submission, default).AsTask());
        Assert.AreEqual(1, handler.Calls);
    }

    [TestMethod]
    public async Task RejectsMalformedDuplicateMismatchedOrOversizedRelayResponsesWithoutRawDetails()
    {
        var fixture = new Fixture();
        var valid = fixture.Receipt();
        var badIdentity = JObject.Parse(valid);
        badIdentity["identity"]!["attemptId"] = Guid.NewGuid().ToString("D");
        string[] invalid =
        [
            "{\"version\":1,\"version\":1}",
            valid.Insert(valid.Length - 1, ","),
            valid.Replace("\"version\":1", "\"version\":\"1\"", StringComparison.Ordinal),
            valid.Insert(valid.Length - 1, ",\"unexpected\":\"secret-from-relay\""),
            badIdentity.ToString(),
            new string('x', 1024 * 1024 + 1)
        ];
        for (var i = 0; i < invalid.Length; i++)
        {
            var response = invalid[i];
            using var handler = new Handler((message, _) => Task.FromResult(Response(message, response)));
            using var invoker = new HttpMessageInvoker(handler, false);
            using var transport = new DotHttpsRelayTransport(invoker, fixture.Secrets);
            var error = await Failure(DotRelayFailure.InvalidResponse, () => transport.EnqueueAsync(fixture.Submission, default).AsTask());
            Assert.IsFalse(error.ToString().Contains("secret-from-relay", StringComparison.Ordinal));
            Assert.AreEqual(1, handler.Calls);
        }
    }

    [TestMethod]
    public async Task ActualCallerCancellationAfterSecretLookupPreventsWireAndAfterWirePreventsResult()
    {
        var fixture = new Fixture();
        using var canceled = new CancellationTokenSource();
        fixture.Secrets.AfterRead = canceled.Cancel;
        using var handler = new Handler((message, _) => Task.FromResult(Response(message, fixture.Receipt())));
        using var invoker = new HttpMessageInvoker(handler, false);
        using var transport = new DotHttpsRelayTransport(invoker, fixture.Secrets);
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => transport.EnqueueAsync(fixture.Submission, canceled.Token).AsTask());
        Assert.AreEqual(0, handler.Calls);
        using var late = new CancellationTokenSource();
        fixture.Secrets.AfterRead = null;
        using var lateHandler = new Handler((message, _) => { late.Cancel(); return Task.FromResult(Response(message, fixture.Receipt())); });
        using var lateInvoker = new HttpMessageInvoker(lateHandler, false);
        using var lateTransport = new DotHttpsRelayTransport(lateInvoker, fixture.Secrets);
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => lateTransport.EnqueueAsync(fixture.Submission, late.Token).AsTask());
        Assert.AreEqual(1, lateHandler.Calls);
    }

    [TestMethod]
    public async Task EventWireRejectsWrongScopeSequenceAndMalformedReport()
    {
        var fixture = new Fixture();
        var wrongScope = fixture.Reply(1);
        wrongScope["identity"]!["scope"]!["generation"] = Guid.NewGuid().ToString("D");
        var duplicate = fixture.Reply(2);
        duplicate["eventId"] = (string?)wrongScope["eventId"];
        var root = Guid.NewGuid();
        var malformed = fixture.Reply(1);
        malformed["kind"] = "report";
        malformed.Remove("text");
        malformed["nodes"] = new JArray(new JObject { ["id"] = root.ToString("D"), ["parentId"] = root.ToString("D"), ["label"] = "bad", ["status"] = "running" });
        string[] invalid = [fixture.Page(wrongScope), fixture.Page(fixture.Reply(2)), fixture.Page(malformed), fixture.Page(wrongScope, duplicate), fixture.Page(fixture.Reply(1)).Replace("Exact reported text", "\\uD800", StringComparison.Ordinal)];
        for (var i = 0; i < invalid.Length; i++)
        {
            var response = invalid[i];
            using var handler = new Handler((message, _) => Task.FromResult(Response(message, response)));
            using var invoker = new HttpMessageInvoker(handler, false);
            using var transport = new DotHttpsRelayTransport(invoker, fixture.Secrets);
            await Failure(DotRelayFailure.InvalidResponse, () => transport.ReadEventsAsync(new DotPoll(fixture.Submission.Connection, fixture.Cursor), default).AsTask());
        }
    }

    [TestMethod]
    public async Task ActualHttpsCoordinatorPersistsUncertainBeforeWireAndReopensWithoutResend()
    {
        var fixture = new Fixture();
        var directory = Directory.CreateTempSubdirectory("parley-dot-fixture-");
        try
        {
            var file = Path.Combine(directory.FullName, "workspace.json");
            var initial = DotWorkspaceState.Create(fixture.Cursor.Scope, fixture.Submission.Connection);
            File.WriteAllText(file, JsonConvert.SerializeObject(new FileStore.SavedFile(initial, [])));
            using var gate = new SemaphoreSlim(1);
            var store = new FileStore(file, gate);
            using var handler = new Handler((message, _) =>
            {
                var state = FileStore.Read(file);
                Assert.AreEqual(DotDeliveryState.Uncertain, state.Current!.State);
                Assert.AreEqual(fixture.Submission.Request.Identity, state.Current.Request.Identity);
                if (message.RequestUri!.AbsolutePath.EndsWith("/requests", StringComparison.Ordinal))
                    throw new HttpRequestException("synthetic uncertain transport");
                return Task.FromResult(Response(message, fixture.Page(fixture.Reply(1))));
            });
            using var invoker = new HttpMessageInvoker(handler, false);
            using var transport = new DotHttpsRelayTransport(invoker, fixture.Secrets);
            await Failure(DotRelayFailure.Uncertain, () => new DotWorkspace(store, transport).SendAsync(fixture.Submission, default).AsTask());
            var reopened = new DotWorkspace(new FileStore(file, gate), transport);
            await Failure(DotRelayFailure.Busy, () => reopened.SendAsync(fixture.Submission, default).AsTask());
            Assert.AreEqual(1, handler.Calls);
            var result = await reopened.RefreshAsync(new DotPoll(fixture.Submission.Connection, fixture.Cursor), default);
            Assert.AreEqual(DotDeliveryState.ReplyReceived, result.Current!.State);
            Assert.IsNull(result.Current.Receipt);
            var persisted = FileStore.Read(file);
            Assert.AreEqual(result.Revision, persisted.Revision);
            Assert.AreEqual(result.Cursor, persisted.Cursor);
            Assert.AreEqual("Exact reported text", persisted.Events[0].Text);
            Assert.AreEqual(2, handler.Calls);
            var compact = await reopened.ArchiveAsync(new DotArchiveRequest(new DotPoll(fixture.Submission.Connection, persisted.Cursor), 1), default);
            var restored = FileStore.ReadEnvelope(file);
            Assert.AreEqual(compact.Cursor, restored.State.Cursor);
            Assert.AreEqual(0, restored.State.Events.Count);
            Assert.AreEqual(persisted.Events[0], restored.State.Current!.Reply);
            Assert.AreEqual(persisted.Events[0], restored.Archived[0]);
        }
        finally { directory.Delete(true); }
    }

    private static HttpResponseMessage Response(HttpRequestMessage request, string json) => new(HttpStatusCode.OK)
    {
        RequestMessage = request, Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static async Task<DotRelayException> Failure(DotRelayFailure expected, Func<Task> operation)
    {
        var error = await Assert.ThrowsExactlyAsync<DotRelayException>(operation);
        Assert.AreEqual(expected, error.Failure);
        return error;
    }

    private sealed class Fixture
    {
        private readonly DotScope _scope = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        public Fixture() => Submission = new(new DotConnection(_scope.ConnectionRevision, new Uri("https://relay.invalid/custom/v1/"), "credential-reference"),
            new DotRequest(new DotIdentity(_scope, Guid.NewGuid(), Guid.NewGuid()), "Synthetic prompt"));
        public DotSubmission Submission { get; }
        public DotCursor Cursor => new(_scope, 0);
        public Secrets Secrets { get; } = new();
        private JObject Scope() => new() { ["conversationId"] = _scope.ConversationId.ToString("D"), ["connectionRevision"] = _scope.ConnectionRevision.ToString("D"), ["generation"] = _scope.Generation.ToString("D") };
        private JObject Identity() => new() { ["scope"] = Scope(), ["requestId"] = Submission.Request.Identity.RequestId.ToString("D"), ["attemptId"] = Submission.Request.Identity.AttemptId.ToString("D") };
        public string Receipt() => new JObject { ["version"] = 1, ["identity"] = Identity(), ["receiptId"] = Guid.NewGuid().ToString("D") }.ToString(Newtonsoft.Json.Formatting.None);
        public JObject Reply(long sequence) => new() { ["identity"] = Identity(), ["eventId"] = Guid.NewGuid().ToString("D"), ["sequence"] = sequence, ["kind"] = "reply", ["text"] = "Exact reported text" };
        public string Page(params JObject[] events) => new JObject { ["version"] = 1, ["scope"] = Scope(), ["after"] = 0, ["events"] = new JArray(events) }.ToString(Newtonsoft.Json.Formatting.None);
    }

    private sealed class FileStore(string path, SemaphoreSlim gate) : IDotWorkspaceStore
    {
        public sealed record SavedFile(DotWorkspaceState State, List<DotEvent> Archived);
        public static SavedFile ReadEnvelope(string path) => JsonConvert.DeserializeObject<SavedFile>(File.ReadAllText(path))!;
        public static DotWorkspaceState Read(string path) => ReadEnvelope(path).State;
        public async ValueTask<IDotWorkspaceLease> OpenAsync(DotScope scope, CancellationToken token)
        {
            await gate.WaitAsync(token);
            return new Lease(path, gate);
        }
        private sealed class Lease(string path, SemaphoreSlim gate) : IDotWorkspaceLease
        {
            public ValueTask<DotWorkspaceState> ReadAsync(CancellationToken token) => ValueTask.FromResult(Read(path));
            public ValueTask<bool> CompareExchangeAsync(DotWorkspaceChange change, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                var current = ReadEnvelope(path);
                if (current.State.Revision != change.ExpectedRevision) return ValueTask.FromResult(false);
                Save(current with { State = change.Next });
                return ValueTask.FromResult(true);
            }
            public ValueTask<bool> ContainsArchivedEventAsync(Guid eventId, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                return ValueTask.FromResult(ReadEnvelope(path).Archived.Exists(item => item.EventId == eventId));
            }
            public ValueTask<bool> ArchiveAsync(DotWorkspaceArchive archive, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                var current = ReadEnvelope(path);
                if (current.State.Revision != archive.Change.ExpectedRevision) return ValueTask.FromResult(false);
                current.Archived.AddRange(archive.Prefix);
                Save(current with { State = archive.Change.Next });
                return ValueTask.FromResult(true);
            }
            private void Save(SavedFile snapshot)
            {
                var staged = path + ".pending";
                File.WriteAllText(staged, JsonConvert.SerializeObject(snapshot));
                File.Move(staged, path, true);
            }
            public ValueTask DisposeAsync() { gate.Release(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { Calls++; return send(request, token); }
    }

    private sealed class Secrets : ISecretStore
    {
        public int Reads { get; private set; }
        public string? Value { get; set; } = "synthetic-token";
        public Action? AfterRead { get; set; }
        public ValueTask<string?> GetAsync(string key, CancellationToken token)
        {
            Assert.AreEqual("credential-reference", key);
            Reads++;
            AfterRead?.Invoke();
            return ValueTask.FromResult(Value);
        }
        public ValueTask SetAsync(string key, string value, CancellationToken token) => throw new NotSupportedException();
        public ValueTask DeleteAsync(string key, CancellationToken token) => throw new NotSupportedException();
    }
}
