using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    internal sealed class JsonlSessionHistory
    {
        private const byte CommitMarker = 10;
        private const int BufferSize = 8192;

        private readonly IStorageFileSystem _files;

        public JsonlSessionHistory(IStorageFileSystem files) => _files = files;

        public async Task AppendAsync(string path, byte[] record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = new FileOpenRequest(path, FileMode.Open, FileAccess.ReadWrite);
            using var stream = await _files.OpenAsync(request, cancellationToken).ConfigureAwait(false);
            var committed = await FindCommittedLengthAsync(stream, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (committed != stream.Length)
            {
                stream.SetLength(committed);
            }

            stream.Position = committed;
            await stream.WriteAsync(record.AsMemory(), cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        public async IAsyncEnumerable<SessionHistoryEntry> ReadAsync(
            string path, long position, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = new FileOpenRequest(path, FileMode.Open, FileAccess.Read) { Share = FileShare.ReadWrite };
            using var stream = await _files.OpenAsync(request, cancellationToken).ConfigureAwait(false);
            var end = stream.Length;
            CheckPosition(stream, position, end);
            using var line = new MemoryStream();
            var buffer = new byte[BufferSize];
            while (position < end)
            {
                var length = (int)Math.Min(buffer.Length, end - position);
                var read = await stream.ReadAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    yield break;
                }

                var first = 0;
                for (var index = 0; index < read; index++)
                {
                    if (buffer[index] != CommitMarker)
                    {
                        continue;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    line.Write(buffer, first, index - first);
                    var bytes = line.ToArray();
                    var record = SessionJson.ReadRecord(bytes);
                    var entry = new SessionHistoryEntry(position + index + 1, record);
                    line.SetLength(0);
                    first = index + 1;
                    yield return entry;
                    cancellationToken.ThrowIfCancellationRequested();
                }

                line.Write(buffer, first, read - first);
                position += read;
            }
        }

        private static void CheckPosition(Stream stream, long position, long length)
        {
            if (position < 0 || position > length)
            {
                throw new ArgumentOutOfRangeException(nameof(position));
            }

            if (position == 0)
            {
                return;
            }

            stream.Position = position - 1;
            if (stream.ReadByte() != CommitMarker)
            {
                throw new ArgumentException("The position must follow a complete record.", nameof(position));
            }
        }

        private static async Task<long> FindCommittedLengthAsync(Stream stream, CancellationToken cancellationToken)
        {
            var end = stream.Length;
            if (end == 0)
            {
                return end;
            }

            stream.Position = end - 1;
            if (stream.ReadByte() == CommitMarker)
            {
                return end;
            }

            var buffer = new byte[BufferSize];
            while (end > 0)
            {
                var count = (int)Math.Min(end, buffer.Length);
                var start = end - count;
                stream.Position = start;
                var offset = 0;
                while (offset < count)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        throw new EndOfStreamException("Session history changed during append.");
                    }

                    offset += read;
                }

                var marker = Array.LastIndexOf(buffer, CommitMarker, count - 1, count);
                if (marker >= 0)
                {
                    return start + marker + 1;
                }

                end = start;
            }

            return 0;
        }
    }
}
