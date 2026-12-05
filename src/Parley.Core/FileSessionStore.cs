using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public sealed class FileSessionStore : ISessionStore
    {
        private const string MetadataFile = "meta.json";
        private const string HistoryFile = "messages.jsonl";
        private readonly string _directory;
        private readonly JsonlSessionHistory _history;

        internal IStorageFileSystem FileSystem { get; }

        internal string ProjectRoot { get; }

        public FileSessionStore(string projectRoot, IStorageFileSystem fileSystem)
        {
            FileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
            ProjectRoot = fileSystem.GetFullPath(projectRoot);
            _history = new JsonlSessionHistory(fileSystem);
            _directory = Path.Combine(ProjectRoot, ".parley", "sessions");
        }

        public ValueTask<SessionMetadata> CreateAsync(SessionCreateRequest request, CancellationToken cancellationToken)
        {
            var id = Guid.NewGuid();
            var metadata = new SessionMetadata(id, DateTimeOffset.UtcNow, request);
            return ImportAsync(metadata, Enumerable.Empty<SessionRecord>(), cancellationToken);
        }

        public async ValueTask<SessionMetadata> ImportAsync(
            SessionMetadata metadata, IEnumerable<SessionRecord> records, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (metadata.Id == Guid.Empty || metadata.CreatedAt == default || metadata.CreatedAt.Offset != TimeSpan.Zero ||
                !SessionJson.IsValid(metadata.Configuration))
            {
                throw new ArgumentException("A valid session ID, UTC creation time and configuration are required.", nameof(metadata));
            }

            var path = SessionPath(metadata.Id);
            var staging = $"{path}.creating-{Guid.NewGuid():N}";
            var metadataPath = Path.Combine(staging, MetadataFile);
            var historyPath = Path.Combine(staging, HistoryFile);
            var bytes = SessionJson.WriteMetadata(metadata);
            FileSystem.CreateDirectory(staging);
            try
            {
                await WriteAsync(metadataPath, bytes, cancellationToken).ConfigureAwait(false);
                await WriteHistoryAsync(historyPath, records, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                FileSystem.MoveDirectory(staging, path);
                return metadata;
            }
            finally
            {
                FileSystem.DeleteDirectoryTree(staging);
            }
        }

        private async ValueTask WriteHistoryAsync(string path, IEnumerable<SessionRecord> records, CancellationToken cancellationToken)
        {
            var request = new FileOpenRequest(path, FileMode.Create, FileAccess.Write);
            using var output = await FileSystem.OpenAsync(request, cancellationToken).ConfigureAwait(false);
            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bytes = SessionJson.WriteRecord(record);
                await output.WriteAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask<SessionMetadata> OpenAsync(Guid sessionId, CancellationToken cancellationToken)
        {
            var path = MetadataPath(sessionId);
            var request = new FileOpenRequest(path, FileMode.Open, FileAccess.Read);
            using var input = await FileSystem.OpenAsync(request, cancellationToken).ConfigureAwait(false);
            using var output = new MemoryStream();
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            var buffer = output.GetBuffer();
            var bytes = new ReadOnlyMemory<byte>(buffer, 0, (int)output.Length);
            return SessionJson.ReadMetadata(bytes, sessionId);
        }

        public async ValueTask AppendAsync(Guid sessionId, SessionRecord record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await OpenAsync(sessionId, cancellationToken).ConfigureAwait(false);
            var bytes = SessionJson.WriteRecord(record);
            var path = HistoryPath(sessionId);
            await _history.AppendAsync(path, bytes, cancellationToken).ConfigureAwait(false);
        }

        public async IAsyncEnumerable<SessionHistoryEntry> ReadHistoryAsync(
            Guid sessionId, long position = 0, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await OpenAsync(sessionId, cancellationToken).ConfigureAwait(false);
            var path = HistoryPath(sessionId);
            var entries = _history.ReadAsync(path, position, cancellationToken);
            await foreach (var entry in entries.ConfigureAwait(false))
            {
                yield return entry;
            }
        }

        private async ValueTask WriteAsync(string path, byte[] bytes, CancellationToken cancellationToken)
        {
            var request = new FileOpenRequest(path, FileMode.Create, FileAccess.Write);
            using var output = await FileSystem.OpenAsync(request, cancellationToken).ConfigureAwait(false);
            var content = bytes.AsMemory();
            await output.WriteAsync(content, cancellationToken).ConfigureAwait(false);
        }

        private string MetadataPath(Guid id) => Path.Combine(SessionPath(id), MetadataFile);

        private string HistoryPath(Guid id) => Path.Combine(SessionPath(id), HistoryFile);

        private string SessionPath(Guid id) => Path.Combine(_directory, id.ToString("D"));
    }
}
