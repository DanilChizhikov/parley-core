using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Mcp
{
    internal sealed class McpHttpTransport : IMcpTransport
    {
        private const string SessionHeader = "Mcp-Session-Id";
        private const string ProtocolHeader = "Mcp-Protocol-Version";
        private readonly HttpMessageInvoker _http;
        private readonly McpLaunch _launch;
        private readonly TaskCompletionSource<bool> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _session;
        private string? _version;
        private int _disposed;

        public Task Closed => _closed.Task;

        internal McpHttpTransport(HttpMessageInvoker http, McpLaunch launch)
        {
            _http = http;
            _launch = launch;
        }

        public void UseProtocolVersion(string version) => _version = version;

        public async Task<JObject> RequestAsync(JObject message, CancellationToken cancellationToken)
        {
            using var response = await PostAsync(message, cancellationToken).ConfigureAwait(false);
            if (message["method"] is JValue { Value: "initialize" } &&
                response.Headers.TryGetValues(SessionHeader, out var sessions))
            {
                var values = sessions.ToArray();
                if (values.Length != 1 || !IsSessionId(values[0]))
                {
                    throw McpWire.ProtocolError();
                }

                _session = values[0];
            }

            using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var reader = new McpTextReader(stream);
            var type = response.Content.Headers.ContentType?.MediaType;
            if (string.Equals(type, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                var json = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                return McpWire.Parse(json);
            }

            if (string.Equals(type, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                var id = (long)message["id"]!;
                return await ReadEventStreamAsync(reader, id, cancellationToken).ConfigureAwait(false);
            }

            throw McpWire.ProtocolError();
        }

        public async Task NotifyAsync(JObject message, CancellationToken cancellationToken)
        {
            using var response = await PostAsync(message, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.Accepted)
            {
                throw McpWire.ProtocolError();
            }
        }

        private async Task<JObject> ReadEventStreamAsync(McpTextReader reader, long id, CancellationToken token)
        {
            var data = new StringBuilder();
            while (true)
            {
                var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                if (line is null)
                {
                    throw McpWire.ProtocolError();
                }

                if (line.Length == 0 && data.Length != 0)
                {
                    var json = data.ToString();
                    data.Clear();
                    if (string.IsNullOrWhiteSpace(json))
                    {
                        continue;
                    }

                    var message = McpWire.Parse(json);
                    if (McpWire.MatchesResponse(message, id))
                    {
                        return message;
                    }

                    if (McpWire.Reply(message) is { } reply)
                    {
                        await NotifyAsync(reply, token).ConfigureAwait(false);
                    }
                }
                else if (line == "data" || line.StartsWith("data:", StringComparison.Ordinal))
                {
                    var start = line.Length > 5 && line[5] == ' ' ? 6 : Math.Min(5, line.Length);
                    data.Append(line, start, line.Length - start).Append('\n');
                    if (data.Length > McpWire.MaxMessageCharacters)
                    {
                        throw McpWire.ProtocolError();
                    }
                }
            }
        }

        private async Task<HttpResponseMessage> PostAsync(JObject message, CancellationToken token)
        {
            if (Closed.IsCompleted || Volatile.Read(ref _disposed) != 0)
            {
                throw McpWire.Closed();
            }

            using var request = CreateRequest(HttpMethod.Post);
            var json = message.ToString(Formatting.None);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            var response = await _http.SendAsync(request, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return response;
            }

            var expired = response.StatusCode == HttpStatusCode.NotFound && _session is not null;
            response.Dispose();
            if (expired)
            {
                _session = null;
                _closed.TrySetResult(true);
                throw new AgentBackendException("mcp_session_expired", "The MCP server ended its session.");
            }

            throw new AgentBackendException("mcp_http_error", "The MCP server rejected an HTTP request.");
        }

        private HttpRequestMessage CreateRequest(HttpMethod method)
        {
            var request = new HttpRequestMessage(method, _launch.Endpoint);
            try
            {
                request.Headers.Add("Accept", "application/json, text/event-stream");
                foreach (var header in _launch.Headers)
                {
                    request.Headers.Add(header.Key, header.Value);
                }

                if (_session is { } session)
                {
                    request.Headers.Add(SessionHeader, session);
                }

                if (_version is { } version)
                {
                    request.Headers.Add(ProtocolHeader, version);
                }

                return request;
            }
            catch (Exception)
            {
                request.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _closed.TrySetResult(true);
            if (_session is not null)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                using var request = CreateRequest(HttpMethod.Delete);
                using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            }
        }

        private static bool IsSessionId(string value)
        {
            if (value.Length == 0)
            {
                return false;
            }

            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] < 0x21 || value[i] > 0x7e)
                {
                    return false;
                }
            }

            return true;
        }
    }
}
