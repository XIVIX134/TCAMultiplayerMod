#if LOCAL_RADAR_RESTORE_FIXTURE
// Selected complete production methods run unchanged. Unity aircraft/radar,
// local lookup, transport and session boundaries are explicit doubles. This
// fixture does not claim native Unity execution or caller operation admission.
using System;
using System.Collections.Generic;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Combat;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

namespace UnityEngine { public static class Time { public static float time = 100; public static int frameCount = 1; } }
namespace Falcon.Targeting
{
    public class Target { public string name = "fixture target"; public ulong Id; }
    public class Radar
    {
        public static List<Radar> ActiveRadars = new List<Radar>();
        public static Dictionary<Target, HashSet<Radar>> RadarLocked = new Dictionary<Target, HashSet<Radar>>();
        public Target OwnTarget, LockedTarget;
        public bool IsActive, RefuseLock, RefuseActive, RefuseUnlock;
        public int LockCalls, ActiveCalls, UnlockCalls;
        public float LastLockTime;
        public Action AfterLock, AfterActive;
        public bool LockTarget(Target target, bool check)
        {
            LockCalls++;
            if (RefuseLock || target == null || ReferenceEquals(target, OwnTarget)) return false;
            LockedTarget = target;
            LastLockTime = UnityEngine.Time.time;
            if (!RadarLocked.TryGetValue(target, out var list)) RadarLocked[target] = list = new HashSet<Radar>();
            list.Add(this); AfterLock?.Invoke(); return true;
        }
        public void UnlockTarget()
        {
            UnlockCalls++;
            if (RefuseUnlock) return;
            if (LockedTarget != null && RadarLocked.TryGetValue(LockedTarget, out var list)) list.Remove(this);
            LockedTarget = null;
        }
        public void SetActive(bool value)
        {
            ActiveCalls++;
            if (RefuseActive) return;
            IsActive = value;
            if (value) ActiveRadars.Add(this);
            else { ActiveRadars.Remove(this); UnlockTarget(); }
            AfterActive?.Invoke();
        }
    }
}
namespace Falcon.UniversalAircraft
{
    public class UniAircraft { public Radar Radar; public Target Target; public bool IsInitialized = true; }
}
namespace TCAMultiplayer.Core
{
    public static class Log { public static void Info(string tag, string message) { } }
    public class PlayerInfo { public uint LifeId = 7; public bool IsAlive = true; }
    public class GameSession
    {
        public bool IsHost, RestoreAircraftOnJoin;
        public ulong LocalPeerId = 1, SessionId = 21;
        public uint MatchId = 2;
        public PlayerInfo Local = new PlayerInfo(), Remote = new PlayerInfo { LifeId = 9 };
        public PlayerInfo GetLocalPlayer() => Local;
        public PlayerInfo GetPlayer(ulong id) => id == LocalPeerId ? Local : Remote;
    }
}
namespace TCAMultiplayer.Sync
{
    public struct WorldScope
    {
        private ulong session; private uint match;
        public WorldScope(ulong s, uint m) { session = s; match = m; }
        public bool Equals(WorldScope other) => session == other.session && match == other.match;
    }
}
namespace TCAMultiplayer.Protocol
{
    public struct RadarLockPacket
    {
        public ulong SessionId, LockerId, TargetId;
        public uint MatchId, LifeId, TargetLifeId, Sequence, AircraftStream;
        public bool RadarActive, IsLocked;
        public byte LockType;
    }
}
namespace TCAMultiplayer.Combat
{
    internal partial class RadarSyncSystem
    {
        private const string Tag = "FIXTURE";
        private const float RadarCheckInterval = 0.1f;
        private bool _disposed, _worldAuthority = true;
        private readonly Core.GameSession _session = new Core.GameSession();
        private readonly Func<UniAircraft> _localAircraftProvider;
        private readonly Func<ulong, uint?> _aircraftInputStream;
        private Target _lastLockedTarget;
        private ulong _lastLockedPeerId;
        private bool _lastRadarActive, _hasLocalLockStream;
        private Radar _localRadar;
        private uint _lockSequence, _localLockLife, _localLockStream;
        private WorldScope _localLockScope;
        private float _nextCheckTime;
        private int _localAircraftCacheFrame = -1, _peerTargetCacheFrame = -1;
        private UniAircraft _cachedLocalAircraft;
        private readonly Dictionary<ulong, Target> _peerTargetCache = new Dictionary<ulong, Target>();
        internal readonly List<RadarLockPacket> Sent = new List<RadarLockPacket>();
        internal readonly Target Lock = new Target { Id = 2 }, Other = new Target { Id = 3 };
        internal UniAircraft Current;
        internal Radar Fallback;
        internal uint Stream = 11;
        internal int Lookups;
        internal Core.GameSession Session => _session;
        internal Radar Native => Current.Radar;
        internal Radar Cached => _localRadar;
        internal Target CachedTarget => _lastLockedTarget;
        internal ulong CachedPeer => _lastLockedPeerId;
        internal bool CachedActive => _lastRadarActive;
        internal bool PeerTargetCacheInvalidated => _peerTargetCacheFrame == -1 && _peerTargetCache.Count == 0;
        internal RadarSyncSystem()
        {
            UnityEngine.Time.time = 100; UnityEngine.Time.frameCount = 1;
            Radar.ActiveRadars.Clear(); Radar.RadarLocked.Clear();
            Current = NewAircraft();
            _localAircraftProvider = () => Current;
            _aircraftInputStream = _ => Stream;
            TryCreateRadarLockPacket(0, false, false, out _);
        }
        internal static UniAircraft NewAircraft()
        {
            var target = new Target { Id = 1 };
            return new UniAircraft { Target = target, Radar = new Radar { OwnTarget = target } };
        }
        internal void DisposeForTest() => _disposed = true;
        internal void PrimeStaleCache()
        {
            _cachedLocalAircraft = Current; _localAircraftCacheFrame = UnityEngine.Time.frameCount;
            _localRadar = Current.Radar; _lastLockedTarget = Current.Radar.LockedTarget;
            _peerTargetCacheFrame = UnityEngine.Time.frameCount; _peerTargetCache[2] = Other;
        }
        internal void Poll() { UnityEngine.Time.time += 1; Update(); }
        private void ApplyPendingLocks() { }
        private void MaintainForcedLocalThreats() { }
        private void ResetFallbackRadarWarnState() { }
        private string FormatTargetLock(ulong id) => id.ToString();
        private ulong ResolveNetworkTargetId(Target target) => target?.Id ?? 0;
        private Radar FindLocalRadar()
        {
            Lookups++;
            if (_localAircraftCacheFrame != UnityEngine.Time.frameCount)
            { _cachedLocalAircraft = Current; _localAircraftCacheFrame = UnityEngine.Time.frameCount; }
            return _cachedLocalAircraft?.Radar ?? Fallback;
        }
        private void SendRadarLockPacket(ulong id, bool locked)
        {
            if (TryCreateRadarLockPacket(id, locked, _localRadar?.IsActive == true, out var packet)) Sent.Add(packet);
        }
    }
}
internal static class LocalRadarRestoreFixtureTests
{
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static void Restored(RadarSyncSystem r, Target target, bool active)
    {
        Require(r.RestoreLocalWorldRadar(target, active), "restore refused");
        Require(ReferenceEquals(r.Cached, r.Native) && ReferenceEquals(r.CachedTarget, target)
            && r.CachedPeer == (target?.Id ?? 0) && r.CachedActive == active, "poll bookkeeping not restored");
        Require(r.Sent.Count == 0, "restoration itself published owner intent");
    }
    public static int Main()
    {
        var tests = new Dictionary<string, Action> {
            ["RestoredLockSurvivesNextPollWithoutFactoryUnlock"] = () => {
                var r = new RadarSyncSystem(); Restored(r, r.Lock, true); r.Poll();
                Require(r.Sent.Count == 0 && ReferenceEquals(r.Native.LockedTarget, r.Lock), "next poll sent factory unlock");
            },
            ["ReconstructionInSameFrameReplacesStaleAircraftCache"] = () => {
                var r = new RadarSyncSystem(); r.PrimeStaleCache(); var old = r.Current;
                r.Current = RadarSyncSystem.NewAircraft(); Restored(r, r.Lock, true); r.Poll();
                Require(ReferenceEquals(r.Cached, r.Native) && r.Sent.Count == 0 && old.Radar.LockCalls == 0
                    && r.PeerTargetCacheInvalidated, "stale frame cache won");
            },
            ["OrdinaryReacquisitionWithoutRestoreBookkeepingDemonstratesUnlockHazard"] = () => {
                var r = new RadarSyncSystem(); r.Native.SetActive(true); r.Native.LockTarget(r.Lock, false); r.Poll();
                Require(r.Sent.Count == 2 && !r.Sent[0].IsLocked && r.Sent[1].IsLocked,
                    "fixture did not reproduce ordinary reacquisition's unlock then lock");
            },
            ["MissingAircraftCannotRestoreFromActiveFallback"] = () => {
                var r = new RadarSyncSystem(); r.Fallback = r.Native; r.Current = null;
                Require(!r.RestoreLocalWorldRadar(null, false) && r.Lookups == 0, "missing aircraft accepted/fallback consulted");
            },
            ["MissingRequiredRadarRejectsInactiveNoTargetEvenWithFallback"] = () => {
                var r = new RadarSyncSystem(); r.Fallback = r.Native; r.Current.Radar = null;
                Require(!r.RestoreLocalWorldRadar(null, false) && r.Lookups == 0 && r.Fallback.ActiveCalls == 0, "missing radar accepted/fabricated");
            },
            ["MissingOwnerTargetRejectsRestore"] = () => {
                var r = new RadarSyncSystem(); r.Current.Target = null;
                Require(!r.RestoreLocalWorldRadar(r.Lock, true) && r.Native.ActiveCalls == 0, "owner target not required");
            },
            ["WrongRadarOwnerRejectsBeforeMutating"] = () => {
                var r = new RadarSyncSystem(); r.Native.OwnTarget = r.Other;
                Require(!r.RestoreLocalWorldRadar(r.Lock, true) && r.Native.ActiveCalls == 0 && r.Native.LockCalls == 0, "wrong owner mutated");
            },
            ["UninitializedNativeAircraftCannotComplete"] = () => {
                var r = new RadarSyncSystem(); r.Current.IsInitialized = false;
                Require(!r.RestoreLocalWorldRadar(null, false), "uninitialized aircraft accepted");
            },
            ["DisposedAdapterCannotMutate"] = () => {
                var r = new RadarSyncSystem(); r.DisposeForTest();
                Require(!r.RestoreLocalWorldRadar(r.Lock, true) && r.Native.ActiveCalls == 0, "disposed adapter mutated");
            },
            ["NativeRefusedLockDefersThenRetries"] = () => {
                var r = new RadarSyncSystem(); r.Native.RefuseLock = true;
                Require(!r.RestoreLocalWorldRadar(r.Lock, true) && r.Cached == null, "refusal accepted");
                r.Native.RefuseLock = false; Restored(r, r.Lock, true);
            },
            ["NativeRefusedActiveFailsReadback"] = () => {
                var r = new RadarSyncSystem(); r.Native.RefuseActive = true;
                Require(!r.RestoreLocalWorldRadar(r.Lock, true) && r.Cached == null, "activation refusal accepted");
            },
            ["NativeRefusedUnlockFailsReadback"] = () => {
                var r = new RadarSyncSystem(); r.Native.LockTarget(r.Lock, false); r.Native.RefuseUnlock = true;
                Require(!r.RestoreLocalWorldRadar(null, false) && r.Cached == null, "unlock refusal accepted");
            },
            ["ChangedProviderDuringNativeWriteCannotComplete"] = () => {
                var r = new RadarSyncSystem(); r.Native.AfterActive = () => r.Current = RadarSyncSystem.NewAircraft();
                Require(!r.RestoreLocalWorldRadar(r.Lock, true) && r.Cached == null, "different aircraft accepted");
            },
            ["ChangedNativeRadarDuringLockCannotComplete"] = () => {
                var r = new RadarSyncSystem(); r.Native.AfterLock = () => r.Current.Radar = new Radar { OwnTarget = r.Current.Target };
                Require(!r.RestoreLocalWorldRadar(r.Lock, true) && r.Cached == null, "different native radar accepted");
            },
            ["WrongOwnerAfterWriteFailsReadback"] = () => {
                var r = new RadarSyncSystem(); r.Native.AfterLock = () => r.Native.OwnTarget = r.Other;
                Require(!r.RestoreLocalWorldRadar(r.Lock, true), "owner mutation passed readback");
            },
            ["StableMatchingNativeLockRetainsTime"] = () => {
                var r = new RadarSyncSystem(); Restored(r, r.Lock, true);
                float stamp = r.Native.LastLockTime; int locks = r.Native.LockCalls;
                UnityEngine.Time.time += 10;
                for (int i = 0; i < 4; i++) Restored(r, r.Lock, true);
                Require(r.Native.LastLockTime == stamp && r.Native.LockCalls == locks, "matching native lock reacquired");
            },
            ["ReplacementRadarHonestlyReacquiresInsteadOfCopyingLockTime"] = () => {
                var r = new RadarSyncSystem(); Restored(r, r.Lock, true); float prior = r.Native.LastLockTime;
                UnityEngine.Time.time += 9; r.Current = RadarSyncSystem.NewAircraft(); Restored(r, r.Lock, true);
                Require(r.Native.LastLockTime > prior && r.Native.LockCalls == 1, "new radar inherited invented old lock time");
            },
            ["ActiveListRepairIsExactAndDoesNotTouchAnotherRadar"] = () => {
                var r = new RadarSyncSystem(); Restored(r, r.Lock, true); var other = new Radar();
                Radar.ActiveRadars.Clear(); Radar.ActiveRadars.Add(other); int activeCalls = r.Native.ActiveCalls;
                Restored(r, r.Lock, true); Radar.ActiveRadars.Add(r.Native); Restored(r, r.Lock, true);
                Require(Radar.ActiveRadars.Count == 2 && Radar.ActiveRadars.Contains(other)
                    && r.Native.ActiveCalls == activeCalls && r.Native.LockCalls == 1, "membership repair churned/affected foreign radar");
            },
            ["LockRegistryRepairDoesNotRelockOrResetTime"] = () => {
                var r = new RadarSyncSystem(); Restored(r, r.Lock, true); float stamp = r.Native.LastLockTime;
                Radar.RadarLocked.Clear(); UnityEngine.Time.time += 7; Restored(r, r.Lock, true);
                Require(Radar.RadarLocked[r.Lock].Contains(r.Native) && r.Native.LastLockTime == stamp && r.Native.LockCalls == 1, "lock registry repair reacquired");
            },
            ["InactiveNoTargetRemovesOnlyOwnRegistrations"] = () => {
                var r = new RadarSyncSystem(); var other = new Radar(); Radar.ActiveRadars.Add(other);
                Radar.ActiveRadars.Add(r.Native); Radar.ActiveRadars.Add(r.Native);
                Restored(r, null, false); Restored(r, null, false); r.Poll();
                Require(Radar.ActiveRadars.Count == 1 && Radar.ActiveRadars[0] == other && r.Native.ActiveCalls == 0
                    && r.Sent.Count == 0, "inactive state churned/affected foreign radar");
            },
            ["ActiveNoTargetDoesNotBecomeInactiveOnNextPoll"] = () => {
                var r = new RadarSyncSystem(); Restored(r, null, true); r.Poll();
                Require(r.Sent.Count == 0 && r.Native.IsActive, "active unlocked restoration changed");
            },
            ["CanonicalInactiveClearsExistingNativeLock"] = () => {
                var r = new RadarSyncSystem(); r.Native.SetActive(true); r.Native.LockTarget(r.Lock, false);
                Restored(r, null, false); r.Poll(); Require(r.Native.LockedTarget == null && r.Sent.Count == 0, "canonical unlock not restored");
            },
            ["FreshOwnerTargetChangeAfterRepairStillPublishes"] = () => {
                var r = new RadarSyncSystem(); Restored(r, r.Lock, true);
                r.Native.UnlockTarget(); r.Native.LockTarget(r.Other, false); r.Poll();
                Require(r.Sent.Count == 1 && r.Sent[0].TargetId == 3 && r.Sent[0].IsLocked, "fresh owner intent suppressed/overwritten");
            },
            ["FreshOwnerPowerOffAfterRepairStillPublishes"] = () => {
                var r = new RadarSyncSystem(); Restored(r, r.Lock, true); r.Native.SetActive(false); r.Poll();
                Require(r.Sent.Count == 1 && !r.Sent[0].IsLocked && !r.Sent[0].RadarActive, "fresh owner power-off suppressed");
            },
            ["FreshOwnerUnlockAfterRepairStillPublishes"] = () => {
                var r = new RadarSyncSystem(); Restored(r, r.Lock, true); r.Native.UnlockTarget(); r.Poll();
                Require(r.Sent.Count == 1 && !r.Sent[0].IsLocked && r.Sent[0].RadarActive, "fresh owner unlock suppressed");
            },
            ["ReconnectStreamPublishesRestoredLockWithoutFactoryUnlock"] = () => {
                var r = new RadarSyncSystem(); r.Stream++; Restored(r, r.Lock, true); r.Poll(); r.Poll();
                Require(r.Sent.Count == 1 && r.Sent[0].AircraftStream == r.Stream && r.Sent[0].IsLocked
                    && r.Sent[0].TargetId == 2 && r.Sent[0].Sequence == 1, "new stream lost/replayed factory unlock");
            },
            ["LifeChangeStillRequiresFreshStreamPublication"] = () => {
                var r = new RadarSyncSystem(); r.Session.Local.LifeId++; Restored(r, r.Lock, true); r.Poll();
                Require(r.Sent.Count == 1 && r.Sent[0].LifeId == 8 && r.Sent[0].Sequence == 1 && r.Sent[0].IsLocked, "life marker overwritten");
            },
            ["MatchChangeStillRequiresFreshStreamPublication"] = () => {
                var r = new RadarSyncSystem(); r.Session.MatchId++; Restored(r, r.Lock, true); r.Poll();
                Require(r.Sent.Count == 1 && r.Sent[0].MatchId == 3 && r.Sent[0].IsLocked, "scope marker overwritten");
            },
            ["HostRestorationNeverPublishesClientIntent"] = () => {
                var r = new RadarSyncSystem(); r.Session.IsHost = true; r.Stream++;
                Restored(r, r.Lock, true); r.Poll(); Require(r.Sent.Count == 0, "host emitted client radar intent");
            },
            ["ReturningAdmissionGateStillDefersPublication"] = () => {
                var r = new RadarSyncSystem(); r.Session.RestoreAircraftOnJoin = true; r.Stream++;
                Restored(r, r.Lock, true); r.Poll(); Require(r.Sent.Count == 0, "return gate bypassed");
                r.Session.RestoreAircraftOnJoin = false; r.Poll();
                Require(r.Sent.Count == 1 && r.Sent[0].IsLocked, "stream proof was consumed before admission");
            }
        };
        int failed = 0;
        foreach (var test in tests)
        {
            try { test.Value(); Console.WriteLine("PASS " + test.Key); }
            catch (Exception e) { failed++; Console.WriteLine("FAIL " + test.Key + ": " + e.Message); }
        }
        Console.WriteLine($"{tests.Count - failed} passed; {failed} failed; {tests.Count} cases. Native boundary doubled; no game execution.");
        return failed == 0 ? 0 : 1;
    }
}
#endif
