using System;
using System.Net.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SisterShip.Server.Services;
using Xunit;

namespace SisterShip.Tests
{
    /// <summary>
    /// Policy checks for Meta attestation. Fixtures use the response shape Meta
    /// documents today: { data: [ { message, claims: "&lt;base64url json&gt;" } ] }.
    /// </summary>
    public class AttestationTests
    {
        private static MetaAttestationService Service(Action<MetaOptions> configure = null)
        {
            var options = new MetaOptions { Enabled = true, AppId = "1", AppSecret = "s" };
            configure?.Invoke(options);
            return new MetaAttestationService(options,
                NullLogger<MetaAttestationService>.Instance, new HttpClient());
        }

        private static string MetaBody(object claims)
        {
            string json = JsonConvert.SerializeObject(claims);
            string b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return JsonConvert.SerializeObject(new { data = new[] { new { message = "success", claims = b64 } } });
        }

        private static object Claims(string nonce = "N1", string app = "StoreRecognized",
            string device = "Basic", string[] certs = null, object ban = null)
        {
            var root = new JObject
            {
                ["request_details"] = new JObject
                {
                    ["nonce"] = nonce,
                    ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                },
                ["app_state"] = new JObject
                {
                    ["app_integrity_state"] = app,
                    ["package_id"] = "com.superior.tag",
                    ["package_cert_sha256_digest"] = new JArray(certs ?? new[] { "AABB" })
                },
                ["device_state"] = new JObject { ["device_integrity_state"] = device }
            };
            if (ban != null) root["device_ban"] = JToken.FromObject(ban);
            return root;
        }

        private static string Verdict(MetaAttestationService svc, object claims, string nonce = "N1")
            => svc.Evaluate(MetaAttestationService.ExtractClaims(MetaBody(claims)), nonce).Verdict;

        [Fact]
        public void Documented_envelope_verifies()
            => Assert.Equal("VERIFIED", Verdict(Service(), Claims()));

        [Fact]
        public void Wrong_nonce_is_rejected()
        {
            var r = Service().Evaluate(MetaAttestationService.ExtractClaims(MetaBody(Claims("OTHER"))), "N1");
            Assert.Equal("INVALID_ATTESTATION", r.Verdict);
            Assert.Equal("NONCE_MISMATCH", r.Reason);
        }

        [Fact]
        public void Not_store_recognized_is_rejected()
            => Assert.Equal("UNRECOGNIZED_APPLICATION", Verdict(Service(), Claims(app: "NotRecognized")));

        [Fact]
        public void NotTrusted_device_is_rejected()
            => Assert.Equal("UNTRUSTED_DEVICE", Verdict(Service(), Claims(device: "NotTrusted")));

        [Fact]
        public void Unevaluated_device_needs_opt_in()
        {
            Assert.Equal("UNTRUSTED_DEVICE", Verdict(Service(), Claims(device: "NotEvaluated")));
            Assert.Equal("VERIFIED",
                Verdict(Service(o => o.AllowUnevaluatedDevice = true), Claims(device: "NotEvaluated")));
        }

        [Fact]
        public void Cert_digest_array_matches_any_entry_case_insensitively()
        {
            var svc = Service(o => o.ExpectedCertSha256 = "ccdd, aabb");
            Assert.Equal("VERIFIED", Verdict(svc, Claims(certs: new[] { "FFFF", "AABB" })));
            Assert.Equal("UNRECOGNIZED_APPLICATION", Verdict(svc, Claims(certs: new[] { "FFFF" })));
        }

        [Fact]
        public void Package_mismatch_is_rejected()
            => Assert.Equal("UNRECOGNIZED_APPLICATION",
                Verdict(Service(o => o.ExpectedPackageId = "com.someone.else"), Claims()));

        [Fact]
        public void Banned_device_is_rejected()
            => Assert.Equal("UNTRUSTED_DEVICE", Verdict(Service(), Claims(ban: new { is_banned = true })));

        [Fact]
        public void Envelope_without_claims_yields_no_claims()
            => Assert.Null(MetaAttestationService.ExtractClaims(
                "{\"data\":[{\"message\":\"invalid signature\"}]}"));
    }
}
