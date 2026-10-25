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
            MetaOptions metaOptions)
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
                utc = DateTimeOffset.UtcNow
            }));

            // ---- session ----
            v1.MapPost("/session/register", async (HttpContext ctx, RegisterRequest req) =>
            {
                if (req == null || string.IsNullOrWhiteSpace(req.DeviceId))
                {
                    return Bad("DEVICE_ID_REQUIRED", "A stable device identifier is required.");
                }

                if (req.DeviceId.Length > 200)
                {
                    return Bad("DEVICE_ID_TOO_LONG", "deviceId exceeds 200 characters.");
                }

                var player = store.GetOrCreatePlayer(req.DeviceId, req.DisplayName, req.ClientVersion);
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
