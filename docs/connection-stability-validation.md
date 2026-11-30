# Connection stability update - 2026-10-21

Direct connections now follow Windows' chosen route instead of staying pinned to
the adapter selected when connecting. Steam connections use Valve's current
connection API and retain the same player/session through recoverable failures.
The unified world/authority system remains the shared gameplay path.

This is a local, unpublished `/5` development candidate for TCA `0.18.2.1T`,
Testing build `25143682`. All players must use `/5`; the old Steam connection API
does not interoperate with the replacement. The normal game installation has
not been updated by these tests.

## Why this transport choice

The review used the upstream repositories and the exact Facepunch assembly
already bundled with this game:

- [Valve GameNetworkingSockets](https://github.com/ValveSoftware/GameNetworkingSockets):
  a maintained game transport with reliable/unreliable messages, encryption,
  congestion handling, connection states and diagnostics. Its Steamworks form
  provides Steam authentication, rendezvous and relay services.
- [Facepunch SteamNetworkingSockets](https://github.com/Facepunch/Facepunch.Steamworks/blob/master/Facepunch.Steamworks/SteamNetworkingSockets.cs)
  and [socket callbacks](https://github.com/Facepunch/Facepunch.Steamworks/blob/master/Facepunch.Steamworks/Networking/ISocketManager.cs):
  the matching C# API is already available in the local game DLL, so no new
  runtime dependency or replacement Steam DLL is needed.
- [Valve's networking guidance](https://partner.steamgames.com/doc/features/multiplayer/networking)
  and [Facepunch's old API notice](https://wiki.facepunch.com/steamworks/SteamNetworking)
  identify the prior API as deprecated and recommend the newer APIs.
- [LiteNetLib](https://github.com/RevenantX/LiteNetLib) is a credible standalone
  UDP library. Adding it would require a second dependency/protocol migration and
  would not itself fix adapter selection. Its current main branch targets .NET
  Standard 2.1, while this mod's project targets net472. The direct-path defects
  reproduced here were fixed in the existing transport, preserving offline/LAN
  operation and its tested application reliability and recovery mechanisms.

Steam uses `CreateRelaySocket`/`ConnectRelay` on TCAMP virtual port 42. Valve's
service owns its network route; the direct UDP `LocalBindAddress` setting is not
applied to Steam. The mod does not initialize or shut down the game's Steam client
or change global Windows routes/adapter state. Service availability is a live
Steam dependency, not guaranteed by compiling against the API.

## Reproduced changes

| Case | Before | After | Verification |
| --- | --- | --- | --- |
| Automatic UDP socket | Bound to the address selected at startup, preventing the same socket from freely following an OS route change. | Wildcard local bind; Windows selects the route for outgoing datagrams. | Real-socket regression failed before, passes after. Actual interface switching was not performed. |
| Explicit valid client adapter, destination outside its local subnet | Rejected because of subnet or guessed VPN address-family rules. | An assigned, active IPv4 address is accepted; gateways may route to other subnets. | Two failing-before/passing-after validation cases. This is validation coverage, not proof of remote Internet reachability. |
| Host with OS-assigned port | Client-only bind preference could limit the listener to one adapter. | All host sockets listen across IPv4 interfaces, including port 0. | Failing-before/passing-after real socket check. |
| Steam reports a connection timeout | Original compiled callback immediately changed connected=true to false and removed the host peer. | Recoverable failures get a bounded grace period; reconnect keeps the same peer and session, including at full capacity. | Original callback probe plus new transport tests with substituted Steam I/O. No live Steam service claim. |
| Steam lobby join | Menu extracted a Steam ID and opened P2P without joining the Steam lobby. | Steam lobby membership and version/owner validation complete before game state is admitted. | Source review of old path; production join/session tests through the new API boundary. |
| Cancel/retry while lobby work is pending | `_isRunning` alone could not distinguish an old asynchronous attempt from a new one. | Cancelled work cleans up its membership without replacing or leaving a newer attempt's lobby. | Delayed create/join and replacement-transport tests. |

The four original direct regressions are saved in
`release/connection-stability/direct-before.log`; `direct-after.log` has the
initial 31 passing transport checks. The original compiled Steam callback is
captured in `steam-baseline-timeout.json`; `BeforeSteamProbe.cs` and its executable
configuration reproduce that observation without contacting Steam.

## Connection behavior

- Host-assigned peer IDs, a fresh attempt nonce and host-session nonce distinguish
  retries from a new player/session. A restarted host cannot silently resume the
  old world. Old native connection handles and callbacks cannot overwrite a
  recovered connection.
- Steam lobby membership can become visible after a native connection callback.
  The native socket is accepted promptly, while game-state admission waits for
  membership. A lost membership is rejoined during recovery.
- Valid returning peers can recover even when the lobby is at capacity. New
  peers still respect capacity, including pending connections.
- Default Steam join/recovery is bounded at 40 seconds (10-second timeout plus
  30-second grace, with at least 15 seconds for initial setup). Explicit kicks,
  normal departures and permanent authentication/protocol failures terminate
  immediately. Repeated failures do not extend the grace indefinitely.
- Control handshakes retry. Incoming application data cannot mark a client
  connected before the transport welcome. The existing validated game welcome
  still completes session setup.
- Early Steam connection callbacks are retained until their native handle is
  attached. Native message buffers are copied before Steam releases them. Oversized native
  messages are bounded; larger state messages retain reliable-delivery fallback.
  Unreliable messages use no-delay delivery. Existing application sequencing,
  fragmentation, ACK/retry and world repair remain shared with direct UDP.
- Automatic UDP uses the OS route. A valid explicit client bind remains an
  override. Stale or incompatible loopback binds are ignored with a diagnostic.
  This does not override a misconfigured OS route or make a VPN carry blocked UDP.

## Verified results

The final full suite passes **620 tests: zero failures, zero skips**. This includes
23 Steam transport lifecycle tests, four native-buffer/callback boundary checks,
real UDP tests, and the existing gameplay/protocol suite. Steam tests execute the
production transport, and an integration case uses the real ConnectionManager,
LobbyManager and reliability layer. Only Steam API I/O is substituted.

```powershell
dotnet test tests/TCAMP.Tests.csproj -c Release --no-restore --verbosity minimal --logger 'trx;LogFileName=connections-final.trx' --results-directory release/connection-stability
git diff --check
```

Evidence: `release/connection-stability/final-suite.log` and
`connections-final.trx`. The final suite includes the last early-callback guard
and the menu-error display update.

Real socket handshakes and replies passed through loopback, Ethernet
(`192.168.1.12`) and the active `neko-tun` interface (`172.19.0.1`). Both interface
routes were active simultaneously; their settings were not changed.

Three actual headless game copies then connected to one host: client through
Ethernet, observer through the tunnel address. The saved Radmin bind was no longer
assigned and was correctly ignored. The native scenario passed flare recovery,
HP475/six-part agreement, aircraft recovery, identical gun ammo and bullet counts,
matching missile identity and recreation of a deleted missile replica.

That native run is `release/sync-overhaul/runs/connection-candidate-01/`, including
`three-peer-scenarios.json`, per-command evidence, `build.json` and archived logs.
Its DLL SHA256 is `C75358595080CECA947C2A84D11C8C745B3CF956814C938CF475F08C2668AF02`.
It preceded the final Steam large-message/buffer/callback checks and menu error text;
the direct UDP code was unchanged afterward. The final candidate's hash and
source/evidence manifest are under `release/connection-stability/candidate/`.

All three reported batch mode, Null graphics, FMOD NOSOUND and zero window
handles. The preloader blocked keyboard/mouse/controller reads. Their BepInEx
logs contain no error/exception entries. The owned processes were stopped and
original test-copy DLLs/configs were restored and hash-checked. Test-created
default settings files were archived; pre-existing shared storage was preserved.

## Remaining validation

Steam was not running on this machine during validation. No real account-to-account
Steam lobby/relay session was played. Native Steam service availability under
TCA's app identity, real WAN latency/loss, router/NAT combinations, live adapter
enable/disable transitions and sustained load remain unverified. The native
gameplay run was on one PC. No claim of universal connectivity or release-ready
Internet performance follows from these tests.

The intended next acceptance run is two logged-in Steam accounts on separate
PCs, with one using the user's tunnel as its working Internet path, including
an interrupted/recovered route and explicit leave/rejoin. Direct Internet play
also needs a reachable host port or a suitable VPN. The candidate remains local,
uncommitted and unpublished until those service-level checks are available.
