#if HOST_OWNER_RECOVERY_FIXTURE
// C:-only source-extraction executable. Compile through the adjacent runner.
// Engine, session, transport, native factory and unrelated dispatcher handlers
// are deliberate boundary doubles. They do not establish native/runtime proof.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Falcon;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Stores;
using Falcon.Weapons;
using Falcon.Vehicles;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using UnityEngine;
using HarmonyLib;

namespace UnityEngine
{
    public class Object
    {
        public bool Dead;
        public static bool operator ==(Object a, Object b) => ReferenceEquals(a, null) ? ReferenceEquals(b, null) || b.Dead : ReferenceEquals(b, null) ? a.Dead : ReferenceEquals(a, b);
        public static bool operator !=(Object a, Object b) => !(a == b);
        public override bool Equals(object other) => ReferenceEquals(this, other);
        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
        public static void Destroy(GameObject value) { if (value != null) { value.Dead = true; value.Owner.Dead = true; } }
    }
    public class Transform
    {
        public Transform Parent;
        public bool IsChildOf(Transform other) => ReferenceEquals(this, other) || (Parent?.IsChildOf(other) ?? false);
    }
    public class GameObject : Object
    {
        public Component Owner;
        public bool activeInHierarchy = true;
        public Transform transform => Owner.transform;
    }
    public class Component : Object
    {
        private GameObject _object;
        public Component Parent;
        public readonly Transform transform = new Transform();
        public GameObject gameObject => _object ?? (_object = new GameObject { Owner = this });
        public T GetComponentInParent<T>() where T : class => this as T ?? Parent?.GetComponentInParent<T>();
    }
    public class Rigidbody : Component { }
    public static class Time { public static int frameCount = 100; public static float unscaledTime = 100; }
    public static class Debug { public static void LogWarning(object message) { } }
    public static class Mathf { public static int Clamp(int value, int min, int max) => Math.Max(min, Math.Min(value, max)); }
}
namespace HarmonyLib
{
    public static class AccessTools
    {
        public static FieldInfo Field(Type type, string name) => type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    }
}
namespace Falcon.Targeting
{
    public class Target : Component { }
    public class Radar
    {
        public Target OwnTarget, LockedTarget;
        public bool IsActive;
        public float LastLockTime = 99;
    }
    public class CountermeasureLauncher
    {
        public UniAircraft Ownship; // Actual native spelling, intentionally not OwnShip.
        public int Flares, Chaff, FlareMaxAmmo = 150, ChaffMaxAmmo = 30;
        public bool UseAmmo;
        public int GetFlareCount() => Flares;
        public int GetChaffAmmo() => Chaff;
    }
}
namespace Falcon.Damage { public class Damageable : Component { public float HP = 73; } }
namespace Falcon.Stores
{
    public class StoreData { public string Name; }
    public class Store : Component { public StoreData Data; }
    public class Munition : Store { public bool IsLaunched, IsJettisoned, HasExploded; }
    public class Loadout { public string Name = "consumed"; }
    public class AmmoBeltSelection { public string Name; public List<string> Ammo; }
    public class StoresManagement : Component
    {
        public UniAircraft OwnShip;
        public SortedDictionary<int, Launcher> StationToLaunchers = new SortedDictionary<int, Launcher>();
        public SortedDictionary<int, List<Store>> StationToSpawnedStore = new SortedDictionary<int, List<Store>>();
        public string LastAmmoBeltName = "Mixed";
        public string LastLoadoutName = "consumed";
        public int Loads;
        public void LoadAmmoBelt(string name) { LastAmmoBeltName = name; }
        public void LoadLoadout(Loadout definition)
        {
            Loads++; StationToLaunchers.Clear(); StationToSpawnedStore.Clear();
            OwnShip.Fuel.CurrentFuelWeightKg = 100;
            if (OwnShip.FireControl.Gun != null) OwnShip.FireControl.Gun.Ammo = 300;
            OwnShip.Countermeasures.Flares = 150; OwnShip.Countermeasures.Chaff = 30;
            AddStation(1, 2); LastLoadoutName = definition.Name; OwnShip.FireControl.ResetWeapons();
        }
        public void AddStation(int station, int count)
        {
            var launcher = new Launcher { StationNumber = station, FireOrder = station, LoadedWeaponName = "AIM" };
            var stores = new List<Store>();
            for (int i = 0; i < count; i++)
            {
                var weapon = new Munition { Data = new StoreData { Name = "AIM" } };
                weapon.transform.Parent = OwnShip.transform; launcher.Add(weapon); stores.Add(weapon);
            }
            StationToLaunchers[station] = launcher; StationToSpawnedStore[station] = stores;
        }
        public void RemoveStoreFromStation(Store store) { foreach (var list in StationToSpawnedStore.Values) if (list.Remove(store)) break; }
    }
}
namespace Falcon.Weapons
{
    public class BulletData { public string Name; }
    public class Bullet2 : Component { public BulletData Data; }
    public class AmmoBelt
    {
        private int Index;
        private readonly List<BulletData> Data;
        private readonly string Name;
        public AmmoBelt(string name, IEnumerable<BulletData> data) { Name = name; Data = data.ToList(); Index = 0; }
        public string GetName() => Name;
    }
    public class GunData { public int AmmoCount = 300; public bool UseAmmo = true; public string Bullet = "AP"; }
    public class Gun2
    {
        public int Ammo; public bool UseAmmo;
        public Target OwnTarget;
        public GunData GunData = new GunData();
        public AmmoBelt AmmoBelt = new AmmoBelt("Mixed", new[] { GameDataBullets.AP, GameDataBullets.AP });
    }
    public class Launcher
    {
        private readonly Queue<Munition> Weapons = new Queue<Munition>();
        public int StationNumber, FireOrder, ReloadsLeft;
        public bool Orphaned;
        public GameObject Model;
        public string LoadedWeaponName;
        public int LoadedWeaponCount => Weapons.Count;
        public bool GetIsOrphaned() => Orphaned;
        public Munition PeekNextWeapon() => Weapons.Count == 0 ? null : Weapons.Peek();
        public Munition ReleaseNextWeapon() => Weapons.Count == 0 ? null : Weapons.Dequeue();
        public void Add(Munition weapon) => Weapons.Enqueue(weapon);
    }
}
namespace Falcon.Vehicles
{
    public class WeaponGroup
    {
        public string Name;
        public Queue<Launcher> Launchers = new Queue<Launcher>();
        public void AddLauncher(Launcher launcher) { Name = launcher.LoadedWeaponName; Launchers.Enqueue(launcher); }
    }
    public class FireControl : Component
    {
        public UniAircraft OwnShip;
        public Gun2 Gun;
        private readonly List<WeaponGroup> weaponGroups = new List<WeaponGroup>();
        private int selectedGroupIndex;
        public IEnumerable<WeaponGroup> GetAllWeaponGroups() => weaponGroups;
        public void ResetWeapons()
        {
            weaponGroups.Clear(); selectedGroupIndex = 0;
            foreach (var launcher in OwnShip.Stores.StationToLaunchers.Values)
            { var group = new WeaponGroup(); group.AddLauncher(launcher); weaponGroups.Add(group); }
        }
    }
}
namespace Falcon.UniversalAircraft
{
    public class UniFuelTank
    {
        public float CurrentFuelWeightKg = 23, MaxFuelWeightKg = 100;
        public List<UniFuelTank> ExternalTanks = new List<UniFuelTank>();
    }
    public class UniAircraft : Component
    {
        public static UniAircraft Player;
        public StoreData Data = new StoreData { Name = "fixture" };
        public Target Target;
        public Falcon.Damage.Damageable Damage;
        public Rigidbody Rigidbody;
        public UniFuelTank Fuel = new UniFuelTank();
        public object WeaponControls = new object();
        public FireControl FireControl;
        public StoresManagement Stores;
        public CountermeasureLauncher Countermeasures;
        public Radar Radar;
        public static UniAircraft Create(bool full = false)
        {
            var a = new UniAircraft(); a.Target = new Target { Parent = a };
            a.Damage = new Falcon.Damage.Damageable { Parent = a }; a.Rigidbody = new Rigidbody { Parent = a };
            a.FireControl = new FireControl { Parent = a, OwnShip = a, Gun = new Gun2 { Ammo = full ? 300 : 37, OwnTarget = a.Target } };
            a.Stores = new StoresManagement { OwnShip = a }; a.Stores.AddStation(1, full ? 2 : 1); a.FireControl.ResetWeapons();
            a.Countermeasures = new CountermeasureLauncher { Ownship = a, Flares = full ? 150 : 11, Chaff = full ? 30 : 7 };
            a.Radar = new Radar { OwnTarget = a.Target }; return a;
        }
    }
}
namespace Falcon
{
    public static class GameDataAircraft { public static bool HasGun(string name) => name != "unarmed"; }
    public static class GameDataBullets
    {
        public static readonly BulletData AP = new BulletData { Name = "AP" };
        public static BulletData GetByName(string name) => name == "AP" ? AP : null;
    }
    public static class GameDataLoadouts
    {
        public static readonly Dictionary<string, List<AmmoBeltSelection>> AircraftToAmmoBeltSelections =
            new Dictionary<string, List<AmmoBeltSelection>> { ["fixture"] = new List<AmmoBeltSelection> { new AmmoBeltSelection { Name = "Mixed", Ammo = new List<string> { "AP", "AP" } } } };
        public static Loadout GetByAircraftAndName(string aircraft, string name) => new Loadout();
    }
}
namespace TCAMultiplayer.Core
{
    public enum GameState { Spawning, InGame, Respawning, CatchingUp, Lobby }
    public class FixtureStateMachine { public GameState CurrentState = GameState.InGame; }
    public class PlayerInfo
    {
        public ulong PeerId;
        public uint LifeId = 7, LoadoutEpoch = 3;
        public bool IsAlive = true, IsAwaitingRespawn, IsConnected = true, IsJoiningMission;
        public string SelectedAircraft = "next aircraft", SelectedLoadout = "next loadout";
    }
    public class GameSession
    {
        public bool IsHost, RestoreAircraftOnJoin;
        public ulong LocalPeerId = 1, SessionId = 21;
        public uint MatchId = 2;
        public readonly FixtureStateMachine StateMachine = new FixtureStateMachine();
        public readonly Dictionary<ulong, PlayerInfo> Players = new Dictionary<ulong, PlayerInfo>();
        public PlayerInfo GetPlayer(ulong peer) => Players.TryGetValue(peer, out var player) ? player : null;
        public PlayerInfo GetLocalPlayer() => GetPlayer(LocalPeerId);
        public PlayerInfo AddPlayer(ulong peer, string name) => Players[peer] = new PlayerInfo { PeerId = peer };
        public bool ApplyHostLife(ulong peer, uint life)
        {
            var p = GetPlayer(peer);
            if (life == 0 || !ReplicatedWorld.Newer(life, p.LifeId)) return false;
            p.LifeId = life; return true;
        }
        public bool IsCurrentLiveLife(ulong peer, uint life) => GetPlayer(peer) is PlayerInfo p && life != 0 && p.LifeId == life && p.IsAlive && !p.IsAwaitingRespawn;
    }
    public static class Log { public static void Info(string tag, string message) { } public static void Warning(string tag, string message) { } }
}
namespace TCAMultiplayer.Protocol
{
    internal class AmmoBeltRearmRequest { internal string Loadout, Belt; internal bool BeltOnly; }
    public struct FixtureCampaignPacket { public uint EntityId; public bool IsAlive; public string DataName; }
}
namespace TCAMultiplayer.Combat
{
    internal static class RadarSyncSystem
    {
        // Native radar implementation has a separate full-method fixture.
        internal static bool NativeRadarMatches(Radar radar, Target own, Target locked, bool active)
            => radar != null && ReferenceEquals(radar.OwnTarget, own) && ReferenceEquals(radar.LockedTarget, locked) && radar.IsActive == active;
    }
}
namespace TCAMultiplayer.Sync
{
    internal class RemoteAircraftController : Component { internal bool WorldCountermeasures; }
    internal class FixturePredictionState { internal uint Epoch, Request; }
    internal class FixturePrediction { internal uint Life; internal bool Flare; internal FixturePredictionState State = new FixturePredictionState(); }
    internal class FixtureRemotes
    {
        internal readonly Dictionary<ulong, UniAircraft> Aircraft = new Dictionary<ulong, UniAircraft>();
        internal int Removed, Created;
        internal bool RefuseCreation;
        internal UniAircraft GetAircraft(ulong peer) => Aircraft.TryGetValue(peer, out var a) ? a : null;
        internal bool IsAircraftBindingCurrent(ulong peer, uint life, UniAircraft aircraft) => life == 7 && aircraft != null && ReferenceEquals(GetAircraft(peer), aircraft);
        internal void RemovePeerForLife(ulong peer, uint life) { Removed++; Aircraft.Remove(peer); }
        internal void HandleWorldStatePacket(WorldRecord record, AircraftStatePacket motion)
        {
            if (RefuseCreation || GetAircraft(record.Owner) != null) return;
            Created++; var a = UniAircraft.Create(true); a.Data.Name = record.Archetype; Aircraft[record.Owner] = a;
        }
    }
    internal class FixtureInputChannel
    {
        internal readonly WorldInputGate Gate;
        internal bool HasClock = true;
        internal double HostTime = 100;
        internal int RejectedInputs, Published;
        internal FixtureInputChannel(GameSession session, WorldScope scope) { Gate = new WorldInputGate(session, scope); }
        internal void Reject(ulong peer, WorldInput input, WorldInputRejection reason) { RejectedInputs++; }
        internal uint CompletedSequence(ulong peer, uint life, WorldInputKind kind) => Gate.CompletedSequence(peer, life, kind);
        internal void ContinueSequences(WorldScope scope, uint life, WorldActorState actor) { }
        internal void CoveragePublished(ulong peer, WorldInput input) { Published++; }
    }
    internal class FixtureStateChannel
    {
        internal int RepairRecordsRequested;
        internal readonly List<WorldRecord> Sent = new List<WorldRecord>();
        internal void SendRecordReliably(WorldRecord record) { Sent.Add(record); }
    }
    internal class FixtureCampaign
    {
        internal bool WorldSnapshotMatches(object state) => throw new NotSupportedException();
        internal bool EnsureWorldSnapshot(object state) => throw new NotSupportedException();
        internal bool ClientReplicaMatches(uint id) => throw new NotSupportedException();
        internal bool TerminalClientReplicaMatches(FixtureCampaignPacket packet) => throw new NotSupportedException();
        internal bool EnsureTerminalClientReplica(FixtureCampaignPacket packet) => throw new NotSupportedException();
        internal bool EnsureClientReplica(uint id) => throw new NotSupportedException();
        internal void HandleStatePacket(FixtureCampaignPacket state) => throw new NotSupportedException();
        internal Target GetTarget(uint id) => throw new NotSupportedException();
    }
    internal sealed partial class NativeWorldReplication
    {
        private readonly GameSession _session;
        private readonly FixtureRemotes _remotes = new FixtureRemotes();
        private readonly FixtureInputChannel _inputs;
        private readonly FixtureStateChannel _states = new FixtureStateChannel();
        private readonly FixtureCampaign _campaign = new FixtureCampaign(), _campaignRuntime = new FixtureCampaign();
        internal ReplicatedWorld World;
        internal WorldScope Scope => World.Scope;
        internal bool Active = true;
        private bool _disposed;
        private readonly Func<UniAircraft> _localAircraft;
        private readonly Func<uint, UniAircraft> _localAircraftForLife;
        private readonly Dictionary<ulong, ulong> _playerObjects = new Dictionary<ulong, ulong>();
        private readonly Dictionary<ulong, View> _views = new Dictionary<ulong, View>();
        private readonly Dictionary<ulong, Target> _targets = new Dictionary<ulong, Target>();
        private readonly Dictionary<Target, ulong> _targetIds = new Dictionary<Target, ulong>();
        private readonly Dictionary<ulong, ulong> _actorOwners = new Dictionary<ulong, ulong>();
        private readonly Dictionary<ulong, UniAircraft> _restoringActors = new Dictionary<ulong, UniAircraft>();
        // Damage adapter boundary only. Parent separately verifies damage admission.
        private sealed class DamageBody { internal Component Root; internal Target Target; internal bool RestorePending; internal int CreatedFrame; internal ulong RecordId; }
        private readonly Dictionary<ulong, DamageBody> _damageBodies = new Dictionary<ulong, DamageBody>();
        private readonly NativeInputCoverage _nativeInputCoverage = new NativeInputCoverage();
        private readonly NativeViewSchedule _viewSchedule = new NativeViewSchedule();
        private readonly List<ulong> _nativeViewBatch = new List<ulong>(), _nativeRetryBatch = new List<ulong>(), _scratch = new List<ulong>();
        private readonly Dictionary<ulong, double> _retireAt = new Dictionary<ulong, double>();
        private float _nextDiagnostics = float.MaxValue;
        internal long NativeChecks, NativeMismatches, NativeRepairs;
        internal Action<string> Fault;
        internal Action<uint> LocalAircraftLossConfirmed;
        internal Func<WorldRecord, UniAircraft, bool> RebuildLivingLocalAircraft;
        internal Func<bool> LocalRepairPending;
        internal Func<bool> LocalLoadoutEditing;
        internal Func<ulong, Target, bool, bool> RadarState;
        private readonly Dictionary<uint, FixturePrediction> _predictedMunitions = new Dictionary<uint, FixturePrediction>(),
            _predictedBullets = new Dictionary<uint, FixturePrediction>(), _predictedCountermeasures = new Dictionary<uint, FixturePrediction>();
        private uint _pendingRearm, _pendingRearmLife, _pendingRearmEpoch, _queuedRearmLife;
        private double _rearmRequestedAt;
        private WorldScope _pendingRearmScope, _queuedRearmScope;
        private AmmoBeltRearmRequest _pendingRearmOperation, _queuedRearm;
        private bool _applyingAmmoBelt;
        private static readonly FieldInfo LauncherWeapons = AccessTools.Field(typeof(Launcher), "Weapons"), NativeWeaponGroups = AccessTools.Field(typeof(FireControl), "weaponGroups"), SelectedWeaponGroup = AccessTools.Field(typeof(FireControl), "selectedGroupIndex");
        private static readonly FieldInfo NativeBeltContents = typeof(AmmoBelt).GetField("Data", BindingFlags.Instance | BindingFlags.NonPublic);
        private static ref int FlareAmmo(CountermeasureLauncher launcher) => ref launcher.Flares;
        private static ref int ChaffAmmo(CountermeasureLauncher launcher) => ref launcher.Chaff;
        private Target ResolveTarget(ulong id) => _targets.TryGetValue(id, out var target) ? target : null;
        private ulong ResolveTargetId(Target target) => !ReferenceEquals(target, null) && _targetIds.TryGetValue(target, out var id) ? id : 0;
        private bool IsLossConfirmed(ulong peer, uint life) => false;
        private static bool ApplyCanonicalAircraftLoss(GameSession session, WorldRecord record, Action<uint> callback) => throw new NotSupportedException("terminal boundary");
        private bool ApplyDamageState(View view) { DamageApplications++; return DamageReadback; }
        private bool ApplyScores(View view) => throw new NotSupportedException();
        private bool ApplyCountermeasure(View view) => throw new NotSupportedException();
        private bool ApplyBullet(View view) => throw new NotSupportedException();
        private bool ApplyMunition(View view) => throw new NotSupportedException();
        private bool ApplyMapState(View view) => throw new NotSupportedException();
        private void BindDamage(ulong id, Target target)
        {
            var root = target.GetComponentInParent<UniAircraft>();
            if (_damageBodies.TryGetValue(id, out var body) && ReferenceEquals(body.Root, root) && ReferenceEquals(body.Target, target)) return;
            _damageBodies[id] = new DamageBody { Root = root, Target = target, RestorePending = true, CreatedFrame = Time.frameCount, RecordId = body?.RecordId ?? 0 };
        }
        // Dispatcher sentinels: reaching these is itself a side effect. Their
        // ammo writes make an incorrectly admitted pending command observable.
        private void AcceptAircraft(ulong peer, WorldInput input) { PoseCommands++; }
        private void AcceptCountermeasure(ulong peer, WorldInput input) { Effects++; if (GetPlayerAircraft(peer)?.Countermeasures != null) GetPlayerAircraft(peer).Countermeasures.Flares--; }
        private void AcceptGunShot(ulong peer, WorldInput input) { Effects++; if (GetPlayerAircraft(peer)?.FireControl?.Gun != null) GetPlayerAircraft(peer).FireControl.Gun.Ammo--; }
        private void AcceptRelease(ulong peer, WorldInput input) { Effects++; GetPlayerAircraft(peer)?.Stores?.StationToLaunchers[1]?.ReleaseNextWeapon(); }
        private void AcceptCurrentAircraftRearm(ulong peer, WorldInput input) { Effects++; _session.GetPlayer(peer).LoadoutEpoch++; }
        private void AcceptEndSortie(ulong peer, WorldInput input) { SortieCommands++; }
        private void AcceptEnvironmentDamage(ulong peer, WorldInput input) { EnvironmentCommands++; }

        internal UniAircraft Local;
        internal ulong Peer, ActorId;
        internal int Effects, Rebuilds, RadarWrites, DamageApplications, PoseCommands, SortieCommands, EnvironmentCommands;
        internal bool DamageReadback = true;
        internal readonly Target FreshLock = new Target();
        internal WorldRecord Record => World.Objects[ActorId];
        internal WorldActorState Actor => WorldActorState.Deserialize(Record.Payload);
        internal UniAircraft Aircraft => GetPlayerAircraft(Peer);
        private View ActorView => _views[ActorId];
        private DamageBody Body => _damageBodies[ActorId];
        private NativeWorldReplication(bool host = true, bool local = false)
        {
            Time.unscaledTime = 100; Time.frameCount = 100;
            _session = new GameSession { IsHost = host }; _session.AddPlayer(1, "local"); _session.AddPlayer(2, "remote");
            Peer = local ? 1UL : 2UL;
            World = new ReplicatedWorld(host, new WorldScope(21, 2));
            _inputs = new FixtureInputChannel(_session, Scope);
            Local = UniAircraft.Create(); UniAircraft.Player = Local; _localAircraft = () => Local;
            _localAircraftForLife = life => life == _session.GetLocalPlayer().LifeId ? Local : null;
            _remotes.Aircraft[2] = UniAircraft.Create();
            var state = new WorldActorState { Alive = true, LoadoutEpoch = 3, Loadout = "consumed", GunAmmo = 37, Flares = 11, Chaff = 7,
                AmmoBelt = "Mixed", AmmoBeltCursor = 0, Motion = new AircraftStatePacket { PlayerId = Peer, RotW = 1 },
                Stores = new[] { new WorldStoreSlot { Station = 1, Type = "AIM", Count = 1 } } };
            WorldRecord record;
            if (host) record = World.Create(WorldObjectKind.Aircraft, Peer, 7, "fixture", state.Serialize());
            else { record = new WorldRecord(Scope, 1, 1, WorldObjectKind.Aircraft, Peer, 7, "fixture", state.Serialize()); World.Accept(record); }
            ActorId = record.Id;
            if (host) _playerObjects[Peer] = ActorId; // Deliberately no host-only index on client.
            _views[ActorId] = new View { Record = record, Native = Aircraft, AppliedVersion = record.Version, NativeLoadoutEpoch = 3 };
            _viewSchedule.Register(ActorId); _viewSchedule.Changed(ActorId, record.Kind);
            BindTarget(ActorId, Aircraft.Target); Body.RestorePending = false; Body.CreatedFrame = 0;
            ActorView.Application.Complete(record.Version, true, false, false, 90);
            RebuildLivingLocalAircraft = (r, a) => { Rebuilds++; return false; };
            RadarState = (peer, target, active) => {
                RadarWrites++; var radar = GetPlayerAircraft(peer)?.Radar;
                if (radar == null) return false; radar.IsActive = active; radar.LockedTarget = target; return true;
            };
        }
        private WorldInput Input(WorldInputKind kind = WorldInputKind.GunShot, uint sequence = 1) => new WorldInput { Scope = Scope, Life = 7, LoadoutEpoch = 3, Kind = kind, Sequence = sequence, HostTime = 100, Payload = Array.Empty<byte>() };
        private void Publish(WorldInput input, bool executed = false)
        {
            // Channel ordering boundary: handler already ran, then the real gate
            // completes it and the real publisher observes its contiguous prefix.
            _inputs.Gate.Complete(Peer, input, _inputs.HostTime, executed); PublishAircraftInputCoverage(Peer, input);
        }
        private void Dispatch(WorldInput input) { OnCommand(Peer, input); Publish(input, true); }
        private void Tick() { Time.frameCount++; Time.unscaledTime += 1; UpdateNativeViews(); }
        private void ReplaceActor(WorldActorState actor)
        {
            var record = _session.IsHost ? World.Update(ActorId, actor.Serialize()) : new WorldRecord(Scope, ActorId, Record.Version + 1, Record.Kind, Peer, Record.Life, Record.Archetype, actor.Serialize());
            if (!_session.IsHost) Require(World.Accept(record), "fixture failed to install canonical record");
            ActorView.Record = record; _viewSchedule.Changed(ActorId, record.Kind);
        }
        private static void Require(bool condition, string reason) { if (!condition) throw new InvalidOperationException(reason); }
        private static string Budgets(WorldActorState a) => $"gun={a.GunAmmo},CM={a.Flares}/{a.Chaff},stores={string.Join(";", a.Stores.Select(s => s.Station + ":" + s.Type + ":" + s.Count))},belt={a.AmmoBelt}/{a.AmmoBeltCursor},radar={a.RadarActive}/{a.RadarTarget},epoch={a.LoadoutEpoch}";
        private static void SameBudget(WorldActorState expected, WorldActorState actual)
            => Require(Budgets(expected) == Budgets(actual), "canonical budget changed: expected " + Budgets(expected) + "; actual " + Budgets(actual));
        private WorldRecord DamageBaseline(string defect = null)
        {
            var state = new WorldDamageState { Actor = defect == "actor" ? ActorId + 90 : ActorId,
                Parts = new[] { new WorldDamageState.Part { Key = "root", Hp = 73 } } };
            var record = World.Create(WorldObjectKind.Damage, defect == "owner" ? 2UL : Peer, defect == "life" ? 6u : 7u,
                defect == "archetype" ? "another aircraft" : Record.Archetype, defect == "malformed" ? new byte[] { 1, 2 } : state.Serialize());
            if (defect == "scope") {
                // Deliberate corrupt-record injection to test the helper's own
                // defensive scope check. Normal ReplicatedWorld rejects this.
                record = new WorldRecord(new WorldScope(99, 2), record.Id, record.Version, record.Kind, record.Owner, record.Life, record.Archetype, record.Payload);
                var objects = (Dictionary<ulong, WorldRecord>)typeof(ReplicatedWorld).GetField("_objects", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(World);
                objects[record.Id] = record;
            }
            return record;
        }
        private void AssertAdmissionRefusedWithoutInvalidation()
        {
            var native = ActorView.Native; var state = Actor; var damageHp = Local.Damage.HP;
            Require(!CanRepairLocalAircraft(Record), "repair admitted without a unique matching damage baseline");
            Require(!InvalidateLocalNativeViewsForRepair(Record, Local), "invalidation admitted without a unique matching damage baseline");
            Require(_restoringActors.Count == 0 && !Body.RestorePending && ReferenceEquals(ActorView.Native, native)
                && _targets.ContainsKey(ActorId) && !Local.Dead && Local.Damage.HP == damageHp && Rebuilds == 0,
                "refused repair changed marker, body, view, target or native source");
            SameBudget(state, Actor);
        }
        private static readonly Dictionary<string, Action<UniAircraft>> Faults = new Dictionary<string, Action<UniAircraft>> {
            ["missingGun"] = a => a.FireControl.Gun = null,
            ["foreignGun"] = a => a.FireControl.Gun.OwnTarget = new Target(),
            ["missingCM"] = a => a.Countermeasures = null,
            ["foreignCM"] = a => a.Countermeasures.Ownship = UniAircraft.Create(),
            ["missingStores"] = a => a.Stores = null,
            ["foreignStores"] = a => a.Stores.OwnShip = UniAircraft.Create(),
            ["missingRadar"] = a => a.Radar = null,
            ["foreignRadar"] = a => a.Radar.OwnTarget = new Target(),
            ["missingTarget"] = a => a.Target = null,
            ["foreignTarget"] = a => a.Target.Parent = UniAircraft.Create(),
            ["missingFireControl"] = a => a.FireControl = null,
            ["foreignFireControl"] = a => a.FireControl.OwnShip = UniAircraft.Create(),
            ["missingDamage"] = a => a.Damage = null,
            ["foreignDamage"] = a => a.Damage.Parent = UniAircraft.Create(),
            ["missingRigidbody"] = a => a.Rigidbody = null,
            ["foreignRigidbody"] = a => a.Rigidbody.Parent = UniAircraft.Create(),
            ["missingFuel"] = a => a.Fuel = null,
            ["missingWeaponControls"] = a => a.WeaponControls = null,
            ["missingLauncherMap"] = a => a.Stores.StationToLaunchers = null,
            ["missingStoreMap"] = a => a.Stores.StationToSpawnedStore = null,
            ["nullLauncher"] = a => a.Stores.StationToLaunchers[1] = null,
            ["destroyedRoot"] = a => a.Dead = true
        };
        internal static Dictionary<string, Action> Cases()
        {
            var tests = new Dictionary<string, Action>();
            foreach (var fault in Faults)
            {
                string name = fault.Key; Action<UniAircraft> breakAircraft = fault.Value;
                tests["HostCaptureAndCoveragePreserveConsumedBudget_" + name] = () => {
                    var r = new NativeWorldReplication(); var expected = r.Actor; breakAircraft(r.Aircraft);
                    Require(r._restoringActors.Count == 0 && !r.Body.RestorePending, "fixture unexpectedly premarked restore");
                    var direct = r.Actor; r.CaptureAmmo(r.Peer, direct); SameBudget(expected, direct);
                    r.Publish(r.Input()); SameBudget(expected, r.Actor);
                    Require(r.Actor.GunInputSequence == 1 && r._states.Sent.Count > 0, "refused input coverage not published");
                    Require(r.IsNativeActorRestoring(r.Peer), "structural fault not classified restoring");
                    Require(!r.IsNativeActorRestorePending(r.Peer), "structural failure blocked first damage baseline via narrow predicate");
                };
                if (name != "destroyedRoot") tests["HostScheduledRepairUsesSameLife_" + name] = () => {
                    var r = new NativeWorldReplication(); var expected = r.Actor; var old = r.Aircraft; breakAircraft(old);
                    r.Tick(); r.Tick();
                    Require(!ReferenceEquals(r.Aircraft, old) && r.Aircraft != null, "ordinary host scheduler left broken replica");
                    Require(!r.IsNativeActorRestoring(r.Peer), "restored body remained blocked");
                    SameBudget(expected, r.Actor);
                    var readback = r.Actor; r.CaptureAmmo(r.Peer, readback); SameBudget(expected, readback);
                    Require(r.Record.Life == 7 && r._session.GetPlayer(r.Peer).LoadoutEpoch == 3, "repair issued a new life or rearm");
                    Require(r._session.GetPlayer(r.Peer).SelectedAircraft == "next aircraft", "repair overwrote queued selection");
                };
            }
            tests["RemotePendingBodyWithoutRestoringMarkerPreservesCaptureAndCoverage"] = () => {
                var r = new NativeWorldReplication(); var expected = r.Actor; r.Body.RestorePending = true;
                r.Aircraft.FireControl.Gun.Ammo = 300; r.Aircraft.Countermeasures.Flares = 150; r.Aircraft.Stores.AddStation(1, 2);
                Require(r._restoringActors.Count == 0, "unexpected owner marker");
                var direct = r.Actor; r.CaptureAmmo(r.Peer, direct); SameBudget(expected, direct);
                foreach (var kind in new[] { WorldInputKind.GunShot, WorldInputKind.Countermeasure, WorldInputKind.MunitionRelease }) r.Publish(r.Input(kind));
                SameBudget(expected, r.Actor);
                Require(r.Actor.GunInputSequence == 1 && r.Actor.CountermeasureInputSequence == 1 && r.Actor.ReleaseInputSequence == 1, "coverage not acknowledged while restore pending");
            };
            foreach (var kind in new[] { WorldInputKind.GunShot, WorldInputKind.Countermeasure, WorldInputKind.MunitionRelease, WorldInputKind.Rearm })
            {
                var selected = kind;
                tests["PendingDispatcherRefusesWithoutSideEffects_" + kind] = () => {
                    var r = new NativeWorldReplication(); r.Body.RestorePending = true; var expected = r.Actor;
                    r.Dispatch(r.Input(selected));
                    Require(r.Effects == 0 && r._inputs.RejectedInputs == 1, "pending command reached handler; effects=" + r.Effects);
                    SameBudget(expected, r.Actor);
                    Require(r.Aircraft.FireControl.Gun.Ammo == 37 && r.Aircraft.Countermeasures.Flares == 11
                        && r.Aircraft.Stores.StationToLaunchers[1].LoadedWeaponCount == 1 && r._session.GetPlayer(r.Peer).LoadoutEpoch == 3, "refusal changed native state");
                    if (selected != WorldInputKind.Rearm) Require(r._inputs.CompletedSequence(r.Peer, 7, selected) == 1, "refusal not completed");
                };
            }
            tests["HealthyNativeDecrementsRemainHostAuthorityThroughScheduler"] = () => {
                var r = new NativeWorldReplication(); var original = r.Aircraft;
                original.FireControl.Gun.Ammo = 30; original.Countermeasures.Flares = 9; original.Countermeasures.Chaff = 6;
                original.Stores.StationToLaunchers[1].ReleaseNextWeapon(); original.Radar.IsActive = true; original.Radar.LockedTarget = r.FreshLock;
                r._targetIds[r.FreshLock] = 90; AmmoBeltState.TrySetCursor(original.FireControl.Gun.AmmoBelt, 1);
                r.Tick(); Require(!r.IsNativeActorRestoring(r.Peer) && r._remotes.Created == 0, "healthy native decrement triggered repair");
                r.Publish(r.Input()); var actor = r.Actor;
                Require(actor.GunAmmo == 30 && actor.Flares == 9 && actor.Chaff == 6 && actor.Stores.Single().Count == 0
                    && actor.RadarActive && actor.RadarTarget == 90 && actor.AmmoBeltCursor == 1, "healthy decrements were reconciled to older snapshot: " + Budgets(actor));
                Require(original.Fuel.CurrentFuelWeightKg == 23 && ReferenceEquals(original, r.Aircraft), "healthy audit refilled/replaced aircraft");
            };
            foreach (bool host in new[] { false, true }) foreach (string radarFault in new[] { "missingRadar", "foreignRadar" })
            {
                bool isHost = host; string fault = radarFault;
                tests[$"OwnerSchedulerRequestsRepairAndDoesNotVerify_{host}_{fault}"] = () => {
                    var r = new NativeWorldReplication(isHost, true); var originalRadar = r.Aircraft.Radar;
                    originalRadar.IsActive = true; originalRadar.LockedTarget = r.FreshLock; originalRadar.LastLockTime = 77;
                    Faults[fault](r.Aircraft); r.Tick();
                    Require(r.Rebuilds == 1, "ordinary owner scheduler did not request same-life repair");
                    if (!isHost) Require(!r.ActorView.Application.IsVerified(r.Record.Version) && r.ActorView.Application.Pending, "broken client owner falsely verified");
                    Require(originalRadar.IsActive && ReferenceEquals(originalRadar.LockedTarget, r.FreshLock) && originalRadar.LastLockTime == 77 && r.RadarWrites == 0, "fresh owner lock/power overwritten");
                };
            }
            tests["HealthyClientOwnerFreshLockAndPowerSurviveOrdinaryVerification"] = () => {
                var r = new NativeWorldReplication(false, true); r.Local.Radar.IsActive = true; r.Local.Radar.LockedTarget = r.FreshLock;
                r.Tick(); Require(r.ActorView.Application.IsVerified(r.Record.Version) && r.Rebuilds == 0 && r.RadarWrites == 0
                    && r.Local.Radar.IsActive && ReferenceEquals(r.Local.Radar.LockedTarget, r.FreshLock), "ordinary verify replayed older owner radar intent");
            };
            tests["ClientOwnerFailedVerificationRetriesAtSameCanonicalVersion"] = () => {
                var r = new NativeWorldReplication(false, true); uint version = r.Record.Version; r.Local.Radar = null; r.Tick();
                Require(r.ActorView.Application.Pending && !r.ActorView.Application.IsVerified(version), "missing radar was verified");
                r.Local.Radar = new Radar { OwnTarget = r.Local.Target, IsActive = true, LockedTarget = r.FreshLock }; r.Tick();
                Require(r.ActorView.Application.IsVerified(version) && r.NativeRepairs == 1 && r.Record.Version == version, "same-version repaired readback not verified");
            };
            foreach (bool marker in new[] { false, true })
            {
                bool useMarker = marker;
                tests["ClientPendingWithoutHostIndex_" + marker] = () => {
                    var r = new NativeWorldReplication(false, true);
                    if (useMarker) r._restoringActors[r.ActorId] = r.Local; else r.Body.RestorePending = true;
                    Require(r._playerObjects.Count == 0 && r.IsNativeActorRestorePending(1) && r.IsNativeActorRestoring(1), "client pending state depended on host-only index");
                    var before = r.Actor; r.Local.FireControl.Gun.Ammo = 300; var captured = r.Actor; r.CaptureAmmo(1, captured); SameBudget(before, captured);
                };
            }
            foreach (bool host in new[] { false, true })
            {
                bool isHost = host;
                tests["LocalInputGuardCoversPreexistingFaultAndIgnoresUnrelatedSource_" + host] = () => {
                    var r = new NativeWorldReplication(isHost, true); var target = r.Local.Target;
                    Require(!r.IsLocalNativeInputBlocked(target), "healthy local input blocked");
                    r.Local.Countermeasures.Ownship = UniAircraft.Create();
                    Require(r.IsLocalNativeInputBlocked(target), "foreign CM did not block local native input");
                    Require(!r.IsLocalNativeInputBlocked(new Target()) && !r.IsLocalNativeInputBlocked(null), "unrelated source blocked");
                };
                tests["LocalInputGuardCoversPendingBodyAndMarker_" + host] = () => {
                    var r = new NativeWorldReplication(isHost, true); var target = r.Local.Target;
                    r.Body.RestorePending = true; Require(r.IsLocalNativeInputBlocked(target), "pending damage body not blocked");
                    r.Body.RestorePending = false; r._restoringActors[r.ActorId] = r.Local; Require(r.IsLocalNativeInputBlocked(target), "current repair marker not blocked");
                };
            }
            tests["StaleMarkersAndBodiesCannotBlockCurrentLife"] = () => {
                var r = new NativeWorldReplication(false, true);
                r._restoringActors[99] = r.Local; r._damageBodies[99] = new DamageBody { Root = r.Local, Target = r.Local.Target, RestorePending = true };
                Require(!r.IsNativeActorRestorePending(1) && !r.IsNativeActorRestoring(1) && !r.IsLocalNativeInputBlocked(r.Local.Target), "retired identity blocked current local life");
            };
            tests["ScopedStaleCommandsCannotDispatchOrPublish"] = () => {
                foreach (int mutation in Enumerable.Range(0, 4)) {
                    var r = new NativeWorldReplication(); var input = r.Input(); var before = r.Actor; uint version = r.Record.Version;
                    if (mutation == 0) input.Scope = new WorldScope(20, 2);
                    if (mutation == 1) input.Scope = new WorldScope(21, 1);
                    if (mutation == 2) input.Life = 6;
                    if (mutation == 3) input.LoadoutEpoch = 2;
                    r.Dispatch(input); Require(r.Effects == 0 && r.Record.Version == version, "stale command mutated current state: mutation=" + mutation); SameBudget(before, r.Actor);
                }
            };
            tests["DeadOrUnadmittedSessionLifeFailsReadiness"] = () => {
                var r = new NativeWorldReplication(); r._session.GetPlayer(r.Peer).IsAlive = false;
                Require(!r.IsNativeAircraftCommandReady(r.Peer, r.Input()), "dead life ready");
                r._session.GetPlayer(r.Peer).IsAlive = true; r._session.GetPlayer(r.Peer).IsAwaitingRespawn = true;
                Require(!r.IsNativeAircraftCommandReady(r.Peer, r.Input()), "unadmitted respawn ready");
            };
            tests["StaleLoadoutRecordCannotEnableCurrentRearm"] = () => {
                var r = new NativeWorldReplication(); r._session.GetPlayer(r.Peer).LoadoutEpoch = 4; var input = r.Input(WorldInputKind.Rearm); input.LoadoutEpoch = 4;
                Require(!r.IsNativeAircraftCommandReady(r.Peer, input), "old canonical epoch admitted rearm"); r.OnCommand(r.Peer, input); Require(r.Effects == 0, "stale epoch reached rearm handler");
            };
            tests["MissingNativeBodyPublishesCoverageWithoutInventingBudget"] = () => {
                var r = new NativeWorldReplication(); var before = r.Actor; r._remotes.Aircraft.Remove(r.Peer);
                r.Publish(r.Input()); SameBudget(before, r.Actor); Require(r.Actor.GunInputSequence == 1, "missing-native refusal stranded coverage");
            };
            tests["OptionalGunAbsentIsAllowedButCatalogGunAndConsumedZeroAreRequired"] = () => {
                var r = new NativeWorldReplication(); var a = r.Aircraft; var state = r.Actor; a.FireControl.Gun = null;
                state.GunAmmo = -1; state.AmmoBelt = ""; state.AmmoBeltCursor = -1; a.Data.Name = "unarmed";
                var unarmed = new WorldRecord(r.Scope, 2, 1, WorldObjectKind.Aircraft, r.Peer, 7, "unarmed", state.Serialize());
                Require(HasRequiredAircraftStructure(unarmed, state, a), "optional gun incorrectly required");
                state.GunAmmo = 0; Require(!HasRequiredAircraftStructure(unarmed, state, a), "consumed zero gun budget treated absent");
                state.GunAmmo = -1; state.AmmoBeltCursor = 0; Require(!HasRequiredAircraftStructure(unarmed, state, a), "canonical belt failed to require gun");
                state.AmmoBeltCursor = -1; a.Data.Name = "fixture"; Require(!HasRequiredAircraftStructure(r.Record, state, a), "native catalog gun not required");
            };
            tests["UnarmedStillRequiresNativeCMAndRadarHelpers"] = () => {
                var r = new NativeWorldReplication(); var a = r.Aircraft; var state = r.Actor; a.Data.Name = "unarmed"; a.FireControl.Gun = null;
                state.GunAmmo = state.AmmoBeltCursor = state.Flares = state.Chaff = -1; state.AmmoBelt = "";
                var record = new WorldRecord(r.Scope, 2, 1, WorldObjectKind.Aircraft, r.Peer, 7, "unarmed", state.Serialize());
                var cm = a.Countermeasures; a.Countermeasures = null; Require(!HasRequiredAircraftStructure(record, state, a), "absent optional ammo excused missing CM helper");
                a.Countermeasures = cm; a.Radar = null; Require(!HasRequiredAircraftStructure(record, state, a), "inactive/no-target excused missing radar");
            };
            tests["CurrentPredictionDefersButStaleLifeAndEpochDoNotReduceBudget"] = () => {
                foreach (var identity in new[] { (7u, 3u), (6u, 3u), (7u, 2u) }) {
                    var r = new NativeWorldReplication(false, true); r._predictedBullets[1] = new FixturePrediction { Life = identity.Item1, State = new FixturePredictionState { Epoch = identity.Item2, Request = 1 } };
                    r.Tick(); bool current = identity.Item1 == 7 && identity.Item2 == 3;
                    Require(r.ActorView.Application.Deferred == current && r.Local.FireControl.Gun.Ammo == 37, "prediction scope changed budget/readiness");
                }
            };
            tests["CurrentRearmDefersAndStaleScopedRearmDoesNot"] = () => {
                foreach (int scope in Enumerable.Range(0, 4)) {
                    var r = new NativeWorldReplication(false, true); r._pendingRearm = 1; r._pendingRearmScope = scope == 1 ? new WorldScope(20, 2) : r.Scope;
                    r._pendingRearmLife = scope == 2 ? 6u : 7u; r._pendingRearmEpoch = scope == 3 ? 2u : 3u; r._rearmRequestedAt = 100;
                    r.Tick(); Require(r.ActorView.Application.Deferred == (scope == 0), "rearm scope incorrectly affected verification: " + scope);
                    Require(r.Local.Fuel.CurrentFuelWeightKg == 23 && r.Local.FireControl.Gun.Ammo == 37, "audit refilled during rearm");
                }
            };
            tests["UnchangedVerifiedActorWrongLoadoutNameRepairsWithoutRefill"] = () => {
                var r = new NativeWorldReplication(false, true); var record = r.Record; var expected = r.Actor;
                r.Local.Stores.LastLoadoutName = "AirSuperiority"; r.Tick();
                Require(r.ActorView.Application.IsVerified(record.Version) && ReferenceEquals(r.Record, record), "name-only drift required a new canonical version or stayed unverified");
                Require(r.Local.Stores.LastLoadoutName == expected.Loadout && r.Local.Stores.Loads == 1, "verified receipt hid wrong native loadout name");
                Require(r.Local.Fuel.CurrentFuelWeightKg == 23 && r.Local.FireControl.Gun.Ammo == 37 && r.Local.Countermeasures.Flares == 11 && r.Local.Countermeasures.Chaff == 7
                    && r.Local.Stores.StationToLaunchers[1].LoadedWeaponCount == 1, "metadata repair refilled consumed fuel/ammo/store budget");
                for (int i = 0; i < 4; i++) r.Tick();
                Require(r.Local.Stores.Loads == 1 && r.ActorView.Application.IsVerified(record.Version), "stable name repair ran native rearm again"); SameBudget(expected, r.Actor);
            };
            foreach (bool newEpoch in new[] { false, true }) {
                tests["NativeDialogClearsVerificationWithoutRewritingChoice_NewEpoch_" + newEpoch] = () => {
                    var r = new NativeWorldReplication(false, true); bool editing = true; r.LocalLoadoutEditing = () => editing;
                    r.Local.Stores.LastLoadoutName = "dialog selection"; r.Local.FireControl.Gun.Ammo = 300; r.Local.Fuel.CurrentFuelWeightKg = 91;
                    if (newEpoch) { var newer = r.Actor; newer.LoadoutEpoch++; r.ReplaceActor(newer); }
                    var record = r.Record; var expected = r.Actor;
                    for (int i = 0; i < 3; i++) r.Tick();
                    Require(r.ActorView.Application.Deferred && !r.ActorView.Application.IsVerified(record.Version), "unfinished menu retained or acquired a verified application receipt");
                    Require(r.ActorView.Application.FailureSince == -1 && r.Local.Stores.LastLoadoutName == "dialog selection" && r.Local.Stores.Loads == 0
                        && r.Local.FireControl.Gun.Ammo == 300 && r.Local.Fuel.CurrentFuelWeightKg == 91, "menu choice was rewritten or classified as failed repair");
                    editing = false; r.Tick();
                    Require(r.ActorView.Application.IsVerified(record.Version) && !r.ActorView.Application.Deferred, "dialog close did not permit real repair/readback");
                    Require(r.Local.Stores.LastLoadoutName == expected.Loadout && r.Local.Stores.Loads == 1 && r.Local.Fuel.CurrentFuelWeightKg == 91
                        && r.Local.FireControl.Gun.Ammo == 37 && r.Local.Stores.StationToLaunchers[1].LoadedWeaponCount == 1, "closed-dialog repair granted free budget"); SameBudget(expected, r.Actor);
                };
            }
            tests["NativeDialogAckVerifiesConsumedBudgetWithoutSecondNativeRearm"] = () => {
                var r = new NativeWorldReplication(false, true);
                r.Local.Stores.LoadLoadout(new Loadout()); r.Local.Fuel.CurrentFuelWeightKg = 91;
                r._pendingRearm = 1; r._pendingRearmScope = r.Scope; r._pendingRearmLife = 7; r._pendingRearmEpoch = 3; r._rearmRequestedAt = 100;
                r._pendingRearmOperation = new AmmoBeltRearmRequest { Loadout = "consumed" };
                r.Tick(); Require(r.ActorView.Application.Deferred && r.Local.Stores.Loads == 1 && r.Local.Stores.StationToLaunchers[1].LoadedWeaponCount == 2, "old actor overwrote completed native rearm before acknowledgment");
                var accepted = r.Actor; accepted.LoadoutEpoch = 4; accepted.GunAmmo = 299; accepted.Flares = 149; accepted.Chaff = 29; accepted.Stores[0].Count = 2;
                r.ReplaceActor(accepted); r.Tick();
                Require(r.ActorView.Application.IsVerified(r.Record.Version) && r._pendingRearm == 0 && r.ActorView.NativeLoadoutEpoch == 4, "accepted epoch did not clear pending operation and verify");
                for (int i = 0; i < 4; i++) r.Tick();
                Require(r.Local.Stores.Loads == 1 && r.Local.Fuel.CurrentFuelWeightKg == 91 && r.Local.FireControl.Gun.Ammo == 299
                    && r.Local.Countermeasures.Flares == 149 && r.Local.Countermeasures.Chaff == 29 && r.Local.Stores.StationToLaunchers[1].LoadedWeaponCount == 2,
                    "accepted or repeated actor applied native rearm side effects twice"); SameBudget(accepted, r.Actor);
            };
            tests["LateCanonicalRecordAndOldLifeCannotVerifyCurrentOwner"] = () => {
                var r = new NativeWorldReplication(false, true); var old = r.Record; var state = r.Actor; state.GunAmmo = 30; r.ReplaceActor(state);
                var obsolete = new View { Record = old, Native = r.Local }; Require(!r.ApplyAndVerify(obsolete, 101), "detached older view verified");
                r._session.GetLocalPlayer().LifeId = 8; r.Tick(); Require(!r.ActorView.Application.IsVerified(r.Record.Version) && r.Local.FireControl.Gun.Ammo == 37, "old actor applied to next life");
            };
            tests["RefusedNativeFactoryAndSameFrameBodyRemainPending"] = () => {
                var r = new NativeWorldReplication(); r._remotes.Aircraft.Remove(r.Peer); r._remotes.RefuseCreation = true; r.Tick();
                Require(r.Aircraft == null && r.IsNativeActorRestoring(r.Peer), "refused factory falsely restored");
                r._remotes.RefuseCreation = false; r.Tick(); Require(r.Body.RestorePending, "new body passed same-frame boundary"); r.Tick();
                Require(!r.Body.RestorePending && r.Aircraft.FireControl.Gun.Ammo == 37, "new body did not recover consumed ammo");
            };
            tests["PreexistingStructuralFaultRejectsEveryBudgetCommandBeforeHandler"] = () => {
                foreach (string fault in new[] { "missingGun", "foreignCM", "missingStores", "missingRadar", "missingTarget" })
                    foreach (var kind in new[] { WorldInputKind.GunShot, WorldInputKind.Countermeasure, WorldInputKind.MunitionRelease, WorldInputKind.Rearm }) {
                        var r = new NativeWorldReplication(); var expected = r.Actor; Faults[fault](r.Aircraft);
                        r.Dispatch(r.Input(kind)); Require(r.Effects == 0 && r._inputs.RejectedInputs == 1, fault + "/" + kind + " reached handler");
                        SameBudget(expected, r.Actor);
                    }
            };
            tests["HealthyDispatcherStillAdmitsCommands"] = () => {
                foreach (var kind in new[] { WorldInputKind.GunShot, WorldInputKind.Countermeasure, WorldInputKind.MunitionRelease, WorldInputKind.Rearm }) {
                    var r = new NativeWorldReplication(); r.Dispatch(r.Input(kind));
                    Require(r.Effects == 1 && r._inputs.RejectedInputs == 0, "healthy command blocked: " + kind);
                    if (kind == WorldInputKind.GunShot) Require(r.Actor.GunAmmo == 36 && r.Actor.GunInputSequence == 1, "post-handler gun decrement not published");
                    if (kind == WorldInputKind.Countermeasure) Require(r.Actor.Flares == 10 && r.Actor.CountermeasureInputSequence == 1, "post-handler CM decrement not published");
                    if (kind == WorldInputKind.MunitionRelease) Require(r.Actor.Stores.Single().Count == 0 && r.Actor.ReleaseInputSequence == 1, "post-handler release not published");
                }
            };
            tests["CoveragePublisherUsesContiguousPrefixAcrossReorderAndSealedLoss"] = () => {
                var r = new NativeWorldReplication(); r.Body.RestorePending = true; var expected = r.Actor;
                r.Publish(r.Input(sequence: 2)); Require(r.Actor.GunInputSequence == 0, "out-of-order completion published unsafe max prefix");
                r.Publish(r.Input(sequence: 1)); Require(r.Actor.GunInputSequence == 2, "completed gap did not advance prefix");
                r.Publish(r.Input(sequence: 1)); Require(r.Actor.GunInputSequence == 2, "duplicate moved prefix backwards");
                r.Publish(r.Input(sequence: 4)); Require(r.Actor.GunInputSequence == 2, "missing third request treated as finished");
                r._inputs.Gate.Seal(102, r.PublishAircraftInputCoverage);
                Require(r.Actor.GunInputSequence == 4, "permanently sealed loss not acknowledged"); SameBudget(expected, r.Actor);
            };
            tests["NoOrForeignDamageBodyDoesNotMasqueradeAsReadyOrPendingBaseline"] = () => {
                foreach (bool foreign in new[] { false, true }) {
                    var r = new NativeWorldReplication(); var expected = r.Actor;
                    if (foreign) r.Body.Root = UniAircraft.Create(); else r._damageBodies.Clear();
                    Require(r.IsNativeActorRestoring(r.Peer) && !r.IsNativeActorRestorePending(r.Peer), "missing/foreign body violated broad versus pending guard separation");
                    r.Aircraft.FireControl.Gun.Ammo = 300; var captured = r.Actor; r.CaptureAmmo(r.Peer, captured); SameBudget(expected, captured);
                }
            };
            tests["DamageAdapterRefusedReadbackDoesNotReleasePendingBudget"] = () => {
                var r = new NativeWorldReplication(); var expected = r.Actor;
                var damage = r.World.Create(WorldObjectKind.Damage, r.Peer, 7, "damage boundary", Array.Empty<byte>());
                r.Body.RecordId = damage.Id; r.Body.RestorePending = true; r.DamageReadback = false;
                r.Tick(); Require(r.Body.RestorePending && r.DamageApplications == 1, "failed damage adapter readback released pending");
                var captured = r.Actor; r.CaptureAmmo(r.Peer, captured); SameBudget(expected, captured);
                r.DamageReadback = true; r.Tick(); Require(!r.Body.RestorePending && r.DamageApplications == 2, "successful damage adapter retry did not release pending");
            };
            tests["ZeroLifeAndMissingIndexedRecordFailCurrentRecordLookup"] = () => {
                foreach (bool zero in new[] { false, true }) {
                    var r = new NativeWorldReplication(); var state = r.Actor;
                    if (zero) {
                        r._session.GetPlayer(r.Peer).LifeId = 0;
                        var record = r.World.Create(WorldObjectKind.Aircraft, r.Peer, 0, "fixture", state.Serialize()); r._playerObjects[r.Peer] = record.Id;
                    } else { r._playerObjects[r.Peer] = 999; }
                    Require(!r.TryGetCurrentAircraftRecord(r.Peer, out _, out _) && !r.IsNativeAircraftCommandReady(r.Peer, r.Input()), "absent or zero-life record treated current");
                }
            };
            tests["OptionalGunAbsentPassesOrdinaryClientOwnerVerification"] = () => {
                var r = new NativeWorldReplication(false, true); var state = r.Actor;
                state.GunAmmo = -1; state.AmmoBeltCursor = -1; state.AmmoBelt = "";
                r.Local.Data.Name = "unarmed"; r.Local.FireControl.Gun = null;
                var record = new WorldRecord(r.Scope, r.ActorId, 1, WorldObjectKind.Aircraft, r.Peer, 7, "unarmed", state.Serialize());
                r.World = new ReplicatedWorld(false, r.Scope); Require(r.World.Accept(record), "fixture optional actor rejected"); r.ActorView.Record = record;
                r.Tick(); Require(r.ActorView.Application.IsVerified(record.Version) && r.Rebuilds == 0, "valid gunless owner failed ordinary verification");
            };
            tests["LocalExplicitRepairPendingStillBlocksOnlyOwnedSource"] = () => {
                var r = new NativeWorldReplication(false, true); r.LocalRepairPending = () => true;
                Require(r.IsNativeActorRestoring(1) && r.IsLocalNativeInputBlocked(r.Local.Target)
                    && !r.IsLocalNativeInputBlocked(new Target()), "explicit owner repair pending lost source isolation");
            };
            tests["DamageAdmissionRequiresBaselineBeforeInvalidatingNativeSource"] = () => {
                var r = new NativeWorldReplication(true, true); r.Local.FireControl.Gun = null;
                Require(r.GetLocalAircraftRepairDamage(r.Record) == null, "manufactured missing baseline"); r.AssertAdmissionRefusedWithoutInvalidation();
            };
            tests["DamageAdmissionValidBaselineAllowsActualScopedInvalidation"] = () => {
                var r = new NativeWorldReplication(true, true); var baseline = r.DamageBaseline(); var actor = r.Record;
                Require(r.GetLocalAircraftRepairDamage(actor)?.Id == baseline.Id && r.CanRepairLocalAircraft(actor), "valid baseline not admitted");
                Require(r.InvalidateLocalNativeViewsForRepair(actor, r.Local), "valid same-life invalidation failed");
                Require(r._restoringActors.ContainsKey(actor.Id) && r.Body.RestorePending && r.ActorView.Native == null
                    && r.ActorView.Application.Pending && r._views[baseline.Id].Application.Pending && !r._targets.ContainsKey(actor.Id), "admitted invalidation did not invalidate actor and damage views");
                Require(!r.Local.Dead && r.Local.Damage.HP == 73 && r.Record.Id == actor.Id && r.World.Objects[baseline.Id].Version == baseline.Version, "invalidation mutated native source or canonical identity");
            };
            foreach (string defect in new[] { "actor", "owner", "life", "scope", "archetype", "malformed" }) {
                string selected = defect;
                tests["DamageAdmissionRejectsInvalidBaseline_" + defect] = () => {
                    var r = new NativeWorldReplication(true, true); r.DamageBaseline(selected);
                    Require(r.GetLocalAircraftRepairDamage(r.Record) == null, "invalid baseline returned: " + selected); r.AssertAdmissionRefusedWithoutInvalidation();
                };
            }
            tests["DamageAdmissionRejectsDuplicateCanonicalDamageIdentities"] = () => {
                var r = new NativeWorldReplication(true, true); r.DamageBaseline(); r.DamageBaseline();
                Require(r.GetLocalAircraftRepairDamage(r.Record) == null, "duplicate valid damage identities accepted"); r.AssertAdmissionRefusedWithoutInvalidation();
            };
            tests["DamageAdmissionRechecksRemovalReplacementAndOrdinaryVersionUpdate"] = () => {
                var r = new NativeWorldReplication(true, true); var originalActor = r.Record; var first = r.DamageBaseline();
                Require(r.GetLocalAircraftRepairDamage(originalActor)?.Id == first.Id, "initial damage identity missing");
                var updated = r.World.Update(first.Id, first.Payload);
                Require(ReferenceEquals(r.GetLocalAircraftRepairDamage(originalActor), updated) && updated.Id == first.Id, "ordinary damage update replaced identity or returned old version");
                r.ReplaceActor(r.Actor); Require(r.GetLocalAircraftRepairDamage(originalActor)?.Id == first.Id, "ordinary actor version update invalidated matching identity");
                r.World.Remove(r.Scope, first.Id); Require(r.GetLocalAircraftRepairDamage(originalActor) == null, "removed baseline still returned"); r.AssertAdmissionRefusedWithoutInvalidation();
                var second = r.DamageBaseline(); Require(second.Id != first.Id && r.GetLocalAircraftRepairDamage(originalActor)?.Id == second.Id, "replacement did not report new damage identity");
            };
            tests["DamageAdmissionRejectsStaleActorIdentityDespiteValidBaseline"] = () => {
                var r = new NativeWorldReplication(true, true); r.DamageBaseline(); var a = r.Record;
                var aliases = new[] {
                    new WorldRecord(new WorldScope(20, 2), a.Id, a.Version, a.Kind, a.Owner, a.Life, a.Archetype, a.Payload),
                    new WorldRecord(a.Scope, a.Id, a.Version, a.Kind, 2, a.Life, a.Archetype, a.Payload),
                    new WorldRecord(a.Scope, a.Id, a.Version, a.Kind, a.Owner, 6, a.Archetype, a.Payload),
                    new WorldRecord(a.Scope, a.Id, a.Version, a.Kind, a.Owner, a.Life, "another aircraft", a.Payload),
                    new WorldRecord(a.Scope, a.Id, a.Version, WorldObjectKind.Vehicle, a.Owner, a.Life, a.Archetype, a.Payload)
                };
                foreach (var stale in aliases) Require(r.GetLocalAircraftRepairDamage(stale) == null, "stale actor identity resolved current damage");
                Require(!r.InvalidateLocalNativeViewsForRepair(a, UniAircraft.Create()) && r._restoringActors.Count == 0, "wrong native root invalidated valid actor");
            };
            tests["EndedHostLifeBurningHuskIsNotTreatedAsRestoring"] = () => {
                // When the host aircraft enters critical burn (HP < 300) or ejects,
                // SpawnManager ends the session life (IsAlive=false) and moves LocalAircraft
                // to _deadHusk (making _localAircraft()==null) before Damage.IsDestroyed fires.
                // IsNativeActorRestoring must return false so subsequent fire/weapon/crash
                // damage can destroy the burning husk and confirm loss for respawn.
                var r = new NativeWorldReplication(true, true);
                r._session.GetPlayer(1).IsAlive = false;
                r.Local = null;
                Require(!r.IsNativeActorRestoring(1), "ended-life burning husk was treated as restoring and made invincible");
                // While a live host aircraft with a broken/null local body is still treated as restoring.
                var live = new NativeWorldReplication(true, true);
                live.Local = null;
                Require(live.IsNativeActorRestoring(1), "live host aircraft with missing body stopped being guarded");
            };
            return tests;
        }
    }
}
internal static class HostOwnerRecoveryFixtureTests
{
    public static int Main()
    {
        var tests = NativeWorldReplication.Cases(); int failed = 0;
        foreach (var test in tests) {
            try { test.Value(); Console.WriteLine("PASS " + test.Key); }
            catch (Exception e) { failed++; Console.WriteLine("FAIL " + test.Key + ": " + (e.InnerException?.Message ?? e.Message)); }
        }
        Console.WriteLine($"{tests.Count - failed} passed; {failed} failed; {tests.Count} cases. Production source fixture; engine/session/external boundaries doubled; no game execution.");
        return failed == 0 ? 0 : 1;
    }
}
#endif
