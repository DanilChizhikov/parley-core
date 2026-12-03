using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.OpenAi
{
    internal sealed class OpenAiChatClient
    {
        private readonly HttpClient _client;
        private readonly Uri _endpoint;

        public OpenAiChatClient(HttpClient client, Uri endpoint)
        {
            _client = client;
            var path = endpoint.AbsoluteUri.TrimEnd('/');
            var completionPath = path.EndsWith("/chat/completions", StringComparison.Ordinal)
                ? path
                : path + "/chat/completions";
            _endpoint = new Uri(completionPath);
        }

        public async IAsyncEnumerable<JObject> StreamAsync(
            JObject body, string? secret, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (secret is null && _client.DefaultRequestHeaders.Contains("Authorization"))
            {
                throw new AgentBackendException("openai_http_config", "Authorization must be supplied through the API credential reference.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
            var payload = body.ToString(Formatting.None);
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            var accept = new MediaTypeWithQualityHeaderValue("text/event-stream");
            request.Headers.Accept.Add(accept);
            request.Headers.Authorization = secret is null ? null : new AuthenticationHeaderValue("Bearer", secret);

            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            CheckStatus(response.StatusCode);
            using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8, true, 4096, true);
            var framing = new OpenAiStreamFraming();
            var buffer = new char[4096];
            var memory = buffer.AsMemory();
            while (true)
            {
                var count = await reader.ReadAsync(memory, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                var packets = framing.Feed(buffer, count);
                for (var i = 0; i < packets.Count; i++)
                {
                    var packet = packets[i];
                    if (packet["error"] is not null)
                    {
                        throw new AgentBackendException("openai_stream_error", "The API reported a streaming error.");
                    }

                    yield return packet;
                }

                if (count == 0 || framing.IsDone)
                {
                    yield break;
                }
            }
        }

        private static void CheckStatus(HttpStatusCode status)
        {
            if ((int)status >= 200 && (int)status < 300)
            {
                return;
            }

            var code = status switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "openai_authentication",
                HttpStatusCode.TooManyRequests => "openai_rate_limited",
                _ => "openai_http_error"
            };
            throw new AgentBackendException(code, $"The API returned HTTP {(int)status}.");
        }
    }
}
