# SisterShip

A plug-and-play backend + Unity client integration for the Superior Tag project.

**One component. One setting. Everything else initialises itself.**

---

## Architecture

```
┌─────────────────────────┐
│  Unity (Quest/Android)  │
│  SisterShipManager      │──1──▶ POST /session/register
│  (single component)     │──2──▶ GET  /profile   (proves the token)
└─────────────────────────┘    ──3──▶ GET  /config, /rooms, /moderation
                                  ──4──▶ attestation challenge + verify
┌─────────────────────────┐
│  ASP.NET Core server    │──▶ graph.oculus.com/platform_integrity/verify
│  net10.0                │    (Meta app secret lives ONLY here)
└─────────────────────────┘
```

**Photon is untouched.** SisterShip is a *directory* over Photon: it lists
rooms and metadata, but `PhotonNetworkController` still owns transport and
room lifetime. No competing networking.

---

## 1. Start the server

```powershell
cd C:\Projects\SisterShip
dotnet run --project src\SisterShip.Server
```

Listens on **http://localhost:5199**. Verify:

```powershell
Invoke-RestMethod http://localhost:5199/api/v1/health
```

### Configuration (server)

`src/SisterShip.Server/appsettings.json` or environment variables:

| Key | Default | Notes |
|---|---|---|
| `Meta:Enabled` | `false` | Turn on attestation |
| `Meta:AppId` | `""` | From Meta dashboard |
| `Meta:AppSecret` | `""` | **Server only. Never in Unity.** |
| `Meta:ExpectedPackageId` | `""` | Your Android package name |
| `Meta:ExpectedCertSha256` | `""` | From `apksigner verify --print-certs`. Comma-separate several; any match passes |
| `Meta:AllowUnevaluatedDevice` | `false` | Accept `device_integrity_state = NotEvaluated` |
| `Meta:Required` | `false` | `/config` and `/rooms` return 403 `ATTESTATION_REQUIRED` until the session attests. Keep off for App Lab |
| `Meta:DevBypass` | `false` | **Server refuses to start if true in Production.** |
| `PlayFab:TitleId` | `""` | Your PlayFab title (`18175B`). **Required in Production** |
| `PlayFab:SecretKey` | `""` | PlayFab server secret key. **Server only.** Registration checks the player's session ticket with it |
| `Admin:Key` | `""` | Long random string for `/api/v1/admin/*` (sent as `X-Admin-Key`). Unset = admin endpoints closed |
| `Storage:Path` | `""` | JSON snapshot file, e.g. `/var/data/sistership.json` on a Render persistent disk. Unset = everything is lost on restart |
| `Game:Motd`, `Game:RequiredVersion`, `Game:MaxPlayersPerRoom`, `Game:MaintenanceMode`, `Game:MaintenanceMessage` | | Starting game config. `PUT /api/v1/admin/config` changes it at runtime |

On Render, use double underscores in env var names: `PlayFab__TitleId`,
`PlayFab__SecretKey`, `Admin__Key`, `Storage__Path`, `Game__Motd`.

**Identity.** In Production a player registers with their PlayFab session
ticket; the server asks PlayFab who owns it. Device-ID registration only works
on a non-Production server (local testing), because a device ID is not a secret.

**Admin endpoints**

```bash
# Set the game config (MOTD, required version, ...)
curl -X PUT https://<host>/api/v1/admin/config -H "X-Admin-Key: <key>" \
     -H "Content-Type: application/json" \
     -d '{"motd":"Welcome!","requiredVersion":"Superior187","maxPlayersPerRoom":10}'

# Restrict a player for 24 hours (hours: 0 = until lifted; restricted:false lifts it)
curl -X POST https://<host>/api/v1/admin/players/<playerId>/restriction -H "X-Admin-Key: <key>" \
     -H "Content-Type: application/json" -d '{"restricted":true,"reason":"cheating","hours":24}'
```

---

## 2. Configure Unity (once)

**Assets → Create → SisterShip → Settings**

| Field | Value |
|---|---|
| Backend URL | `http://localhost:5199` (Editor) / your LAN IP (headset) |
| Auto Initialize | ✅ On |
| Auto Authenticate | ✅ On |

That asset lives in `Assets/SisterShip/Resources/` and is found automatically by
every scene. No per-scene setup.

> **Headset note:** `localhost` on the headset means *the headset*. For a real
> device use your PC's LAN IP (`http://192.168.x.x:5199`) or a public HTTPS URL.
> The settings validator warns about this.

---

## 3. Run it

**Automatic mode (default):** just press Play. `SisterShipBootstrap` creates one
`SisterShipManager` before the first scene loads, marks it
`DontDestroyOnLoad`, and never creates a second one.

**Manual mode:** turn *Auto Initialize* off in the settings asset, then add
`SisterShipManager` to any GameObject.

Either way you add **one** component, not twenty.

---

## 4. Using it from gameplay code

```csharp
using SisterShip;
using SisterShip.Shared;

if (SisterShipManager.Instance == null) return;

// Simple state checks - no HTTP, no JSON, no token handling
if (SisterShipManager.Instance.IsAuthenticated) { /* ... */ }

// Async API
var rooms = await SisterShipManager.Instance.GetPublicRoomsAsync();
foreach (var r in rooms.Rooms) Debug.Log(r.RoomName + " " + r.CurrentPlayers);

// Coroutine flavour
StartCoroutine(SisterShipManager.Instance.FetchPublicRooms(list => { /* ... */ }));

// State changes
SisterShipManager.Instance.StateChanged += state => Debug.Log(state);
```

### States

`NotInitialized → Initializing → Connecting → Authenticating → Connected`
with `Disconnected` and `Failed` on the error paths.

**`IsConnected` is never true unless the server actually accepted the session
token.** A reachable URL alone does not authenticate.

---

## 5. Optional Meta Quest attestation

Enable in the settings asset. Flow:

1. Client asks **SisterShip** for a single-use challenge nonce
2. Client calls `Oculus.Platform.DeviceApplicationIntegrity.GetIntegrityToken(nonce)`
3. Client posts the token to **SisterShip**
4. **SisterShip** verifies it with `graph.oculus.com/platform_integrity/verify`
5. Only an explicit `VERIFIED` verdict counts

- The **Meta app secret never leaves the server**.
- Attestation **fails closed**: `UNAVAILABLE` is not success.
- In the Editor it reports **UNSUPPORTED** (the Meta native lib is Android-only).
  This is not a bypass — `IsAttestationVerified` stays `false`.
- Requires Meta Platform SDK **v55+**. This project has **v57**.

---

## Files

### Server — `C:\Projects\SisterShip`
| File | Purpose |
|---|---|
| `src/SisterShip.Shared/Contracts.cs` | DTOs shared by client and server (`netstandard2.1`) |
| `src/SisterShip.Client/Transport.cs` | Async HTTP, bearer handling, HTTPS enforcement |
| `src/SisterShip.Client/SisterShipCore.cs` | State machine, retry/backoff, typed API |
| `src/SisterShip.Server/Program.cs` | Host, DI, rate limiting, fail-fast checks |
| `src/SisterShip.Server/Api/V1Endpoints.cs` | `/api/v1/*` routes |
| `src/SisterShip.Server/Api/Auth.cs` | Bearer token validation |
| `src/SisterShip.Server/Data/IStore.cs` | Storage, single-use nonces, sanitisation |
| `src/SisterShip.Server/Services/MetaAttestationService.cs` | Meta token verification |
| `tests/SisterShip.Tests/CoreTests.cs` | 16 tests |

### Unity — `Assets/SisterShip/`
| File | Purpose |
|---|---|
| `Runtime/SisterShipManager.cs` | **The one component** |
| `Runtime/SisterShipBootstrap.cs` | `RuntimeInitializeOnLoadMethod`, once per process |
| `Runtime/SisterShipSettings.cs` | Project-wide config asset |
| `Runtime/MetaAttestationBridge.cs` | Meta SDK attestation calls |
| `Editor/SisterShipWindow.cs` | Editor-only status window (`#if UNITY_EDITOR`) |
| `Plugins/SisterShip.Client.dll` | Compiled client library |
| `Plugins/SisterShip.Shared.dll` | Compiled contracts |

---

## 6. Rebuilding the DLL

```powershell
cd C:\Projects\SisterShip
dotnet build src\SisterShip.Client -c Release -o build\unity
copy build\unity\SisterShip.Client.dll "C:\Projects\SuperiorTagRebornRemake\SuperiorTagRebornRemake\Assets\Scripts\SisterShip\Plugins\" -Force
copy build\unity\SisterShip.Shared.dll "C:\Projects\SuperiorTagRebornRemake\SuperiorTagRebornRemake\Assets\Scripts\SisterShip\Plugins\" -Force
```

Targets `netstandard2.1`, which Unity 2022.3 supports. `Newtonsoft.Json` is
already present in the project, so no extra dependency is introduced.

---

## 7. Tests

```powershell
cd C:\Projects\SisterShip
dotnet test
```

**16/16 passing**, covering:

- Token is only considered authenticated after the server accepts it
- No session ⇒ no network call
- Expired/revoked session drops the token and fails closed
- Transient failures retry; permanent failures (`4xx`) do not
- Retry budget is respected
- Malformed JSON is reported, not thrown
- State transitions fire once each, in order
- Null transport / empty URL rejected
- Attestation endpoints exposed

Verified live over HTTP against the running server:

| Check | Result |
|---|---|
| Unauthenticated `/profile` | `401` ✅ |
| Forged bearer token | `401` ✅ |
| Register → authenticated profile | ✅ |
| Replayed attestation nonce | `INVALID_ATTESTATION` ✅ |
| Unknown nonce | `INVALID_ATTESTATION` ✅ |
| Missing fields | `400` ✅ |
| Empty deviceId | `400` ✅ |

---

## Security notes

- **Meta secret is server-side only.** It is never in Unity, the DLL, the
  settings asset, or any APK.
- **Session tokens** are only sent over HTTPS; `HttpSisterShipTransport`
  refuses to attach a bearer token to a plaintext request.
- **Nonces are single-use** — removed on first claim, so replay cannot verify.
- **No auto-bans.** A failed request is never treated as cheating. A failed
  *attestation* means "unverified", not "banned".
- **Client flags are never trusted.** Ban status, integrity and verdicts are
  decided server-side only.
- The server **refuses to start** in Production with `Meta:DevBypass = true`.

### Known gaps

- **Storage is in-memory with an optional JSON snapshot** (`Storage:Path`).
  Players, restrictions and config are saved; sessions, challenges and rooms are
  not, and clients re-register automatically after a restart. Not safe for
  multiple replicas.
- **No database migrations**, because there is no database yet.
- **Display names are stored verbatim.** That is not a server-side XSS (no HTML
  is rendered), but **your Unity UI must escape them** before rendering.
- No refresh-token rotation; sessions are fixed 12-hour lifetimes.
- The standalone attestation backend you already have on Vercel is separate and
  still running. SisterShip does not depend on it.

---

## Troubleshooting

| Symptom | Cause |
|---|---|
| `404` on `/api/v1/*` | Server not running, or wrong port |
| `No SisterShipManager in the scene` | Auto-init off **and** no manual component |
| Works in Editor, fails on headset | `localhost` on device — use your LAN IP |
| `Attestation unavailable` | Not a Quest build, or Meta SDK not initialised |
| `UNAUTHORIZED` after registering | Token expired or server restarted (in-memory) |

Open **Window → SisterShip → Status** in the Editor for live state.
