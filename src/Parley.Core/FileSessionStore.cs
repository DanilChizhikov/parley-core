using System;
using System.Collections.Generic;
using System.IO;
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

        public FileSessionStore(string projectRoot)
        {
            ProjectRoot = Path.GetFullPath(projectRoot);
            _directory = Path.Combine(ProjectRoot, ".parley", "sessions");
        }

        internal string ProjectRoot { get; }

        public async ValueTask<SessionMetadata> CreateAsync(SessionCreateRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!SessionJson.IsValid(request))
            {
                throw new ArgumentException("Working directory, backend and capabilities are required.", nameof(request));
            }

            var id = Guid.NewGuid();
            var metadata = new SessionMetadata(id, DateTimeOffset.UtcNow, request);
            var path = SessionPath(id);
            var staging = path + ".creating";
            var metadataPath = Path.Combine(staging, MetadataFile);
            var historyPath = Path.Combine(staging, HistoryFile);
            var bytes = SessionJson.WriteMetadata(metadata);
            Directory.CreateDirectory(staging);
            try
            {
                await File.WriteAllBytesAsync(metadataPath, bytes, cancellationToken).ConfigureAwait(false);
                await File.WriteAllBytesAsync(historyPath, Array.Empty<byte>(), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(staging, path);
                return metadata;
            }
            finally
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, true);
                }
            }
        }

        public async ValueTask<SessionMetadata> OpenAsync(Guid sessionId, CancellationToken cancellationToken)
        {
            var path = MetadataPath(sessionId);
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            return SessionJson.ReadMetadata(bytes, sessionId);
        }

        public async ValueTask AppendAsync(Guid sessionId, SessionRecord record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await OpenAsync(sessionId, cancellationToken).ConfigureAwait(false);
            var bytes = SessionJson.WriteRecord(record);
            var path = HistoryPath(sessionId);
            await JsonlSessionHistory.AppendAsync(path, bytes, cancellationToken).ConfigureAwait(false);
        }

        public async IAsyncEnumerable<SessionHistoryEntry> ReadHistoryAsync(
            Guid sessionId, long position = 0, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await OpenAsync(sessionId, cancellationToken).ConfigureAwait(false);
            var path = HistoryPath(sessionId);
            var entries = JsonlSessionHistory.ReadAsync(path, position, cancellationToken);
            await foreach (var entry in entries.ConfigureAwait(false))
            {
                yield return entry;
            }
        }

        private string MetadataPath(Guid id) => Path.Combine(SessionPath(id), MetadataFile);

        private string HistoryPath(Guid id) => Path.Combine(SessionPath(id), HistoryFile);

        private string SessionPath(Guid id) => Path.Combine(_directory, id.ToString("D"));
    }
}
