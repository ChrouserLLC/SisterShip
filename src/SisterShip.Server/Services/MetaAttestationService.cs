using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using SisterShip.Server.Data;

namespace SisterShip.Server.Services
{
    public class MetaOptions
    {
        public string AppId { get; set; } = string.Empty;
        public string AppSecret { get; set; } = string.Empty;
        public string ExpectedPackageId { get; set; } = string.Empty;
        public string ExpectedCertSha256 { get; set; } = string.Empty;
        public bool DevBypass { get; set; }
        public bool Enabled { get; set; }
    }

    public class AttestationResult
    {
        public string Verdict { get; set; }
        public string Reason { get; set; }
    }

    /// <summary>
    /// Verifies Meta Quest attestation tokens server-side against
    /// https://graph.oculus.com/platform_integrity/verify.
    ///
    /// The Meta application secret is used only here, server-side. It is never
    /// returned to a client and never logged.
    /// </summary>
    public interface IMetaAttestationService
    {
        bool IsConfigured { get; }
        Task<AttestationResult> VerifyAsync(string token, System.Threading.CancellationToken cancellationToken = default);
    }

    public class MetaAttestationService : IMetaAttestationService
    {
        private readonly MetaOptions _options;
        private readonly ILogger<MetaAttestationService> _log;
        private readonly HttpClient _http;

        public MetaAttestationService(
            MetaOptions options,
            ILogger<MetaAttestationService> log,
            HttpClient http)
        {
            _options = options;
            _log = log;
            _http = http;
        }

        public bool IsConfigured =>
            !string.IsNullOrWhiteSpace(_options.AppId) &&
            !string.IsNullOrWhiteSpace(_options.AppSecret);

        public async Task<AttestationResult> VerifyAsync(string token, System.Threading.CancellationToken cancellationToken = default)
        {
            if (!_options.Enabled)
            {
                return new AttestationResult { Verdict = "DISABLED", Reason = "Attestation is not enabled" };
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                return new AttestationResult { Verdict = "INVALID_ATTESTATION", Reason = "EMPTY_TOKEN" };
            }

            // Explicit dev bypass, server-side only. Never enable in production.
            if (_options.DevBypass)
            {
                _log.LogWarning("Meta attestation DEV_BYPASS is enabled - accepting without verification.");
                return new AttestationResult { Verdict = "VERIFIED", Reason = "DEV_BYPASS" };
            }

            if (!IsConfigured)
            {
                // Fail safe: missing credentials is never success.
                return new AttestationResult { Verdict = "UNAVAILABLE", Reason = "MISSING_CREDENTIALS" };
            }

            try
            {
                var accessToken = $"OC|{_options.AppId}|{_options.AppSecret}";

                using (var request = new System.Net.Http.HttpRequestMessage(
                           System.Net.Http.HttpMethod.Post,
                           "https://graph.oculus.com/platform_integrity/verify"))
                {
                    request.Headers.Authorization =
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
                    request.Content = new System.Net.Http.StringContent(
                        JsonConvert_Serialize(new { token }),
                        System.Text.Encoding.UTF8,
                        "application/json");

                    using (var response = await _http.SendAsync(request, cancellationToken))
                    {
                        string body = await response.Content.ReadAsStringAsync();

                        if (!response.IsSuccessStatusCode)
                        {
                            _log.LogError("Meta rejected the attestation token (HTTP {Status}).", (int)response.StatusCode);
                            return new AttestationResult
                            {
                                Verdict = "UNAVAILABLE",
                                Reason = "META_REJECTED"
                            };
                        }

                        return Evaluate(body);
                    }
                }
            }
            catch (Exception ex)
            {
                // A network failure is NOT a successful attestation.
                _log.LogError(ex, "Meta attestation call failed.");
                return new AttestationResult { Verdict = "UNAVAILABLE", Reason = "META_UNREACHABLE" };
            }
        }

        private AttestationResult Evaluate(string body)
        {
            JObject payload = ExtractClaims(body);
            if (payload == null)
            {
                return new AttestationResult { Verdict = "INVALID_ATTESTATION", Reason = "MALFORMED_RESPONSE" };
            }

            string appState = (string)payload["app_integrity_state"];
            string deviceState = (string)payload["device_integrity_state"];
            string packageId = (string)payload["package_id"];

            if (appState != "StoreRecognized")
            {
                return new AttestationResult
                {
                    Verdict = "UNRECOGNIZED_APPLICATION",
                    Reason = "APP_STATE_" + (appState ?? "MISSING")
                };
            }

            if (!string.IsNullOrWhiteSpace(_options.ExpectedPackageId) &&
                packageId != _options.ExpectedPackageId)
            {
                return new AttestationResult { Verdict = "UNRECOGNIZED_APPLICATION", Reason = "PACKAGE_MISMATCH" };
            }

            if (!string.IsNullOrWhiteSpace(_options.ExpectedCertSha256))
            {
                string digest = (string)payload["package_cert_sha256_digest"];
                if (string.IsNullOrEmpty(digest) ||
                    !digest.Equals(_options.ExpectedCertSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return new AttestationResult
                    {
                        Verdict = "UNRECOGNIZED_APPLICATION",
                        Reason = "CERT_MISMATCH"
                    };
                }
            }

            if (deviceState == "FAILED")
            {
                return new AttestationResult { Verdict = "UNTRUSTED_DEVICE", Reason = "DEVICE_FAILED" };
            }

            return new AttestationResult { Verdict = "VERIFIED", Reason = "OK" };
        }

        private static JObject ExtractClaims(string body)
        {
            try
            {
                var root = JObject.Parse(body);
                var signed = root["signed_details"];

                // Meta returns claims inside a signed JWT in some versions, and
                // as a plain object in others. Handle both.
                if (signed != null && signed.Type == JTokenType.Object)
                {
                    return (JObject)signed;
                }

                if (signed != null && signed.Type == JTokenType.String)
                {
                    string jwt = signed.Value<string>();
                    if (!string.IsNullOrEmpty(jwt))
                    {
                        string[] parts = jwt.Split('.');
                        if (parts.Length >= 2)
                        {
                            string payload = parts[1].Replace('-', '+').Replace('_', '/');
                            switch (payload.Length % 4)
                            {
                                case 2: payload += "=="; break;
                                case 3: payload += "="; break;
                            }
                            return JObject.Parse(
                                System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
                        }
                    }
                }

                if (root["app_integrity_state"] != null)
                {
                    return root;
                }

                return null;
            }
            catch
            {
                return null;
            }
        }

        private static string JsonConvert_Serialize(object value)
            => Newtonsoft.Json.JsonConvert.SerializeObject(value);
    }
}
