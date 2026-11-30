# TCAMP Deep Performance Upgrade Plan

*Audit date: 2026-07-04. Covers network sync, per-frame CPU, GC pressure, and hitches for multiplayer (Direct IP + Steam), based on a full review of the protocol, transport, sync, combat, campaign, UI, and diagnostics layers plus the uncommitted working tree.*

## Executive summary

The codebase has already absorbed a solid first optimization wave (see "Already done" below). What remains falls into five clear buckets, in priority order:

1. **Logging & diagnostics overhead that ships ON for every user** — zero-risk config/gating fixes worth immediate, measurable wins (the 5–8 ms census spike every 2 s, ungated `Log.Debug` string interpolation on 60 Hz paths, `DeepProfiler` defaulting to true).
2. **Per-packet GC churn in the protocol layer** — every packet pays ~6–7 allocations and 3 full buffer copies on send; the host deserializes every relayed `AircraftState` **twice**. Unity's Boehm GC turns this into full-heap collections and frame hitches. Fixable without any wire-format change.
3. **Reflection boxing storms on the 50–60 Hz paths** — `RemoteAircraftController.LateUpdate`, `LocalAircraftStateReader.ReadState`, and campaign broadcast lookups together produce thousands of boxed objects per second. Fix: compiled delegates + cached components.
4. **Entity-count-scaling scans** — the reason custom missions lag: `GunSyncSystem`'s world-wide Damageable scan per remote clone, the O(targets×vehicles) client bind scan, the 50 Hz puppet hierarchy search. Fix: shared caches + event-driven invalidation.
5. **Bandwidth & hitches** — unquantized 114 B aircraft state at 60 Hz with host fan-out, un-gated 1 Hz full campaign snapshots, synchronous spawn bursts, first-run manifest hash freeze, sync DNS on connect.

Estimated combined effect: removes ~80 % of steady-state allocations on the packet path, roughly halves the dominant bandwidth stream, eliminates the known multi-ms recurring spikes, and removes the worst entity-scaling costs that make custom missions lag.

---

## Already done — do NOT re-plan (verified in working tree)

- PacketRouter handler-snapshot caching (killed per-packet `ToArray()`); delegate dispatch, no reflection.
- `InterpolationBuffer`: pre-allocated struct ring buffer, zero-alloc interpolation hot path.
- One-time, instance-change-aware reflection *lookup* caches in `RemoteAircraftController`, `LocalAircraftStateReader`, `MissileSyncSystem.MotorReflection`.
- ExplosionSync rework: bullet explosions never replicate (`BulletExplosionScopePatch`), AI explosion token bucket 10/s, VFX prefab cache + 8-slot instance ring.
- `BulletTimeoutPatch`: client-side skip of native timeout-explosion damage pass for host-owned AI rounds.
- Campaign host discovery via `TargetManagement.OnTargetAdded/Removed` (no more 10 Hz scene scans); idle-vehicle send suppression (~5–10× packet cut); identity strings at ~1 Hz; despawn tombstones; reliable channel only for final packets.
- Mod sync ACK-window flow control (768 KB in-flight) + per-file SHA-256 cache keyed by size+mtime (repeat `Collect()` is stat-only).
- Adaptive state send rate (10–120 Hz) + low-bandwidth mode; reliable retransmit budget; lock-free DirectUdp send path; background receive thread.
- PerfProbe zero-alloc instrumentation + HITCH attribution + per-peer perf reports; radar pending-lock retry throttled 0.5 s; RemoteAircraftController debug paths gated behind flag file.
- ScoreboardHUD compact K/D change-gated; Canvas/TMP (no OnGUI); arena menu refresh at 4 Hz.

---

## Phase 0 — Free wins: config, logging, diagnostics gating

*Small diffs, zero gameplay risk, immediately measurable. Do first so later phases are measured against a clean baseline.*

| # | Change | Where | Why |
|---|--------|-------|-----|
| 0.1 | Add verbosity gating to `Log` — a static `DebugEnabled` bool checked inside `Log.Debug`, and actually wire the `Verbose*` config entries (all 10 are currently dead config; nothing reads them) | `src/Core/Log.cs:29-67`, `src/Core/ModConfig.cs:54-63` | 103 `Log.Debug` call sites interpolate strings unconditionally, including per-packet 60 Hz paths (`Plugin.cs:2449`). Steady gen0 garbage on Boehm GC. |
| 0.2 | Guard the hottest call sites with `if (Log.DebugEnabled)` so interpolation itself is skipped | per-packet handlers in `Plugin.cs`, `DamageSync.cs` (14 sites), `ExplosionSyncSystem.cs` (12 sites) | The gate inside `Log.Debug` stops the BepInEx call but not the caller's string build; hot paths need the caller-side guard. |
| 0.3 | Gate the 2 s scene census behind `DeepProfiler` (or lengthen to 10 s and reuse the event-driven `_hostCandidates` counts) | `Plugin.cs:356-359` → `CampaignEntityStateManager.GetDebugObjectCounts` (`:93-109`, 2× `FindObjectsByType`) | Measured 5–8 ms spike every 2 s in a near-empty scene; worse in custom missions. Currently unconditional during a session. |
| 0.4 | Default `Diagnostics.DeepProfiler` to **false** for release; keep ON in dev builds | `src/Core/ModConfig.cs:127` | Ships QPC timestamps per packet/puppet-tick and a ~2 KB/frame array roll to every user. |
| 0.5 | Check `PerfProbe.Enabled` before calling `PerfProbe.Begin()` (QPC syscall runs even when disabled) | `PacketRouter.cs:84`, `RemoteAircraftController.cs:194`, `CampaignVehiclePuppetController.cs:80` | Tens of ns × packets + puppet ticks, paid even when "off". |
| 0.6 | Cache the reflected `FieldInfo`/Canvas in ScoreboardHUD's native-HUD attach; rebuild kill-feed text only on `OnKillFeedUpdated` and full scoreboard only on `OnScoresChanged` (keep per-frame alpha fades) | `src/UI/ScoreboardHUD.cs:70-73, 387-392, 429-435, 571-573, 590-626` | Per-frame reflection + TMP mesh regeneration ×6 entries at 60 fps; full-board rebuild every frame while Tab held. |

**Verify:** `[PERF]` window line shows the census `scan=` term gone (or DeepProfiler-only); heap-growth rate in the 2 s GC report drops; no behavior change.

## Phase 1 — Protocol layer: kill per-packet allocations and copies

*The single biggest GC lever. No wire-format changes in this phase — output bytes stay identical, so old/new versions interoperate and existing serialization tests keep passing.*

1.1 **Buffer-based serializer.** Replace the `new MemoryStream()` + `BinaryWriter` + `ToArray()` pattern (all ~30 `Serialize*` methods, e.g. `PacketSerializer.cs:112-144`) with manual little-endian writes into a reusable growable `byte[]` (thread-static or instance scratch buffer), returning `(byte[] buffer, int length)` segments. Mirror on deserialize: fixed-offset reads over the received span instead of `MemoryStream` + `BinaryReader`. Helper offset read/write routines already exist in `ReliabilityLayer`/`DirectUdpTransport` — consolidate them.
   - Removes ~4–5 allocs + 1 copy per packet each way on every packet type.

1.2 **Single-buffer framing.** Serialize payloads with header space reserved up front so the type byte (`PacketSerializer.Serialize`, `:39-51`), the reliability header (`ReliabilityLayer.cs:511-518`), and the transport header (`DirectUdpTransport.BuildDataPacket`, `:977-997`) are written into the same buffer instead of three prepend-copies. `Broadcast` should build the frame once when the token is constant (host token is always 0, `DirectUdpTransport.cs:993`) instead of per peer.

1.3 **Host relay: peek, don't parse.** `HostPacketRelay.RelayIfNeeded` (`:80-89`) fully deserializes `AircraftState` (MemoryStream + string alloc) just to compare `PlayerId == fromPeerId`. Read the ulong at its fixed offset (offset 1) directly from the raw buffer. Then `Plugin.HandleAircraftStateRaw` (`:2408-2412`) remains the single real deserialize. Kills the host's double-parse: ~10 allocs/packet × 420 pkt/s at 8 players.

1.4 **Struct endpoint keys.** `DirectUdpTransport` builds an interpolated `EndpointKey` string twice per received datagram plus `IPAddress.ToString()` (`:421, 647, 667, 1590`). Key peers on a readonly struct (packed address bytes + port) with a custom comparer, and pass the resolved peer through instead of re-looking-up.

1.5 **Receive-path hygiene.** Add a per-frame drain budget with carry-over to the DirectUdp queue drain (`:327-330`) and Steam poll loop (`SteamP2PTransport.cs:325-410`) so packet bursts degrade smoothly instead of hitching one frame (the measured `AircraftState=26@321.9ms` HITCH). Drop `PendingPacket.RawData` (diagnostics-only duplicate buffer, `ReliabilityLayer.cs:117, 555`). Cache the `ConnectionManager.ConnectedPeers` snapshot instead of LINQ `ToArray()` per read (`:86-87`).

**Verify:** PerfProbe `pktsIn` handler ms per type before/after; GC delta line (alloc rate) at fixed 2-plane scenario; serialization round-trip tests unchanged.

## Phase 2 — Reflection: boxing storms → compiled delegates

*Second-biggest steady GC source. Keep the existing instance-change-aware cache invalidation — stale reflection caches after respawn have bitten this codebase before (frozen flag values). Delegates must be re-created whenever the cached aircraft/component instance changes.*

2.1 **RemoteAircraftController.LateUpdate** (`:1116-1133, 1214-1229`): per clone per frame it does `MethodInfo.Invoke` with fresh `object[]` for each animated part (5–15 parts), each EngineFX call, and 8 `FieldInfo.SetValue` boxes on the dummy FlightInput. Replace with `Delegate.CreateDelegate` typed open-instance delegates (Mono supports them) for the fixed signatures (`SetThrottle(float)`, part auto-update, EngineFX update); where a delegate isn't possible, reuse one pre-allocated `object[]` per signature. ~100–200 boxes/frame with 3 clones → ~0.

2.2 **LocalAircraftStateReader.ReadState** (`:171-175, 232-445`): cache the five `StateReader` method-group delegates in readonly fields (currently re-allocated per tick = 300 delegate allocs/s); convert the ~15–22 `Convert.ToSingle(member.GetValue(...))` reads to compiled `Func<object,float>` delegates (kills ~1,000 boxes/s at 60 Hz). Cache the `Rigidbody` (`:134`) alongside the existing per-aircraft cache.

2.3 **CampaignEntityStateManager host broadcast** (`:509, 525, 741, 744, 1312, 1320, 1353-1367`): store `Rigidbody`, `Target`, RemoteAircraftController-presence, and a compiled NavMeshAgent-velocity getter in `HostEntityState`/`HostCandidate` at registration instead of `GetComponent*`/`GetProperty` per entity per 10 Hz tick (~2,000 component walks + 1,000 reflection calls/s at 100 entities).

2.4 **FireControlPatch delegates** (`Plugin.cs:1182-1196`): each remote FireControl update does 3–4 component-tree walks (`GetComponentInParent<UniAircraft>` ×2, `GetComponentInChildren<Target>`, per-peer dictionary walk). Cache FireControl-instanceID → (isRemote, peerId) in a dictionary invalidated on clone despawn.

2.5 **Small ones:** cached `FieldInfo` for `GetAreLightsOn` (`CampaignEntityStateManager.cs:1561-1573`); `instanceID → entityId` reverse map to replace linear scans in `TryResolveEntityId`/`IsCampaignEntityDamageable` hot combat paths (`:152-220`); weapon-name → category memo dictionary in `DamageSync.ResolveWeaponCategory` (`:743-813`).

**Verify:** PerfProbe puppet ms/f and GC alloc rate with 3+ remote clones; flag-sync live test (gear/lights/afterburner) after respawn to prove delegate caches invalidate correctly.

## Phase 3 — Entity-scaling scans: the custom-mission lag killers

3.1 **GunSyncSystem gun-safety scan** (`GunSyncSystem.cs:212-238`) — the #1 custom-mission suspect, and now confirmed to run every 1 s per remote clone *regardless of firing* (invoked from `FireControlPatch.Prefix`). Two `FindObjectsByType<Damageable>` sweeps + per-damageable `GetComponentsInChildren<Collider>(true)` each pass. Fix:
   - Build the visual-only ignore set **once per scene**, shared across all clones, in a static cache.
   - Invalidate incrementally on damageable spawn/despawn (reuse the `TargetManagement.OnTargetAdded/Removed` hooks the campaign manager already uses) rather than rescanning.
   - Track per-gun which colliders have already been fed to `AddIgnoredCollider` and only add new ones; verify the native ignore list dedups (if it's a List, the current code grows it unboundedly every second — check `.decompiled/`).

3.2 **Client bind scan** (`CampaignEntityStateManager.cs:950-987, 1121-1127`) — O(unbound × targets × vehicles) every 0.5 s. Build one `Dictionary<Target, JVehicle2>` (or position-bucketed grid) per scan pass shared by *all* pending entities, and a `HashSet<JVehicle2>` of already-bound vehicles to replace the linear `IsClientVehicleAlreadyBound`. Turns ~25k component walks per pass into one O(targets) pass.

3.3 **Puppet Target null-cache** (`CampaignVehiclePuppetController.cs:134`) — `GetComponentInChildren<Target>(true)` at 50 Hz per vehicle whenever `Target` is null; a null result is never cached. Resolve once in `Initialize`, cache the null, retry on a 1 s timer. Also skip rewriting `target.enabled`/`IsDestroyed` when unchanged (`:136-138`), and consider running `DriveTurret`'s terrain-height + Perlin + ballistic solve (`:224-308`) at 25 Hz instead of 50.

3.4 *(Obsolete: both systems were never constructed under world authority and were removed on 2026-10-28.)* **Missile/bomb foreign-ID caches** (`MissileSyncSystem.cs:78, 114`; `BombSyncSystem.cs:65, 93`) — `ContainsValue` O(n) scans and per-peer `GetComponentInChildren<Target>` per candidate per frame; campaign AI munitions are re-classified every frame forever. Keep a `HashSet<int>` of known-remote and known-foreign instance IDs; cache per-peer Target components. Throttle `SendTrackingUpdates` checks to ~5 Hz (`:176`) and hoist the always-allocated scratch Lists (`:176, 359, 373`; `BombSyncSystem.cs:205, 209`) to reused fields.

3.5 **Radar forced-threat maintenance** (`RadarSyncSystem.cs:475-516, 627, 649`) — per-frame `new List<ulong>` + per-locker `GetComponentInParent` while locked, and `DetectedTargets.Add`/`Threats.Add` called every frame. **Check the decompiled game source whether those native containers dedup** — if they're plain Lists this is an unbounded leak during every lock. Add contains-checks, throttle to ~5 Hz, reuse the key list.

3.6 **Campaign snapshot dirty-gating** (`CampaignPvEManager.cs:392-394, 898-961, 1415-1426`) — full objectives+strategic-targets snapshot broadcast reliably at 1 Hz even when nothing changed, and the client applies a `Traverse` reflection write per target every time. Hash the serialized snapshot (or bump a dirty counter on mutation) and skip identical broadcasts; client skips per-target writes when values match.

**Verify:** custom mission with heavy vehicle count — PerfProbe window line (`puppets veh=`, `seg sim=`) and HITCH frequency before/after; the live-test recipe (`RunLiveTest.ps1 -Mode AutoLobby -StartGame`) with a vehicle-dense mission.

## Phase 4 — Bandwidth: shrink the dominant stream

*Wire-format change — bump protocol version and reject mismatched versions at join (mod already has manifest/version checking). Do as one coordinated change.*

4.1 **Quantize `AircraftState`** (~114 B payload → ~55–60 B, at 60 Hz × host fan-out this halves the dominant stream):
   - Quaternion → smallest-three (16 B → 7 B).
   - Controls/throttle/brake floats → bytes (20 B → 5 B).
   - Drop `SpeedKIAS` (derivable from velocity).
   - Velocity/angular velocity → half or 16-bit fixed-point per axis.
   - Keep position as-is (doubles; map scale likely needs it — confirm before touching).
   - `InterpolationBuffer` consumes the same struct after decode; quantization noise is far below its smoothing threshold, but verify with the `camRelFlips` diagnostic (must stay 0).

4.2 **Stop sending `AircraftType` string in every state packet** (`PacketSerializer.cs:119`) — send until acked/spawn-confirmed (mirror the campaign manager's seq ≤ 20 pattern), then omit via a flags bit.

4.3 **Optional, only if syscall pressure shows up at 8 players:** per-peer coalescing of small packets into one MTU-sized datagram per Update tick, and ACK piggybacking (currently every ACK is its own 5 B datagram, `ReliabilityLayer.cs:477-483`). This is the largest-risk item in the plan — defer until measurements justify it.

**Verify:** wire bytes/s per peer in the transport stats; remote-motion smoothness via `camRelFlips=0` over a full flight; cross-version join rejection works.

## Phase 5 — Hitch removal (one-time stalls)

5.1 **Spawn queue:** campaign entity spawns run fully inline on packet arrival — native spawn + two `GetComponentsInChildren<MonoBehaviour>(true)` sweeps with string matching + audio/animator sweeps (`CampaignEntityStateManager.cs:402-403, 814-836, 926-1018`; `AircraftSpawner.cs:435-451, 632-704`). Name bursts (seq ≤ 20) can spawn several entities in one frame — the measured ~12 ms/packet `AircraftState` hitch. Queue spawn requests, dequeue max 1 per frame, and merge the two MonoBehaviour sweeps into one pass.

5.2 **Manifest first-collect off main thread:** the first `ModFileManifest.Collect()` per run still SHA-256 hashes the whole Mods folder synchronously (~1.4 s freeze measured; `ModFileManifest.cs:85-123`, triggered from `Plugin.cs:293-297`). It touches no Unity API and the hash cache already has a lock — run it on a ThreadPool task with a completion callback, and/or persist the size+mtime hash cache to disk so later launches skip hashing entirely.

5.3 **Async DNS on connect:** `Dns.GetHostAddresses` runs synchronously on the main thread inside `Connect()` (`DirectUdpTransport.cs:1429`) — multi-second UI freeze on slow resolvers. Resolve on a worker thread before starting the connection attempt.

5.4 **Turret aim-state array only when sending:** `BuildTurretAimStates` allocates per turreted vehicle at 10 Hz even when the idle check then suppresses the send (`CampaignEntityStateManager.cs:616-627`); compute `anyTurretEngaged` first. Hoist the per-pass `HashSet`/`List` allocations (`:440, 472, 588, 634`).

**Verify:** HITCH log stays silent during mass spawn-in; lobby join shows no freeze on first manifest exchange; Direct IP connect with a hostname doesn't stall the UI.

---

## Sequencing & effort

| Phase | Effort | Risk | Expected payoff |
|-------|--------|------|-----------------|
| 0 — logging/diag gating | ~½ day | none | Removes recurring 5–8 ms spike + steady log garbage; clean baseline |
| 1 — protocol allocations | 2–3 days | low (bytes unchanged, tests cover round-trip) | ~80 % of packet-path allocs gone; host relay CPU cut |
| 2 — reflection delegates | 2–3 days | medium (respawn cache invalidation) | Kills the largest steady boxing sources at 50–60 Hz |
| 3 — scaling scans | 2–3 days | medium (needs decompiled-source checks for native list dedup) | The custom-mission lag fix |
| 4 — quantization | 2 days | medium-high (wire format, motion quality) | ~50 % bandwidth on dominant stream |
| 5 — hitch removal | 1–2 days | low-medium | Removes all known one-time stalls |

Each phase is independently shippable and independently measurable with the PerfProbe/HITCH instrumentation that's already in the tree. Recommended order is as numbered: 0 → 1 → 2 → 3 are pure wins with no protocol impact; 4 is the only wire break; 5 can be interleaved anytime.

## Measurement protocol (before each phase and after each change)

1. Launch two instances via `RunLiveTest.ps1 -Mode AutoLobby -StartGame` (shared Player.log), one flight ~5 min, plus one vehicle-dense custom mission session.
2. Record from the `[PERF]` window lines: avg/min FPS, mod ms/frame, heap growth rate, GC counts, `seg sim/render`, `puppets`, `bulletSim`, `pktsIn` top handlers, and HITCH count.
3. For any change near remote motion (Phases 1, 2, 4): enable the remote-motion debug flag and confirm `camRelFlips=0` and `mode=Interpolate ≥ 99 %`.
4. For Phase 2: cycle a respawn mid-session and confirm synced flags (gear, lights, afterburner) still track — guards against stale delegate caches.

## Open questions to resolve during implementation

- Does the native `Gun.AddIgnoredCollider` / `Radar.DetectedTargets` / `ThreatWarning.Threats` dedup, or are they plain Lists? (Check `.decompiled/` — determines whether 3.1/3.5 are also fixing unbounded growth bugs.)
- Is double precision actually required for position on the largest maps, or does the native sim run in float space? (Determines whether 4.1 can also compress position.)
- How often does the native FireControl poll the patched delegates? (Sets the priority of 2.4.)
