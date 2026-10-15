// Integration test: drives the REAL SisterShip client (compiled DLL) against the
// REAL running server over HTTP. No fake transport.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using SisterShip.Client;
using SisterShip.Shared;

class IntegrationTest
{
    static int pass = 0, fail = 0;

    static void Check(string name, bool cond, string extra = "")
    {
        if (cond) { Console.WriteLine("  PASS  " + name); pass++; }
        else { Console.WriteLine("  FAIL  " + name + (extra != "" ? "  -> " + extra : "")); fail++; }
    }

    static async Task<int> Main(string[] args)
    {
        string baseUrl = args != null && args.Length > 0 ? args[0] : "http://localhost:5199";
        Console.WriteLine("\nTarget: " + baseUrl);

        // ---------- 1. Successful registration + authentication ----------
        Console.WriteLine("\n--- registration & authentication ---");
        using (var core = New(baseUrl, retries: 1))
        {
            var p = await core.RegisterAsync("unity-device-A", "Rich<Player>&Name", "2022.3.2f1");
            Check("register succeeds", p.Success, p.Error);
            Check("IsAuthenticated true after register", core.IsAuthenticated);
            Check("IsConnected true after register", core.IsConnected);
            Check("State == Connected", core.State == SisterShipState.Connected, core.State.ToString());
            Check("playerId assigned", !string.IsNullOrEmpty(core.PlayerId), core.PlayerId);
        }

        // ---------- 2. Authenticated profile round-trip ----------
        Console.WriteLine("\n--- authenticated requests ---");
        using (var core = New(baseUrl, retries: 1))
        {
            await core.RegisterAsync("unity-device-B", "Tester", "1.0");

            var profile = await core.GetPlayerProfileAsync();
            Check("GetPlayerProfile succeeds", profile.Success, profile.Error);
            Check("profile matches registered name", profile.DisplayName == "Tester", profile.DisplayName);

            var cfg = await core.GetGameConfigurationAsync();
            Check("GetGameConfiguration succeeds", cfg.Success, cfg.Error);

            var rooms = await core.GetPublicRoomsAsync();
            Check("GetPublicRooms succeeds", rooms.Success, rooms.Error);
            Check("rooms list present", rooms.Rooms != null);

            var mod = await core.GetModerationStatusAsync();
            Check("GetModerationStatus succeeds", mod.Success, mod.Error);
            Check("not restricted", mod.IsRestricted == false);
        }

        // ---------- 3. Refresh keeps a valid session ----------
        Console.WriteLine("\n--- session refresh ---");
        using (var core = New(baseUrl, retries: 1))
        {
            await core.RegisterAsync("unity-device-C", "Refresher", "1.0");
            var r = await core.RefreshAuthenticationAsync();
            Check("refresh succeeds", r.Success, r.Error);
            Check("still authenticated after refresh", core.IsAuthenticated);
            Check("still connected after refresh", core.IsConnected);
        }

        // ---------- 4. Unauthenticated access is refused ----------
        Console.WriteLine("\n--- unauthenticated access ---");
        using (var core = New(baseUrl, retries: 0))
        {
            // No register: the core has no token, so calls must fail closed.
            var p = await core.GetPlayerProfileAsync();
            Check("profile without session fails", !p.Success, "unexpectedly succeeded");
            Check("no auth without register", !core.IsAuthenticated);
            Check("not connected without register", !core.IsConnected);
        }

        // ---------- 5. Server disconnection + recovery ----------
        Console.WriteLine("\n--- disconnection & recovery ---");
        using (var core = New(baseUrl, retries: 0))
        {
            await core.RegisterAsync("unity-device-D", "Flaky", "1.0");
            Check("connected before disconnect", core.IsConnected);

            core.MarkDisconnected("simulated network loss");
            Check("MarkDisconnected clears auth", !core.IsAuthenticated);
            Check("MarkDisconnected clears connected", !core.IsConnected);
            Check("State == Disconnected", core.State == SisterShipState.Disconnected);

            // Recovery: a fresh register must restore a working session.
            var again = await core.RegisterAsync("unity-device-D", "Flaky", "1.0");
            Check("recovers after reconnect", again.Success, again.Error);
            Check("authenticated after recovery", core.IsAuthenticated);
            Check("connected after recovery", core.IsConnected);
        }

        // ---------- 6. Wrong port / dead server ----------
        Console.WriteLine("\n--- unreachable server ---");
        using (var core = New("http://localhost:5999", retries: 1))
        {
            var p = await core.RegisterAsync("unity-device-E", "Nobody", "1.0");
            Check("dead server fails", !p.Success, "unexpectedly succeeded");
            Check("not authenticated vs dead server", !core.IsAuthenticated);
            Check("not connected vs dead server", !core.IsConnected);
        }

        // ---------- 7. Rich-text hostile display name round-trip ----------
        Console.WriteLine("\n--- untrusted display name ---");
        using (var core = New(baseUrl, retries: 1))
        {
            // Short enough to survive the server's 24-character cap, so this
            // proves the value is stored verbatim rather than mangled.
            const string hostile = "<b>Hi</b>&<>";
            var p = await core.RegisterAsync("unity-device-F-" + DateTime.UtcNow.Ticks, hostile, "1.0");
            Check("hostile name registers", p.Success, p.Error);
            // The backend must NOT alter the stored value; escaping is a
            // presentation concern handled on the client.
            Check("name stored verbatim by server", p.DisplayName == hostile, p.DisplayName);
        }

        // ---------- 8. Attestation challenge is single-use ----------
        Console.WriteLine("\n--- attestation challenge ---");
        using (var core = New(baseUrl, retries: 0))
        {
            await core.RegisterAsync("unity-device-G", "Attester", "1.0");
            var c1 = await core.RequestAttestationChallengeAsync();
            Check("challenge issued", c1.Success && !string.IsNullOrEmpty(c1.Nonce), c1.Error);

            var c2 = await core.RequestAttestationChallengeAsync();
            Check("second challenge differs", c2.Nonce != c1.Nonce);

            // Replay the first nonce.
            var v1 = await core.SubmitAttestationAsync(c1.Nonce, "fake.jwt.token");
            var v2 = await core.SubmitAttestationAsync(c1.Nonce, "fake.jwt.token");
            Check("first use evaluated", v1.Verdict != null, "null verdict");
            Check("replayed nonce rejected", v2.Verdict == "INVALID_ATTESTATION", v2.Verdict);
            Check("replay is not success", v2.Success == false);
        }

        Console.WriteLine("\n" + pass + " passed, " + fail + " failed\n");
        return fail == 0 ? 0 : 1;
    }

    static SisterShipCore New(string url, int retries)
    {
        var opts = new SisterShipOptions
        {
            BackendUrl = url,
            MaxRetries = retries
        };
        return new SisterShipCore(new HttpSisterShipTransport(url), opts);
    }
}
