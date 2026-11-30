#if ACCEPTED_RELEASE_CONSISTENCY_FIXTURE
// Standalone only: production methods/codecs are extracted by the paired PS1.
// Native operations and passive comparison leaves are explicit test boundaries.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Falcon.Stores;
using Falcon.Vehicles;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using UnityEngine;

namespace UnityEngine
{
    public struct Vector3
    {
        public float x, y, z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
        public float sqrMagnitude => x * x + y * y + z * z;
        public float magnitude => (float)Math.Sqrt(sqrMagnitude);
        public static Vector3 operator -(Vector3 a, Vector3 b) => new Vector3(a.x - b.x, a.y - b.y, a.z - b.z);
    }
    public struct Quaternion
    {
        public float x, y, z, w;
        public Quaternion(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }
        public static float Angle(Quaternion a, Quaternion b)
            => (float)(2 * Math.Acos(Math.Min(1, Math.Abs(a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w))) * 180 / Math.PI);
    }
    public sealed class Transform
    {
        public Transform Parent;
        public Vector3 position;
        public Quaternion rotation = new Quaternion(0, 0, 0, 1);
        public int Writes;
        public bool IsChildOf(Transform parent) => Parent == parent;
        public void SetPositionAndRotation(Vector3 p, Quaternion q) { Writes++; position = p; rotation = q; }
    }
    public sealed class GameObject { public bool activeInHierarchy = true; }
}
namespace HarmonyLib
{
    public static class AccessTools
    {
        public static FieldInfo Field(Type type, string name)
            => type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    }
}
namespace Falcon.Targeting
{
    public sealed class Target { public Vector3 Velocity; }
}
namespace Falcon.Stores
{
    public sealed class StoreData { public string Name; }
    public sealed class Munition
    {
        public readonly Transform transform = new Transform();
        public readonly GameObject gameObject = new GameObject();
        public StoreData Data;
        public Falcon.Targeting.Target Target;
        public bool IsLaunched, IsJettisoned, HasExploded, ThrowOnLaunch;
        public int LaunchCalls;
        public Vector3 InheritedVelocity;
        public Action BeforeLaunch;
        public void Launch(Vector3 velocity)
        {
            LaunchCalls++; BeforeLaunch?.Invoke();
            if (ThrowOnLaunch) throw new InvalidOperationException("fixture launch failure");
            IsLaunched = true; InheritedVelocity = velocity;
        }
    }
    public sealed class Launcher
    {
        private readonly Queue<Munition> Weapons = new Queue<Munition>();
        public int StationNumber, FireOrder, ReleaseCalls;
        public string LoadedWeaponName;
        public bool Orphaned, ThrowOnRelease;
        public int LoadedWeaponCount => Weapons.Count;
        public bool GetIsOrphaned() => Orphaned;
        public Munition PeekNextWeapon() => Weapons.Count == 0 ? null : Weapons.Peek();
        public void Add(Munition weapon) => Weapons.Enqueue(weapon);
        public Munition[] Contents => Weapons.ToArray();
        public Munition ReleaseNextWeapon()
        {
            ReleaseCalls++;
            if (ThrowOnRelease) throw new InvalidOperationException("fixture release failure");
            return Weapons.Count == 0 ? null : Weapons.Dequeue();
        }
    }
    public sealed class StoresManagement
    {
        public string LastLoadoutName = "fixture";
        public Dictionary<int, Launcher> StationToLaunchers = new Dictionary<int, Launcher>();
        public readonly Dictionary<int, List<Munition>> StationToSpawnedStore = new Dictionary<int, List<Munition>>();
        public int RemoveCalls;
        public bool ThrowOnRemove;
        public Action BeforeRemove;
        public void RemoveStoreFromStation(Munition weapon)
        {
            RemoveCalls++; BeforeRemove?.Invoke();
            if (ThrowOnRemove) throw new InvalidOperationException("fixture remove failure");
            foreach (var stores in StationToSpawnedStore.Values) stores.Remove(weapon);
        }
    }
}
namespace Falcon.Vehicles
{
    public sealed class WeaponGroup
    {
        public string Name;
        public Queue<Launcher> Launchers = new Queue<Launcher>();
        public void AddLauncher(Launcher launcher) { Name = launcher.LoadedWeaponName; Launchers.Enqueue(launcher); }
    }
    public sealed class FireControl
    {
        private readonly List<WeaponGroup> weaponGroups = new List<WeaponGroup>();
        public int SelectedIndex;
        public IEnumerable<WeaponGroup> GetAllWeaponGroups() => weaponGroups;
        public void Add(WeaponGroup group) => weaponGroups.Add(group);
        public WeaponGroup Selected => weaponGroups[SelectedIndex];
    }
}
namespace Falcon.UniversalAircraft
{
    public sealed class Damage { public bool IsDestroyed; }
    public sealed class UniAircraft
    {
        public readonly Transform transform = new Transform();
        public Falcon.Targeting.Target Target = new Falcon.Targeting.Target();
        public Damage Damage = new Damage();
        public StoreData Data = new StoreData { Name = "fixture" };
        public StoresManagement Stores = new StoresManagement();
        public FireControl FireControl = new FireControl();
    }
}
namespace TCAMultiplayer.Core
{
    internal static class Log
    {
        internal static int Warnings;
        internal static void Warning(string category, string message) { Warnings++; }
    }
}
namespace TCAMultiplayer.Protocol
{
    // Actor/damage decoding is outside this fixture. Release/motion decoding is
    // production code. Tokens bind the current case's actor/damage test objects.
    internal sealed class WorldActorState
    {
        internal static WorldActorState Current;
        internal string Loadout = "fixture";
        internal bool Alive = true;
        internal uint LoadoutEpoch = 3, GunInputSequence = 8, CountermeasureInputSequence = 6, ReleaseInputSequence = 4;
        internal FixtureActorMotion Motion = new FixtureActorMotion();
        internal WorldStoreSlot[] Stores;
        internal static WorldActorState Deserialize(byte[] payload) => payload?.FirstOrDefault() == 1 ? Current : null;
    }
    internal sealed class FixtureActorMotion { internal ulong PlayerId = 2; }
    internal sealed class WorldStoreSlot { internal int Station, Count; internal string Type; }
    internal sealed class FixturePart { internal string Key = "body"; }
    internal sealed class WorldDamageState
    {
        internal static WorldDamageState Current;
        internal ulong Actor;
        internal FixturePart[] Parts = { new FixturePart() };
        internal static WorldDamageState Deserialize(byte[] payload) => payload?.FirstOrDefault() == 2 ? Current : null;
    }
}
namespace TCAMultiplayer.Sync
{
    internal enum WorldInputKind { GunShot, Countermeasure, MunitionRelease }
    internal enum WorldInputRejection { None, Invalid, NoAmmo, NativeFailure }
    internal sealed class WorldInput
    {
        internal byte[] Payload;
        internal double HostTime = 10;
        internal uint Sequence = 12, Life = 7, LoadoutEpoch = 3;
    }
    internal sealed class FixtureInputs
    {
        internal bool HasClock = true;
        internal double HostTime = 10;
        internal int ContinueCalls;
        internal uint SubmittedLife, GunSequence, CountermeasureSequence, ReleaseSequence;
        internal readonly List<WorldInputRejection> Rejections = new List<WorldInputRejection>();
        internal void Reject(ulong peer, WorldInput input, WorldInputRejection why) => Rejections.Add(why);
        internal void ContinueSequences(WorldScope scope, uint life, WorldActorState state)
        {
            ContinueCalls++; SubmittedLife = life;
            GunSequence = state.GunInputSequence; CountermeasureSequence = state.CountermeasureInputSequence; ReleaseSequence = state.ReleaseInputSequence;
        }
    }
    internal sealed class FixturePlayer { internal ulong PeerId = 2; internal uint LifeId = 7; }
    internal sealed class FixtureSession
    {
        internal bool IsHost, Live = true;
        internal ulong LocalPeerId = 2, SessionId = 71;
        internal uint MatchId = 9;
        internal FixturePlayer Player = new FixturePlayer();
        internal FixturePlayer GetLocalPlayer() => Player;
        internal bool IsCurrentLiveLife(ulong peer, uint life) => Live && Player != null && peer == Player.PeerId && life == Player.LifeId;
    }
    internal sealed class FixtureOrigin
    {
        internal Vector3 AbsoluteToLocal(double x, double y, double z) => new Vector3((float)x, (float)y, (float)z);
    }
    internal sealed partial class NativeWorldReplication
    {
        internal sealed class View
        {
            internal WorldRecord Record;
            internal UniAircraft Native;
            internal readonly NativeApplicationState Application = new NativeApplicationState();
        }
        internal sealed class DamageBody
        {
            internal UniAircraft Root;
            internal Falcon.Targeting.Target Target;
            internal FixturePart[] Parts = { new FixturePart() };
            internal readonly Dictionary<string, object> ByKey = new Dictionary<string, object> { ["body"] = new object() };
        }
        internal readonly FixtureSession _session = new FixtureSession();
        internal readonly FixtureInputs _inputs = new FixtureInputs();
        private readonly FixtureOrigin _origin = new FixtureOrigin();
        internal readonly NativeInputCoverage _nativeInputCoverage = new NativeInputCoverage();
        internal readonly WorldScope Scope = new WorldScope(71, 9);
        internal readonly ReplicatedWorld World;
        internal readonly Dictionary<ulong, View> _views = new Dictionary<ulong, View>();
        internal readonly Dictionary<ulong, DamageBody> _damageBodies = new Dictionary<ulong, DamageBody>();
        internal UniAircraft Aircraft = new UniAircraft();
        internal readonly List<Munition> AllWeapons = new List<Munition>();
        internal bool Active = true, StructureMatches = true, AmmoMatchesResult = true, BeltMatchesResult = true, DamageMatchesResult = true;
        internal int StructureReads, AmmoReads, BeltReads, DamageReads, AdapterCalls;
        internal WorldInput _releaseInput;
        internal readonly Falcon.Targeting.Target ResolvedTarget = new Falcon.Targeting.Target();
        internal WorldActorState Actor;
        internal WorldRecord ActorRecord, DamageRecord;
        internal NativeWorldReplication(int firstCount = 1)
        {
            World = new ReplicatedWorld(true, Scope);
            AddStation(1, firstCount, "AIM"); AddStation(2, 2, "AIM"); AddStation(3, 1, "AIM"); AddStation(4, 1, "BOMB");
            var missiles = new WeaponGroup { Name = "AIM" };
            foreach (int station in new[] { 3, 1, 2 }) missiles.Launchers.Enqueue(Aircraft.Stores.StationToLaunchers[station]);
            var bombs = new WeaponGroup { Name = "BOMB" }; bombs.Launchers.Enqueue(Aircraft.Stores.StationToLaunchers[4]);
            Aircraft.FireControl.Add(missiles); Aircraft.FireControl.Add(bombs); Aircraft.FireControl.SelectedIndex = 1;
            Actor = new WorldActorState { Stores = Aircraft.Stores.StationToLaunchers.Select(p => new WorldStoreSlot { Station = p.Key, Count = p.Value.LoadedWeaponCount, Type = p.Value.LoadedWeaponName }).ToArray() };
            WorldActorState.Current = Actor;
            ActorRecord = World.Create(WorldObjectKind.Aircraft, 2, 7, "fixture", new byte[] { 1 });
            WorldDamageState.Current = new WorldDamageState { Actor = ActorRecord.Id };
            DamageRecord = World.Create(WorldObjectKind.Damage, 2, 7, "damage", new byte[] { 2 });
            _views.Add(ActorRecord.Id, VerifiedView(ActorRecord)); _views.Add(DamageRecord.Id, VerifiedView(DamageRecord));
            _damageBodies[ActorRecord.Id] = new DamageBody { Root = Aircraft, Target = Aircraft.Target };
        }
        private View VerifiedView(WorldRecord record)
        {
            var view = new View { Record = record, Native = Aircraft };
            view.Application.Complete(record.Version, true, false, false, 5);
            return view;
        }
        private void AddStation(int station, int count, string type)
        {
            var launcher = new Launcher { StationNumber = station, FireOrder = station, LoadedWeaponName = type };
            Aircraft.Stores.StationToLaunchers.Add(station, launcher);
            var stores = new List<Munition>(); Aircraft.Stores.StationToSpawnedStore[station] = stores;
            for (int i = 0; i < count; i++)
            {
                var weapon = new Munition { Data = new StoreData { Name = type } }; weapon.transform.Parent = Aircraft.transform;
                launcher.Add(weapon); stores.Add(weapon); AllWeapons.Add(weapon);
            }
        }
        private UniAircraft _localAircraft() => Aircraft;
        private UniAircraft GetPlayerAircraft(ulong peer) => Aircraft;
        private Falcon.Targeting.Target ResolveTarget(ulong id) => id == 99 ? ResolvedTarget : null;
        private bool HasRequiredAircraftStructure(WorldRecord r, WorldActorState s, UniAircraft a) { StructureReads++; return StructureMatches && a != null; }
        private bool AmmoMatches(ulong peer, WorldActorState state) { AmmoReads++; return AmmoMatchesResult; }
        private bool AmmoBeltMatches(ulong peer, WorldActorState state) { BeltReads++; return BeltMatchesResult; }
        private bool DamageMatches(DamageBody body, WorldDamageState state, bool rebuild, out bool required)
        { DamageReads++; required = false; return DamageMatchesResult; }
        // Mutation sentinels for accidental active-work calls from readiness.
        private bool ApplyAndVerify(View view, double now) { AdapterCalls++; throw new InvalidOperationException("passive query invoked adapter"); }
        private bool FinishLocalNativeRepair() { AdapterCalls++; throw new InvalidOperationException("passive query finished repair"); }
        private void BindTarget(ulong id, Falcon.Targeting.Target target) { AdapterCalls++; throw new InvalidOperationException("passive query bound target"); }
        private static double ReadNativeAuditTime() => 5;
        internal void Release(WorldInput input) { _session.IsHost = true; AcceptRelease(2, input); }
        internal WorldInput Request(int station = 1, Action<WorldReleaseRequest> alter = null)
        {
            var request = new WorldReleaseRequest { Station = station, Type = station == 4 ? "BOMB" : "AIM", Motion = new WorldMotionState { Lifetime = 30, Target = 99, Vx = 2 } };
            alter?.Invoke(request); return new WorldInput { Payload = request.Serialize() };
        }
        internal int[] Queue(int group = 0) => Aircraft.FireControl.GetAllWeaponGroups().ElementAt(group).Launchers.Select(l => l.StationNumber).ToArray();
        internal string PassiveSnapshot()
        {
            var applications = string.Join(";", _views.Values.Select(v => string.Join(",", new object[] { v.Application.VerifiedVersion, v.Application.LastAttemptVersion, v.Application.VerifiedAt, v.Application.FailureSince, v.Application.NextAttemptAt, v.Application.Deferred, v.Application.Pending, v.Application.Checks, v.Application.Mismatches, v.Application.Repairs })));
            var coverage = string.Join(",", typeof(NativeInputCoverage).GetFields(BindingFlags.NonPublic | BindingFlags.Instance).OrderBy(f => f.Name).Select(f => {
                object value = f.GetValue(_nativeInputCoverage);
                return value is WorldScope scope ? scope.Session + ":" + scope.Match : value?.ToString();
            }));
            return string.Join("|", new object[] { _inputs.ContinueCalls, _inputs.SubmittedLife, _inputs.GunSequence, _inputs.CountermeasureSequence, _inputs.ReleaseSequence, _inputs.Rejections.Count,
                Aircraft.FireControl.SelectedIndex, Aircraft.Stores.LastLoadoutName, string.Join(",", Queue()), string.Join(",", Queue(1)),
                string.Join(",", Aircraft.Stores.StationToLaunchers.Values.Select(l => l.LoadedWeaponCount + ":" + l.ReleaseCalls)),
                string.Join(",", Aircraft.Stores.StationToSpawnedStore.Values.Select(s => s.Count)), Aircraft.Stores.RemoveCalls,
                string.Join(",", AllWeapons.Select(w => w.LaunchCalls + ":" + w.IsLaunched + ":" + w.transform.Writes)), applications, coverage, AdapterCalls });
        }
    }
}
internal static class AcceptedReleaseConsistencyCases
{
    private static void Require(bool ok, string why) { if (!ok) throw new Exception(why); }
    private static void QueueIs(NativeWorldReplication r, params int[] stations)
        => Require(r.Queue().SequenceEqual(stations), "selectable queue expected [" + string.Join(",", stations) + "] actual [" + string.Join(",", r.Queue()) + "]");
    private static void NoRejection(NativeWorldReplication r) => Require(r._inputs.Rejections.Count == 0, "unexpected rejection");
    private static void RejectionIs(NativeWorldReplication r, WorldInputRejection reason)
        => Require(r._inputs.Rejections.SequenceEqual(new[] { reason }), "expected exactly one " + reason + " rejection");
    private static void Passive(NativeWorldReplication r, bool expected)
    {
        string before = r.PassiveSnapshot();
        for (int i = 0; i < 3; i++) Require(r.LocalAircraftRestored() == expected, "readiness result differs from expected " + expected);
        Require(r._inputs.ContinueCalls == 0, "passive readiness called ContinueSequences " + r._inputs.ContinueCalls + " times");
        Require(r.AdapterCalls == 0 && r.PassiveSnapshot() == before, "passive readiness changed input, coverage, application receipt or native state");
    }
    private static void RejectedWithoutMutation(Action<NativeWorldReplication, WorldInput> arrange, WorldInputRejection rejection)
    {
        var r = new NativeWorldReplication(); var input = r.Request(); arrange(r, input);
        int releases = r.AllWeapons.Sum(w => w.LaunchCalls);
        int[] queue = r.Queue(); int[] counts = r.Aircraft.Stores.StationToLaunchers.Values.Select(l => l.LoadedWeaponCount).ToArray();
        r.Release(input); RejectionIs(r, rejection);
        Require(r.AllWeapons.Sum(w => w.LaunchCalls) == releases && r.Aircraft.Stores.RemoveCalls == 0, "rejected release launched or removed a store");
        Require(r.Queue().SequenceEqual(queue) && r.Aircraft.Stores.StationToLaunchers.Values.Select(l => l.LoadedWeaponCount).SequenceEqual(counts), "rejected release repaired queue or consumed ammunition");
        Require(r._releaseInput == null, "release context leaked");
    }
    private static int Main()
    {
        var tests = new Dictionary<string, Action>
        {
            ["LastStorePrunesOnlyExhaustedStationPreservesOrderSelectionAndConsumption"] = () => {
                var r = new NativeWorldReplication(); var control = r.Aircraft.FireControl; var groups = control.GetAllWeaponGroups().ToArray();
                var launcher = r.Aircraft.Stores.StationToLaunchers[1]; var weapon = launcher.PeekNextWeapon(); var input = r.Request();
                int captures = 0; weapon.BeforeLaunch = () => { Require(ReferenceEquals(r._releaseInput, input), "release capture lost accepted input"); captures++; };
                r.Aircraft.Stores.BeforeRemove = () => Require(groups[0].Launchers.Contains(launcher), "queue pruned before store removal");
                r.Release(input); NoRejection(r); QueueIs(r, 3, 2);
                Require(control.GetAllWeaponGroups().SequenceEqual(groups) && control.SelectedIndex == 1 && ReferenceEquals(control.Selected, groups[1]), "remaining groups/selection changed");
                Require(launcher.LoadedWeaponCount == 0 && r.Aircraft.Stores.StationToSpawnedStore[1].Count == 0, "consumed store restored");
                Require(r.Aircraft.Stores.StationToLaunchers[2].LoadedWeaponCount == 2 && r.Aircraft.Stores.StationToLaunchers[3].LoadedWeaponCount == 1 && r.Aircraft.Stores.StationToLaunchers[4].LoadedWeaponCount == 1, "unreleased stores changed");
                Require(captures == 1 && launcher.ReleaseCalls == 1 && weapon.LaunchCalls == 1 && weapon.IsLaunched && r.Aircraft.Stores.RemoveCalls == 1, "native release duplicated or skipped");
                Require(ReferenceEquals(weapon.Target, r.ResolvedTarget) && weapon.InheritedVelocity.x == 2 && weapon.transform.Writes == 1 && r._releaseInput == null, "launch arguments/context changed");
            },
            ["ExhaustedSelectedGroupKeepsItsIdentityAndSelection"] = () => {
                var r = new NativeWorldReplication(); var selected = r.Aircraft.FireControl.Selected;
                r.Release(r.Request(4)); NoRejection(r);
                Require(!selected.Launchers.Any() && ReferenceEquals(r.Aircraft.FireControl.Selected, selected) && r.Aircraft.FireControl.SelectedIndex == 1, "exhausted selected group changed selection or retained launcher");
                QueueIs(r, 3, 1, 2);
            },
            ["NonFinalReleasePreservesLauncherQueueAndRemainingWeaponIdentity"] = () => {
                var r = new NativeWorldReplication(2); var launcher = r.Aircraft.Stores.StationToLaunchers[1]; var weapons = launcher.Contents;
                r.Release(r.Request()); NoRejection(r); QueueIs(r, 3, 1, 2);
                Require(launcher.LoadedWeaponCount == 1 && ReferenceEquals(launcher.PeekNextWeapon(), weapons[1]) && weapons[0].LaunchCalls == 1 && weapons[1].LaunchCalls == 0, "nonfinal release altered remaining store or launched twice");
                Require(r.Aircraft.FireControl.SelectedIndex == 1, "selection changed");
            },
            ["RepeatedExhaustedRequestRejectsNoAmmoWithoutSecondLaunch"] = () => {
                var r = new NativeWorldReplication(); var input = r.Request(); var weapon = r.Aircraft.Stores.StationToLaunchers[1].PeekNextWeapon();
                r.Release(input); r.Release(input); RejectionIs(r, WorldInputRejection.NoAmmo); QueueIs(r, 3, 2);
                Require(weapon.LaunchCalls == 1 && r.Aircraft.Stores.RemoveCalls == 1 && r.Aircraft.Stores.StationToLaunchers[1].ReleaseCalls == 1 && r._releaseInput == null, "exhausted retry duplicated release");
            },
            ["ConsecutiveDistinctReleasesPruneOnlyTheirStations"] = () => {
                var r = new NativeWorldReplication(); r.Release(r.Request(1)); r.Release(r.Request(3)); NoRejection(r); QueueIs(r, 2);
                Require(r.AllWeapons.Sum(w => w.LaunchCalls) == 2 && r.Aircraft.Stores.RemoveCalls == 2 && r.Aircraft.Stores.StationToLaunchers[2].LoadedWeaponCount == 2, "repair consumed other station");
            },
            ["MalformedRequestRejectedWithoutMutation"] = () => RejectedWithoutMutation((r, i) => i.Payload = new byte[] { 1 }, WorldInputRejection.Invalid),
            ["MissingStationRejectedWithoutMutation"] = () => RejectedWithoutMutation((r, i) => i.Payload = r.Request(88).Payload, WorldInputRejection.Invalid),
            ["EmptyStationRejectedWithoutQueueRepair"] = () => RejectedWithoutMutation((r, i) => r.Aircraft.Stores.StationToLaunchers[1].ReleaseNextWeapon(), WorldInputRejection.NoAmmo),
            ["WrongWeaponTypeRejectedWithoutMutation"] = () => RejectedWithoutMutation((r, i) => i.Payload = r.Request(1, q => q.Type = "BOMB").Payload, WorldInputRejection.Invalid),
            ["DistantReleaseRejectedWithoutMutation"] = () => RejectedWithoutMutation((r, i) => i.Payload = r.Request(1, q => q.Motion.X = 1000).Payload, WorldInputRejection.Invalid),
            ["WrongRotationRejectedWithoutMutation"] = () => RejectedWithoutMutation((r, i) => i.Payload = r.Request(1, q => { q.Motion.Qw = 0; q.Motion.Qy = 1; }).Payload, WorldInputRejection.Invalid),
            ["WrongInheritedVelocityRejectedWithoutMutation"] = () => RejectedWithoutMutation((r, i) => i.Payload = r.Request(1, q => q.Motion.Vx = 101).Payload, WorldInputRejection.Invalid),
            ["NativeReleaseFailurePreservesUnconsumedQueueAndClearsContext"] = () => {
                var r = new NativeWorldReplication(); var launcher = r.Aircraft.Stores.StationToLaunchers[1]; launcher.ThrowOnRelease = true;
                r.Release(r.Request()); RejectionIs(r, WorldInputRejection.NativeFailure); QueueIs(r, 3, 1, 2);
                Require(launcher.LoadedWeaponCount == 1 && launcher.ReleaseCalls == 1 && r.AllWeapons.Sum(w => w.LaunchCalls) == 0 && r.Aircraft.Stores.RemoveCalls == 0 && r._releaseInput == null, "release failure consumption/context changed");
            },
            ["NativeLaunchFailureKeepsExistingPartialConsumptionSemantics"] = () => {
                var r = new NativeWorldReplication(); var launcher = r.Aircraft.Stores.StationToLaunchers[1]; var weapon = launcher.PeekNextWeapon(); weapon.ThrowOnLaunch = true;
                r.Release(r.Request()); RejectionIs(r, WorldInputRejection.NativeFailure); QueueIs(r, 3, 1, 2);
                Require(launcher.LoadedWeaponCount == 0 && weapon.LaunchCalls == 1 && !weapon.IsLaunched && r.Aircraft.Stores.RemoveCalls == 0 && r.Aircraft.Stores.StationToSpawnedStore[1].Contains(weapon) && r._releaseInput == null, "launch failure retried/refilled/removed unexpectedly");
            },
            ["NativeStoreRemovalFailureDoesNotRunSuccessQueueRepair"] = () => {
                var r = new NativeWorldReplication(); var weapon = r.Aircraft.Stores.StationToLaunchers[1].PeekNextWeapon(); r.Aircraft.Stores.ThrowOnRemove = true;
                r.Release(r.Request()); RejectionIs(r, WorldInputRejection.NativeFailure); QueueIs(r, 3, 1, 2);
                Require(weapon.LaunchCalls == 1 && weapon.IsLaunched && r.Aircraft.Stores.RemoveCalls == 1 && r.Aircraft.Stores.StationToSpawnedStore[1].Contains(weapon) && r._releaseInput == null, "remove failure retried, rolled back or leaked context");
            },
            ["VerifiedReadinessIsPassiveAcrossRepeatedFullReadbacks"] = () => {
                var r = new NativeWorldReplication(); Passive(r, true);
                Require(r.StructureReads == 3 && r.AmmoReads == 3 && r.BeltReads == 3 && r.DamageReads == 3, "positive readiness failed to exercise all comparison leaves");
            },
            ["UncoveredInputReadinessIsFalseWithoutSeedingOrRepair"] = () => {
                var r = new NativeWorldReplication(); r._nativeInputCoverage.Observe(r.Scope, 7, 3, WorldInputKind.MunitionRelease, 5); Passive(r, false);
            },
            ["CoveredInputReadinessIsTrueWithoutSeedingOrRepair"] = () => {
                var r = new NativeWorldReplication(); r._nativeInputCoverage.Observe(r.Scope, 7, 3, WorldInputKind.MunitionRelease, 4); Passive(r, true);
            },
            ["StaleLifeCoverageDoesNotMutateCurrentReadiness"] = () => {
                var r = new NativeWorldReplication(); r._nativeInputCoverage.Observe(r.Scope, 6, 3, WorldInputKind.MunitionRelease, 100); Passive(r, true);
            },
            ["StaleEpochCoverageDoesNotMutateCurrentReadiness"] = () => {
                var r = new NativeWorldReplication(); r._nativeInputCoverage.Observe(r.Scope, 7, 2, WorldInputKind.MunitionRelease, 100); Passive(r, true);
            },
            ["UnverifiedActorQueryDoesNotApplyOrChangeReceipt"] = () => {
                var r = new NativeWorldReplication(); r._views[r.ActorRecord.Id].Application.Invalidate(); Passive(r, false);
            },
            ["StoreDriftQueryDoesNotRepairSelectableQueue"] = () => {
                var r = new NativeWorldReplication(); r.Aircraft.FireControl.GetAllWeaponGroups().First().Launchers.Clear(); Passive(r, false);
            },
            ["WrongNativeLoadoutNameCannotPassPassiveVerifiedReadiness"] = () => {
                var r = new NativeWorldReplication(); r.Aircraft.Stores.LastLoadoutName = "AirSuperiority"; Passive(r, false);
                Require(r.Aircraft.Stores.LastLoadoutName == "AirSuperiority", "passive readiness rewrote native loadout selection");
            },
            ["MissingStructureQueryDoesNotReconstructAircraft"] = () => { var r = new NativeWorldReplication(); r.StructureMatches = false; Passive(r, false); },
            ["AmmoDriftQueryDoesNotRefill"] = () => { var r = new NativeWorldReplication(); r.AmmoMatchesResult = false; Passive(r, false); },
            ["BeltDriftQueryDoesNotResetCursor"] = () => { var r = new NativeWorldReplication(); r.BeltMatchesResult = false; Passive(r, false); },
            ["DamageDriftQueryDoesNotRepairDamage"] = () => { var r = new NativeWorldReplication(); r.DamageMatchesResult = false; Passive(r, false); },
            ["UnverifiedDamageQueryDoesNotApplyOrChangeReceipt"] = () => {
                var r = new NativeWorldReplication(); r._views[r.DamageRecord.Id].Application.Invalidate(); Passive(r, false);
            },
            ["WrongLocalLifeQueryDoesNotSeedOrRepair"] = () => { var r = new NativeWorldReplication(); r._session.Player.LifeId = 8; Passive(r, false); },
            ["MissingClockQueryDoesNotSeedOrRepair"] = () => { var r = new NativeWorldReplication(); r._inputs.HasClock = false; Passive(r, false); }
        };
        int failed = 0;
        foreach (var test in tests)
        {
            try { test.Value(); Console.WriteLine("PASS " + test.Key); }
            catch (Exception ex) { failed++; Console.WriteLine("FAIL " + test.Key + ": " + (ex.InnerException?.Message ?? ex.Message)); }
        }
        Console.WriteLine($"{tests.Count - failed} passed; {failed} failed; {tests.Count} cases. Extracted production methods; doubled native boundaries; no game execution.");
        return failed == 0 ? 0 : 1;
    }
}
#endif
