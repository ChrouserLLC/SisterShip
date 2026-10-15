using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using SisterShip.Server.Data;

namespace SisterShip.Server.Api
{
    /// <summary>Bearer token extraction and session validation.</summary>
    public static class Auth
    {
        public static string TokenFrom(HttpContext ctx)
        {
            string header = ctx.Request.Headers["Authorization"].ToString();
            if (string.IsNullOrWhiteSpace(header))
            {
                return null;
            }

            const string prefix = "Bearer ";
            if (header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return header.Substring(prefix.Length).Trim();
            }

            return null;
        }

        /// <summary>
        /// Resolves the caller's player record, or null when the token is
        /// missing, malformed, unknown or expired. Callers must treat null as
        /// "not authenticated" - never infer trust from anything else.
        /// </summary>
        public static async Task<PlayerRecord> AuthenticateAsync(HttpContext ctx, IStore store)
        {
            string token = TokenFrom(ctx);
            if (string.IsNullOrWhiteSpace(token))
            {
                return null;
            }

            var session = store.GetSession(token);
            if (session == null)
            {
                return null;
            }

            return await Task.FromResult(store.GetPlayer(session.PlayerId));
        }
    }
}
