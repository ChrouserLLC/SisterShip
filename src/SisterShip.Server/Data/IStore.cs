using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using SisterShip.Shared;

namespace SisterShip.Server.Data
{
    /// <summary>
    /// In-memory store with optional snapshot persistence.
    ///
    /// Players, their moderation state and the game configuration are written to
    /// a JSON snapshot when Storage:Path is set, so a restart (Render restarts the
    /// service on every deploy) no longer forgets every player and restriction.
    /// Sessions, challenges and rooms are deliberately NOT persisted: they are
    /// short-lived, and clients simply register again after a restart.
    ///
    /// Not shared across replicas. Run one instance, or move to a database.
    /// </summary>
    public class IStore
    {
        // Players are keyed by their login identity ("pf:<PlayFabId>", or
        // "dev:<deviceId>" in development), with a second index by PlayerId so
        // looking a player up from a session is O(1) instead of a full scan.
        private readonly ConcurrentDictionary<string, PlayerRecord> _players
            = new ConcurrentDictionary<string, PlayerRecord>();
        private readonly ConcurrentDictionary<string, PlayerRecord> _playersById
            = new ConcurrentDictionary<string, PlayerRecord>();
        private readonly ConcurrentDictionary<string, SessionRecord> _sessions
            = new ConcurrentDictionary<string, SessionRecord>();
        private readonly ConcurrentDictionary<string, RoomRecord> _rooms
            = new ConcurrentDictionary<string, RoomRecord>();
        private readonly ConcurrentDictionary<string, ChallengeRecord> _challenges
            = new ConcurrentDictionary<string, ChallengeRecord>();

        private readonly object _configGate = new object();
        private GameConfigurationDto _config = new GameConfigurationDto
        {
            Success = true,
            Motd = string.Empty,
            RequiredVersion = string.Empty,
            MaxPlayersPerRoom = 10,
            MaintenanceMode = false,
            MaintenanceMessage = string.Empty
        };

        private readonly object _nonceGate = new object();
        private readonly object _saveGate = new object();
        private readonly string _snapshotPath;
        private volatile bool _dirty;

        /// <summary>Hard cap on sessions per player, so re-registering cannot grow memory without bound.</summary>
        private const int MaxSessionsPerPlayer = 5;

        public IStore() : this(null) { }

        public IStore(string snapshotPath)
        {
            _snapshotPath = string.IsNullOrWhiteSpace(snapshotPath) ? null : snapshotPath;
            Load();
        }

        public bool PersistenceEnabled => _snapshotPath != null;

        // ---- Players ----

        public PlayerRecord GetOrCreatePlayer(string loginKey, string displayName, string clientVersion)
        {
            if (string.IsNullOrWhiteSpace(loginKey))
            {
                throw new ArgumentException("A login key is required.", nameof(loginKey));
            }

            bool created = false;
            var player = _players.GetOrAdd(loginKey, key =>
            {
                created = true;
                return new PlayerRecord
                {
                    DeviceId = key,
                    PlayerId = "p_" + Guid.NewGuid().ToString("N").Substring(0, 16),
                    DisplayName = SanitizeName(displayName, key),
                    ClientVersion = clientVersion ?? string.Empty,
                    CreatedUtc = DateTimeOffset.UtcNow
                };
            });
            _playersById[player.PlayerId] = player;

            if (!created)
            {
                // Keep the latest name/version the player reported.
                string name = SanitizeName(displayName, null);
                if (!string.IsNullOrEmpty(name)) player.DisplayName = name;
                if (!string.IsNullOrEmpty(clientVersion)) player.ClientVersion = clientVersion;
            }
            ExpireRestriction(player);
            _dirty = true;
            return player;
        }

        public PlayerRecord GetPlayer(string playerId)
        {
            if (string.IsNullOrEmpty(playerId) || !_playersById.TryGetValue(playerId, out var p)) return null;
            ExpireRestriction(p);
            return p;
        }

        public PlayerRecord GetPlayerByDevice(string loginKey)
            => _players.TryGetValue(loginKey, out var p) ? p : null;

        public IEnumerable<PlayerRecord> AllPlayers() => _players.Values;

        /// <summary>Sets or clears a restriction. Persisted.</summary>
        public bool SetRestriction(string playerId, bool restricted, string reason, DateTimeOffset? expiresUtc)
        {
            var p = GetPlayer(playerId);
            if (p == null) return false;
            p.IsRestricted = restricted;
            p.RestrictionReason = restricted ? (reason ?? "Restricted") : null;
            p.RestrictionExpiresUtc = restricted ? expiresUtc : null;
            _dirty = true;
            return true;
        }

        private void ExpireRestriction(PlayerRecord p)
        {
            if (p.IsRestricted && p.RestrictionExpiresUtc.HasValue && p.RestrictionExpiresUtc.Value < DateTimeOffset.UtcNow)
            {
                p.IsRestricted = false;
                p.RestrictionReason = null;
                p.RestrictionExpiresUtc = null;
                _dirty = true;
            }
        }

        // ---- Sessions ----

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

            // Each launch registers again. Keep only the newest few sessions per
            // player so repeated registering cannot grow memory forever.
            var mine = _sessions.Values.Where(s => s.PlayerId == playerId)
                .OrderByDescending(s => s.IssuedUtc).Skip(MaxSessionsPerPlayer).ToList();
            foreach (var old in mine) _sessions.TryRemove(old.Token, out _);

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

        // ---- Rooms ----

        public enum UpsertOutcome { Ok, NotOwner }

        /// <summary>
        /// Adds or refreshes a room entry owned by <paramref name="ownerPlayerId"/>.
        /// A live entry can only be refreshed by the player who created it, and a
        /// player can only advertise one room at a time.
        /// </summary>
        public UpsertOutcome UpsertRoom(RoomUpsertRequest req, string ownerPlayerId, out RoomRecord room)
        {
            var cutoff = DateTimeOffset.UtcNow.AddMinutes(-5);
            room = null;

            if (_rooms.TryGetValue(req.RoomId, out var existing) &&
                existing.OwnerPlayerId != ownerPlayerId && existing.UpdatedUtc > cutoff)
            {
                return UpsertOutcome.NotOwner;
            }

            foreach (var kv in _rooms.Where(kv => kv.Value.OwnerPlayerId == ownerPlayerId && kv.Key != req.RoomId).ToList())
            {
                _rooms.TryRemove(kv.Key, out _);
            }

            var record = new RoomRecord { RoomId = req.RoomId, CreatedUtc = DateTimeOffset.UtcNow };
            if (existing != null && existing.OwnerPlayerId == ownerPlayerId) record.CreatedUtc = existing.CreatedUtc;
            record.OwnerPlayerId = ownerPlayerId;
            record.RoomName = req.RoomName ?? req.RoomId;
            record.CurrentPlayers = req.CurrentPlayers;
            record.MaxPlayers = req.MaxPlayers;
            record.IsPublic = req.IsPublic;
            record.MapName = req.MapName ?? string.Empty;
            record.PhotonRoomName = req.PhotonRoomName ?? string.Empty;
            record.UpdatedUtc = DateTimeOffset.UtcNow;
            _rooms[req.RoomId] = record;
            room = record;
            return UpsertOutcome.Ok;
        }

        public bool RemoveRoom(string roomId, string ownerPlayerId)
        {
            if (_rooms.TryGetValue(roomId, out var r) && r.OwnerPlayerId == ownerPlayerId)
            {
                return _rooms.TryRemove(roomId, out _);
            }
            return false;
        }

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

        /// <summary>
        /// Periodic housekeeping: drops expired sessions, expired challenges and
        /// stale rooms. Previously only rooms were pruned, so sessions and unused
        /// challenges accumulated for as long as the process ran.
        /// </summary>
        public void Prune()
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var kv in _sessions.Where(kv => kv.Value.ExpiresUtc < now).ToList())
            {
                _sessions.TryRemove(kv.Key, out _);
            }
            foreach (var kv in _challenges.Where(kv => kv.Value.ExpiresUtc < now).ToList())
            {
                _challenges.TryRemove(kv.Key, out _);
            }
            PruneStaleRooms();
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
            lock (_configGate)
            {
                return new GameConfigurationDto
                {
                    Success = true,
                    Motd = _config.Motd ?? string.Empty,
                    RequiredVersion = _config.RequiredVersion ?? string.Empty,
                    MaxPlayersPerRoom = _config.MaxPlayersPerRoom,
                    MaintenanceMode = _config.MaintenanceMode,
                    MaintenanceMessage = _config.MaintenanceMessage ?? string.Empty
                };
            }
        }

        public void SetConfig(GameConfigurationDto cfg)
        {
            if (cfg == null) return;
            lock (_configGate)
            {
                _config = new GameConfigurationDto
                {
                    Success = true,
                    Motd = cfg.Motd ?? string.Empty,
                    RequiredVersion = cfg.RequiredVersion ?? string.Empty,
                    MaxPlayersPerRoom = Math.Max(1, Math.Min(64, cfg.MaxPlayersPerRoom <= 0 ? 10 : cfg.MaxPlayersPerRoom)),
                    MaintenanceMode = cfg.MaintenanceMode,
                    MaintenanceMessage = cfg.MaintenanceMessage ?? string.Empty
                };
            }
            _dirty = true;
        }

        // ---- Persistence ----

        private class Snapshot
        {
            public Dictionary<string, PlayerRecord> Players { get; set; } = new Dictionary<string, PlayerRecord>();
            public GameConfigurationDto Config { get; set; }
            public bool ConfigSet { get; set; }
        }

        private bool _configLoadedFromSnapshot;

        /// <summary>True when the configuration came from a saved snapshot (so startup defaults must not override it).</summary>
        public bool ConfigLoadedFromSnapshot => _configLoadedFromSnapshot;

        private void Load()
        {
            if (_snapshotPath == null || !File.Exists(_snapshotPath)) return;
            try
            {
                var snap = JsonConvert.DeserializeObject<Snapshot>(File.ReadAllText(_snapshotPath));
                if (snap == null) return;
                foreach (var kv in snap.Players ?? new Dictionary<string, PlayerRecord>())
                {
                    if (kv.Value == null || string.IsNullOrEmpty(kv.Value.PlayerId)) continue;
                    _players[kv.Key] = kv.Value;
                    _playersById[kv.Value.PlayerId] = kv.Value;
                }
                if (snap.ConfigSet && snap.Config != null)
                {
                    SetConfig(snap.Config);
                    _configLoadedFromSnapshot = true;
                }
                _dirty = false;
            }
            catch (Exception)
            {
                // A corrupt snapshot must not stop the server starting. It is kept
                // on disk (renamed) so it can be inspected.
                try { File.Move(_snapshotPath, _snapshotPath + ".corrupt-" + DateTime.UtcNow.Ticks); } catch { }
            }
        }

        /// <summary>Writes the snapshot if anything changed. Safe to call often.</summary>
        public void SaveIfDirty()
        {
            if (_snapshotPath == null || !_dirty) return;
            lock (_saveGate)
            {
                if (!_dirty) return;
                _dirty = false;
                try
                {
                    var snap = new Snapshot
                    {
                        Players = _players.ToDictionary(kv => kv.Key, kv => kv.Value),
                        Config = GetConfig(),
                        ConfigSet = true
                    };
                    string dir = Path.GetDirectoryName(Path.GetFullPath(_snapshotPath));
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    string tmp = _snapshotPath + ".tmp";
                    File.WriteAllText(tmp, JsonConvert.SerializeObject(snap));
                    File.Move(tmp, _snapshotPath, true);
                }
                catch (Exception)
                {
                    _dirty = true; // try again next time
                }
            }
        }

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
                if (fallbackId == null) return null;
                // Never derive a visible name from the login key itself.
                return "Player_" + Guid.NewGuid().ToString("N").Substring(0, 6);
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
        /// <summary>The login key this record is stored under ("pf:..." or "dev:..."). Never sent to clients.</summary>
        public string DeviceId { get; set; }
        public string PlayerId { get; set; }
        public string PlayFabId { get; set; }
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
        public string OwnerPlayerId { get; set; }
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
