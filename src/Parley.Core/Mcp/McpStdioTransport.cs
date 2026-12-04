using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Mcp
{
    internal sealed class McpStdioTransport : IMcpTransport
    {
        private readonly IRunningProcess _process;
        private readonly McpTextReader _reader;
        private readonly Task _stderr;
        private readonly Task _pump;
        private readonly TaskCompletionSource<bool> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _writes = new(1);
        private readonly CancellationTokenSource _lifetime = new();
        private readonly ConcurrentDictionary<long, TaskCompletionSource<JObject>> _pending = new();
        private int _disposed;

        public Task Closed => _closed.Task;

        internal McpStdioTransport(IRunningProcess process)
        {
            _process = process;
            _reader = new McpTextReader(process.StandardOutput);
            _stderr = process.StandardError.CopyToAsync(Stream.Null, _lifetime.Token);
            _pump = PumpAsync();
        }

        public void UseProtocolVersion(string version)
        {
        }

        public async Task<JObject> RequestAsync(JObject message, CancellationToken cancellationToken)
        {
            var id = (long)message["id"]!;
            var pending = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_pending.TryAdd(id, pending))
            {
                throw McpWire.ProtocolError();
            }

            try
            {
                await NotifyAsync(message, cancellationToken).ConfigureAwait(false);
                return await McpWire.WaitAsync(pending.Task, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _pending.TryRemove(id, out _);
                pending.TrySetCanceled();
            }
        }

        public async Task NotifyAsync(JObject message, CancellationToken cancellationToken)
        {
            var json = message.ToString(Formatting.None);
            var bytes = Encoding.UTF8.GetBytes(json + "\n");
            await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (Closed.IsCompleted || Volatile.Read(ref _disposed) != 0)
                {
                    throw McpWire.Closed();
                }

                await _process.StandardInput.WriteAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
                await _process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                Close();
                throw;
            }
            finally
            {
                _writes.Release();
            }
        }

        private async Task PumpAsync()
        {
            AgentBackendException? error = null;
            try
            {
                while (await _reader.ReadLineAsync(_lifetime.Token).ConfigureAwait(false) is { } line)
                {
                    var message = McpWire.Parse(line);
                    if (message["method"] is null && message["id"]?.Type == JTokenType.Integer)
                    {
                        var id = (long)message["id"]!;
                        if (_pending.TryGetValue(id, out var pending))
                        {
                            pending.TrySetResult(message);
                        }
                    }
                    else if (McpWire.Reply(message) is { } reply)
                    {
                        await NotifyAsync(reply, _lifetime.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (AgentBackendException failure)
            {
                error = failure;
            }
            catch (Exception)
            {
            }
            finally
            {
                Close(error);
            }
        }

        private void Close(AgentBackendException? error = null)
        {
            _closed.TrySetResult(true);
            var failure = error ?? McpWire.Closed();
            foreach (var request in _pending)
            {
                request.Value.TrySetException(failure);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _lifetime.Cancel();
            Close();
            try
            {
                using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    _process.StandardInput.Dispose();
                    await _process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or OperationCanceledException)
                {
                    using var termination = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try
                    {
                        await _process.TerminateAsync(termination.Token).ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        var code = error is OperationCanceledException && termination.IsCancellationRequested
                            ? "mcp_shutdown_timeout" : "mcp_shutdown_failed";
                        throw new AgentBackendException(code, "The MCP process did not shut down normally.");
                    }
                }
            }
            finally
            {
                try
                {
                    await _process.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    throw new AgentBackendException("mcp_shutdown_failed", "The host could not dispose the MCP process.");
                }
                finally
                {
                    _reader.Dispose();
                    _ = McpWire.ObserveAsync(_pump);
                    _ = McpWire.ObserveAsync(_stderr);
                    _lifetime.Dispose();
                }
            }
        }
    }
}
