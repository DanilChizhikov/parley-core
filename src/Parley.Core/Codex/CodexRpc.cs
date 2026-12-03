using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Codex
{
    internal sealed class CodexRpc : IAsyncDisposable
    {
        private readonly IRunningProcess _process;
        private readonly StreamReader _reader;
        private readonly Task _drainError;
        private readonly SemaphoreSlim _writeGate = new(1);
        private Task<string?>? _pendingRead;
        private int _requestId;
        private bool _writeInterrupted;
        private bool _terminalReceived;

        public CodexRpc(IRunningProcess process)
        {
            _process = process;
            _reader = new StreamReader(process.StandardOutput);
            _drainError = process.StandardError.CopyToAsync(Stream.Null);
        }

        public async Task<int> SendRequestAsync(string method, JObject parameters, CancellationToken token)
        {
            var id = ++_requestId;
            var request = new JObject { ["id"] = id, ["method"] = method, ["params"] = parameters };
            await SendAsync(request, token).ConfigureAwait(false);
            return id;
        }

        public async Task SendErrorAsync(JToken id, int code, CancellationToken token)
        {
            var message = code == -32601 ? "Unsupported request." : "Request is outside the active turn.";
            var error = new JObject { ["id"] = id.DeepClone(), ["error"] = new JObject { ["code"] = code, ["message"] = message } };
            await SendAsync(error, token).ConfigureAwait(false);
        }

        public async Task SendAsync(JObject message, CancellationToken token)
        {
            var json = message.ToString(Formatting.None);
            var bytes = Encoding.UTF8.GetBytes(json + "\n");
            Task? write = null;
            try
            {
                await _writeGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (_writeInterrupted)
                    {
                        throw Exited();
                    }

                    var stdin = _process.StandardInput;
                    write = stdin.WriteAsync(bytes, 0, bytes.Length, token);
                    await CodexAwait.WithCancellationAsync(write, token).ConfigureAwait(false);
                    var flush = stdin.FlushAsync(token);
                    await CodexAwait.WithCancellationAsync(flush, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    _writeInterrupted = true;
                    throw;
                }
                catch (IOException)
                {
                    throw Exited();
                }
                finally
                {
                    _writeGate.Release();
                }
            }
            finally
            {
                if (write is null || write.IsCompleted)
                {
                    Array.Clear(bytes, 0, bytes.Length);
                }
                else
                {
                    _ = write.ContinueWith(_ => Array.Clear(bytes, 0, bytes.Length), TaskScheduler.Default);
                }
            }
        }

        public async Task<JObject> ReadAsync(CancellationToken token)
        {
            var read = _pendingRead ??= _reader.ReadLineAsync();
            try
            {
                await CodexAwait.WithCancellationAsync(read, token).ConfigureAwait(false);
            }
            catch (IOException)
            {
                throw Exited();
            }

            _pendingRead = null;
            var line = await read.ConfigureAwait(false);
            if (line is null)
            {
                throw Exited();
            }

            try
            {
                using var source = new StringReader(line);
                using var json = new JsonTextReader(source) { DateParseHandling = DateParseHandling.None, MaxDepth = 64 };
                var message = JObject.Load(json);
                if (json.Read())
                {
                    throw new JsonReaderException();
                }

                return message;
            }
            catch (JsonException)
            {
                throw new AgentBackendException("codex_protocol_error", "Codex sent invalid JSON.");
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!_terminalReceived || !await TryCloseAsync().ConfigureAwait(false))
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await _process.TerminateAsync(deadline.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                try
                {
                    await _process.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    _reader.Dispose();
                    CodexAwait.Observe(_drainError);
                    if (_pendingRead is not null)
                    {
                        CodexAwait.Observe(_pendingRead);
                    }
                }
            }
        }

        public void MarkTerminal()
        {
            _terminalReceived = true;
        }

        public static JToken? Id(JObject message)
        {
            return ReadId(message["id"]);
        }

        public static JToken? ReadId(JToken? id)
        {
            return id?.Type is JTokenType.String or JTokenType.Integer ? id : null;
        }

        public static string RequestKey(JToken id)
        {
            return id.ToString(Formatting.None);
        }

        public static bool MatchesResponse(JObject message, int id)
        {
            var responseId = Id(message);
            return message["method"] is null && responseId?.Type == JTokenType.Integer && (long)responseId == id;
        }

        public static JObject Result(JObject message, string failureCode)
        {
            if (message["error"] is not null || message["result"] is not JObject result)
            {
                throw new AgentBackendException(failureCode, "The Codex request failed.");
            }

            return result;
        }

        private async Task<bool> TryCloseAsync()
        {
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                _process.StandardInput.Dispose();
                await _process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (grace.IsCancellationRequested)
            {
                return false;
            }
            catch (IOException)
            {
                return false;
            }
        }

        private static AgentBackendException Exited()
        {
            return new AgentBackendException("codex_process_exited", "Codex closed its protocol stream.");
        }
    }
}
