using System.Diagnostics;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using Parley.ConsoleHost;

namespace Parley.Core.Tests;

[TestClass]
public sealed class SessionOwnershipTests
{
    private DirectoryInfo _root = null!;
    private FileSessionStore _store = null!;
    private ProjectSessionStore _project = null!;

    [TestInitialize]
    public void Initialize()
    {
        _root = Directory.CreateTempSubdirectory("parley-ownership-");
        _store = new FileSessionStore(_root.FullName, ConsoleFileSystem.Instance);
        var locks = new OperatingSystemSessionFileLocks();
        _project = new ProjectSessionStore(_store, locks);
    }

    [TestCleanup]
    public void Cleanup() => _root.Delete(true);

    [TestMethod]
    public async Task ContendersReadHistoryAndOnlyTheWinningGenerationCanAppend()
    {
        var token = CancellationToken.None;
        var metadata = await CreateSessionAsync();
        var other = await CreateSessionAsync();
        var secondStorage = new FileSessionStore(_root.FullName, ConsoleFileSystem.Instance);
        var secondLocks = new OperatingSystemSessionFileLocks();
        var secondProject = new ProjectSessionStore(secondStorage, secondLocks);
        await using var owner = await _project.AcquireAsync(metadata.Id, token);
        await using var contender = await secondProject.AcquireAsync(metadata.Id, token);
        await using var differentSession = await secondProject.AcquireAsync(other.Id, token);
        var ownerBinding = owner.CreateBinding();
        var readerBinding = contender.CreateBinding();
        var record = new SessionRecord("text", Guid.NewGuid()) { Text = "committed" };

        owner.IsWritable.Should().BeTrue();
        contender.IsWritable.Should().BeFalse();
        differentSession.IsWritable.Should().BeFalse();
        differentSession.ActiveLease.Should().Be(owner.ActiveLease);
        await ownerBinding.Store.AppendAsync(metadata.Id, record, token);

        var history = Path.Combine(_root.FullName, ".parley", "sessions", metadata.Id.ToString("D"), "messages.jsonl");
        await File.AppendAllTextAsync(history, "interrupted", token);
        var before = await File.ReadAllBytesAsync(history, token);
        var records = await ReadAsync(contender);
        records.Should().BeEquivalentTo([record]);
        Func<Task> readerAppend = () => readerBinding.Store.AppendAsync(metadata.Id, record, token).AsTask();
        await readerAppend.Should().ThrowAsync<SessionOwnershipException>();
        var after = await File.ReadAllBytesAsync(history, token);
        after.Should().Equal(before);

        var expected = contender.ActiveLease!;
        await using var replacement = await secondProject.TakeoverAsync(expected, token);
        replacement.IsWritable.Should().BeTrue();
        replacement.ActiveLease.Should().NotBe(expected);
        Func<Task> oldAppend = () => ownerBinding.Store.AppendAsync(metadata.Id, record, token).AsTask();
        await oldAppend.Should().ThrowAsync<SessionOwnershipException>();
        owner.IsWritable.Should().BeFalse();
        await owner.DisposeAsync();
        await replacement.EnsureWritableAsync(token);

        await using var stale = await _project.TakeoverAsync(expected, token);
        stale.IsWritable.Should().BeFalse();
        stale.ActiveLease.Should().Be(replacement.ActiveLease);
        var replacementBinding = replacement.CreateBinding();
        await replacementBinding.Store.AppendAsync(metadata.Id, record, token);
        var repaired = await ReadAsync(contender);
        repaired.Should().BeEquivalentTo([record, record]);

        await replacement.DisposeAsync();
        await using var reacquired = await _project.AcquireAsync(metadata.Id, token);
        await using var staleAfterReacquiring = await secondProject.TakeoverAsync(expected, token);
        staleAfterReacquiring.IsWritable.Should().BeFalse();
        staleAfterReacquiring.ActiveLease.Should().Be(reacquired.ActiveLease);
    }

    [TestMethod]
    public async Task EffectAdmissionSerializesTakeoverAndRejectsStaleOrCancelledOwner()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var metadata = await CreateSessionAsync();
        var locks = new AdmissionProbeLocks();
        var other = new ProjectSessionStore(_store, locks);
        await using var owner = await _project.AcquireAsync(metadata.Id, token);
        Task<SessionAccess> takeover;
        using (await owner.AcquireEffectAdmissionAsync(token, token))
        {
            takeover = other.TakeoverAsync(owner.ActiveLease!, token).AsTask();
            await locks.Waiting.Task.WaitAsync(token);
            Assert.IsFalse(takeover.IsCompleted);
        }

        await using var replacement = await takeover.WaitAsync(token);
        Assert.IsTrue(replacement.IsWritable);
        await Assert.ThrowsExactlyAsync<SessionOwnershipException>(
            () => owner.AcquireEffectAdmissionAsync(token, token).AsTask());
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => replacement.AcquireEffectAdmissionAsync(cancelled.Token, token).AsTask());
        using var admission = await replacement.AcquireEffectAdmissionAsync(token, token);
    }

    private sealed class AdmissionProbeLocks : ISessionFileLocks
    {
        private readonly OperatingSystemSessionFileLocks _locks = new();

        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? TryAcquire(string path)
        {
            var gate = _locks.TryAcquire(path);
            if (gate is null && Path.GetFileName(path) == "session.lock")
            {
                Waiting.TrySetResult();
            }

            return gate;
        }
    }

    [TestMethod]
    public async Task ConcurrentAcquisitionsForDifferentSessionsHaveExactlyOneWinner()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var first = await CreateSessionAsync();
        var second = await CreateSessionAsync();
        var secondStorage = new FileSessionStore(_root.FullName, ConsoleFileSystem.Instance);
        var secondLocks = new OperatingSystemSessionFileLocks();
        var secondProject = new ProjectSessionStore(secondStorage, secondLocks);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstAcquisition = AcquireAsync(_project, first.Id);
        var secondAcquisition = AcquireAsync(secondProject, second.Id);
        start.SetResult();
        await using var firstAccess = await firstAcquisition;
        await using var secondAccess = await secondAcquisition;

        firstAccess.IsWritable.Should().NotBe(secondAccess.IsWritable);
        firstAccess.ActiveLease.Should().Be(secondAccess.ActiveLease);

        async Task<SessionAccess> AcquireAsync(ProjectSessionStore project, Guid id)
        {
            await start.Task.WaitAsync(token);
            return await project.AcquireAsync(id, token);
        }
    }

    [TestMethod]
    public async Task SessionScopedTurnsRunConcurrentlyAndTakeoverOnlyCancelsItsOwnTurn()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var request = CreateRequest() with { UseSessionScopedLease = true };
        var first = await _store.CreateAsync(request, token);
        var second = await _store.CreateAsync(request, token);
        var other = new ProjectSessionStore(_store, new OperatingSystemSessionFileLocks());
        await using var firstOwner = await _project.AcquireAsync(first.Id, token);
        await using var secondOwner = await other.AcquireAsync(second.Id, token);
        await using var reader = await other.AcquireAsync(first.Id, token);
        firstOwner.Metadata.Configuration.UseSessionScopedLease.Should().BeTrue();
        reader.IsWritable.Should().BeFalse();
        var firstBackend = new WaitingBackend();
        var secondBackend = new WaitingBackend();
        await using var firstSession = new AgentSession(firstBackend, Substitute.For<ISessionHost>(), firstOwner.CreateBinding());
        await using var secondSession = new AgentSession(secondBackend, Substitute.For<ISessionHost>(), secondOwner.CreateBinding());
        var firstTurn = new TurnRequest("first", first.CreateContext());
        var secondTurn = new TurnRequest("second", second.CreateContext());
        var firstWork = firstSession.RunTurnAsync(firstTurn, token);
        var secondWork = secondSession.RunTurnAsync(secondTurn, token);
        await Task.WhenAll(firstBackend.Entered.Task, secondBackend.Entered.Task).WaitAsync(token);

        await using var replacement = await other.TakeoverAsync(reader.ActiveLease!, token);
        await firstBackend.Cancelled.Task.WaitAsync(token);
        await secondOwner.EnsureWritableAsync(token);
        secondBackend.Cancelled.Task.IsCompleted.Should().BeFalse();
        secondSession.CancelTurn().Should().BeTrue();
        Func<Task> finishFirst = () => firstWork;
        await finishFirst.Should().ThrowAsync<SessionOwnershipException>();
        await secondWork.WaitAsync(token);
        replacement.IsWritable.Should().BeTrue();
    }

    [TestMethod]
    public async Task DifferentProjectRootsAcquireIndependently()
    {
        var token = CancellationToken.None;
        var root = _root.CreateSubdirectory("other-project");
        var storage = new FileSessionStore(root.FullName, ConsoleFileSystem.Instance);
        var locks = new OperatingSystemSessionFileLocks();
        var project = new ProjectSessionStore(storage, locks);
        var first = await CreateSessionAsync();
        var request = CreateRequest();
        var other = await storage.CreateAsync(request, token);

        await using var firstOwner = await _project.AcquireAsync(first.Id, token);
        await using var secondOwner = await project.AcquireAsync(other.Id, token);

        firstOwner.IsWritable.Should().BeTrue();
        secondOwner.IsWritable.Should().BeTrue();
    }

    [TestMethod]
    public async Task TakeoverWaitsForTheEntireInFlightAppend()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var locks = new MemoryLocks();
        var metadata = await CreateSessionAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var storage = Substitute.For<ISessionStore>();
        storage.OpenAsync(metadata.Id, Arg.Any<CancellationToken>()).Returns(metadata);
        storage.ReadHistoryAsync(metadata.Id, Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call => _store.ReadHistoryAsync(metadata.Id, call.Arg<long>(), call.Arg<CancellationToken>()));
        storage.AppendAsync(metadata.Id, Arg.Any<SessionRecord>(), Arg.Any<CancellationToken>())
            .Returns(call => WaitAndAppendAsync(new AppendRequest(call.Arg<SessionRecord>(), call.Arg<CancellationToken>()), metadata.Id, proceed.Task));
        var project = new ProjectSessionStore(_root.FullName, storage, locks, ConsoleFileSystem.Instance);
        await using var owner = await project.AcquireAsync(metadata.Id, token);
        var binding = owner.CreateBinding();
        var record = new SessionRecord("text", Guid.NewGuid()) { Text = "before takeover" };
        var append = binding.Store.AppendAsync(metadata.Id, record, token).AsTask();
        await entered.Task.WaitAsync(token);

        var takeover = project.TakeoverAsync(owner.ActiveLease!, token).AsTask();
        try
        {
            await locks.Contended.Task.WaitAsync(token);
            takeover.IsCompleted.Should().BeFalse();
        }
        finally
        {
            proceed.TrySetResult();
        }

        await append;
        await using var replacement = await takeover;
        replacement.IsWritable.Should().BeTrue();
        var history = await ReadAsync(replacement);
        history.Should().BeEquivalentTo([record]);

        async ValueTask WaitAndAppendAsync(AppendRequest operation, Guid id, Task barrier)
        {
            entered.TrySetResult();
            await barrier.WaitAsync(operation.Token);
            await _store.AppendAsync(id, operation.Record, operation.Token);
        }
    }

    [TestMethod]
    public async Task FailedPublicationAndCancelledWaitReleaseAllLocks()
    {
        var token = CancellationToken.None;
        var locks = new MemoryLocks();
        var metadata = await CreateSessionAsync();
        var project = new ProjectSessionStore(_root.FullName, _store, locks, ConsoleFileSystem.Instance);
        var leasePath = Path.Combine(_root.FullName, ".parley", "sessions", metadata.Id.ToString("D"), "lease");
        Directory.CreateDirectory(leasePath);
        Func<Task> blocked = () => project.AcquireAsync(metadata.Id, token).AsTask();
        await blocked.Should().ThrowAsync<IOException>();
        locks.HeldCount.Should().Be(0);
        Directory.Delete(leasePath);

        var gatePath = Path.Combine(_root.FullName, ".parley", "session.lock");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using (var gate = locks.TryAcquire(gatePath))
        using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
        {
            var wait = project.AcquireAsync(metadata.Id, cancellation.Token).AsTask();
            await locks.Contended.Task.WaitAsync(timeout.Token);
            cancellation.Cancel();
            Func<Task> waitForCancellation = () => wait;
            await waitForCancellation.Should().ThrowAsync<OperationCanceledException>();
            locks.HeldCount.Should().Be(1);
        }

        await using var acquired = await project.AcquireAsync(metadata.Id, token);
        acquired.IsWritable.Should().BeTrue();
    }

    [TestMethod]
    public async Task TakeoverCancelsAnIdleBackendWithoutAllowingItToFinishTheTranscript()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var metadata = await CreateSessionAsync();
        await using var owner = await _project.AcquireAsync(metadata.Id, token);
        var host = Substitute.For<ISessionHost>();
        var backend = new WaitingBackend();
        var binding = owner.CreateBinding();
        await using var session = new AgentSession(backend, host, binding);
        var context = metadata.CreateContext();
        var request = new TurnRequest("wait", context);

        var running = session.RunTurnAsync(request, token);
        await backend.Entered.Task.WaitAsync(token);
        await using var replacement = await _project.TakeoverAsync(owner.ActiveLease!, token);
        await backend.Cancelled.Task.WaitAsync(token);
        token.IsCancellationRequested.Should().BeFalse();
        Func<Task> finish = () => running;
        await finish.Should().ThrowAsync<SessionOwnershipException>();
        var history = await ReadAsync(replacement);
        history.Select(record => record.Kind).Should().Equal("turn_started");
    }

    [TestMethod]
    public async Task LiveChildBlocksOtherWritersAndKilledChildCanBeReclaimed()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var metadata = await CreateSessionAsync();
        var other = await CreateSessionAsync();
        using var child = StartInteractiveSession(metadata.Id);
        try
        {
            string? line;
            do
            {
                line = await child.StandardOutput.ReadLineAsync(token);
                if (line is null)
                {
                    var error = await child.StandardError.ReadToEndAsync(token);
                    Assert.Fail($"The child exited before acquiring a lease. {error}");
                }
            }
            while (!line!.StartsWith("Approval requested for ", StringComparison.Ordinal));

            await using var same = await _project.AcquireAsync(metadata.Id, token);
            await using var different = await _project.AcquireAsync(other.Id, token);
            same.IsWritable.Should().BeFalse();
            different.IsWritable.Should().BeFalse();
            different.ActiveLease.Should().Be(same.ActiveLease);

            var history = await ReadAsync(same);
            history.Select(record => record.Kind).Should().Contain("approval_requested");
            child.Kill();
            await child.WaitForExitAsync(token);
            child.HasExited.Should().BeTrue();

            while (true)
            {
                await using var recovered = await _project.AcquireAsync(metadata.Id, token);
                if (recovered.IsWritable)
                {
                    recovered.ActiveLease.Should().NotBe(same.ActiveLease);
                    break;
                }

                recovered.ActiveLease.Should().Be(same.ActiveLease);
                await Task.Delay(TimeSpan.FromMilliseconds(20), token);
            }
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private Process StartInteractiveSession(Guid id)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        var assembly = typeof(OperatingSystemSessionFileLocks).Assembly.Location;
        string[] arguments = [assembly, "session", "run", _root.FullName, id.ToString("D"), "--interactive", "wait"];
        for (var index = 0; index < arguments.Length; index++)
        {
            info.ArgumentList.Add(arguments[index]);
        }

        return Process.Start(info) ?? throw new InvalidOperationException("Could not start the console host.");
    }

    private ValueTask<SessionMetadata> CreateSessionAsync()
    {
        var request = CreateRequest();
        return _store.CreateAsync(request, CancellationToken.None);
    }

    private SessionCreateRequest CreateRequest()
    {
        var capabilities = new SessionCapabilitySnapshot([], []);
        return new SessionCreateRequest(_root.FullName, "reference", capabilities);
    }

    private static async Task<SessionRecord[]> ReadAsync(SessionAccess session)
    {
        var records = new List<SessionRecord>();
        await foreach (var entry in session.ReadHistoryAsync())
        {
            records.Add(entry.Record);
        }

        return records.ToArray();
    }

    private sealed record AppendRequest(SessionRecord Record, CancellationToken Token);

    private sealed class WaitingBackend : IAgentBackend
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RunTurnAsync(TurnRequest request, IAgentSink sink, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MemoryLocks : ISessionFileLocks
    {
        private readonly HashSet<string> _held = [];

        public TaskCompletionSource Contended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int HeldCount
        {
            get
            {
                lock (_held)
                {
                    return _held.Count;
                }
            }
        }

        public IDisposable? TryAcquire(string path)
        {
            lock (_held)
            {
                if (_held.Add(path))
                {
                    return new HeldLock(this, path);
                }

                Contended.TrySetResult();
                return null;
            }
        }

        private sealed class HeldLock(MemoryLocks owner, string path) : IDisposable
        {
            public void Dispose()
            {
                lock (owner._held)
                {
                    owner._held.Remove(path);
                }
            }
        }
    }
}
