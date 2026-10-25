using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using SisterShip.Shared;

namespace SisterShip.Server.Data
{
    /// <summary>
    /// In-memory persistence. Deliberately simple and swappable: swap this for
    /// EF Core / SQLite / Postgres without touching the API surface.
    ///
    /// NOTE: in-memory storage does not survive a restart and is not shared
    /// across replicas. See README for the Postgres migration path.
    /// </summary>
    public class IStore
    {
        private readonly ConcurrentDictionary<string, PlayerRecord> _players
            = new ConcurrentDictionary<string, PlayerRecord>();
        private readonly ConcurrentDictionary<string, SessionRecord> _sessions
            = new ConcurrentDictionary<string, SessionRecord>();
        private readonly ConcurrentDictionary<string, RoomRecord> _rooms
            = new ConcurrentDictionary<string, RoomRecord>();
        private readonly ConcurrentDictionary<string, ChallengeRecord> _challenges
            = new ConcurrentDictionary<string, ChallengeRecord>();
        private readonly ConcurrentDictionary<string, GameConfigurationDto> _config
            = new ConcurrentDictionary<string, GameConfigurationDto>();

        private readonly object _nonceGate = new object();
        private long _nonceCounter;

        public PlayerRecord GetOrCreatePlayer(string deviceId, string displayName, string clientVersion)
        {
            if (string.IsNullOrWhiteSpace(deviceId))
            {
                deviceId = Guid.NewGuid().ToString("N");
            }

            return _players.GetOrAdd(deviceId, id => new PlayerRecord
            {
                DeviceId = id,
                PlayerId = "p_" + Guid.NewGuid().ToString("N").Substring(0, 16),
                DisplayName = SanitizeName(displayName, id),
                ClientVersion = clientVersion ?? string.Empty,
                CreatedUtc = DateTimeOffset.UtcNow
            });
        }

        public PlayerRecord GetPlayer(string playerId)
            => _players.Values.FirstOrDefault(p => p.PlayerId == playerId);

        public PlayerRecord GetPlayerByDevice(string deviceId)
            => _players.TryGetValue(deviceId, out var p) ? p : null;

        public IEnumerable<PlayerRecord> AllPlayers() => _players.Values;

        public SessionRecord CreateSession(string playerId, TimeSpan lifetime)
        {
            var session = new SessionRecord
            {
                Token = NewToken(),
                PlayerId = playerId,
                IssuedUtc = DateTimeOffset.UtcNow,
                ExpiresUtc = DateTimeOffset.UtcNow.Add(lifetime)
            };
            _sessions[session.Token] = session;
            return session;
        }

        public SessionRecord GetSession(string token)
        {
            if (string.IsNullOrEmpty(token) || !_sessions.TryGetValue(token, out var s))
            {
                return null;
            }
            if (s.ExpiresUtc < DateTimeOffset.UtcNow)
            {
                _sessions.TryRemove(token, out _);
                return null;
            }
            return s;
        }

        public void RevokeSession(string token) => _sessions.TryRemove(token, out _);

        /// <summary>
        /// Records that this session passed Meta attestation. Attestation proves
        /// something about the device and build that made THIS session, so it is
        /// stored per session, not per player: a new session must attest again.
        /// </summary>
        public void MarkSessionAttested(string token)
        {
            if (!string.IsNullOrEmpty(token) && _sessions.TryGetValue(token, out var s))
            {
                s.AttestedUtc = DateTimeOffset.UtcNow;
            }
        }

        public bool IsSessionAttested(string token)
            => GetSession(token)?.AttestedUtc != null;

        public RoomRecord UpsertRoom(RoomUpsertRequest req)
        {
            var room = _rooms.GetOrAdd(req.RoomId, _ => new RoomRecord { RoomId = req.RoomId, CreatedUtc = DateTimeOffset.UtcNow });
            room.RoomName = req.RoomName ?? room.RoomName;
            room.CurrentPlayers = req.CurrentPlayers;
            room.MaxPlayers = req.MaxPlayers;
            room.IsPublic = req.IsPublic;
            room.MapName = req.MapName ?? string.Empty;
            room.PhotonRoomName = req.PhotonRoomName ?? string.Empty;
            room.UpdatedUtc = DateTimeOffset.UtcNow;
            return room;
        }

        public void RemoveRoom(string roomId) => _rooms.TryRemove(roomId, out _);

        public IEnumerable<RoomRecord> PublicRooms()
            => _rooms.Values
                .Where(r => r.IsPublic && r.UpdatedUtc > DateTimeOffset.UtcNow.AddMinutes(-5))
                .OrderByDescending(r => r.UpdatedUtc)
                .ToList();

        public void PruneStaleRooms()
        {
            var cutoff = DateTimeOffset.UtcNow.AddMinutes(-5);
            foreach (var kv in _rooms.Where(kv => kv.Value.UpdatedUtc < cutoff).ToList())
            {
                _rooms.TryRemove(kv.Key, out _);
            }
        }

        public int RoomCount() => _rooms.Count;
        public int SessionCount() => _sessions.Count;
        public int PlayerCount() => _players.Count;

        // ---- Attestation challenges (single-use, expiring) ----

        public string IssueChallenge(string playerId, TimeSpan ttl)
        {
            lock (_nonceGate)
            {
                // Cryptographically random bytes, base64url encoded.
                var bytes = new byte[32];
                System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
                string nonce = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

                _challenges[nonce] = new ChallengeRecord
                {
                    Nonce = nonce,
                    PlayerId = playerId,
                    IssuedUtc = DateTimeOffset.UtcNow,
                    ExpiresUtc = DateTimeOffset.UtcNow.Add(ttl)
                };
                return nonce;
            }
        }

        /// <summary>
        /// Atomically claims a nonce. The record is removed on first use, so a
        /// replayed token can never verify twice.
        /// </summary>
        public ChallengeRecord ConsumeChallenge(string nonce, string playerId)
        {
            if (string.IsNullOrEmpty(nonce) || !_challenges.TryRemove(nonce, out var record))
            {
                return null;
            }

            if (record.ExpiresUtc < DateTimeOffset.UtcNow)
            {
                return null;
            }

            if (!string.IsNullOrEmpty(playerId) && !string.IsNullOrEmpty(record.PlayerId) &&
                record.PlayerId != playerId)
            {
                return null;
            }

            return record;
        }

        // ---- Game configuration ----

        public GameConfigurationDto GetConfig()
        {
            return _config.GetOrAdd("default", _ => new GameConfigurationDto
            {
                Success = true,
                Motd = string.Empty,
                RequiredVersion = string.Empty,
                MaxPlayersPerRoom = 10,
                MaintenanceMode = false
            });
        }

        public void SetConfig(GameConfigurationDto cfg) => _config["default"] = cfg;

        private static string NewToken()
        {
            var bytes = new byte[32];
            System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private static string SanitizeName(string name, string fallbackId)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return "Player_" + fallbackId.Substring(0, Math.Min(6, fallbackId.Length));
            }

            name = name.Trim();
            if (name.Length > 24)
            {
                name = name.Substring(0, 24);
            }

            // Strip control characters that could corrupt logs or UI.
            return new string(name.Where(c => !char.IsControl(c)).ToArray());
        }
    }

    public class PlayerRecord
    {
        public string DeviceId { get; set; }
        public string PlayerId { get; set; }
        public string DisplayName { get; set; }
        public string ClientVersion { get; set; }
        public DateTimeOffset CreatedUtc { get; set; }
        public bool IsRestricted { get; set; }
        public string RestrictionReason { get; set; }
        public DateTimeOffset? RestrictionExpiresUtc { get; set; }
        public int CompletedMatches { get; set; }
    }

    public class SessionRecord
    {
        public string Token { get; set; }
        public string PlayerId { get; set; }
        public DateTimeOffset IssuedUtc { get; set; }
        public DateTimeOffset ExpiresUtc { get; set; }

        /// <summary>When this session passed attestation, or null if it has not.</summary>
        public DateTimeOffset? AttestedUtc { get; set; }
    }

    public class RoomRecord
    {
        public string RoomId { get; set; }
        public string RoomName { get; set; }
        public int CurrentPlayers { get; set; }
        public int MaxPlayers { get; set; }
        public bool IsPublic { get; set; }
        public string MapName { get; set; }
        public string PhotonRoomName { get; set; }
        public DateTimeOffset CreatedUtc { get; set; }
        public DateTimeOffset UpdatedUtc { get; set; }
    }

    public class ChallengeRecord
    {
        public string Nonce { get; set; }
        public string PlayerId { get; set; }
        public DateTimeOffset IssuedUtc { get; set; }
        public DateTimeOffset ExpiresUtc { get; set; }
    }
}
