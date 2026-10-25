namespace SisterShip.Shared
{
    /// <summary>Verbosity of the client logger.</summary>
    public enum LogLevel
    {
        Debug = 0,
        Info = 1,
        Warning = 2,
        Error = 3,
        None = 4
    }

    /// <summary>Client connection lifecycle. Exposed verbatim to Unity.</summary>
    public enum SisterShipState
    {
        NotInitialized = 0,
        Initializing = 1,
        Connecting = 2,
        Authenticating = 3,
        Connected = 4,
        Disconnected = 5,
        Failed = 6
    }

    /// <summary>Standard envelope so the client never has to guess a response shape.</summary>
    public class ApiResult
    {
        public bool Success { get; set; }
        public string Error { get; set; }
        public string ErrorCode { get; set; }
    }

    public class PlayerProfileDto : ApiResult
    {
        public string PlayerId { get; set; }
        public string SessionToken { get; set; }
        public string DisplayName { get; set; }
        public bool IsModerated { get; set; }
        public string ModerationReason { get; set; }
        public System.DateTimeOffset CreatedUtc { get; set; }
        public int CompletedMatches { get; set; }
    }

    public class GameConfigurationDto : ApiResult
    {
        public string Motd { get; set; }
        public string RequiredVersion { get; set; }
        public int MaxPlayersPerRoom { get; set; }
        public bool MaintenanceMode { get; set; }
        public string MaintenanceMessage { get; set; }
    }

    /// <summary>
    /// A room entry. SisterShip is the directory only; Photon owns the actual
    /// transport and room lifetime.
    /// </summary>
    public class RoomDirectoryEntryDto : ApiResult
    {
        public string RoomId { get; set; }
        public string RoomName { get; set; }
        public int CurrentPlayers { get; set; }
        public int MaxPlayers { get; set; }
        public bool IsPublic { get; set; }
        public string MapName { get; set; }
        public string PhotonRoomName { get; set; }
    }

    public class RoomListDto : ApiResult
    {
        public System.Collections.Generic.List<RoomDirectoryEntryDto> Rooms { get; set; }
            = new System.Collections.Generic.List<RoomDirectoryEntryDto>();
    }

    public class ModerationStatusDto : ApiResult
    {
        public bool IsRestricted { get; set; }
        public string RestrictionType { get; set; }
        public System.DateTimeOffset? ExpiresUtc { get; set; }
    }

    public class ChallengeResponseDto : ApiResult
    {
        public string Nonce { get; set; }
        public int ExpiresInSeconds { get; set; }
    }

    public class AttestationVerifyResponseDto : ApiResult
    {
        public string Verdict { get; set; }
        public string Reason { get; set; }
    }

    public class RegisterRequest
    {
        /// <summary>Only used by development servers. Production identifies players by PlayFabSessionTicket.</summary>
        public string DeviceId { get; set; }
        public string DisplayName { get; set; }
        public string ClientVersion { get; set; }

        /// <summary>
        /// The player's PlayFab session ticket. The server asks PlayFab who owns it;
        /// that is the identity the account is keyed on.
        /// </summary>
        public string PlayFabSessionTicket { get; set; }
    }

    public class AttestationRequest
    {
        public string Nonce { get; set; }
        public string Token { get; set; }
    }

    public class RoomUpsertRequest
    {
        public string RoomId { get; set; }
        public string RoomName { get; set; }
        public int CurrentPlayers { get; set; }
        public int MaxPlayers { get; set; }
        public bool IsPublic { get; set; }
        public string MapName { get; set; }
        public string PhotonRoomName { get; set; }
    }
}
