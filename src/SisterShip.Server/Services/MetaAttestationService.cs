using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace SisterShip.Server.Services
{
    public class MetaOptions
    {
        public string AppId { get; set; } = string.Empty;
        public string AppSecret { get; set; } = string.Empty;
        public string ExpectedPackageId { get; set; } = string.Empty;

        /// <summary>
        /// Allowed signing-certificate SHA-256 digests, comma separated. Meta
        /// returns an ARRAY of digests (one per certificate in the chain); the
        /// build passes when any of them is on this list.
        /// </summary>
        public string ExpectedCertSha256 { get; set; } = string.Empty;

        /// <summary>Accept device_integrity_state = NotEvaluated (some Quest models).</summary>
        public bool AllowUnevaluatedDevice { get; set; }

        /// <summary>
        /// When true, /config and /rooms refuse a session that has not passed
        /// attestation. Leave false while testing through App Lab, where Meta may
        /// never report StoreRecognized.
        /// </summary>
        public bool Required { get; set; }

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
    ///
    /// The checks mirror attestation-backend/lib/metaVerify.js, which has been
    /// run against Meta's live responses.
    /// </summary>
    public interface IMetaAttestationService
    {
        bool IsConfigured { get; }

        /// <param name="token">Token from DeviceApplicationIntegrity.GetIntegrityToken.</param>
        /// <param name="expectedNonce">
        /// The nonce this server issued for this request. The token must carry it,
        /// otherwise any old token (or one captured from another player) would pass.
        /// </param>
        Task<AttestationResult> VerifyAsync(string token, string expectedNonce,
            CancellationToken cancellationToken = default);
    }

    public class MetaAttestationService : IMetaAttestationService
    {
        private const string MetaVerifyUrl = "https://graph.oculus.com/platform_integrity/verify";

        private readonly MetaOptions _options;
        private readonly ILogger<MetaAttestationService> _log;
        private readonly HttpClient _http;
        private readonly HashSet<string> _allowedDigests;

        public MetaAttestationService(
            MetaOptions options,
            ILogger<MetaAttestationService> log,
            HttpClient http)
        {
            _options = options;
            _log = log;
            _http = http;
            _http.Timeout = TimeSpan.FromSeconds(10);
            _allowedDigests = new HashSet<string>(
                (options.ExpectedCertSha256 ?? string.Empty)
                    .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(NormalizeDigest)
                    .Where(d => d.Length > 0));
        }

        public bool IsConfigured =>
            !string.IsNullOrWhiteSpace(_options.AppId) &&
            !string.IsNullOrWhiteSpace(_options.AppSecret);

        public async Task<AttestationResult> VerifyAsync(string token, string expectedNonce,
            CancellationToken cancellationToken = default)
        {
            if (!_options.Enabled)
            {
                return new AttestationResult { Verdict = "DISABLED", Reason = "Attestation is not enabled" };
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                return new AttestationResult { Verdict = "INVALID_ATTESTATION", Reason = "EMPTY_TOKEN" };
            }

            if (string.IsNullOrWhiteSpace(expectedNonce))
            {
                return new AttestationResult { Verdict = "INVALID_ATTESTATION", Reason = "NO_EXPECTED_NONCE" };
            }

            // Explicit dev bypass, server-side only. Program.cs refuses to start
            // in Production with this on.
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

                // Meta's documented call is a GET with the token as a QUERY
                // parameter. A POST with a JSON body is rejected with HTTP 400 /
                // subcode 33 ("Unsupported post request") before Meta even looks
                // at the token, which made every real attestation fail.
                // The app credential goes in the Authorization header so it never
                // appears in a URL or access log.
                string url = MetaVerifyUrl + "?token=" + Uri.EscapeDataString(token);

                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.Authorization =
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

                    using (var response = await _http.SendAsync(request, cancellationToken))
                    {
                        string body = await response.Content.ReadAsStringAsync(cancellationToken);

                        if (!response.IsSuccessStatusCode)
                        {
                            _log.LogError("Meta rejected the attestation token (HTTP {Status}): {Message}",
                                (int)response.StatusCode, MetaMessage(body) ?? "-");
                            return new AttestationResult
                            {
                                Verdict = "UNAVAILABLE",
                                Reason = "META_REJECTED"
                            };
                        }

                        JObject claims = ExtractClaims(body);
                        if (claims == null)
                        {
                            return new AttestationResult
                            {
                                Verdict = "INVALID_ATTESTATION",
                                Reason = ReasonForMessage(MetaMessage(body))
                            };
                        }

                        return Evaluate(claims, expectedNonce);
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new AttestationResult { Verdict = "UNAVAILABLE", Reason = "META_TIMEOUT" };
            }
            catch (Exception ex)
            {
                // A network failure is NOT a successful attestation.
                _log.LogError(ex, "Meta attestation call failed.");
                return new AttestationResult { Verdict = "UNAVAILABLE", Reason = "META_UNREACHABLE" };
            }
        }

        /// <summary>Applies our policy to Meta's (already flattened) claims.</summary>
        public AttestationResult Evaluate(JObject claims, string expectedNonce)
        {
            if (claims == null)
            {
                return new AttestationResult { Verdict = "INVALID_ATTESTATION", Reason = "NO_CLAIMS" };
            }

            // 1. Nonce must match exactly. This is what defeats replay of an old
            //    or borrowed token.
            string nonce = Str(claims, "nonce");
            if (nonce == null || !FixedTimeEquals(nonce, expectedNonce))
            {
                return new AttestationResult { Verdict = "INVALID_ATTESTATION", Reason = "NONCE_MISMATCH" };
            }

            // 2. Freshness (unix seconds).
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long? exp = Num(claims, "exp");
            if (exp.HasValue && exp.Value < now)
            {
                return new AttestationResult { Verdict = "INVALID_ATTESTATION", Reason = "TOKEN_EXPIRED" };
            }
            long? iat = Num(claims, "iat");
            if (iat.HasValue && iat.Value > now + 60)
            {
                return new AttestationResult { Verdict = "INVALID_ATTESTATION", Reason = "TOKEN_NOT_YET_VALID" };
            }

            // 3. Application integrity.
            string appState = Str(claims, "app_integrity_state");
            if (appState != "StoreRecognized")
            {
                return new AttestationResult
                {
                    Verdict = "UNRECOGNIZED_APPLICATION",
                    Reason = "APP_STATE_" + (appState ?? "MISSING")
                };
            }

            // 4. Package identity must be ours.
            if (!string.IsNullOrWhiteSpace(_options.ExpectedPackageId) &&
                Str(claims, "package_id") != _options.ExpectedPackageId)
            {
                return new AttestationResult { Verdict = "UNRECOGNIZED_APPLICATION", Reason = "PACKAGE_ID_MISMATCH" };
            }

            // 5. Signing certificate. Meta sends an array; accept a single string
            //    too for older response shapes.
            if (_allowedDigests.Count > 0)
            {
                List<string> presented = Digests(claims["package_cert_sha256_digest"]);
                if (presented.Count == 0 || !presented.Any(_allowedDigests.Contains))
                {
                    return new AttestationResult { Verdict = "UNRECOGNIZED_APPLICATION", Reason = "CERT_DIGEST_MISMATCH" };
                }
            }

            // 6. Device integrity. Meta documents Advanced / Basic / NotTrusted.
            //    Anything unrecognised counts as not evaluated, never as trusted.
            string deviceState = Str(claims, "device_integrity_state");
            if (deviceState == "NotTrusted" || deviceState == "FAILED")
            {
                return new AttestationResult { Verdict = "UNTRUSTED_DEVICE", Reason = "DEVICE_STATE_NOT_TRUSTED" };
            }
            bool deviceTrusted = deviceState == "Advanced" || deviceState == "Basic" || deviceState == "PASSED";
            if (!deviceTrusted && !_options.AllowUnevaluatedDevice)
            {
                return new AttestationResult { Verdict = "UNTRUSTED_DEVICE", Reason = "DEVICE_NOT_EVALUATED" };
            }

            // 7. Device ban. Meta omits this section unless a ban exists.
            JToken ban = claims["device_ban"];
            if (ban != null &&
                ((ban.Type == JTokenType.Boolean && ban.Value<bool>()) ||
                 (ban.Type == JTokenType.Object && ban["is_banned"]?.Type == JTokenType.Boolean &&
                  ban["is_banned"].Value<bool>())))
            {
                return new AttestationResult { Verdict = "UNTRUSTED_DEVICE", Reason = "DEVICE_BANNED" };
            }

            return new AttestationResult { Verdict = "VERIFIED", Reason = "OK" };
        }

        // ------------------------------------------------------------------
        // Response parsing
        // ------------------------------------------------------------------

        /// <summary>
        /// Meta has returned its claims in several shapes; all are flattened to
        /// one level (nonce, exp, iat, app_integrity_state, package_id,
        /// package_cert_sha256_digest, device_integrity_state, device_ban):
        ///  - { data: [ { message, claims: "&lt;base64url json&gt;" } ] }  (documented, current)
        ///  - { signed_details: "&lt;jwt&gt;" } or { signed_details: { ... } }
        ///  - { claims: "&lt;base64url json&gt;" }
        ///  - the claim object itself, nested or flat
        /// Returns null when no claims are present (e.g. "invalid signature").
        /// </summary>
        public static JObject ExtractClaims(string body)
        {
            JObject root;
            try
            {
                root = JObject.Parse(body);
            }
            catch
            {
                return null;
            }

            if (root["data"] is JArray data)
            {
                if (data.Count > 0 && data[0] is JObject entry && entry["claims"]?.Type == JTokenType.String)
                {
                    return Normalize(DecodeBase64UrlJson(entry["claims"].Value<string>()));
                }
                // An envelope without claims is Meta refusing the token.
                return null;
            }

            JToken signed = root["signed_details"];
            if (signed != null && signed.Type == JTokenType.Object)
            {
                return Normalize((JObject)signed);
            }
            if (signed != null && signed.Type == JTokenType.String)
            {
                string[] parts = signed.Value<string>().Split('.');
                if (parts.Length >= 2)
                {
                    JObject decoded = DecodeBase64UrlJson(parts[1]);
                    if (decoded != null) return Normalize(decoded);
                }
            }

            if (root["claims"]?.Type == JTokenType.String)
            {
                JObject decoded = DecodeBase64UrlJson(root["claims"].Value<string>());
                if (decoded != null) return Normalize(decoded);
            }

            if (root["request_details"] != null || root["app_state"] != null ||
                root["device_state"] != null || root["nonce"] != null ||
                root["app_integrity_state"] != null)
            {
                return Normalize(root);
            }

            return null;
        }

        /// <summary>
        /// Flattens Meta's nested structure:
        ///   request_details { nonce, exp, timestamp }
        ///   app_state       { app_integrity_state, package_cert_sha256_digest, package_id, version }
        ///   device_state    { device_integrity_state, unique_id, security_update_pending_days }
        ///   device_ban      { is_banned, remaining_ban_time }
        /// Existing top-level keys always win, so flat input passes through.
        /// </summary>
        public static JObject Normalize(JObject raw)
        {
            if (raw == null) return null;
            var output = (JObject)raw.DeepClone();

            void SetIfMissing(string key, JToken value)
            {
                if (value != null && value.Type != JTokenType.Null && output[key] == null)
                {
                    output[key] = value.DeepClone();
                }
            }

            if (raw["request_details"] is JObject rd)
            {
                SetIfMissing("nonce", rd["nonce"]);
                SetIfMissing("exp", rd["exp"]);
                SetIfMissing("iat", rd["timestamp"] ?? rd["iat"]);
            }
            if (raw["app_state"] is JObject app)
            {
                SetIfMissing("app_integrity_state", app["app_integrity_state"]);
                SetIfMissing("package_id", app["package_id"]);
                SetIfMissing("package_cert_sha256_digest", app["package_cert_sha256_digest"]);
                SetIfMissing("version", app["version"]);
            }
            if (raw["device_state"] is JObject dev)
            {
                SetIfMissing("device_integrity_state", dev["device_integrity_state"]);
                SetIfMissing("unique_id", dev["unique_id"]);
            }
            return output;
        }

        private static JObject DecodeBase64UrlJson(string input)
        {
            if (string.IsNullOrEmpty(input)) return null;
            try
            {
                string s = input.Replace('-', '+').Replace('_', '/');
                switch (s.Length % 4)
                {
                    case 1: return null;
                    case 2: s += "=="; break;
                    case 3: s += "="; break;
                }
                return JObject.Parse(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(s)));
            }
            catch
            {
                return null;
            }
        }

        private static string MetaMessage(string body)
        {
            try
            {
                JObject root = JObject.Parse(body);
                if (root["data"] is JArray data && data.Count > 0 && data[0] is JObject e &&
                    e["message"]?.Type == JTokenType.String)
                {
                    return e["message"].Value<string>();
                }
                if (root["message"]?.Type == JTokenType.String) return root["message"].Value<string>();
                if (root["error"] is JObject err && err["message"]?.Type == JTokenType.String)
                {
                    string msg = err["message"].Value<string>();
                    return err["error_subcode"] != null ? msg + " (subcode " + err["error_subcode"] + ")" : msg;
                }
            }
            catch
            {
                // fall through
            }
            return null;
        }

        private static string ReasonForMessage(string message)
        {
            if (string.IsNullOrEmpty(message)) return "MALFORMED_RESPONSE";
            if (message.IndexOf("invalid signature", StringComparison.OrdinalIgnoreCase) >= 0) return "META_INVALID_SIGNATURE";
            if (message.IndexOf("token expired", StringComparison.OrdinalIgnoreCase) >= 0) return "META_TOKEN_EXPIRED";
            return "META_TOKEN_REJECTED";
        }

        private static string Str(JObject o, string key)
            => o[key]?.Type == JTokenType.String ? o[key].Value<string>() : null;

        private static long? Num(JObject o, string key)
        {
            JToken t = o[key];
            if (t == null) return null;
            if (t.Type == JTokenType.Integer) return t.Value<long>();
            if (t.Type == JTokenType.Float) return (long)t.Value<double>();
            return null;
        }

        private static List<string> Digests(JToken value)
        {
            var list = new List<string>();
            if (value == null) return list;
            if (value.Type == JTokenType.String)
            {
                string d = NormalizeDigest(value.Value<string>());
                if (d.Length > 0) list.Add(d);
            }
            else if (value is JArray arr)
            {
                foreach (JToken t in arr)
                {
                    if (t.Type != JTokenType.String) continue;
                    string d = NormalizeDigest(t.Value<string>());
                    if (d.Length > 0) list.Add(d);
                }
            }
            return list;
        }

        private static string NormalizeDigest(string d) => (d ?? string.Empty).Trim().ToLowerInvariant();

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null) return false;
            byte[] x = System.Text.Encoding.UTF8.GetBytes(a);
            byte[] y = System.Text.Encoding.UTF8.GetBytes(b);
            return x.Length == y.Length &&
                   System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(x, y);
        }
    }
}
