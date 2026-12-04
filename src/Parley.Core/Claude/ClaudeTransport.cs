using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    internal sealed class ClaudeTransport : IAsyncDisposable
    {
        private readonly IRunningProcess _process;
        private readonly StreamReader _reader;
        private readonly Task _drainError;
        private readonly SemaphoreSlim _writeGate = new SemaphoreSlim(1);
        private Task<string?>? _reading;

        internal ClaudeTransport(IRunningProcess process)
        {
            _process = process;
            _reader = new StreamReader(process.StandardOutput, Encoding.UTF8);
            _drainError = process.StandardError.CopyToAsync(Stream.Null);
        }

        internal async Task WriteAsync(JObject message, CancellationToken token)
        {
            var line = ClaudeWire.Serialize(message);
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            await _writeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await _process.StandardInput.WriteAsync(bytes.AsMemory(), token).ConfigureAwait(false);
                await _process.StandardInput.FlushAsync(token).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }

        internal async Task<JObject> ReadAsync(CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                _reading ??= _reader.ReadLineAsync();
                var line = await AwaitReadAsync(_reading, token).ConfigureAwait(false);
                _reading = null;
                if (line is null)
                {
                    throw new AgentBackendException("claude_process_exited", "Claude exited before the turn completed.");
                }

                if (line.TrimStart().StartsWith("{", StringComparison.Ordinal))
                {
                    try
                    {
                        var message = JObject.Parse(line);
                        if (message["type"]?.Type == JTokenType.String)
                        {
                            return message;
                        }
                    }
                    catch (JsonException)
                    {
                    }
                }
            }
        }

        internal async Task InterruptAsync(CancellationToken forceStop)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(forceStop);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
            var id = Guid.NewGuid().ToString("N");
            var body = new JObject { ["subtype"] = "interrupt" };
            var request = ClaudeWire.Request(id, body);
            try
            {
                await WriteAsync(request, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _process.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _reader.Dispose();
                if (_reading is { } read)
                {
                    await IgnoreClosedStreamAsync(read).ConfigureAwait(false);
                }

                await IgnoreClosedStreamAsync(_drainError).ConfigureAwait(false);
                _writeGate.Dispose();
            }
        }

        private static async Task<string?> AwaitReadAsync(Task<string?> read, CancellationToken token)
        {
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = token.Register(() => cancelled.TrySetResult(true));
            var finished = await Task.WhenAny(read, cancelled.Task).ConfigureAwait(false);
            if (finished != read)
            {
                throw new OperationCanceledException(token);
            }

            return await read.ConfigureAwait(false);
        }

        private static async Task IgnoreClosedStreamAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }
    }
}
