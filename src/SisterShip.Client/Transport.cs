using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SisterShip.Shared;

namespace SisterShip.Client
{
    /// <summary>
    /// Minimal async HTTP transport for the SisterShip client.
    ///
    /// Returns the raw response body so the caller can deserialize into the
    /// exact DTO it wants. Keeping this Unity-free means the whole client
    /// library compiles to plain netstandard2.1 and is unit testable.
    /// </summary>
    public interface ISisterShipTransport
    {
        Task<TransportResult> SendAsync(
            string method,
            string path,
            string jsonBody,
            string bearerToken,
            CancellationToken cancellationToken);
    }

    /// <summary>Raw outcome of a request, including transport-level failure codes.</summary>
    public class TransportResult
    {
        public bool Success { get; set; }
        public int StatusCode { get; set; }
        public string Body { get; set; }
        public string Error { get; set; }
        public string ErrorCode { get; set; }

        /// <summary>True when retrying could plausibly help (network, timeout, 5xx).</summary>
        public bool IsTransient =>
            ErrorCode == "TRANSPORT_ERROR" ||
            ErrorCode == "TIMEOUT" ||
            (StatusCode >= 500 && StatusCode < 600);
    }

    public class HttpSisterShipTransport : ISisterShipTransport, IDisposable
    {
        private readonly string _baseUrl;
        private readonly Func<HttpMessageHandler> _handlerProvider;
        private bool _disposed;

        public HttpSisterShipTransport(string baseUrl, Func<HttpMessageHandler> handlerProvider = null)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                throw new ArgumentException("baseUrl is required", nameof(baseUrl));
            }

            _baseUrl = baseUrl.TrimEnd('/');
            _handlerProvider = handlerProvider;
        }

        public bool IsSecure => _baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// True when the base URL points at the local machine (loopback).
        ///
        /// Loopback traffic never leaves the device, so a bearer token may be
        /// sent over plain HTTP for local development. This is derived purely
        /// from the URL and is deliberately not something gameplay code can
        /// toggle: any remote host still requires HTTPS.
        /// </summary>
        public bool IsLoopback
        {
            get
            {
                if (!Uri.TryCreate(_baseUrl, UriKind.Absolute, out Uri uri))
                {
                    return false;
                }

                return uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback;
            }
        }

        /// <summary>A bearer token is only ever sent over TLS or to loopback.</summary>
        private bool CanSendToken => IsSecure || IsLoopback;

        public async Task<TransportResult> SendAsync(
            string method,
            string path,
            string jsonBody,
            string bearerToken,
            CancellationToken cancellationToken)
        {
            if (_disposed)
            {
                return new TransportResult
                {
                    Success = false,
                    Error = "Transport already disposed",
                    ErrorCode = "DISPOSED"
                };
            }

            try
            {
                using (HttpClient client = CreateClient())
                using (HttpRequestMessage request =
                       new HttpRequestMessage(new HttpMethod(method), _baseUrl + path))
                {
                    if (!string.IsNullOrEmpty(jsonBody))
                    {
                        request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                    }

                    // Never leak a bearer token over the network in clear text.
                    // Loopback is exempt because the traffic never leaves the host.
                    if (!string.IsNullOrEmpty(bearerToken) && CanSendToken)
                    {
                        request.Headers.Authorization =
                            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerToken);
                    }

                    using (HttpResponseMessage response =
                           await client.SendAsync(request, cancellationToken).ConfigureAwait(false))
                    {
                        string body = response.Content == null
                            ? string.Empty
                            : await response.Content.ReadAsStringAsync().ConfigureAwait(false);

                        return new TransportResult
                        {
                            Success = response.IsSuccessStatusCode,
                            StatusCode = (int)response.StatusCode,
                            Body = body,
                            Error = response.IsSuccessStatusCode ? null : "HTTP " + (int)response.StatusCode,
                            ErrorCode = response.IsSuccessStatusCode ? null : "HTTP_" + (int)response.StatusCode
                        };
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return new TransportResult
                {
                    Success = false,
                    Error = "Request timed out",
                    ErrorCode = "TIMEOUT"
                };
            }
            catch (Exception ex)
            {
                return new TransportResult
                {
                    Success = false,
                    Error = ex.Message,
                    ErrorCode = "TRANSPORT_ERROR"
                };
            }
        }

        private HttpClient CreateClient()
        {
            HttpClient client = _handlerProvider != null
                ? new HttpClient(_handlerProvider())
                : new HttpClient();

            client.Timeout = TimeSpan.FromSeconds(30);
            return client;
        }

        public void Dispose() => _disposed = true;
    }
}
