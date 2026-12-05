using System.Buffers.Binary;
using System.Net.Http.Headers;
using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed class GovernedResponsesBroker
{
    private const int MaxRequestBytes = 32 * 1024 * 1024;
    private static readonly HttpClient Client = CreateHttpClient();

    private readonly Uri _responses;
    private readonly Uri _compact;
    private readonly string? _authorization;

    public GovernedResponsesBroker(Uri endpoint, string? authorization)
    {
        _responses = new Uri(endpoint, "responses");
        _compact = new Uri(endpoint, "responses/compact");
        _authorization = authorization;
    }

    public async Task RelayAsync(IRunningProcess channel, CancellationToken token)
    {
        var incoming = channel.StandardOutput;
        var outgoing = channel.StandardInput;
        var header = new byte[5];
        var chunkHeader = new byte[4];
        var chunk = new byte[16384];
        while (await incoming.ReadAsync(header.AsMemory(0, 1), token) != 0)
        {
            await incoming.ReadExactlyAsync(header.AsMemory(1), token);
            var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
            if (header[0] is not (1 or 2) || length <= 0 || length > MaxRequestBytes)
            {
                throw new InvalidDataException("Invalid model relay request.");
            }

            var payload = GC.AllocateUninitializedArray<byte>(length);
            await incoming.ReadExactlyAsync(payload, token);
            using var reply = await PostAsync(header[0], payload, token);
            var status = (ushort)reply.StatusCode;
            var streaming = reply.Content.Headers.ContentType?.MediaType == "text/event-stream";
            BinaryPrimitives.WriteUInt16BigEndian(header, status);
            header[2] = streaming ? (byte)1 : (byte)0;
            await outgoing.WriteAsync(header.AsMemory(0, 3), token);

            await using var body = await reply.Content.ReadAsStreamAsync(token);
            int count;
            do
            {
                count = await body.ReadAsync(chunk, token);
                BinaryPrimitives.WriteInt32BigEndian(chunkHeader, count);
                await outgoing.WriteAsync(chunkHeader, token);
                await outgoing.WriteAsync(chunk.AsMemory(0, count), token);
                await outgoing.FlushAsync(token);
            } while (count > 0);
        }
    }

    private async Task<HttpResponseMessage> PostAsync(byte operation, byte[] payload, CancellationToken token)
    {
        var destination = operation == 1 ? _responses : _compact;
        using var request = new HttpRequestMessage(HttpMethod.Post, destination);
        request.Content = new ByteArrayContent(payload);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (_authorization is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _authorization);
        }

        return await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }
}
