using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using SisterShip.Shared;

namespace SisterShip.Client
{
    /// <summary>Configuration supplied by the Unity layer.</summary>
    public class SisterShipOptions
    {
        public string BackendUrl { get; set; } = "http://localhost:5199";
        public string Environment { get; set; } = "Development";
        public int MaxRetries { get; set; } = 2;
        public bool AttestationEnabled { get; set; }
        public Shared.LogLevel LogLevel { get; set; } = Shared.LogLevel.Info;
    }

    /// <summary>Diagnostics sink, implemented by the Unity layer.</summary>
    public interface ISisterShipLogger
    {
        void Log(Shared.LogLevel level, string message);
    }

    public class NullLogger : ISisterShipLogger
    {
        public void Log(Shared.LogLevel level, string message) { }
    }

    /// <summary>
    /// Transport-agnostic SisterShip core: owns the state machine, the session
    /// token, retry/backoff and the typed API. The Unity MonoBehaviour is a thin
    /// adapter over this class.
    /// </summary>
    public class SisterShipCore : IDisposable
    {
        /// <summary>
        /// Serialisation settings shared by every response.
        /// Matching is case-insensitive so PascalCase DTOs bind to the
        /// camelCase JSON that ASP.NET Core emits.
        /// </summary>
        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            MissingMemberHandling = MissingMemberHandling.Ignore
        };

        private readonly ISisterShipTransport _transport;
        private readonly ISisterShipLogger _logger;
        private readonly SisterShipOptions _options;
        private readonly SemaphoreSlim _authGate = new SemaphoreSlim(1, 1);

        private string _bearerToken = string.Empty;
        private bool _disposed;

        public SisterShipCore(
            ISisterShipTransport transport,
            SisterShipOptions options,
            ISisterShipLogger logger = null)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _logger = logger ?? new NullLogger();
            State = Shared.SisterShipState.NotInitialized;
        }

        public event Action<Shared.SisterShipState> StateChanged;

        public Shared.SisterShipState State { get; private set; } = Shared.SisterShipState.NotInitialized;

        public bool IsInitialized => State != Shared.SisterShipState.NotInitialized;
        public bool IsConnected => State == Shared.SisterShipState.Connected;
        public bool IsAuthenticated => !string.IsNullOrEmpty(_bearerToken);

        public string LastError { get; private set; } = string.Empty;
        public string PlayerId { get; private set; } = string.Empty;
        public Shared.SisterShipState CurrentState => State;

        private void SetState(Shared.SisterShipState next)
        {
            if (State == next)
            {
                return;
            }

            State = next;
            _logger.Log(Shared.LogLevel.Info, "SisterShip state -> " + next);
            StateChanged?.Invoke(next);
        }

        /// <summary>
        /// Registers this device and obtains a session token.
        ///
        /// The session is only reported authenticated after re-reading the
        /// profile through the authenticated endpoint. A reachable server URL
        /// never implies a valid session.
        /// </summary>
        public Task<PlayerProfileDto> RegisterAsync(
            string deviceId,
            string displayName,
            string clientVersion,
            CancellationToken cancellationToken = default)
            => RegisterAsync(deviceId, displayName, clientVersion, null, cancellationToken);

        /// <summary>
        /// Registers using the player's PlayFab session ticket, which is what a
        /// production server requires. deviceId is only used by development servers.
        /// </summary>
        public async Task<PlayerProfileDto> RegisterAsync(
            string deviceId,
            string displayName,
            string clientVersion,
            string playFabSessionTicket,
            CancellationToken cancellationToken = default)
        {
            SetState(Shared.SisterShipState.Initializing);
            SetState(Shared.SisterShipState.Connecting);

            PlayerProfileDto registered = await PostAsync<PlayerProfileDto>(
                "/api/v1/session/register",
                new RegisterRequest
                {
                    DeviceId = deviceId,
                    DisplayName = displayName,
                    ClientVersion = clientVersion,
                    PlayFabSessionTicket = playFabSessionTicket
                },
                cancellationToken).ConfigureAwait(false);

            if (registered == null || !registered.Success || string.IsNullOrEmpty(registered.SessionToken))
            {
                SetState(Shared.SisterShipState.Failed);

                // Never hand back a Success=true DTO. The server said 200, but
                // without a token we are not authenticated, and the caller must
                // not be able to mistake this for a successful registration.
                return new PlayerProfileDto
                {
                    Success = false,
                    Error = string.IsNullOrEmpty(registered?.SessionToken)
                        ? "Server did not return a session token"
                        : (registered?.Error ?? "Register failed"),
                    ErrorCode = "REGISTER_INCOMPLETE"
                };
            }

            _bearerToken = registered.SessionToken;
            PlayerId = registered.PlayerId ?? string.Empty;

            // Prove the token is actually accepted.
            SetState(Shared.SisterShipState.Authenticating);
            PlayerProfileDto verified = await GetAsync<PlayerProfileDto>(
                "/api/v1/profile", cancellationToken).ConfigureAwait(false);

            if (verified == null || !verified.Success)
            {
                // Token rejected - never leave a half-authenticated state.
                _bearerToken = string.Empty;
                SetState(Shared.SisterShipState.Failed);
                LastError = verified?.Error ?? "Session token was not accepted";
                return verified ?? new PlayerProfileDto { Success = false, Error = LastError };
            }

            SetState(Shared.SisterShipState.Connected);
            return verified;
        }

        public Task<PlayerProfileDto> GetPlayerProfileAsync(CancellationToken ct = default)
            => GetAsync<PlayerProfileDto>("/api/v1/profile", ct);

        public Task<GameConfigurationDto> GetGameConfigurationAsync(CancellationToken ct = default)
            => GetAsync<GameConfigurationDto>("/api/v1/config", ct);

        public Task<RoomListDto> GetPublicRoomsAsync(CancellationToken ct = default)
            => GetAsync<RoomListDto>("/api/v1/rooms", ct);

        public Task<ModerationStatusDto> GetModerationStatusAsync(CancellationToken ct = default)
            => GetAsync<ModerationStatusDto>("/api/v1/moderation/status", ct);

        public async Task<PlayerProfileDto> RefreshAuthenticationAsync(CancellationToken ct = default)
        {
            if (!IsAuthenticated)
            {
                return new PlayerProfileDto
                {
                    Success = false,
                    Error = "No session to refresh",
                    ErrorCode = "NOT_AUTHENTICATED"
                };
            }

            await _authGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                SetState(Shared.SisterShipState.Authenticating);
                PlayerProfileDto profile =
                    await GetAsync<PlayerProfileDto>("/api/v1/profile", ct).ConfigureAwait(false);

                if (profile != null && profile.Success)
                {
                    SetState(Shared.SisterShipState.Connected);
                }
                else
                {
                    // Expired or revoked: drop the token and fail closed.
                    _bearerToken = string.Empty;
                    SetState(Shared.SisterShipState.Disconnected);
                }

                return profile ?? new PlayerProfileDto { Success = false, Error = "No response" };
            }
            finally
            {
                _authGate.Release();
            }
        }

        public Task<ChallengeResponseDto> RequestAttestationChallengeAsync(CancellationToken ct = default)
            => GetAsync<ChallengeResponseDto>("/api/v1/attestation/challenge", ct);

        public Task<AttestationVerifyResponseDto> SubmitAttestationAsync(
            string nonce, string token, CancellationToken ct = default)
            => PostAsync<AttestationVerifyResponseDto>(
                "/api/v1/attestation/verify",
                new AttestationRequest { Nonce = nonce, Token = token },
                ct);

        /// <summary>Advertises (or refreshes) a room in the directory. Call every ~30s while hosting.</summary>
        public Task<ApiResult> UpsertRoomAsync(RoomUpsertRequest room, CancellationToken ct = default)
            => PostAsync<ApiResult>("/api/v1/rooms", room, ct);

        /// <summary>Removes a room this player advertised.</summary>
        public Task<ApiResult> RemoveRoomAsync(string roomId, CancellationToken ct = default)
            => SendWithRetryAsync<ApiResult>(
                () => _transport.SendAsync("DELETE", "/api/v1/rooms/" + Uri.EscapeDataString(roomId ?? string.Empty),
                    null, _bearerToken, ct), ct);

        public void MarkDisconnected(string reason = null)
        {
            _bearerToken = string.Empty;
            LastError = reason ?? string.Empty;
            SetState(Shared.SisterShipState.Disconnected);
        }

        public void Reset()
        {
            _bearerToken = string.Empty;
            PlayerId = string.Empty;
            LastError = string.Empty;
            SetState(Shared.SisterShipState.NotInitialized);
        }

        private Task<T> GetAsync<T>(string path, CancellationToken ct) where T : ApiResult, new()
            => SendWithRetryAsync<T>(() => _transport.SendAsync("GET", path, null, _bearerToken, ct), ct);

        private Task<T> PostAsync<T>(string path, object body, CancellationToken ct) where T : ApiResult, new()
        {
            string json = JsonConvert.SerializeObject(body);
            return SendWithRetryAsync<T>(
                () => _transport.SendAsync("POST", path, json, _bearerToken, ct), ct);
        }

        private async Task<T> SendWithRetryAsync<T>(Func<Task<TransportResult>> send, CancellationToken ct)
            where T : ApiResult, new()
        {
            TransportResult last = null;

            for (int attempt = 0; attempt <= _options.MaxRetries; attempt++)
            {
                ct.ThrowIfCancellationRequested();

                if (attempt > 0)
                {
                    int delayMs = (int)(500 * Math.Pow(2, attempt - 1));
                    _logger.Log(Shared.LogLevel.Debug, "Retrying in " + delayMs + "ms (attempt " + attempt + ")");
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }

                last = await send().ConfigureAwait(false);

                T parsed = Materialize<T>(last);
                if (parsed != null && parsed.Success)
                {
                    return parsed;
                }

                // Only retry failures a retry could actually fix.
                if (last == null || !last.IsTransient)
                {
                    break;
                }
            }

            T result = Materialize<T>(last);
            if (result != null && !result.Success && string.IsNullOrEmpty(result.Error))
            {
                result.Error = last?.Error;
                result.ErrorCode = last?.ErrorCode;
            }
            return result ?? new T { Success = false, Error = "No response" };
        }

        private static T Materialize<T>(TransportResult result) where T : ApiResult, new()
        {
            if (result == null)
            {
                return null;
            }

            if (!result.Success && string.IsNullOrWhiteSpace(result.Body))
            {
                return new T
                {
                    Success = false,
                    Error = result.Error,
                    ErrorCode = result.ErrorCode
                };
            }

            try
            {
                // ASP.NET Core serialises with camelCase by default, while the
                // DTOs are PascalCase. Newtonsoft is case-sensitive by default,
                // so an explicit setting is required or every field silently
                // deserialises to null (which previously hid the session token
                // and made register look like it "returned no token").
                return JsonConvert.DeserializeObject<T>(result.Body, JsonSettings) ?? new T
                {
                    Success = false,
                    Error = result.Error,
                    ErrorCode = result.ErrorCode
                };
            }
            catch (Exception)
            {
                return new T
                {
                    Success = false,
                    Error = "Malformed response from server",
                    ErrorCode = "BAD_JSON"
                };
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            (_transport as IDisposable)?.Dispose();
            _authGate.Dispose();
        }
    }
}
