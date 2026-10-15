using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using SisterShip.Client;
using SisterShip.Shared;
using Xunit;

namespace SisterShip.Tests
{
    /// <summary>
    /// Scripted fake transport. Lets us assert the exact request/response
    /// sequence without a network or a running server.
    /// </summary>
    public class FakeTransport : ISisterShipTransport
    {
        private readonly Queue<Func<string, string, object>> _responders =
            new Queue<Func<string, string, object>>();

        public List<(string Method, string Path, string Body)> Requests { get; }
            = new List<(string, string, string)>();

        public List<string> BearerTokensSeen { get; } = new List<string>();

        public FakeTransport EnqueueJson(string json) =>
            Enqueue((_, __) => json);

        public FakeTransport EnqueueFailure(string code, string error = "boom")
        {
            _responders.Enqueue((_, __) => new TransportResult
            {
                Success = false,
                Error = error,
                ErrorCode = code
            });
            return this;
        }

        public FakeTransport Enqueue(Func<string, string, object> responder)
        {
            _responders.Enqueue(responder);
            return this;
        }

        public Task<TransportResult> SendAsync(
            string method, string path, string jsonBody, string bearerToken, CancellationToken ct)
        {
            Requests.Add((method, path, jsonBody));
            BearerTokensSeen.Add(bearerToken);

            if (_responders.Count == 0)
            {
                return Task.FromResult(new TransportResult
                {
                    Success = false,
                    Error = "FakeTransport has no queued response for " + path,
                    ErrorCode = "NO_STUB"
                });
            }

            var responder = _responders.Dequeue();
            var result = responder(method, jsonBody);

            if (result is TransportResult tr)
            {
                return Task.FromResult(tr);
            }

            return Task.FromResult(new TransportResult { Success = true, StatusCode = 200, Body = result as string });
        }
    }

    public class CoreTests
    {
        private static SisterShipOptions Opts(int retries = 0) => new SisterShipOptions
        {
            BackendUrl = "https://example.test",
            MaxRetries = retries
        };

        private static string ProfileJson(string token, string playerId = "p_1") => JsonConvert.SerializeObject(new
        {
            success = true,
            playerId,
            sessionToken = token,
            displayName = "Tester"
        });

        [Fact]
        public async Task Register_Succeeds_And_Checks_Token_Is_Actually_Accepted()
        {
            var transport = new FakeTransport()
                .EnqueueJson(ProfileJson("tok-123"))
                .EnqueueJson(ProfileJson("tok-123"));

            using var core = new SisterShipCore(transport, Opts());

            var result = await core.RegisterAsync("device-1", "Tester", "1.0");

            Assert.True(result.Success);
            Assert.True(core.IsAuthenticated);
            Assert.True(core.IsConnected);
            Assert.Equal(Shared.SisterShipState.Connected, core.State);
            // Must have made the second (authenticated) call to prove the token.
            Assert.Equal(2, transport.Requests.Count);
            Assert.Equal("/api/v1/profile", transport.Requests[1].Path);
            Assert.Equal("tok-123", transport.BearerTokensSeen[1]);
        }

        [Fact]
        public async Task Register_Does_Not_Claim_Connected_If_Second_Call_Fails()
        {
            var transport = new FakeTransport()
                .EnqueueJson(ProfileJson("tok-123"))
                .EnqueueFailure("HTTP_401", "unauthorized");

            using var core = new SisterShipCore(transport, Opts());

            var result = await core.RegisterAsync("device-1", "Tester", "1.0");

            Assert.False(result.Success);
            // A reachable server must never imply an authenticated session.
            Assert.False(core.IsAuthenticated);
            Assert.False(core.IsConnected);
            Assert.Equal(Shared.SisterShipState.Failed, core.State);
        }

        [Fact]
        public async Task Register_Fails_When_Server_Returns_No_Token()
        {
            // Server replies 200 but omits sessionToken. The core must not
            // treat that as authenticated, and must not issue a second call.
            var transport = new FakeTransport()
                .EnqueueJson(JsonConvert.SerializeObject(new { success = true, playerId = "p_1" }));

            using var core = new SisterShipCore(transport, Opts());

            var result = await core.RegisterAsync("device-1", "Tester", "1.0");

            Assert.False(result.Success);
            Assert.False(core.IsAuthenticated);
            Assert.Single(transport.Requests);
        }

        [Fact]
        public async Task State_Changes_Are_Raised_In_Order()
        {
            var transport = new FakeTransport()
                .EnqueueJson(ProfileJson("t"))
                .EnqueueJson(ProfileJson("t"));

            using var core = new SisterShipCore(transport, Opts());

            var seen = new List<Shared.SisterShipState>();
            core.StateChanged += s => seen.Add(s);

            await core.RegisterAsync("d", "n", "v");

            // NotInitialized -> Initializing -> Connecting -> Authenticating -> Connected
            Assert.Equal(
                new[]
                {
                    Shared.SisterShipState.Initializing,
                    Shared.SisterShipState.Connecting,
                    Shared.SisterShipState.Authenticating,
                    Shared.SisterShipState.Connected
                },
                seen);
        }

        [Fact]
        public async Task State_Not_Raised_When_Unchanged()
        {
            var transport = new FakeTransport()
                .EnqueueJson(ProfileJson("t"))
                .EnqueueJson(ProfileJson("t"));

            using var core = new SisterShipCore(transport, Opts());
            int count = 0;
            core.StateChanged += _ => count++;

            await core.RegisterAsync("d", "n", "v");
            Assert.Equal(4, count);

            // Registering again from Connected re-enters the same four states;
            // a transition to the state we are already in must not fire.
            transport.EnqueueJson(ProfileJson("t")).EnqueueJson(ProfileJson("t"));
            await core.RegisterAsync("d", "n", "v");
            Assert.Equal(8, count);
        }

        [Fact]
        public async Task Refresh_Drops_Token_When_Server_Rejects_Session()
        {
            var transport = new FakeTransport()
                .EnqueueJson(ProfileJson("t"))
                .EnqueueJson(ProfileJson("t"))
                .EnqueueFailure("HTTP_401", "expired");

            using var core = new SisterShipCore(transport, Opts());
            await core.RegisterAsync("d", "n", "v");
            Assert.True(core.IsAuthenticated);

            var refreshed = await core.RefreshAuthenticationAsync();

            Assert.False(refreshed.Success);
            Assert.False(core.IsAuthenticated);
            Assert.Equal(Shared.SisterShipState.Disconnected, core.State);
        }

        [Fact]
        public async Task Refresh_Without_Session_Fails_Without_Calling_Server()
        {
            var transport = new FakeTransport();
            using var core = new SisterShipCore(transport, Opts());

            var result = await core.RefreshAuthenticationAsync();

            Assert.False(result.Success);
            Assert.Equal("NOT_AUTHENTICATED", result.ErrorCode);
            Assert.Empty(transport.Requests);
        }

        [Fact]
        public async Task Transient_Failure_Is_Retried_But_Permanent_Failure_Is_Not()
        {
            var transport = new FakeTransport()
                .EnqueueFailure("TIMEOUT", "timed out")
                .EnqueueFailure("TIMEOUT", "timed out")
                .EnqueueJson(JsonConvert.SerializeObject(new { success = true, motd = "hi" }));

            using var core = new SisterShipCore(transport, Opts(retries: 2));

            var result = await core.GetGameConfigurationAsync();

            Assert.True(result.Success);
            Assert.Equal(3, transport.Requests.Count);
        }

        [Fact]
        public async Task Permanent_Failure_Is_Not_Retried()
        {
            var transport = new FakeTransport().EnqueueFailure("HTTP_400", "bad request");
            using var core = new SisterShipCore(transport, Opts(retries: 3));

            var result = await core.GetGameConfigurationAsync();

            Assert.False(result.Success);
            Assert.Single(transport.Requests);
        }

        [Fact]
        public async Task Retry_Budget_Is_Respected()
        {
            var transport = new FakeTransport()
                .EnqueueFailure("TRANSPORT_ERROR", "offline")
                .EnqueueFailure("TRANSPORT_ERROR", "offline")
                .EnqueueFailure("TRANSPORT_ERROR", "offline")
                .EnqueueFailure("TRANSPORT_ERROR", "offline")
                .EnqueueFailure("TRANSPORT_ERROR", "offline");

            using var core = new SisterShipCore(transport, Opts(retries: 2));

            await core.GetGameConfigurationAsync();

            // initial attempt + 2 retries
            Assert.Equal(3, transport.Requests.Count);
        }

        [Fact]
        public async Task Malformed_Json_Is_Reported_Not_Thrown()
        {
            var transport = new FakeTransport().EnqueueJson("{ this is not json ");
            using var core = new SisterShipCore(transport, Opts());

            var result = await core.GetGameConfigurationAsync();

            Assert.False(result.Success);
            Assert.Equal("BAD_JSON", result.ErrorCode);
        }

        [Fact]
        public async Task Reset_Clears_Session_And_State()
        {
            var transport = new FakeTransport()
                .EnqueueJson(ProfileJson("t"))
                .EnqueueJson(ProfileJson("t"));

            using var core = new SisterShipCore(transport, Opts());
            await core.RegisterAsync("d", "n", "v");

            core.Reset();

            Assert.False(core.IsAuthenticated);
            Assert.Equal(Shared.SisterShipState.NotInitialized, core.State);
            Assert.Equal(string.Empty, core.PlayerId);
        }

        [Fact]
        public async Task MarkDisconnected_Clears_Auth()
        {
            var transport = new FakeTransport()
                .EnqueueJson(ProfileJson("t"))
                .EnqueueJson(ProfileJson("t"));

            using var core = new SisterShipCore(transport, Opts());
            await core.RegisterAsync("d", "n", "v");

            core.MarkDisconnected("network lost");

            Assert.False(core.IsAuthenticated);
            Assert.Equal(Shared.SisterShipState.Disconnected, core.State);
            Assert.Equal("network lost", core.LastError);
        }

        [Fact]
        public void Constructor_Rejects_Null_Transport()
        {
            Assert.Throws<ArgumentNullException>(() => new SisterShipCore(null, Opts()));
        }

        [Fact]
        public void HttpTransport_Requires_BaseUrl()
        {
            Assert.Throws<ArgumentException>(() => new HttpSisterShipTransport(""));
            Assert.Throws<ArgumentException>(() => new HttpSisterShipTransport(null));
        }

        [Fact]
        public async Task Attestation_Endpoints_Are_Exposed()
        {
            var transport = new FakeTransport()
                .EnqueueJson(JsonConvert.SerializeObject(new { success = true, nonce = "n1", expiresInSeconds = 300 }))
                .EnqueueJson(JsonConvert.SerializeObject(new { success = true, verdict = "VERIFIED", reason = "OK" }));

            using var core = new SisterShipCore(transport, Opts());

            var challenge = await core.RequestAttestationChallengeAsync();
            Assert.True(challenge.Success);
            Assert.Equal("n1", challenge.Nonce);

            var verdict = await core.SubmitAttestationAsync("n1", "token");
            Assert.True(verdict.Success);
            Assert.Equal("VERIFIED", verdict.Verdict);
        }
    }
}
