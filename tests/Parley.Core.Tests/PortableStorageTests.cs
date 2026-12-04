using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;

namespace Parley.Core.Tests;

[TestClass]
public sealed class PortableStorageTests
{
    [TestMethod]
    public async Task VirtualProjectRepairsHistoryAndPreservesTakeoverAcrossStores()
    {
        var root = VirtualRoot();
        var files = new MemoryFileSystem();
        var locks = new MemoryLocks();
        var storage = new FileSessionStore(root, files);
        var project = new ProjectSessionStore(storage, locks);
        var configuration = CreateRequest(root);
        var metadata = await storage.CreateAsync(configuration, default);
        var id = metadata.Id;
        var path = Path.Combine(root, ".parley", "sessions", id.ToString("D"), "messages.jsonl");
        var turn = Guid.NewGuid();
        var first = new SessionRecord("text", turn) { Text = "first 🌍" };
        var next = new SessionRecord("text", turn) { Text = "second" };

        await using var owner = await project.AcquireAsync(id, default);
        var ownerStore = owner.CreateBinding().Store;
        await ownerStore.AppendAsync(id, first, default);
        var cursor = files.SimulateInterruptedWrite(path);

        var reopened = new FileSessionStore(root, files);
        var anotherHost = new ProjectSessionStore(reopened, locks);
        await using var reader = await anotherHost.AcquireAsync(id, default);
        Assert.IsFalse(reader.IsWritable);
        var retained = await ReadAsync(reader);
        Assert.AreEqual(first, retained.Single().Record);
        Assert.AreEqual(cursor, retained.Single().Position);

        await using var replacement = await anotherHost.TakeoverAsync(reader.ActiveLease!, default);
        await Assert.ThrowsExactlyAsync<SessionOwnershipException>(() => ownerStore.AppendAsync(id, next, default).AsTask());
        await owner.DisposeAsync();
        var replacementStore = replacement.CreateBinding().Store;
        await replacementStore.AppendAsync(id, next, default);
        var rest = await ReadAsync(replacement, cursor);
        Assert.AreEqual(next, rest.Single().Record);
        Assert.IsTrue(rest.Single().Position > cursor);

        var active = Path.Combine(root, ".parley", "active-session");
        Assert.AreEqual(id.ToString("D"), files.ReadAllText(active));
        await replacement.DisposeAsync();
        Assert.ThrowsExactly<FileNotFoundException>(() => files.ReadAllText(active));
    }

    [TestMethod]
    public async Task FailedStagingWriteCleansVirtualDirectoryAndCanBeRetried()
    {
        var root = VirtualRoot();
        var files = new MemoryFileSystem { FailOnFileName = "messages.jsonl" };
        var storage = new FileSessionStore(root, files);
        var request = CreateRequest(root);

        await Assert.ThrowsExactlyAsync<IOException>(() => storage.CreateAsync(request, default).AsTask());
        Assert.AreEqual(0, files.FileCount);
        files.FailOnFileName = null;
        var metadata = await storage.CreateAsync(request, default);
        var reopened = await storage.OpenAsync(metadata.Id, default);
        Assert.AreEqual(metadata.Id, reopened.Id);
        Assert.AreEqual(2, files.FileCount);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(@"\\server\share\project")]
    [DataRow(@"\\?\UNC\server\share\project")]
    public async Task PolicyChecksVirtualWorkingDirectoryAndRefusesInjectedLinks(string? networkProject)
    {
        if (networkProject is not null && !OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("UNC path parsing requires Windows.");
        }

        var root = networkProject ?? VirtualRoot();
        var volume = Path.GetPathRoot(root);
        var files = new MemoryFileSystem { VolumeWithoutAttributes = volume };
        files.CreateDirectory(root);
        var projectFiles = Path.Combine(root, "data");
        files.CreateDirectory(projectFiles);
        var linked = Path.Combine(projectFiles, "linked.txt");
        files.Links.Add(linked);
        var storage = new FileSessionStore(root, files);
        var locks = new MemoryLocks();
        var project = new ProjectSessionStore(storage, locks);
        var configuration = CreateRequest(root);
        var metadata = await storage.CreateAsync(configuration, default);
        await using var access = await project.AcquireAsync(metadata.Id, default);
        var provider = Substitute.For<IToolProvider>();
        var definition = new ToolDefinition("read", "Read a file.", "{\"type\":\"object\"}")
        {
            Effect = ToolEffect.Read,
            PathArguments = ["path"]
        };
        provider.Tools.Returns([definition]);
        var tools = new ToolRegistry(provider);
        var executor = Substitute.For<IBoundedToolExecutor>();
        executor.ValidateArguments(Arg.Any<ToolCall>()).Returns(true);
        var allowed = new ToolCompleted("expected", "read");
        var completion = ValueTask.FromResult(allowed);
        executor.ExecuteAsync(Arg.Any<BoundedToolInvocation>(), Arg.Any<CancellationToken>()).Returns(completion);
        var policy = new SessionToolPolicy(access, tools, executor);
        var sink = Substitute.For<IAgentSink>();
        var turn = (PermissionMode.AcceptEdits, sink);
        var call = new ToolCall("call", "read", "{\"path\":\"data/linked.txt\"}");

        var denied = await policy.DispatchAsync(call, turn, default);
        Assert.IsTrue(denied.IsError);
        Assert.AreEqual(0, executor.ReceivedCalls().Count());

        var safe = call with { ArgumentsJson = "{\"path\":\"data/new.txt\"}" };
        var result = await policy.DispatchAsync(safe, turn, default);
        Assert.IsFalse(result.IsError);
        Assert.AreEqual("read", result.Result);
    }

    private static string VirtualRoot()
    {
        var root = Path.GetPathRoot(AppContext.BaseDirectory)!;
        var name = $"virtual parley project {Guid.NewGuid():N}";
        return Path.Combine(root, name);
    }

    private static SessionCreateRequest CreateRequest(string root)
    {
        var capabilities = new SessionCapabilitySnapshot([], []);
        return new SessionCreateRequest(root, "reference", capabilities);
    }

    private static async Task<SessionHistoryEntry[]> ReadAsync(SessionAccess access, long position = 0)
    {
        var entries = new List<SessionHistoryEntry>();
        await foreach (var entry in access.ReadHistoryAsync(position))
        {
            entries.Add(entry);
        }

        return entries.ToArray();
    }

    private sealed class MemoryFileSystem : IStorageFileSystem
    {
        private readonly Dictionary<string, byte[]> _files = [];
        private readonly HashSet<string> _directories = [];

        public HashSet<string> Links { get; } = [];

        public string? FailOnFileName { get; set; }

        public string? VolumeWithoutAttributes { get; init; }

        public int FileCount => _files.Count;

        public StringComparison PathComparison => StringComparison.Ordinal;

        public string GetFullPath(string path) => path;

        public string NormalizeSystemAliases(string absolutePath) => absolutePath;

        public string GetFullPath(string path, string basePath) => Path.GetFullPath(path, basePath);

        public ValueTask<Stream> OpenAsync(FileOpenRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FailOnFileName == Path.GetFileName(request.Path))
            {
                throw new IOException("Injected file open failure.");
            }

            var bytes = request.Mode == FileMode.Create ? [] : ReadBytes(request.Path);
            var file = new MemoryFile(bytes);
            if (request.Access != FileAccess.Read)
            {
                file.Commit = content => _files[request.Path] = content;
            }

            return ValueTask.FromResult<Stream>(file);
        }

        public FileAttributes GetAttributes(string path)
        {
            if (path == VolumeWithoutAttributes)
            {
                throw new IOException("The volume root does not expose attributes.");
            }

            if (Links.Contains(path))
            {
                return FileAttributes.ReparsePoint;
            }

            if (_directories.Contains(path))
            {
                return FileAttributes.Directory;
            }

            if (_files.ContainsKey(path))
            {
                return FileAttributes.Normal;
            }

            throw new FileNotFoundException(null, path);
        }

        public void CreateDirectory(string path)
        {
            string? current = path;
            while (current is not null && _directories.Add(current))
            {
                current = Path.GetDirectoryName(current);
            }
        }

        public void MoveDirectory(string source, string destination)
        {
            var sourcePrefix = source + Path.DirectorySeparatorChar;
            var destinationPrefix = destination + Path.DirectorySeparatorChar;
            var children = EntriesUnder(sourcePrefix);
            for (var i = 0; i < children.Length; i++)
            {
                var path = children[i];
                var target = destinationPrefix + path[sourcePrefix.Length..];
                _files.Add(target, _files[path]);
            }

            DeleteDirectoryTree(source);
            CreateDirectory(destination);
        }

        public void DeleteDirectoryTree(string path)
        {
            var prefix = path + Path.DirectorySeparatorChar;
            var children = EntriesUnder(prefix);
            for (var i = 0; i < children.Length; i++)
            {
                _files.Remove(children[i]);
            }

            _directories.Remove(path);
        }

        public string ReadAllText(string path)
        {
            var bytes = ReadBytes(path);
            return Encoding.UTF8.GetString(bytes);
        }

        public void ReplaceFileAtomically(string path, ReadOnlyMemory<byte> content) => _files[path] = content.ToArray();

        public void DeleteFile(string path) => _files.Remove(path);

        public long SimulateInterruptedWrite(string path)
        {
            var committed = ReadBytes(path);
            _files[path] = [.. committed, .. "{\"version\":"u8];
            return committed.Length;
        }

        private string[] EntriesUnder(string prefix) =>
            _files.Keys.Where(path => path.StartsWith(prefix, StringComparison.Ordinal)).ToArray();

        private byte[] ReadBytes(string path) =>
            _files.TryGetValue(path, out var bytes) ? bytes : throw new FileNotFoundException(null, path);

        private sealed class MemoryFile : MemoryStream
        {
            public Action<byte[]>? Commit { get; set; }

            public MemoryFile(byte[] bytes)
            {
                Write(bytes);
                Position = 0;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && Commit is { } commit)
                {
                    Commit = null;
                    var bytes = ToArray();
                    commit(bytes);
                }

                base.Dispose(disposing);
            }
        }
    }

    private sealed class MemoryLocks : ISessionFileLocks
    {
        private readonly HashSet<string> _held = [];

        public IDisposable? TryAcquire(string path) => _held.Add(path) ? new Lease(this, path) : null;

        private sealed class Lease(MemoryLocks locks, string path) : IDisposable
        {
            public void Dispose() => locks._held.Remove(path);
        }
    }
}
