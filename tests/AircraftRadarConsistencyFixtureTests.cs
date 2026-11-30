#if AIRCRAFT_RADAR_FIXTURE
using System;
using System.Collections.Generic;
using System.Reflection;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Combat;

namespace UnityEngine { public static class Time { public static float time; } }
namespace Falcon.Targeting
{
    public class Target { }
    public class Radar
    {
        public static List<Radar> ActiveRadars = new List<Radar>();
        public static Dictionary<Target, HashSet<Radar>> RadarTracking = new Dictionary<Target, HashSet<Radar>>();
        public static Dictionary<Target, HashSet<Radar>> RadarLocked = new Dictionary<Target, HashSet<Radar>>();
        public HashSet<Target> DetectedTargets = new HashSet<Target>();
        public Target OwnTarget, LockedTarget;
        public bool IsActive, RefuseLock;
        public int LockCalls, ActiveCalls, LockStamp;
        public bool LockTarget(Target target, bool check)
        {
            LockCalls++;
            if (RefuseLock || target == null || ReferenceEquals(target, OwnTarget)) return false;
            LockedTarget = target; LockStamp++;
            if (!RadarLocked.TryGetValue(target, out var list)) RadarLocked[target] = list = new HashSet<Radar>();
            list.Add(this); return true;
        }
        public void UnlockTarget()
        {
            if (LockedTarget != null && RadarLocked.TryGetValue(LockedTarget, out var list)) list.Remove(this);
            LockedTarget = null;
        }
        public void SetActive(bool value)
        {
            ActiveCalls++; IsActive = value;
            if (value) ActiveRadars.Add(this);
            else { ActiveRadars.Remove(this); UnlockTarget(); }
        }
    }
    public class ThreatWarning { public bool IsActive; public Radar OwnRadar; public HashSet<Radar> Threats = new HashSet<Radar>(); }
}
namespace Falcon.UniversalAircraft
{
    public class UniAircraft { public Radar Radar; public Target Target; public ThreatWarning ThreatWarning; }
}
namespace TCAMultiplayer.Combat
{
    internal class FixtureRadarSession { internal ulong LocalPeerId = 1; }
    internal class FixtureRadarRemotes { internal UniAircraft Aircraft; internal UniAircraft GetAircraft(ulong peer) => Aircraft; }
    internal partial class RadarSyncSystem
    {
        private bool _disposed;
        private readonly FixtureRadarSession _session = new FixtureRadarSession();
        private readonly FixtureRadarRemotes _remoteManager = new FixtureRadarRemotes();
        private readonly Dictionary<ulong, Radar> _remoteRadars = new Dictionary<ulong, Radar>();
        private readonly Dictionary<ulong, Target> _forcedLocalThreatTargets = new Dictionary<ulong, Target>();
        private float _lastRwrDiagnosticTime;
        internal readonly Target LocalTarget = new Target(), OtherTarget = new Target();
        internal readonly UniAircraft Local = new UniAircraft();
        internal Radar Native => _remoteManager.Aircraft.Radar;
        internal RadarSyncSystem()
        {
            Radar.ActiveRadars.Clear(); Radar.RadarTracking.Clear(); Radar.RadarLocked.Clear();
            var owner = new Target();
            _remoteManager.Aircraft = new UniAircraft { Target = owner, Radar = new Radar { OwnTarget = owner } };
            _remoteRadars[2] = Native;
            Local.Target = LocalTarget; Local.Radar = new Radar { OwnTarget = LocalTarget };
            Local.ThreatWarning = new ThreatWarning { OwnRadar = Local.Radar };
        }
        private Target GetPeerTarget(ulong peer) => _remoteManager.Aircraft.Target;
        private bool IsRadarAlive(Radar radar) => radar != null;
        private Radar SetupRemoteRadar(ulong peer, bool active = true)
        {
            var radar = Native;
            if (radar == null) return null;
            if (radar.IsActive != active) radar.SetActive(active);
            _remoteRadars[peer] = radar; return radar;
        }
        private void DeactivateRemoteRadar(ulong peer, Radar radar) { if (radar.IsActive) radar.SetActive(false); }
        private bool IsLocalTarget(Target target) => ReferenceEquals(target, LocalTarget);
        private UniAircraft FindLocalPlayerAircraft() => Local;
        private void RefreshLocalThreatWarning() { }
        private void LogRwrState(string context) { }
        internal bool Apply(Target target, bool active)
        {
            var method = typeof(RadarSyncSystem).GetMethod("ApplyWorldRadar", BindingFlags.NonPublic | BindingFlags.Instance);
            var result = method.Invoke(this, new object[] { 2UL, target, active });
            return method.ReturnType == typeof(void) || (bool)result;
        }
    }
}
public static class AircraftRadarConsistencyFixtureTests
{
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    public static int Main()
    {
        var tests = new Dictionary<string, Action> {
            ["StableLockNeverResetsFreshNativeLockTime"] = () => {
                var r = new RadarSyncSystem(); Require(r.Apply(r.OtherTarget, true), "initial lock failed");
                int stamp = r.Native.LockStamp, calls = r.Native.LockCalls;
                for (int i = 0; i < 5; i++) Require(r.Apply(r.OtherTarget, true), "stable lock failed");
                Require(r.Native.LockStamp == stamp && r.Native.LockCalls == calls, "stable verification relocked target");
            },
            ["InactiveRadarStaysInactiveWithoutActivationChurn"] = () => {
                var r = new RadarSyncSystem(); for (int i = 0; i < 4; i++) Require(r.Apply(null, false), "inactive state failed");
                Require(!r.Native.IsActive && r.Native.ActiveCalls == 0 && Radar.ActiveRadars.Count == 0, "stable inactive radar repeatedly reactivated");
            },
            ["MissingActiveRegistrationRepairsWithoutRelocking"] = () => {
                var r = new RadarSyncSystem(); r.Apply(r.OtherTarget, true); int calls = r.Native.LockCalls;
                Radar.ActiveRadars.Clear(); Require(r.Apply(r.OtherTarget, true), "repair failed");
                Require(Radar.ActiveRadars.Count == 1 && ReferenceEquals(Radar.ActiveRadars[0], r.Native), "active radar registration not restored");
                Require(r.Native.LockCalls == calls, "registration repair reset fresh lock");
            },
            ["DuplicateRegistrationIsReducedToOneWithoutActivation"] = () => {
                var r = new RadarSyncSystem(); r.Apply(null, true); int calls = r.Native.ActiveCalls; Radar.ActiveRadars.Add(r.Native);
                Require(r.Apply(null, true) && Radar.ActiveRadars.Count == 1 && r.Native.ActiveCalls == calls, "duplicate registration survived or activation replayed");
            },
            ["MissingLockRegistryRepairsWithoutResettingLockTime"] = () => {
                var r = new RadarSyncSystem(); r.Apply(r.OtherTarget, true); int stamp = r.Native.LockStamp;
                Radar.RadarLocked.Clear(); Require(r.Apply(r.OtherTarget, true), "lock registry repair failed");
                Require(Radar.RadarLocked.TryGetValue(r.OtherTarget, out var locked) && locked.Contains(r.Native), "lock registry remains empty");
                Require(r.Native.LockStamp == stamp, "repair reset lock time");
            },
            ["NativeLockRefusalRemainsPending"] = () => {
                var r = new RadarSyncSystem(); r.Native.RefuseLock = true;
                Require(!r.Apply(r.OtherTarget, true) && r.Native.LockedTarget == null, "refused native lock reported applied");
                r.Native.RefuseLock = false; Require(r.Apply(r.OtherTarget, true), "recovery failed");
            },
            ["TrackingAndRwrRecoverAtUnchangedLockedTarget"] = () => {
                var r = new RadarSyncSystem(); r.Apply(r.LocalTarget, true); int stamp = r.Native.LockStamp;
                r.Native.DetectedTargets.Clear(); Radar.RadarTracking.Clear(); r.Local.ThreatWarning.Threats.Clear();
                r.Local.ThreatWarning.OwnRadar = new Radar { OwnTarget = new Target() };
                Require(r.Apply(r.LocalTarget, true), "RWR repair failed");
                Require(r.Native.DetectedTargets.Contains(r.LocalTarget) && Radar.RadarTracking[r.LocalTarget].Contains(r.Native)
                    && r.Local.ThreatWarning.Threats.Contains(r.Native) && ReferenceEquals(r.Local.ThreatWarning.OwnRadar, r.Local.Radar), "native detection/RWR chain not repaired");
                Require(stamp == r.Native.LockStamp, "RWR repair reset lock time");
            }
        };
        int failed = 0;
        foreach (var test in tests)
        {
            try { test.Value(); Console.WriteLine("PASS " + test.Key); }
            catch (Exception e) { failed++; Console.WriteLine("FAIL " + test.Key + ": " + (e.InnerException?.Message ?? e.Message)); }
        }
        Console.WriteLine($"{tests.Count - failed} passed; {failed} failed; {tests.Count} cases. Native boundary doubled; no game execution.");
        return failed == 0 ? 0 : 1;
    }
}
#endif
