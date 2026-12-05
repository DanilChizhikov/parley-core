using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.Mcp
{
    internal sealed class McpTextReader : IDisposable
    {
        private readonly StreamReader _reader;
        private readonly char[] _buffer = new char[4096];
        private int _offset;
        private int _count;
        private bool _skipLineFeed;

        internal McpTextReader(Stream stream)
        {
            _reader = new StreamReader(stream, Encoding.UTF8);
        }

        public void Dispose() => _reader.Dispose();

        internal async Task<string> ReadToEndAsync(CancellationToken token)
        {
            var text = new StringBuilder();
            var buffer = _buffer.AsMemory();
            while (true)
            {
                var count = await _reader.ReadAsync(buffer, token).ConfigureAwait(false);
                if (count == 0)
                {
                    return text.ToString();
                }

                Append(text, 0, count);
            }
        }

        internal async Task<string?> ReadLineAsync(CancellationToken token)
        {
            var line = new StringBuilder();
            while (true)
            {
                if (_offset == _count)
                {
                    var buffer = _buffer.AsMemory();
                    _count = await _reader.ReadAsync(buffer, token).ConfigureAwait(false);
                    _offset = 0;
                    if (_count == 0)
                    {
                        return line.Length == 0 ? null : line.ToString();
                    }
                }

                if (_skipLineFeed)
                {
                    _skipLineFeed = false;
                    if (_buffer[_offset] == '\n')
                    {
                        _offset++;
                        continue;
                    }
                }

                var end = _offset;
                while (end < _count && _buffer[end] is not ('\r' or '\n'))
                {
                    end++;
                }

                var length = end - _offset;
                Append(line, _offset, length);
                _offset = end;
                if (end < _count)
                {
                    _skipLineFeed = _buffer[end] == '\r';
                    _offset++;
                    return line.ToString();
                }
            }
        }

        private void Append(StringBuilder text, int offset, int count)
        {
            if (text.Length + count > McpWire.MaxMessageCharacters)
            {
                throw McpWire.ProtocolError();
            }

            text.Append(_buffer, offset, count);
        }
    }
}
