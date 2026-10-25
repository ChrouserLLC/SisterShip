using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SisterShip.Server.Services
{
    public class PlayFabOptions
    {
        public string TitleId { get; set; } = string.Empty;

        /// <summary>PlayFab server secret key. Server only. Never in Unity.</summary>
        public string SecretKey { get; set; } = string.Empty;
    }

    /// <summary>
    /// Resolves a PlayFab session ticket to the PlayFab ID that owns it, by asking
    /// PlayFab (Server/AuthenticateSessionTicket).
    ///
    /// This is what registration trusts. A device ID is not a secret, so keying
    /// accounts on it let anyone who learned a device ID register as that player.
    /// A session ticket can only come from actually being logged in.
    /// </summary>
    public interface IPlayFabTicketService
    {
        bool IsConfigured { get; }

        /// <returns>The PlayFab ID, or null when the ticket is missing, expired, forged or PlayFab is unreachable.</returns>
        Task<string> AuthenticateAsync(string sessionTicket, CancellationToken cancellationToken = default);
    }

    public class PlayFabTicketService : IPlayFabTicketService
    {
        private readonly PlayFabOptions _options;
        private readonly HttpClient _http;
        private readonly ILogger<PlayFabTicketService> _log;

        public PlayFabTicketService(PlayFabOptions options, HttpClient http, ILogger<PlayFabTicketService> log)
        {
            _options = options;
            _http = http;
            _http.Timeout = TimeSpan.FromSeconds(8);
            _log = log;
        }

        public bool IsConfigured =>
            !string.IsNullOrWhiteSpace(_options.TitleId) && !string.IsNullOrWhiteSpace(_options.SecretKey);

        public async Task<string> AuthenticateAsync(string sessionTicket, CancellationToken cancellationToken = default)
        {
            if (!IsConfigured || string.IsNullOrWhiteSpace(sessionTicket) || sessionTicket.Length > 4096)
            {
                return null;
            }

            try
            {
                string url = "https://" + Uri.EscapeDataString(_options.TitleId.Trim()) +
                             ".playfabapi.com/Server/AuthenticateSessionTicket";
                using (var request = new HttpRequestMessage(HttpMethod.Post, url))
                {
                    request.Headers.Add("X-SecretKey", _options.SecretKey.Trim());
                    request.Content = new StringContent(
                        JsonConvert.SerializeObject(new { SessionTicket = sessionTicket }),
                        Encoding.UTF8, "application/json");

                    using (var response = await _http.SendAsync(request, cancellationToken))
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            return null;
                        }

                        JObject root = JObject.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                        JToken data = root["data"];
                        if (data == null || data["IsSessionTicketExpired"]?.Value<bool>() == true)
                        {
                            return null;
                        }

                        string playFabId = data["UserInfo"]?["PlayFabId"]?.Value<string>();
                        return string.IsNullOrWhiteSpace(playFabId) || playFabId.Length > 32 ? null : playFabId;
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning("PlayFab ticket check failed: {Error}", ex.GetType().Name);
                return null;
            }
        }
    }
}
