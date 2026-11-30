using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using Falcon;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Weapons;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using TCAMultiplayer;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using UnityEngine;
using Object = UnityEngine.Object;
using GameState = TCAMultiplayer.Core.GameState;

namespace TCAMP.RuntimeProbe
{
    // TEST COPY ONLY. Creates native actors/actions; never writes production records,
    // application receipts, ammo, lives, loadout epochs, clocks, or player controls.
    // Synthetic aircraft are NOT connected peers. Direct manager launches are NOT
    // player gun inputs and do not consume/advance/refill an aircraft's gun/belt.
    public sealed partial class RuntimeProbe
    {
        private const string PwProductionSha256 = "85EECBD0AC7186B93A0FA5ED2851202B2E29F6751F6B330C862E4DB957D73573";
        private const int PwMaxAircraft = 24, PwMaxPopulationIncrement = 8, PwMaxPerTick = 4;
        private const float PwAircraftSpeed = 180f, PwBulletSpeed = 600f;
        private GameSession _pwSession;
        private ulong _pwSessionId;
        private uint _pwMatch;
        private object _pwWorld;
        private FloatingOriginService _pwOrigin;
        private bool _pwHashVerified, _pwHoldPatched, _pwRunning;
        private string _pwVerifiedHash;
        private string _pwStopReason = "never-started", _pwError, _pwMarker;
        private int _pwGeneration, _pwPopulationSerial;
        private double _pwStarted, _pwStopped, _pwDuration;
        private float _pwSimulationStarted, _pwSimulationStopped, _pwOriginalLifetime, _pwLifetime;
        private int _pwRate, _pwMaxConcurrent, _pwRequestedMaxConcurrent, _pwBudget, _pwSlot;
        private long _pwAttempts, _pwEmitted, _pwPublished, _pwScheduleSkipped, _pwCapSkipped, _pwPoolSkipped;
        private long _pwNativeRejected, _pwNaturallyRetired, _pwReusedAfterExpiry, _pwLostActivations, _pwSafetyRetired, _pwHoldCalls;
        private long _pwDriverTicks, _pwDriverCalls, _pwDriverMaxTicks;
        private long _pwHoldTicks, _pwHoldCallbackCalls, _pwHoldMaxTicks, _pwWindowPoseClamps;
        private int _pwPeak;
        private BulletData _pwBulletData;
        private Bullet2[] _pwPool;
        private readonly List<PwAircraft> _pwAircraft = new List<PwAircraft>();
        private readonly Dictionary<UniAircraft, PwAircraft> _pwHeld = new Dictionary<UniAircraft, PwAircraft>();
        private readonly List<PwSource> _pwSources = new List<PwSource>();
        private readonly List<PwBullet> _pwBullets = new List<PwBullet>();

        private sealed class PwAircraft
        {
            internal UniAircraft Native;
            internal UniFlight Flight;
            internal double X, Y, Z;
            internal long FixedCalls;
        }

        private sealed class PwSource
        {
            internal UniAircraft Native;
            internal Target Target;
            internal Gun2 Gun;
            internal ulong Actor;
            internal uint Life, Epoch;
            internal Collider[] IgnoredColliders;
            internal Rigidbody[] IgnoredRigidbodies;
            internal int StartingAmmo;
        }

        private sealed class PwBullet
        {
            internal Bullet2 Native;
            internal string Marker;
            internal float BornSimulation;
        }

        // Parent wires action "performance_workload" here. Status is strictly passive,
        // including when scope is stale; Tick owns cleanup and generation.
        private object PerformanceWorkload(GameSession session, JObject command)
        {
            string op = (string)command["op"] ?? "status";
            if (op == "status") return PwStatus(session, command);
            if (op == "stop")
            {
                PwStop("requested");
                return PwStatus(session, command);
            }
            if (op != "population" && op != "start") throw new ArgumentException("Unknown performance workload op: " + op);
            PwRequireHost(session, (string)command["expectedSha256"] ?? PwProductionSha256);
            if (_pwRunning) throw new InvalidOperationException("Stop the existing window before changing population or starting another");
            PwEnsureScope(session);
            PwPruneBullets();
            if (_pwBullets.Count != 0) throw new InvalidOperationException("Wait for the preceding native projectiles to retire normally");
            if (op == "population") PwSetPopulation(session, command);
            else PwStart(session, command);
            return PwStatus(session, command);
        }

        // Call every Update, BEFORE the existing 0.1-second command-poll early return.
        private void TickPerformanceWorkload()
        {
            bool measured = _pwRunning;
            long started = measured ? Stopwatch.GetTimestamp() : 0;
            try { PwTickCore(); }
            finally
            {
                if (measured)
                {
                    long elapsed = Stopwatch.GetTimestamp() - started;
                    _pwDriverTicks += elapsed; _pwDriverCalls++;
                    _pwDriverMaxTicks = Math.Max(_pwDriverMaxTicks, elapsed);
                }
            }
        }

        private void PwTickCore()
        {
            if (_pwSession == null) return;
            try
            {
                if (!PwScopeCurrent()) { PwResetScope("scope-ended"); return; }
                PwPruneBullets();
                if (!_pwRunning) return;
                if (Math.Abs(Time.timeScale - 1f) > .0001f) { PwStop("time-scale-changed"); return; }
                if (_pwAircraft.Any(a => !PwAlive(a.Native))) { PwStop("population-lost"); return; }
                if (_pwSources.Any(s => !PwSourceCurrent(s))) { PwStop("source-life-or-loadout-changed"); return; }
                double elapsed = Math.Max(0, PwNow() - _pwStarted);
                if (elapsed >= _pwDuration)
                {
                    _pwScheduleSkipped += _pwBudget - _pwSlot; _pwSlot = _pwBudget;
                    PwStop("duration-complete"); return;
                }
                if (_pwRate == 0) return;
                int due = PwScheduledBatch(elapsed, _pwRate, _pwBudget, ref _pwSlot, out int overdue);
                _pwScheduleSkipped += overdue;
                while (_pwSlot < due && _pwRunning)
                {
                    int sourceIndex = _pwSlot++ % _pwSources.Count;
                    if (_pwBullets.Count >= _pwMaxConcurrent) { _pwCapSkipped++; continue; }
                    // RingBufferSafe grows when all slots are occupied. Prevent that
                    // native allocation, rather than filling/overwriting the pool.
                    int activePool = 0;
                    foreach (var b in _pwPool) if (b != null && b.IsActive) activePool++;
                    if (activePool >= _pwPool.Length - 1) { _pwPoolSkipped++; continue; }
                    PwFire(_pwSources[sourceIndex]);
                }
            }
            catch (Exception ex)
            {
                // One bounded diagnostic, not a per-frame/per-shot error log.
                _pwError = ex.GetType().Name + ": " + ex.Message;
                PwStop("driver-error");
            }
        }

        private void PwRequireHost(GameSession session, string expectedHash)
        {
            if (_directory == null || !_silent || !Application.isBatchMode)
                throw new InvalidOperationException("Requires the isolated silent headless RuntimeProbe launcher");
            if (session == null || !session.IsHost || session.StateMachine.CurrentState != GameState.InGame)
                throw new InvalidOperationException("Requires an active host flight");
            if (Math.Abs(Time.timeScale - 1f) > .0001f) throw new InvalidOperationException("Requires timeScale=1");
            if (expectedHash == null || expectedHash.Length != 64 || expectedHash.Any(c => !Uri.IsHexDigit(c)))
                throw new ArgumentException("expectedSha256 must be an explicit SHA256 digest");
            expectedHash = expectedHash.ToUpperInvariant();
            if (!_pwHashVerified)
            {
                using (var sha = SHA256.Create())
                using (var stream = System.IO.File.OpenRead(typeof(Plugin).Assembly.Location))
                {
                    string actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
                    if (actual != expectedHash) throw new InvalidOperationException("Workload requires frozen production " + expectedHash + "; loaded " + actual);
                    _pwVerifiedHash = actual;
                }
                _pwHashVerified = true;
            }
            if (_pwVerifiedHash != expectedHash) throw new InvalidOperationException("Workload expected hash differs from the pinned loaded production");
        }

        private void PwEnsureScope(GameSession session)
        {
            if (_pwSession != null && !PwScopeCurrent()) PwResetScope("scope-ended");
            if (_pwSession != null) return;
            _pwWorld = Read(_runner, "_world") ?? throw new InvalidOperationException("World absent");
            _pwOrigin = Read(_runner, "_originService") as FloatingOriginService ?? throw new InvalidOperationException("Origin absent");
            _pwSession = session; _pwSessionId = session.SessionId; _pwMatch = session.MatchId;
        }

        private bool PwScopeCurrent()
        {
            var session = Read(_runner, "_activeSession") as GameSession;
            return _pwSession != null && ReferenceEquals(session, _pwSession) && session.IsHost
                && session.SessionId == _pwSessionId && session.MatchId == _pwMatch
                && ReferenceEquals(Read(_runner, "_world"), _pwWorld)
                && (session.StateMachine.CurrentState == GameState.InGame || session.StateMachine.CurrentState == GameState.Respawning);
        }

        private void PwSetPopulation(GameSession session, JObject command)
        {
            int count = PwInt(command, "count", -1, 0, PwMaxAircraft);
            if (!session.IsCampaignPvE && count != 0)
                throw new InvalidOperationException("Native campaign discovery is inactive in dogfight; use Campaign T04 for synthetic aircraft");
            if (count > _pwAircraft.Count + PwMaxPopulationIncrement)
                throw new ArgumentException("Add at most eight aircraft per preparation step; validate all peers and memory between increments");
            if (_pwAircraft.Any(a => !PwAlive(a.Native)) && count != 0)
                throw new InvalidOperationException("Population lost a native aircraft; explicitly clear it before preparing another population");
            while (_pwAircraft.Count > count)
            {
                var last = _pwAircraft[_pwAircraft.Count - 1];
                PwDestroyAircraft(last); _pwAircraft.RemoveAt(_pwAircraft.Count - 1);
            }
            if (_pwAircraft.Count == count) return;
            var local = UniAircraft.Player ?? throw new InvalidOperationException("Host aircraft absent");
            string type = (string)command["aircraft"] ?? local.Data?.Name;
            if (string.IsNullOrWhiteSpace(type) || GameDataAircraft.GetByName(type) == null)
                throw new ArgumentException("Aircraft type unavailable");
            var faction = GameDataFactions.GetByName(local.Target.Faction)
                ?? throw new InvalidOperationException("Native host faction unavailable");
            if (!_pwHoldPatched)
            {
                _harmony.Patch(AccessTools.Method(typeof(UniAircraft), "FixedUpdate"),
                    postfix: new HarmonyMethod(typeof(RuntimeProbe), nameof(PwHoldAfterNative)));
                _pwHoldPatched = true;
            }
            _pwOrigin.LocalToAbsolute(local.transform.position, out double baseX, out double baseY, out double baseZ);
            int before = _pwAircraft.Count;
            try
            {
                while (_pwAircraft.Count < count)
                {
                    int index = _pwAircraft.Count;
                    var item = new PwAircraft { X = baseX + 8000 + (index % 6) * 650,
                        Y = Math.Max(8000, baseY + 6000) + (index / 6) * 120,
                        Z = baseZ + 8000 + (index / 6) * 900 };
                    string name = "TCAMP_PerformanceSynthetic_" + (++_pwPopulationSerial);
                    item.Native = GameDataAircraft.SpawnAircraft(name, type, faction, PilotSkill.Ace,
                        _pwOrigin.AbsoluteToLocal(item.X, item.Y, item.Z), Quaternion.identity, true);
                    if (item.Native == null) throw new InvalidOperationException("Native aircraft creation returned null");
                    // Track immediately so a failed setup can only clean up our objects.
                    _pwAircraft.Add(item); _pwHeld.Add(item.Native, item);
                    // Native UniPilot only implements Aggressive thinking. Both other
                    // stances emit errors. Retain its AI/control/system updates and
                    // establish real flight membership and a normal native idle mission.
                    item.Flight = new UniFlight(name, Stance.Aggressive, ROEData.Fighter);
                    item.Flight.AddAircraft(item.Native);
                    item.Flight.StartNewMission(new MissionIdle((float)item.Y));
                    PwHold(item);
                    // Deliberately NO campaign Register/Update/Broadcast or world
                    // adapter call: TargetManagement and production ticks discover it.
                }
            }
            catch
            {
                while (_pwAircraft.Count > before)
                {
                    var item = _pwAircraft[_pwAircraft.Count - 1];
                    PwDestroyAircraft(item); _pwAircraft.RemoveAt(_pwAircraft.Count - 1);
                }
                throw;
            }
        }

        private static void PwHoldAfterNative(UniAircraft __instance)
        {
            var probe = _active;
            if (probe == null) return;
            bool measured = probe._pwRunning;
            long started = measured ? Stopwatch.GetTimestamp() : 0;
            try
            {
                if (!probe._pwHeld.TryGetValue(__instance, out var item) || !probe.PwScopeCurrent()) return;
                probe.PwHold(item); item.FixedCalls++; probe._pwHoldCalls++;
                if (measured) probe._pwWindowPoseClamps++;
            }
            catch (Exception ex) { probe._pwError = ex.GetType().Name + ": " + ex.Message; probe.PwStop("hold-error"); }
            finally
            {
                if (measured)
                {
                    long elapsed = Stopwatch.GetTimestamp() - started;
                    probe._pwHoldTicks += elapsed; probe._pwHoldCallbackCalls++;
                    probe._pwHoldMaxTicks = Math.Max(probe._pwHoldMaxTicks, elapsed);
                }
            }
        }

        private void PwHold(PwAircraft item)
        {
            if (!PwAlive(item.Native)) return;
            var body = item.Native.Rigidbody;
            Vector3 position = _pwOrigin.AbsoluteToLocal(item.X, item.Y, item.Z);
            // Spatial constraint only, after native physics/pilot work. Nonzero
            // native velocity is retained; this is NOT a free-flight benchmark.
            body.isKinematic = false; body.constraints = RigidbodyConstraints.FreezeRotation;
            item.Native.transform.SetPositionAndRotation(position, Quaternion.identity);
            body.position = position; body.rotation = Quaternion.identity;
            body.velocity = Vector3.forward * PwAircraftSpeed; body.angularVelocity = Vector3.zero;
        }

        private void PwStart(GameSession session, JObject command)
        {
            int rate = PwInt(command, "rate", 8, 0, 60);
            int duration = PwInt(command, "duration", 75, 60, 180);
            int maximum = PwInt(command, "maxConcurrent", 192, 8, 256);
            float requestedLifetime = PwFloat(command, "lifetime", 4, .1f, 8);
            var sourcesForRun = new List<PwSource>();
            foreach (var item in _pwAircraft)
            {
                if (!PwAlive(item.Native) || PwActorId(item.Native.Target) == 0 || PwEntityId(item.Native) == 0)
                    throw new InvalidOperationException("Synthetic population has not been discovered and published naturally; poll status on every peer first");
            }
            var local = UniAircraft.Player;
            var original = local?.FireControl?.Gun?.AmmoBelt?.PeekNextBullet();
            float originalLifetime = original?.TimeToLive ?? 0;
            float effectiveLifetime = rate == 0 ? 0 : PwEffectiveLifetime(requestedLifetime, originalLifetime, Time.fixedDeltaTime);
            BulletData bulletData = null;
            Bullet2[] pool = null;
            if (rate > 0)
            {
                if (original == null || !PwFinite(effectiveLifetime) || effectiveLifetime <= Time.fixedDeltaTime * 2)
                    throw new InvalidOperationException("Native bullet data/lifetime unavailable or too short");
                // Only shorten this private copy; NEVER lengthen native lifetime or
                // change the shared data, damage, gravity, effects, or ammo belt.
                bulletData = (BulletData)typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(original, null);
                bulletData.TimeToLive = effectiveLifetime;
                if (Math.Ceiling(rate * effectiveLifetime) + PwMaxPerTick > maximum)
                    throw new ArgumentException("maxConcurrent must cover ceil(rate * effectiveLifetime) + 4");
                var manager = Bullet2Manager.Instance;
                if (manager == null || !Equals(Read(manager, "IsInitialized"), true))
                    throw new InvalidOperationException("Native bullet manager uninitialized");
                string poolName = original.Type.ToString() == "Machinegun" ? "MachineGunBullets"
                    : original.Type.ToString() == "TankShell" ? "TankShells" : original.Type.ToString();
                pool = Read(Read(Read(manager, poolName), "SpawnedBullets"), "Data") as Bullet2[];
                if (pool == null || pool.Length < 2)
                    throw new InvalidOperationException("Native bullet pool capacity unavailable");
                maximum = Math.Min(maximum, pool.Length - 1);
                if (Math.Ceiling(rate * effectiveLifetime) + PwMaxPerTick > maximum)
                    throw new InvalidOperationException("Requested rate/lifetime exceeds existing native pool capacity " + pool.Length + "; lower rate or lifetime");
                IEnumerable<UniAircraft> sources = _pwAircraft.Count == 0 ? new[] { local } : _pwAircraft.Select(a => a.Native);
                foreach (var aircraft in sources)
                {
                    ulong actor = PwActorId(aircraft?.Target);
                    object record = PwRecords(_pwWorld)?[actor];
                    if (!PwAlive(aircraft) || actor == 0 || record == null)
                        throw new InvalidOperationException("Projectile source has no living canonical actor");
                    var player = session.GetPlayer(Convert.ToUInt64(Read(record, "Owner")));
                    var gun = aircraft.FireControl?.Gun;
                    sourcesForRun.Add(new PwSource { Native = aircraft, Target = aircraft.Target, Gun = gun, Actor = actor,
                        Life = Convert.ToUInt32(Read(record, "Life")),
                        Epoch = Read(record, "Kind")?.ToString() == "Aircraft" ? player?.LoadoutEpoch ?? 0 : 0,
                        StartingAmmo = gun?.Ammo ?? -1, IgnoredColliders = aircraft.GetComponentsInChildren<Collider>(true),
                        IgnoredRigidbodies = new[] { aircraft.Rigidbody } });
                }
            }
            // Commit only after every validation succeeds. A rejected start must
            // leave the previous run's counters/configuration/ammo report intact.
            _pwSources.Clear(); _pwSources.AddRange(sourcesForRun);
            _pwOriginalLifetime = originalLifetime; _pwLifetime = effectiveLifetime;
            _pwBulletData = bulletData; _pwPool = pool;
            _pwRate = rate; _pwDuration = duration; _pwMaxConcurrent = maximum;
            _pwRequestedMaxConcurrent = PwInt(command, "maxConcurrent", 192, 8, 256); _pwBudget = checked(rate * duration);
            _pwSlot = 0; _pwAttempts = _pwEmitted = _pwPublished = _pwScheduleSkipped = _pwCapSkipped = _pwPoolSkipped = 0;
            _pwNativeRejected = _pwNaturallyRetired = _pwReusedAfterExpiry = _pwLostActivations = _pwSafetyRetired = 0; _pwPeak = 0;
            _pwDriverTicks = _pwDriverCalls = _pwDriverMaxTicks = 0;
            _pwHoldTicks = _pwHoldCallbackCalls = _pwHoldMaxTicks = _pwWindowPoseClamps = 0;
            _pwError = null; _pwStopReason = null; _pwStarted = PwNow(); _pwStopped = 0;
            _pwSimulationStarted = Time.time; _pwSimulationStopped = 0;
            _pwMarker = "TCAMP_PerformanceSynthetic_" + (++_pwGeneration);
            _pwRunning = true;
        }

        private void PwFire(PwSource source)
        {
            _pwAttempts++;
            _pwOrigin.LocalToAbsolute(source.Native.transform.position, out double x, out double y, out double z);
            // Shoot UP in an elevated, separated lane, never into distant unloaded
            // terrain. A local-player source is offset from the actual aircraft;
            // this explicitly synthetic launch does not pretend to be a muzzle shot.
            bool syntheticAircraft = _pwHeld.ContainsKey(source.Native);
            Vector3 position = _pwOrigin.AbsoluteToLocal(x + (syntheticAircraft ? 0 : 8000),
                Math.Max(8500, y + 500), z + (syntheticAircraft ? 0 : 8000));
            string marker = _pwMarker + "_" + _pwAttempts;
            var bullet = Bullet2Manager.Instance.FireBullet(source.Target, _pwBulletData, marker,
                position, Vector3.up * PwBulletSpeed, source.IgnoredColliders, source.IgnoredRigidbodies);
            if (bullet == null || !bullet.IsActive) { _pwNativeRejected++; return; }
            _pwEmitted++;
            _pwBullets.Add(new PwBullet { Native = bullet, Marker = marker, BornSimulation = Time.time });
            _pwPeak = Math.Max(_pwPeak, _pwBullets.Count);
            // Passive proof of publication through the production postfix, not an
            // invocation of CaptureBullet/Create or a fabricated canonical ID.
            var owners = Read(_pwWorld, "_bulletOwners") as IDictionary;
            var body = owners?[bullet];
            ulong id = body == null ? 0 : Convert.ToUInt64(Read(body, "Id"));
            if (id != 0 && PwRecords(_pwWorld)?[id] != null) _pwPublished++;
            else PwStop("native-bullet-not-published");
        }

        private void PwPruneBullets()
        {
            for (int i = _pwBullets.Count - 1; i >= 0; i--)
            {
                var item = _pwBullets[i]; var bullet = item.Native;
                if (bullet == null)
                { _pwLostActivations++; _pwBullets.RemoveAt(i); PwStop("native-projectile-lost"); continue; }
                if (bullet.GunDisplayName != item.Marker)
                {
                    // Native RingBufferSafe only chooses inactive slots. Other
                    // native firing may reuse one after expiry but before this
                    // Update observes it; this is retirement, not loss. Never
                    // deactivate the replacement activation.
                    _pwReusedAfterExpiry++; _pwNaturallyRetired++; _pwBullets.RemoveAt(i); continue;
                }
                if (!bullet.IsActive) { _pwNaturallyRetired++; _pwBullets.RemoveAt(i); continue; }
                // An unexpected ricochet can reset native age and extend lifespan.
                // Treat it as a failed clean workload, safely retire only this owned
                // activation, and let production publish the normal terminal state.
                if (bullet.HasRicocheted || Time.time - item.BornSimulation > _pwLifetime + .25f)
                {
                    bullet.SetInactive(); _pwSafetyRetired++; _pwBullets.RemoveAt(i);
                    PwStop("unexpected-projectile-lifetime-or-collision");
                }
            }
        }

        private bool PwSourceCurrent(PwSource source)
        {
            if (!PwAlive(source.Native) || source.Native.Target != source.Target || PwActorId(source.Target) != source.Actor) return false;
            var record = PwRecords(_pwWorld)?[source.Actor];
            if (record == null || Convert.ToUInt32(Read(record, "Life")) != source.Life) return false;
            if (Read(record, "Kind")?.ToString() == "Aircraft")
            {
                var player = _pwSession.GetPlayer(Convert.ToUInt64(Read(record, "Owner")));
                if (source.Native != UniAircraft.Player || player == null || player.LifeId != source.Life
                    || player.LoadoutEpoch != source.Epoch || !ReferenceEquals(source.Native.FireControl?.Gun, source.Gun)) return false;
            }
            return true;
        }

        private void PwStop(string reason)
        {
            if (!_pwRunning) return;
            _pwRunning = false; _pwStopped = PwNow(); _pwSimulationStopped = Time.time; _pwStopReason = reason;
            // Keep population and live bullets. Native expiry/production retirement
            // drains the previous run before another can begin.
        }

        // Parent may also call this from OnDestroy before clearing _active/unpatching.
        private void ResetPerformanceWorkload() => PwResetScope("probe-destroyed");

        private void PwResetScope(string reason)
        {
            PwStop(reason);
            foreach (var item in _pwAircraft) PwDestroyAircraft(item);
            _pwAircraft.Clear(); _pwHeld.Clear(); _pwSources.Clear(); _pwBullets.Clear();
            _pwSession = null; _pwWorld = null; _pwOrigin = null; _pwPool = null; _pwBulletData = null;
        }

        private void PwDestroyAircraft(PwAircraft item)
        {
            if (!ReferenceEquals(item.Native, null)) _pwHeld.Remove(item.Native);
            if (item.Flight != null && item.Flight.FlightSize > 0 && !ReferenceEquals(item.Native, null)) item.Flight.RemoveAircraft(item.Native);
            if (item.Native != null) Object.Destroy(item.Native.gameObject);
            // Native Target removal -> normal campaign discovery retirement. No
            // direct world delete and no damage/score/kill injection.
        }

        private object PwStatus(GameSession session, JObject command)
        {
            object world = Read(_runner, "_world");
            var records = PwRecords(world);
            var targets = Read(world, "_targets") as IDictionary;
            var views = Read(world, "_views") as IDictionary;
            var entities = Read(_runner, "_campaignEntities");
            var hostAircraft = Read(entities, "_hostAircraft") as IDictionary;
            var clientAircraft = Read(entities, "_clientAircraft") as IDictionary;
            uint[] expected = command["entities"] is JArray ids ? ids.Values<uint>().Distinct().ToArray()
                : _pwAircraft.Select(a => PwEntityId(a.Native)).Where(id => id != 0).ToArray();
            if (expected.Length > PwMaxAircraft) throw new ArgumentException("At most 24 expected synthetic entity IDs");
            ulong[] sources = command["sources"] is JArray sourceIds ? sourceIds.Values<ulong>().Distinct().ToArray()
                : _pwSources.Select(s => s.Actor).ToArray();
            if (sources.Length > PwMaxAircraft) throw new ArgumentException("At most 24 source actor IDs");
            var sourceSet = new HashSet<ulong>(sources);
            var campaignRows = new List<object>();
            var expectedPresent = new HashSet<uint>(); var expectedNative = new HashSet<uint>();
            int worldBullets = 0, selectedBulletRecords = 0, selectedActiveNativeBullets = 0, invalidBulletPayloads = 0;
            var bulletBodies = Read(world, "_bullets") as IDictionary;
            MethodInfo decodeMotion = typeof(Plugin).Assembly.GetType("TCAMultiplayer.Protocol.WorldMotionState")
                ?.GetMethod("Deserialize", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (records != null) foreach (DictionaryEntry entry in records)
            {
                object record = entry.Value; string kind = Read(record, "Kind")?.ToString();
                if (kind == "CampaignAircraft")
                {
                    var p = PacketSerializer.DeserializeCampaignEntityState((byte[])Read(record, "Payload"));
                    bool selected = expected.Contains(p.EntityId);
                    var boundTarget = targets?[entry.Key] as Target;
                    UniAircraft native = null;
                    if (session?.IsHost == true) native = boundTarget != null ? boundTarget.GetComponentInParent<UniAircraft>() : null;
                    else native = Read(clientAircraft?[p.EntityId], "Aircraft") as UniAircraft;
                    bool targetRegistered = native != null && native.Target != null && TargetManagement.AllTargets.Contains(native.Target);
                    bool bound = native != null && native.Target == boundTarget;
                    bool verified = p.IsAlive && PwAlive(native) && targetRegistered && bound;
                    if (selected && p.IsAlive) expectedPresent.Add(p.EntityId);
                    if (selected && verified) expectedNative.Add(p.EntityId);
                    campaignRows.Add(new { entity = p.EntityId, actor = entry.Key, selectedSynthetic = selected,
                        alive = p.IsAlive, version = Read(record, "Version"), sequence = p.SequenceNumber,
                        aircraft = p.DataName, canonicalVelocity = new[] { p.VelX, p.VelY, p.VelZ },
                        native = PwInstance(native), viewNative = PwInstance(Read(views?[entry.Key], "Native") as Object),
                        targetRegistered, worldTargetBound = bound, verified, nativeEnabled = native != null && native.enabled,
                        pilotBypassed = native != null && native.IsPilotBypassed, pilotPresent = native?.UniPilot != null,
                        hp = native?.Damage?.HitPoints, ammo = native?.FireControl?.Gun?.Ammo,
                        useAmmo = native?.FireControl?.Gun?.UseAmmo,
                        nativeVelocity = native != null ? PwVector(native.Rigidbody.velocity) : null });
                }
                else if (kind == "Bullet")
                {
                    worldBullets++;
                    object motion = decodeMotion?.Invoke(null, new object[] { Read(record, "Payload") });
                    if (motion == null) { invalidBulletPayloads++; continue; }
                    if (!sourceSet.Contains(Convert.ToUInt64(Read(motion, "Source")))) continue;
                    selectedBulletRecords++;
                    var native = Read(bulletBodies?[entry.Key], "Native") as Bullet2;
                    if (native != null && native.IsActive && Convert.ToByte(Read(motion, "Terminal")) == 0) selectedActiveNativeBullets++;
                }
            }
            // Explicit command-time census. Never called from the generator tick.
            var allAircraft = Object.FindObjectsByType<UniAircraft>(FindObjectsSortMode.None);
            var allBullets = Object.FindObjectsByType<Bullet2>(FindObjectsSortMode.None);
            double elapsed = _pwStarted == 0 ? 0 : Math.Max(0, (_pwRunning ? PwNow() : _pwStopped) - _pwStarted);
            return new {
                boundary = "synthetic native campaign aircraft / finite direct native projectile launches; NOT real players or gun command throughput",
                running = _pwRunning, scopeCurrent = PwScopeCurrent(), session = session?.SessionId, match = session?.MatchId,
                configuredSession = _pwSessionId, configuredMatch = _pwMatch, generation = _pwGeneration,
                stopReason = _pwStopReason, error = _pwError, productionHashVerified = _pwHashVerified, productionSha256 = _pwVerifiedHash,
                populationRequested = _pwAircraft.Count, expectedEntities = expected, sources,
                expectedCanonicalAlive = expectedPresent.Count, expectedNativeVerified = expectedNative.Count,
                missingCanonicalEntities = expected.Except(expectedPresent).ToArray(), missingNativeEntities = expected.Except(expectedNative).ToArray(),
                hostCampaignAircraftRegistryCount = hostAircraft?.Count, clientCampaignAircraftRegistryCount = clientAircraft?.Count,
                campaignAircraft = campaignRows, nativeAircraftSceneCount = allAircraft.Length,
                nativeAircraftEnabledCount = allAircraft.Count(a => a != null && a.enabled), nativeTargetRegistryCount = TargetManagement.AllTargets.Count,
                population = _pwAircraft.Select(a => new { instance = PwInstance(a.Native), entity = PwEntityId(a.Native),
                    actor = a.Native != null ? PwActorId(a.Native.Target) : 0, alive = PwAlive(a.Native), fixedCalls = a.FixedCalls,
                    absoluteHeldPosition = new[] { a.X, a.Y, a.Z }, heldNativeVelocity = new[] { 0f, 0f, PwAircraftSpeed } }).ToArray(),
                spatialHold = "post-native FixedUpdate pose clamp; native aircraft/pilot/sensors/physics execute; 180 m/s reported native velocity; no free flight",
                configuredDurationSeconds = _pwDuration, elapsedSeconds = elapsed, configuredRate = _pwRate,
                budget = _pwBudget, scheduledSlots = _pwSlot, unconsumedSlots = _pwBudget - _pwSlot,
                originalLifetime = _pwOriginalLifetime, effectiveLifetime = _pwLifetime,
                nominalOccupancy = _pwRate * _pwLifetime, maxConcurrent = _pwMaxConcurrent,
                requestedMaxConcurrent = _pwRequestedMaxConcurrent, nativePoolCapacity = _pwPool?.Length,
                attempted = _pwAttempts, emitted = _pwEmitted, observedPublished = _pwPublished,
                missedSchedule = _pwScheduleSkipped, concurrencySkips = _pwCapSkipped, poolSkips = _pwPoolSkipped,
                nativeRejected = _pwNativeRejected, naturallyRetired = _pwNaturallyRetired,
                retiredObservedThroughPoolReuse = _pwReusedAfterExpiry,
                lostActivations = _pwLostActivations, safetyRetired = _pwSafetyRetired, peakOwnedActive = _pwPeak,
                ownedActive = _pwBullets.Count(b => b.Native != null && b.Native.IsActive && b.Native.GunDisplayName == b.Marker),
                nativeBulletsSceneActive = allBullets.Count(b => b != null && b.IsActive), canonicalBulletRecords = worldBullets,
                selectedSourceBulletRecords = selectedBulletRecords, selectedSourceActiveNativeBullets = selectedActiveNativeBullets, invalidBulletPayloads,
                sourceAmmo = _pwSources.Select(s => new { actor = s.Actor, startingAmmo = s.StartingAmmo,
                    currentAmmo = s.Native?.FireControl?.Gun?.Ammo, useAmmo = s.Native?.FireControl?.Gun?.UseAmmo }).ToArray(),
                simulationTime = Time.time, fixedTime = Time.fixedTime, fixedDeltaTime = Time.fixedDeltaTime, timeScale = Time.timeScale,
                simulationElapsed = _pwStarted == 0 ? 0 : (_pwRunning ? Time.time : _pwSimulationStopped) - _pwSimulationStarted,
                frame = Time.frameCount, holdNativeFixedCalls = _pwHoldCalls,
                lightweightSample = PerformanceWorkloadSample(),
                selectedSourceCountsIncludeAnyNaturalFireFromThoseActors = true,
                statusCost = "passive scene census and record decode; sample outside measured window or account separately"
            };
        }

        // Optional low-rate metrics hook. No scene scan, JSON serialization,
        // dictionary mutation, canonical writes, or adapter calls. Source ammo is
        // read as native fields; the sampler owns when/how this is serialized.
        private object PerformanceWorkloadSample()
        {
            return new { running = _pwRunning, generation = _pwGeneration, rate = _pwRate,
                duration = _pwDuration, budget = _pwBudget, scheduledSlots = _pwSlot,
                attempted = _pwAttempts, emitted = _pwEmitted, observedPublished = _pwPublished,
                scheduleSkipped = _pwScheduleSkipped, concurrencySkipped = _pwCapSkipped, poolSkipped = _pwPoolSkipped,
                nativeRejected = _pwNativeRejected, naturallyRetired = _pwNaturallyRetired,
                retiredObservedThroughPoolReuse = _pwReusedAfterExpiry,
                safetyRetired = _pwSafetyRetired, lostActivations = _pwLostActivations,
                ownedActive = _pwBullets.Count(b => b.Native != null && b.Native.IsActive && b.Native.GunDisplayName == b.Marker),
                peakOwnedActive = _pwPeak, effectiveLifetime = _pwLifetime, originalLifetime = _pwOriginalLifetime,
                population = _pwAircraft.Count, populationNativeAlive = _pwAircraft.Count(a => PwAlive(a.Native)),
                simulationTime = Time.time, fixedTime = Time.fixedTime, timeScale = Time.timeScale, frame = Time.frameCount,
                stopReason = _pwStopReason, error = _pwError,
                sourceAmmo = _pwSources.Select(s => new { actor = s.Actor, startingAmmo = s.StartingAmmo,
                    currentAmmo = s.Native?.FireControl?.Gun?.Ammo, useAmmo = s.Native?.FireControl?.Gun?.UseAmmo }).ToArray(),
                driver = new { frequency = Stopwatch.Frequency, tickCalls = _pwDriverCalls,
                    tickTicks = _pwDriverTicks, tickMaxTicks = _pwDriverMaxTicks,
                    tickMilliseconds = _pwDriverTicks * 1000.0 / Stopwatch.Frequency,
                    holdCallbackCalls = _pwHoldCallbackCalls, poseClamps = _pwWindowPoseClamps,
                    holdTicks = _pwHoldTicks, holdMaxTicks = _pwHoldMaxTicks,
                    holdMilliseconds = _pwHoldTicks * 1000.0 / Stopwatch.Frequency,
                    boundary = "Start-to-stop cumulative; tick INCLUDES native FireBullet/publication and validation; hold measures added postfix only, not native FixedUpdate. Do not subtract blindly." }
            };
        }

        private uint PwEntityId(UniAircraft aircraft)
        {
            if (aircraft == null) return 0;
            var table = Read(Read(_runner, "_campaignEntities"), "_hostAircraft") as IDictionary;
            object state = table?[aircraft.GetInstanceID()];
            return state == null ? 0 : Convert.ToUInt32(Read(state, "EntityId"));
        }

        private ulong PwActorId(Target target)
        {
            var table = Read(_pwWorld, "_targetIds") as IDictionary;
            return target == null || table == null || !table.Contains(target) ? 0 : Convert.ToUInt64(table[target]);
        }

        private static IDictionary PwRecords(object world) => Read(Read(world, "World"), "Objects") as IDictionary;
        private static bool PwAlive(UniAircraft a) => a != null && a.gameObject.activeInHierarchy && a.Target != null
            && !a.Target.IsDestroyed && a.Damage != null && a.Damage.IsAlive;
        private static int PwInstance(Object o) => o != null ? o.GetInstanceID() : 0;
        private static float[] PwVector(Vector3 v) => new[] { v.x, v.y, v.z };
        private static double PwNow() => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
        private static bool PwFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        private static float PwEffectiveLifetime(float requested, float native, float fixedStep)
        {
            if (!PwFinite(requested) || !PwFinite(native) || !PwFinite(fixedStep) || fixedStep <= 0)
                throw new ArgumentException("Lifetime and fixed step must be finite");
            float effective = Math.Min(requested, native);
            if (effective <= fixedStep * 2) throw new ArgumentException("Lifetime too short to survive native startup steps");
            return effective;
        }

        // Pure scheduler shared by the actual driver and isolated regression checks.
        // Skips the oldest overdue slots; it never changes the rate or emits a flood.
        private static int PwScheduledBatch(double elapsed, int rate, int budget, ref int cursor, out int missed)
        {
            int due = rate == 0 ? 0 : (int)Math.Min(budget, Math.Floor(Math.Max(0, elapsed) * rate) + 1);
            missed = Math.Max(0, due - cursor - PwMaxPerTick);
            cursor += missed;
            return due;
        }

        private static int PwInt(JObject command, string key, int fallback, int minimum, int maximum)
        {
            JToken token = command[key];
            if (token != null && token.Type != JTokenType.Integer) throw new ArgumentException(key + " must be an integer");
            int value = token == null ? fallback : (int)token;
            if (value < minimum || value > maximum) throw new ArgumentOutOfRangeException(key, "Allowed range " + minimum + ".." + maximum);
            return value;
        }

        private static float PwFloat(JObject command, string key, float fallback, float minimum, float maximum)
        {
            float value = command[key] == null ? fallback : (float)command[key];
            if (!PwFinite(value) || value < minimum || value > maximum) throw new ArgumentOutOfRangeException(key);
            return value;
        }
    }
}
