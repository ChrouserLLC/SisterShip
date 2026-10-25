using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using SisterShip.Server.Data;
using SisterShip.Server.Services;
using SisterShip.Shared;

namespace SisterShip.Server.Api
{
    /// <summary>
    /// Versioned REST surface. Everything lives under /api/v1 so a future v2 can
    /// be added without breaking existing clients.
    /// </summary>
    public static class V1Endpoints
    {
        public static void MapV1(this IEndpointRouteBuilder app, IStore store, IMetaAttestationService meta,
            MetaOptions metaOptions, IPlayFabTicketService playFab, bool isProduction, string adminKey)
        {
            // When attestation is required, gameplay endpoints refuse a session
            // that has not passed it. The client-side IsAttestationVerified flag
            // is never trusted; only what this server recorded counts.
            bool attestationRequired = metaOptions != null && metaOptions.Enabled && metaOptions.Required;

            var v1 = app.MapGroup("/api/v1");

            // ---- health (unauthenticated) ----
            v1.MapGet("/health", () => Results.Ok(new
            {
                success = true,
                service = "SisterShip",
                version = "1.0.0",
                players = store.PlayerCount(),
                sessions = store.SessionCount(),
                rooms = store.RoomCount(),
                attestationConfigured = meta.IsConfigured,
                playFabConfigured = playFab.IsConfigured,
                persistence = store.PersistenceEnabled,
                utc = DateTimeOffset.UtcNow
            }));

            // ---- session ----
            v1.MapPost("/session/register", async (HttpContext ctx, RegisterRequest req) =>
            {
                if (req == null)
                {
                    return Bad("BAD_REQUEST", "A request body is required.");
                }

                // Identity. A device ID is not a secret, so it is no longer enough
                // to register as a player: the caller must present a PlayFab
                // session ticket, and the account is whoever PlayFab says owns it.
                string loginKey;
                string playFabId = null;
                if (playFab.IsConfigured)
                {
                    playFabId = await playFab.AuthenticateAsync(req.PlayFabSessionTicket, ctx.RequestAborted);
                    if (playFabId == null)
                    {
                        return Unauthorized("A valid PlayFab session ticket is required.");
                    }
                    loginKey = "pf:" + playFabId;
                }
                else if (isProduction)
                {
                    return Results.Json(new ApiResult
                    {
                        Success = false,
                        Error = "Registration is unavailable: PlayFab is not configured on the server.",
                        ErrorCode = "SERVER_NOT_CONFIGURED"
                    }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                else
                {
                    // Development only: device-ID registration for local testing.
                    if (string.IsNullOrWhiteSpace(req.DeviceId))
                    {
                        return Bad("DEVICE_ID_REQUIRED", "A stable device identifier is required.");
                    }
                    if (req.DeviceId.Length > 200)
                    {
                        return Bad("DEVICE_ID_TOO_LONG", "deviceId exceeds 200 characters.");
                    }
                    loginKey = "dev:" + req.DeviceId;
                }

                var player = store.GetOrCreatePlayer(loginKey, req.DisplayName, req.ClientVersion);
                if (playFabId != null) player.PlayFabId = playFabId;
                var session = store.CreateSession(player.PlayerId, TimeSpan.FromHours(12));

                return Results.Ok(new PlayerProfileDto
                {
                    Success = true,
                    PlayerId = player.PlayerId,
                    SessionToken = session.Token,
                    DisplayName = player.DisplayName,
                    IsModerated = player.IsRestricted,
                    ModerationReason = player.RestrictionReason,
                    CreatedUtc = player.CreatedUtc,
                    CompletedMatches = player.CompletedMatches
                });
            });

            // ---- profile (authenticated) ----
            v1.MapGet("/profile", async (HttpContext ctx) =>
            {
                var player = await Auth.AuthenticateAsync(ctx, store);
                if (player == null)
                {
                    return Unauthorized("A valid session token is required.");
                }

                return Results.Ok(new PlayerProfileDto
                {
                    Success = true,
                    PlayerId = player.PlayerId,
                    SessionToken = Auth.TokenFrom(ctx),
                    DisplayName = player.DisplayName,
                    IsModerated = player.IsRestricted,
                    ModerationReason = player.RestrictionReason,
                    CreatedUtc = player.CreatedUtc,
                    CompletedMatches = player.CompletedMatches
                });
            });

            // ---- game config (authenticated) ----
            v1.MapGet("/config", async (HttpContext ctx) =>
            {
                var player = await Auth.AuthenticateAsync(ctx, store);
                if (player == null)
                {
                    return Unauthorized("A valid session token is required.");
                }

                if (attestationRequired && !store.IsSessionAttested(Auth.TokenFrom(ctx)))
                {
                    return NotAttested();
                }

                var cfg = store.GetConfig();

                // A moderated player must not receive playable configuration.
                if (player.IsRestricted)
                {
                    return Results.Ok(new GameConfigurationDto
                    {
                        Success = false,
                        MaintenanceMode = true,
                        MaintenanceMessage = player.RestrictionReason ?? "Account is restricted.",
                        Error = "RESTRICTED",
                        ErrorCode = "RESTRICTED"
                    });
                }

                return Results.Ok(new GameConfigurationDto
                {
                    Success = true,
                    Motd = cfg.Motd,
                    RequiredVersion = cfg.RequiredVersion,
                    MaxPlayersPerRoom = cfg.MaxPlayersPerRoom,
                    MaintenanceMode = cfg.MaintenanceMode,
                    MaintenanceMessage = cfg.MaintenanceMessage
                });
            });

            // ---- room directory (authenticated) ----
            v1.MapGet("/rooms", async (HttpContext ctx) =>
            {
                var player = await Auth.AuthenticateAsync(ctx, store);
                if (player == null)
                {
                    return Unauthorized("A valid session token is required.");
                }

                if (player.IsRestricted)
                {
                    return Bad("RESTRICTED", "Account is restricted.");
                }

                if (attestationRequired && !store.IsSessionAttested(Auth.TokenFrom(ctx)))
                {
                    return NotAttested();
                }

                var list = store.PublicRooms()
                    .Select(r => new RoomDirectoryEntryDto
                    {
                        Success = true,
                        RoomId = r.RoomId,
                        RoomName = r.RoomName,
                        CurrentPlayers = r.CurrentPlayers,
                        MaxPlayers = r.MaxPlayers,
                        IsPublic = r.IsPublic,
                        MapName = r.MapName,
                        PhotonRoomName = r.PhotonRoomName
                    })
                    .ToList();

                return Results.Ok(new RoomListDto { Success = true, Rooms = list });
            });

            // Advertise (or refresh) the caller's room. Called by the Photon master
            // client every ~30s; entries not refreshed for 5 minutes disappear.
            v1.MapPost("/rooms", async (HttpContext ctx, RoomUpsertRequest req) =>
            {
                var player = await Auth.AuthenticateAsync(ctx, store);
                if (player == null)
                {
                    return Unauthorized("A valid session token is required.");
                }
                if (player.IsRestricted)
                {
                    return Bad("RESTRICTED", "Account is restricted.");
                }
                if (attestationRequired && !store.IsSessionAttested(Auth.TokenFrom(ctx)))
                {
                    return NotAttested();
                }
                if (req == null || string.IsNullOrWhiteSpace(req.RoomId) || req.RoomId.Length > 64)
                {
                    return Bad("BAD_ROOM", "roomId is required (max 64 characters).");
                }

                int cap = Math.Max(1, store.GetConfig().MaxPlayersPerRoom);
                req.MaxPlayers = Math.Max(1, Math.Min(cap, req.MaxPlayers <= 0 ? cap : req.MaxPlayers));
                req.CurrentPlayers = Math.Max(0, Math.Min(req.MaxPlayers, req.CurrentPlayers));
                req.RoomName = Clip(req.RoomName, 64);
                req.MapName = Clip(req.MapName, 64);
                req.PhotonRoomName = Clip(req.PhotonRoomName, 64);

                if (store.UpsertRoom(req, player.PlayerId, out var room) == IStore.UpsertOutcome.NotOwner)
                {
                    return Results.Json(new ApiResult
                    {
                        Success = false,
                        Error = "That room is advertised by another player.",
                        ErrorCode = "NOT_ROOM_OWNER"
                    }, statusCode: StatusCodes.Status403Forbidden);
                }
                return Results.Ok(new ApiResult { Success = true });
            });

            v1.MapDelete("/rooms/{roomId}", async (HttpContext ctx, string roomId) =>
            {
                var player = await Auth.AuthenticateAsync(ctx, store);
                if (player == null)
                {
                    return Unauthorized("A valid session token is required.");
                }
                store.RemoveRoom(roomId, player.PlayerId);
                return Results.Ok(new ApiResult { Success = true });
            });

            // ---- admin (operator only, X-Admin-Key) ----
            // Game configuration was previously impossible to set, so MOTD and the
            // required version were always blank.
            v1.MapPut("/admin/config", (HttpContext ctx, GameConfigurationDto cfg) =>
            {
                if (!IsAdmin(ctx, adminKey))
                {
                    return Unauthorized("Admin key required.");
                }
                if (cfg == null)
                {
                    return Bad("BAD_REQUEST", "A configuration body is required.");
                }
                store.SetConfig(cfg);
                store.SaveIfDirty();
                return Results.Ok(store.GetConfig());
            });

            v1.MapPost("/admin/players/{playerId}/restriction", (HttpContext ctx, string playerId, RestrictionRequest req) =>
            {
                if (!IsAdmin(ctx, adminKey))
                {
                    return Unauthorized("Admin key required.");
                }
                if (req == null)
                {
                    return Bad("BAD_REQUEST", "A body is required.");
                }
                DateTimeOffset? until = req.Hours > 0 ? DateTimeOffset.UtcNow.AddHours(req.Hours) : (DateTimeOffset?)null;
                if (!store.SetRestriction(playerId, req.Restricted, Clip(req.Reason, 200), until))
                {
                    return Results.Json(new ApiResult { Success = false, Error = "Unknown player.", ErrorCode = "NOT_FOUND" },
                        statusCode: StatusCodes.Status404NotFound);
                }
                store.SaveIfDirty();
                return Results.Ok(new ApiResult { Success = true });
            });

            // ---- moderation (authenticated) ----
            v1.MapGet("/moderation/status", async (HttpContext ctx) =>
            {
                var player = await Auth.AuthenticateAsync(ctx, store);
                if (player == null)
                {
                    return Unauthorized("A valid session token is required.");
                }

                return Results.Ok(new ModerationStatusDto
                {
                    Success = true,
                    IsRestricted = player.IsRestricted,
                    RestrictionType = player.IsRestricted ? "ACCOUNT" : null,
                    ExpiresUtc = player.RestrictionExpiresUtc
                });
            });

            // ---- attestation ----
            v1.MapGet("/attestation/challenge", async (HttpContext ctx) =>
            {
                var player = await Auth.AuthenticateAsync(ctx, store);
                if (player == null)
                {
                    return Unauthorized("A valid session token is required.");
                }

                int ttl = 300;
                string nonce = store.IssueChallenge(player.PlayerId, TimeSpan.FromSeconds(ttl));

                return Results.Ok(new ChallengeResponseDto
                {
                    Success = true,
                    Nonce = nonce,
                    ExpiresInSeconds = ttl
                });
            });

            v1.MapPost("/attestation/verify", async (HttpContext ctx, AttestationRequest req) =>
            {
                var player = await Auth.AuthenticateAsync(ctx, store);
                if (player == null)
                {
                    return Unauthorized("A valid session token is required.");
                }

                if (req == null || string.IsNullOrWhiteSpace(req.Nonce) || string.IsNullOrWhiteSpace(req.Token))
                {
                    return Bad("MISSING_FIELDS", "nonce and token are both required.");
                }

                // Single-use: consuming removes the nonce, so a replay fails.
                var challenge = store.ConsumeChallenge(req.Nonce, player.PlayerId);
                if (challenge == null)
                {
                    return Results.Ok(new AttestationVerifyResponseDto
                    {
                        Success = false,
                        Verdict = "INVALID_ATTESTATION",
                        Reason = "NONCE_UNKNOWN_USED_OR_EXPIRED"
                    });
                }

                // The token must carry the exact nonce we issued and just consumed.
                var result = await meta.VerifyAsync(req.Token, challenge.Nonce, ctx.RequestAborted);

                if (result.Verdict == "VERIFIED")
                {
                    store.MarkSessionAttested(Auth.TokenFrom(ctx));
                }

                return Results.Ok(new AttestationVerifyResponseDto
                {
                    Success = result.Verdict == "VERIFIED",
                    Verdict = result.Verdict,
                    Reason = result.Reason
                });
            });
        }

        private static IResult Bad(string code, string message)
            => Results.Json(new ApiResult { Success = false, Error = message, ErrorCode = code },
                            statusCode: StatusCodes.Status400BadRequest);

        private static string Clip(string value, int max)
            => string.IsNullOrEmpty(value) ? value : (value.Length > max ? value.Substring(0, max) : value);

        /// <summary>Constant-time admin key check. An unset key closes the admin endpoints.</summary>
        private static bool IsAdmin(HttpContext ctx, string adminKey)
        {
            if (string.IsNullOrEmpty(adminKey)) return false;
            string presented = ctx.Request.Headers["X-Admin-Key"].ToString();
            if (string.IsNullOrEmpty(presented)) return false;
            byte[] a = System.Text.Encoding.UTF8.GetBytes(presented);
            byte[] b = System.Text.Encoding.UTF8.GetBytes(adminKey);
            return a.Length == b.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
        }

        public class RestrictionRequest
        {
            public bool Restricted { get; set; }
            public string Reason { get; set; }

            /// <summary>Duration in hours; 0 or less = until lifted.</summary>
            public double Hours { get; set; }
        }

        private static IResult NotAttested()
            => Results.Json(new ApiResult
                            {
                                Success = false,
                                Error = "This session has not passed device attestation.",
                                ErrorCode = "ATTESTATION_REQUIRED"
                            },
                            statusCode: StatusCodes.Status403Forbidden);

        private static IResult Unauthorized(string message)
            => Results.Json(new ApiResult { Success = false, Error = message, ErrorCode = "UNAUTHORIZED" },
                            statusCode: StatusCodes.Status401Unauthorized);
    }
}
