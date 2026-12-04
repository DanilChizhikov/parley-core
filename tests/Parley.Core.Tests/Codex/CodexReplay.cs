using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Parley.Core.Tests;

internal sealed class CodexReplay : IRunningProcess, IProcessRunner
{
    private readonly Channel<string> _clientLines = Channel.CreateUnbounded<string>();
    private readonly ReplayOutput _output = new();
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Stream StandardInput { get; }
    public Stream StandardOutput => _output;
    public Stream StandardError { get; } = new MemoryStream(new byte[128 * 1024]);
    public ProcessRequest? Request { get; private set; }
    public bool Terminated { get; private set; }
    public bool Disposed { get; private set; }
    public bool ErrorDrained { get; private set; }
    public bool InputClosed { get; private set; }

    public CodexReplay()
    {
        StandardInput = new ReplayInput(_clientLines.Writer, CloseInput);
    }

    public static string[] Load(string scenario)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Replay", "Codex", "v1", scenario + ".jsonl");
        return File.ReadAllLines(path);
    }

    public ValueTask<IRunningProcess> StartAsync(ProcessRequest request, CancellationToken cancellationToken)
    {
        Request = request;
        return ValueTask.FromResult<IRunningProcess>(this);
    }

    public void Send(string line)
    {
        _output.Send(line);
    }

    public async Task<JsonObject> ReceiveAsync(CancellationToken cancellationToken)
    {
        var line = await _clientLines.Reader.ReadAsync(cancellationToken);
        return JsonNode.Parse(line)!.AsObject();
    }

    public bool HasPendingRequest() => _clientLines.Reader.TryPeek(out _);

    public void Exit(int code)
    {
        _exit.TrySetResult(code);
        _output.Finish();
    }

    public ValueTask<int> WaitForExitAsync(CancellationToken cancellationToken)
    {
        var result = _exit.Task.WaitAsync(cancellationToken);
        return new ValueTask<int>(result);
    }

    public ValueTask TerminateAsync(CancellationToken cancellationToken)
    {
        Terminated = true;
        Exit(0);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        ErrorDrained = StandardError.Position == StandardError.Length;
        StandardInput.Dispose();
        StandardError.Dispose();
        _output.Dispose();
        return ValueTask.CompletedTask;
    }

    private void CloseInput()
    {
        InputClosed = true;
        Exit(0);
    }

    private sealed class ReplayInput(ChannelWriter<string> lines, Action close) : MemoryStream
    {
        private readonly StringBuilder _line = new();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var text = Encoding.UTF8.GetString(buffer.Span);
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n')
                {
                    var line = _line.ToString().TrimEnd('\r');
                    lines.TryWrite(line);
                    _line.Clear();
                }
                else
                {
                    _line.Append(text[i]);
                }
            }

            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var bytes = new ReadOnlyMemory<byte>(buffer, offset, count);
            return WriteAsync(bytes, cancellationToken).AsTask();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                close();
            }
        }
    }

    private sealed class ReplayOutput : MemoryStream
    {
        private readonly Channel<byte[]> _lines = Channel.CreateUnbounded<byte[]>();
        private byte[]? _current;
        private int _offset;

        public void Send(string line)
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            _lines.Writer.TryWrite(bytes);
        }

        public void Finish()
        {
            _lines.Writer.TryComplete();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_current is null || _offset == _current.Length)
            {
                if (!await _lines.Reader.WaitToReadAsync(cancellationToken))
                {
                    return 0;
                }

                _current = await _lines.Reader.ReadAsync(cancellationToken);
                _offset = 0;
            }

            var length = Math.Min(buffer.Length, _current.Length - _offset);
            var bytes = _current.AsMemory(_offset, length);
            bytes.CopyTo(buffer);
            _offset += length;
            return length;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var bytes = new Memory<byte>(buffer, offset, count);
            return ReadAsync(bytes, cancellationToken).AsTask();
        }
    }
}
