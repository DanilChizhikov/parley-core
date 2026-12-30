using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.PersonalDot
{
    public sealed class DotHttpsRelayTransport : IDotRelayTransport, IDisposable
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
        private readonly HttpMessageInvoker _http;
        private readonly ISecretStore _secrets;
        private readonly bool _ownsHttp;

        public DotHttpsRelayTransport(ISecretStore secrets)
            : this(new HttpMessageInvoker(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }), secrets, true) { }

        public DotHttpsRelayTransport(HttpMessageInvoker http, ISecretStore secrets) : this(http, secrets, false) { }

        private DotHttpsRelayTransport(HttpMessageInvoker http, ISecretStore secrets, bool ownsHttp)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
            _ownsHttp = ownsHttp;
        }

        public async ValueTask<DotDeliveryReceipt> EnqueueAsync(DotSubmission submission, CancellationToken cancellationToken)
        {
            DotBounds.Require(submission is not null);
            DotBounds.Request(submission!.Request);
            DotBounds.Connection(submission.Connection, submission.Request.Identity.Scope);
            using var request = CreateRequest(submission.Connection, "requests", DotWire.WriteRequest(submission.Request));
            var bytes = await SendAsync(request, submission.Connection, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var receipt = DotWire.ReadReceipt(bytes, submission.Request.Identity);
            cancellationToken.ThrowIfCancellationRequested();
            return receipt;
        }

        public async ValueTask<DotEventPage> ReadEventsAsync(DotPoll poll, CancellationToken cancellationToken)
        {
            DotBounds.Require(poll is not null);
            DotBounds.Cursor(poll!.Cursor);
            DotBounds.Connection(poll.Connection, poll.Cursor.Scope);
            using var request = CreateRequest(poll.Connection, "events/read", DotWire.WritePoll(poll.Cursor));
            var bytes = await SendAsync(request, poll.Connection, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var page = DotWire.ReadPage(bytes, poll.Cursor);
            cancellationToken.ThrowIfCancellationRequested();
            return page;
        }

        private static HttpRequestMessage CreateRequest(DotConnection connection, string route, byte[] bytes)
        {
            var target = new Uri(connection.RelayEndpoint, route);
            DotBounds.Require(target.Scheme == Uri.UriSchemeHttps && target.Host == connection.RelayEndpoint.Host &&
                target.Port == connection.RelayEndpoint.Port && target.UserInfo.Length == 0 && target.Query.Length == 0 && target.Fragment.Length == 0);
            var request = new HttpRequestMessage(HttpMethod.Post, target) { Content = new ByteArrayContent(bytes) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }

        private async ValueTask<byte[]> SendAsync(HttpRequestMessage request, DotConnection connection, CancellationToken caller)
        {
            caller.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(caller);
            timeout.CancelAfter(Deadline);
            var token = timeout.Token;
            try
            {
                var credential = await ReadCredentialAsync(connection.CredentialReference, token).ConfigureAwait(false);
                caller.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                var authorization = new AuthenticationHeaderValue("Bearer", credential);
                if (string.Equals(connection.BearerHeaderName, "Authorization", StringComparison.OrdinalIgnoreCase))
                    request.Headers.Authorization = authorization;
                else if (!request.Headers.TryAddWithoutValidation(connection.BearerHeaderName, authorization.ToString()))
                    throw new DotRelayException(DotRelayFailure.InvalidInput);
                caller.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
                caller.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (!response.IsSuccessStatusCode || response.RequestMessage?.RequestUri != request.RequestUri)
                    throw new DotRelayException(DotRelayFailure.Transport);
                var content = response.Content;
                var type = content?.Headers.ContentType;
                if (content is null || !string.Equals(type?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                    (type?.CharSet is { } charset && !string.Equals(charset.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase)) ||
                    content.Headers.ContentLength > DotBounds.MaxBody)
                    throw new DotRelayException(DotRelayFailure.InvalidResponse);
                return await ReadBodyAsync(content, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (caller.IsCancellationRequested) { throw; }
            catch (DotRelayException) { throw; }
            catch (Exception) { throw new DotRelayException(DotRelayFailure.Transport); }
        }

        private async ValueTask<string> ReadCredentialAsync(string reference, CancellationToken token)
        {
            string? value;
            try { value = await _secrets.GetAsync(reference, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { throw new DotRelayException(DotRelayFailure.CredentialUnavailable); }
            token.ThrowIfCancellationRequested();
            if (value is null || value.Length == 0 || value.Length > 4096)
                throw new DotRelayException(DotRelayFailure.CredentialUnavailable);
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.' or '_' or '~' or '+' or '/' or '='))
                    throw new DotRelayException(DotRelayFailure.CredentialUnavailable);
            }
            return value;
        }

        private static async ValueTask<byte[]> ReadBodyAsync(HttpContent content, CancellationToken token)
        {
            using var stream = await content.ReadAsStreamAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            using var result = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var count = await stream.ReadAsync(buffer, 0, Math.Min(buffer.Length, DotBounds.MaxBody + 1 - (int)result.Length), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (count == 0) return result.ToArray();
                if (result.Length + count > DotBounds.MaxBody)
                    throw new DotRelayException(DotRelayFailure.InvalidResponse);
                result.Write(buffer, 0, count);
            }
        }

        public void Dispose()
        {
            if (_ownsHttp) _http.Dispose();
        }
    }
}
