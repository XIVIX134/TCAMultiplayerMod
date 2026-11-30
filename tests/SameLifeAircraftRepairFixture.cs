// Built only by SameLifeAircraftRepairFixture.ps1. No Unity/native game runs.
// The repair transaction, runner, record types, and wire codec are production
// extracts. Session admission and native world readback are explicit boundaries;
// these tests do not claim to verify their internal policies or native adapters.
// Callback injection deliberately tests adversarial reentrancy at native calls.
#if SAME_LIFE_AIRCRAFT_REPAIR_FIXTURE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Falcon;
using Falcon.Controls;
using Falcon.Game2;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using TCAMultiplayer;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using UnityEngine;

internal static class Boundary
{
    internal static Action<string, UniAircraft> Callback;
    internal static Func<UniAircraft> Allocate;
    internal static readonly List<UniAircraft> Allocations = new List<UniAircraft>();
    internal static readonly List<GameObject> Destructions = new List<GameObject>();
    internal static bool HasPrefab, HasType;
    internal static void Invoke(string step, UniAircraft aircraft = null) => Callback?.Invoke(step, aircraft);
    internal static void EndFrame()
    {
        foreach (var value in Destructions.ToArray()) {
            value.Dead = true;
            if (!ReferenceEquals(value.Aircraft, null)) value.Aircraft.Dead = true;
        }
    }
    internal static void Reset()
    {
        Callback = null; Allocate = () => new UniAircraft(); HasPrefab = HasType = true;
        Allocations.Clear(); Destructions.Clear(); Time.frameCount = 10; Time.realtimeSinceStartup = 100;
    }
}

namespace UnityEngine
{
    public class Object
    {
        public bool Dead;
        public string name;
        public static bool operator ==(Object a, Object b) => ReferenceEquals(a, null)
            ? ReferenceEquals(b, null) || b.Dead : ReferenceEquals(b, null) ? a.Dead : ReferenceEquals(a, b);
        public static bool operator !=(Object a, Object b) => !(a == b);
        public override bool Equals(object value) => ReferenceEquals(this, value);
        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
        public static T Instantiate<T>(T prefab, Vector3 position, Quaternion rotation) where T : Object
        {
            var result = Boundary.Allocate();
            result.transform.SetPositionAndRotation(position, rotation);
            result.Rigidbody.position = position; result.Rigidbody.rotation = rotation;
            Boundary.Allocations.Add(result);
            Boundary.Invoke("instantiate", result);
            return (T)(Object)result;
        }
        // Native Destroy is deferred. Keep the component live until the driver
        // explicitly drains the queue after the production call returns.
        public static void Destroy(GameObject value)
        {
            if (value == null) return;
            Boundary.Destructions.Add(value); value.DestroyScheduled = true;
        }
    }
    public class GameObject : Object
    {
        public UniAircraft Aircraft; public bool DestroyScheduled;
        public T GetComponent<T>() where T : Object => Aircraft as T;
    }
    public class Transform
    {
        public Vector3 position; public Quaternion rotation;
        public void SetPositionAndRotation(Vector3 p, Quaternion r) { position = p; rotation = r; }
    }
    public struct Vector3
    {
        public float x, y, z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
        public override string ToString() => $"({x},{y},{z})";
    }
    public struct Quaternion
    {
        public float x, y, z, w;
        public Quaternion(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }
    }
    [Flags] public enum RigidbodyConstraints { None = 0, FreezePositionX = 2, FreezeRotationZ = 64, FreezeAll = 126 }
    public class Rigidbody
    {
        public Vector3 position, velocity, angularVelocity; public Quaternion rotation;
        public bool isKinematic, detectCollisions = true;
        public RigidbodyConstraints constraints;
    }
    public static class Resources
    {
        public static string RequestedPath;
        public static T Load<T>(string path) where T : Object
        { RequestedPath = path; Boundary.Invoke("resources"); return Boundary.HasPrefab ? new UniAircraft() as T : null; }
    }
    public static class Time { public static int frameCount; public static float realtimeSinceStartup; }
    public static class Debug { public static void LogWarning(string message) { } }
    public static class Mathf { public static float Clamp(float value, float min, float max) => Math.Max(min, Math.Min(max, value)); }
}
namespace HarmonyLib
{
    public static class AccessTools
    {
        public static FieldInfo Field(Type type, string name) => type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    }
}
namespace Falcon.Factions { public class JFaction { } }
namespace Falcon.Utilities { }
namespace Falcon
{
    public enum PilotSkill { Ace }
    public class AircraftData { public string Name; }
    public static class GameDataAircraft
    {
        public static string RequestedType;
        public static AircraftData GetByName(string type)
        { RequestedType = type; Boundary.Invoke("aircraft-data"); return Boundary.HasType ? new AircraftData { Name = type } : null; }
    }
    public static class GameDataLoadouts { public static string GetDefaultAmmoBeltName(string type) => "Default-Belt"; }
}
namespace Falcon.Controls
{
    // Value type, like the native FlightInput. All retained input fields are
    // independently varied in fixtures rather than relying on default zeros.
    public struct FlightInput
    {
        public float Throttle, Afterburner, NozzleAnalog, Brakes, Pitch, Roll, Yaw;
        public bool AreFlapsRequested, IsEngineOn, IsEjecting;
        public void Reset() { this = new FlightInput { Throttle = .5f, IsEngineOn = true }; }
    }
    public class WeaponInput
    {
        public bool IsFiring, IsFlareFiring, IsChaffFiring; public Action OnWeaponReleased;
        public void Reset() { IsFiring = IsFlareFiring = IsChaffFiring = false; }
    }
    public class PlayerInput
    {
        public FlightInput FlightInput; public WeaponInput WeaponInput = new WeaponInput();
        public bool IsInputBlockedFromGame, IsEjectHeld; public float EjectPower, EjectHoldTime; public int Resets;
        public void Reset()
        { Resets++; IsEjectHeld = false; EjectPower = EjectHoldTime = 0; WeaponInput.Reset(); FlightInput.Reset(); Boundary.Invoke("input-reset"); }
    }
}
namespace Falcon.Vehicles
{
    public class Launcher { public int StationNumber; }
    public class WeaponGroup
    {
        public string Name; public Queue<Launcher> Launchers = new Queue<Launcher>();
        public WeaponGroup(string name, params int[] stations)
        { Name = name; foreach (var station in stations) Launchers.Enqueue(new Launcher { StationNumber = station }); }
    }
    public class Gun { public int Ammo = 300; }
    public class FireControl
    {
        private int selectedGroupIndex;
        public bool IsNavMode = true; public Gun Gun = new Gun();
        public List<WeaponGroup> Groups = new List<WeaponGroup>(); public UniAircraft Own;
        public IEnumerable<WeaponGroup> GetAllWeaponGroups() => Groups;
        public string Selected => Groups.ElementAtOrDefault(selectedGroupIndex)?.Name;
        public void Select(int value) => selectedGroupIndex = value;
        public bool SwitchToNavMode() { bool changed = !IsNavMode; IsNavMode = true; if (changed) Boundary.Invoke("nav-mode", Own); return changed; }
        public bool SwitchToCombatMode() { bool changed = IsNavMode; IsNavMode = false; if (changed) Boundary.Invoke("combat-mode", Own); return changed; }
    }
}
namespace Falcon.UniversalAircraft
{
    public class UniFuelTank
    {
        public float CurrentFuelWeightKg, MaxFuelWeightKg;
        public bool HasFuel => CurrentFuelWeightKg >= 0; // Verified native signed-empty boundary.
        public List<UniFuelTank> ExternalTanks = new List<UniFuelTank>();
        public UniFuelTank(float capacity = 100, float amount = 100) { MaxFuelWeightKg = capacity; CurrentFuelWeightKg = amount; }
    }
    public class LandingGear
    {
        public bool IsGearLowered; public UniAircraft Own;
        public void ForceGearLowered(bool value) { IsGearLowered = value; Boundary.Invoke("gear", Own); }
    }
    public class StoresManagement
    {
        public bool InitializeWithLoadout = true; public UniAircraft Own;
        public string LastLoadoutName, LastAmmoBelt; public bool FailLoadout, FailBelt;
        public void LoadLoadout(string name)
        {
            LastLoadoutName = name;
            Own.Fuel.CurrentFuelWeightKg = Own.Fuel.MaxFuelWeightKg;
            Own.Fuel.ExternalTanks = new List<UniFuelTank> {
                new UniFuelTank(30, 30), new UniFuelTank(50, 50), new UniFuelTank(50, 50), new UniFuelTank(80, 80) };
            Own.FireControl.Groups = new List<WeaponGroup> { new WeaponGroup("BOMB", 4), new WeaponGroup("AIM", 1, 2, 7) };
            Own.FireControl.Select(0); Own.FireControl.IsNavMode = true;
            Own.FireControl.Gun.Ammo = 300;
            Boundary.Invoke("loadout", Own);
            if (FailLoadout) throw new InvalidOperationException("injected loadout failure after native refill");
        }
        public void LoadAmmoBelt(string name)
        { LastAmmoBelt = name; Boundary.Invoke("ammo-belt", Own); if (FailBelt) throw new InvalidOperationException("injected ammo belt failure"); }
    }
    public class UniAircraft : UnityEngine.Object
    {
        public readonly GameObject NativeObject; private readonly Transform _transform = new Transform();
        public GameObject gameObject { get { CheckAlive(); return NativeObject; } }
        public Transform transform { get { CheckAlive(); return _transform; } }
        private bool _enabled = true;
        public bool enabled
        {
            get => _enabled;
            set { bool changed = _enabled != value; _enabled = value; if (changed) Boundary.Invoke(value ? "enable" : "disable", this); }
        }
        public Rigidbody Rigidbody = new Rigidbody(); public UniFuelTank Fuel = new UniFuelTank();
        public StoresManagement Stores; public FireControl FireControl; public LandingGear LandingGear;
        public AircraftData Data = new AircraftData { Name = "CANONICAL-TYPE" };
        public FlightInput FlightControls; public WeaponInput WeaponControls = new WeaponInput();
        public bool IsPilotBypassed, ForceFrozen, InitializedAirStart;
        public int HitPoints = 500; public string InitializedType;
        public event Action<UniAircraft> OnAircraftDestroyed;
        public UniAircraft()
        {
            NativeObject = new GameObject { Aircraft = this };
            Stores = new StoresManagement { Own = this }; FireControl = new FireControl { Own = this };
            LandingGear = new LandingGear { Own = this };
        }
        public void InitializeAircraft(AircraftData data, Falcon.Factions.JFaction faction, PilotSkill skill, bool isAirStart)
        { Data = data; InitializedType = data.Name; InitializedAirStart = isAirStart; Boundary.Invoke("initialize", this); }
        private void CheckAlive() { if (Dead) throw new InvalidOperationException("destroyed component wrapper dereferenced"); }
        internal int DestructionSubscribers => OnAircraftDestroyed?.GetInvocationList().Length ?? 0;
    }
}
namespace Falcon.Game2
{
    public class FloatingOrigin
    {
        private Transform _reference; public Transform ReferenceObject
        { get => _reference; set { _reference = value; Boundary.Invoke("origin-reference"); } }
    }
    public class FlightGame
    {
        public static FlightGame Instance; public UniAircraft PlayerAircraft;
        public PlayerInput PlayerInput = new PlayerInput(); public FloatingOrigin FloatingOrigin = new FloatingOrigin();
        public int Attachments;
        public void SetNewPlayerAircraft(UniAircraft value)
        { Attachments++; PlayerAircraft = value; Boundary.Invoke("attach", value); }
    }
}
namespace TCAMultiplayer.Core
{
    public enum GameState { InGame, Lobby, Loading }
    public class StateMachine { public GameState CurrentState = GameState.InGame; }
    public class PlayerInfo
    {
        public ulong PeerId = 2; public uint LifeId = 7, LoadoutEpoch = 3, ParticipatedMatch = 9;
        public bool IsConnected = true, IsJoiningMission, AwaitingFirstAircraft, Alive = true;
        public int Kills = 12, Deaths = 4, TeamScore = 19;
        public string SelectedAircraft = "QUEUED-NEXT-TYPE", SelectedLoadout = "QUEUED-NEXT-LOADOUT", SelectedBelt = "QUEUED-NEXT-BELT";
    }
    public class GameSession
    {
        public ulong SessionId = 1234, LocalPeerId = 2; public uint MatchId = 9;
        public bool RestoreAircraftOnJoin; public StateMachine StateMachine = new StateMachine();
        public PlayerInfo Player = new PlayerInfo();
        public PlayerInfo GetLocalPlayer() => Player;
        public bool IsCurrentLiveLife(ulong peer, uint life) => Player != null && Player.Alive && Player.PeerId == peer && Player.LifeId == life;
    }
    public class ConnectionManager { public int Failures; public string Reason; public void FailSession(string reason) { Failures++; Reason = reason; } }
    public static class Log
    {
        public static void Info(string tag, string message) { }
        public static void Warning(string tag, string message) { }
        public static void Error(string tag, string message) { }
    }
}
namespace TCAMultiplayer.Game
{
    public class FloatingOriginService
    {
        public double X = 100000, Y = 200000, Z = -300000;
        public void LocalToAbsolute(Vector3 p, out double x, out double y, out double z) { x = X + p.x; y = Y + p.y; z = Z + p.z; }
        public Vector3 AbsoluteToLocal(double x, double y, double z) => new Vector3((float)(x - X), (float)(y - Y), (float)(z - Z));
    }
    public class GameEventBridge
    {
        public readonly HashSet<UniAircraft> Subscribers = new HashSet<UniAircraft>();
        public void SubscribeToAircraft(UniAircraft aircraft) { Subscribers.Add(aircraft); Boundary.Invoke("subscribe", aircraft); }
        public void UnsubscribeFromAircraft(UniAircraft aircraft) { Subscribers.Remove(aircraft); Boundary.Invoke("unsubscribe", aircraft); }
    }
    // Only context and unrelated native boundaries are supplied here. None of
    // the production repair logic is repeated in this partial definition.
    public partial class SpawnManager
    {
        private const string Tag = "fixture";
        private GameSession _session; private FloatingOriginService _originService; private GameEventBridge _eventBridge;
        private UniAircraft _localAircraft, _deadHusk; private (uint Match, uint Life) _localAircraftIdentity; private bool _disposed;
        public event Action<UniAircraft> OnPlayerSpawned;
        internal int SpawnEventSubscriptions => OnPlayerSpawned?.GetInvocationList().Length ?? 0;
        public UniAircraft LocalAircraft => _localAircraft;
        internal SpawnManager(GameSession session, FloatingOriginService origin, GameEventBridge bridge, UniAircraft aircraft)
        { _session = session; _originService = origin; _eventBridge = bridge; Bind(aircraft); }
        private void EnsureLocalFaction() => Boundary.Invoke("faction");
        private Falcon.Factions.JFaction ResolveLocalFaction() => new Falcon.Factions.JFaction();
        private void HandleAircraftDestroyed(UniAircraft aircraft) { throw new InvalidOperationException("repair must not invent a death"); }
        internal void Bind(UniAircraft value) { _localAircraft = value; _localAircraftIdentity = (_session.MatchId, _session.Player.LifeId); }
        internal void SetDeadHusk(UniAircraft value) => _deadHusk = value;
        internal void MarkDisposed() => _disposed = true;
    }
}
namespace TCAMultiplayer.Sync
{
    internal class NativeWorldReplication
    {
        internal bool Active = true, Restored, AllowInvalidation = true, RepairAllowed = true; internal WorldRecord Record;
        internal int Readbacks, Invalidations;
        internal WorldRecord GetLocalAircraftRecord() => Record;
        // This fixture doubles canonical admission; the real damage-record
        // identity/presence contract is exercised in host recovery tests.
        internal WorldRecord GetLocalAircraftRepairDamage(WorldRecord record) => Record;
        internal bool CanRepairLocalAircraft(WorldRecord record) => RepairAllowed;
        internal bool InvalidateLocalNativeViewsForRepair(WorldRecord record, UniAircraft root)
        { Invalidations++; Boundary.Invoke("invalidate", root); return AllowInvalidation; }
        internal bool EnsureLocalAircraftRestored() { Readbacks++; Boundary.Invoke("readback"); return Restored; }
    }
}
namespace TCAMultiplayer.Patches
{
    public static class PlayerCameraSetup { public static void PrepareViewable(UniAircraft aircraft) => Boundary.Invoke("camera", aircraft); }
}
namespace TCAMultiplayer
{
    public partial class PluginRunner
    {
        private const string Tag = "fixture";
        private GameSession _activeSession; private NativeWorldReplication _world;
        private SpawnManager _spawnManager; private ConnectionManager _connection;
        internal PluginRunner(GameSession session, NativeWorldReplication world, SpawnManager manager, ConnectionManager connection)
        { _activeSession = session; _world = world; _spawnManager = manager; _connection = connection; }
        internal bool Request(WorldRecord record, UniAircraft root) => RequestLocalAircraftRepair(record, root);
        // Test driver boundary: all same-frame checks still use the supplied
        // Time.frameCount; destruction drains only after the production method.
        internal void Tick() { try { TickLocalAircraftRepair(); } finally { Boundary.EndFrame(); } }
        internal bool Pending => LocalAircraftRepairPending;
        internal bool Failed => _localAircraftRepair?.Failed ?? false;
        internal SpawnManager.LocalAircraftRepair Repair => _localAircraftRepair?.Repair;
        internal void ReplaceSession(GameSession session) => _activeSession = session;
        internal void ReplaceWorld(NativeWorldReplication world) => _world = world;
        internal void ReplaceManager(SpawnManager manager) => _spawnManager = manager;
    }
}

internal sealed class Scenario
{
    internal readonly GameSession Session = new GameSession();
    internal readonly FloatingOriginService Origin = new FloatingOriginService();
    internal readonly GameEventBridge Bridge = new GameEventBridge();
    internal readonly NativeWorldReplication World = new NativeWorldReplication();
    internal readonly FlightGame Flight = new FlightGame();
    internal readonly ConnectionManager Connection = new ConnectionManager();
    internal readonly UniAircraft Old = new UniAircraft();
    internal readonly SpawnManager Manager; internal readonly PluginRunner Runner;
    internal readonly FlightInput Input; internal int SpawnEvents;
    internal Scenario()
    {
        Boundary.Reset();
        Input = new FlightInput { Throttle = .73f, Afterburner = .21f, NozzleAnalog = .14f, Brakes = .37f,
            Pitch = -.13f, Roll = .43f, Yaw = -.22f, AreFlapsRequested = true, IsEngineOn = true };
        Old.FlightControls = Input; Old.WeaponControls.IsFiring = true;
        Old.transform.position = new Vector3(11, 22, 33); Old.transform.rotation = new Quaternion(0, .6f, 0, .8f);
        Old.Rigidbody.position = Old.transform.position; Old.Rigidbody.rotation = Old.transform.rotation;
        Old.Rigidbody.velocity = new Vector3(101, -2, 33); Old.Rigidbody.angularVelocity = new Vector3(.1f, -.2f, .3f);
        Old.Rigidbody.constraints = RigidbodyConstraints.FreezePositionX | RigidbodyConstraints.FreezeRotationZ;
        Old.Fuel.CurrentFuelWeightKg = 37.25f;
        Old.Fuel.ExternalTanks.AddRange(new[] { new UniFuelTank(50, 12.5f), new UniFuelTank(50, 2.25f), new UniFuelTank(30, -.125f) });
        Old.LandingGear.IsGearLowered = true; Old.FireControl.IsNavMode = false;
        Old.FireControl.Groups.Add(new WeaponGroup("AIM", 2, 1)); Old.FireControl.Groups.Add(new WeaponGroup("BOMB", 4));
        Old.FireControl.Select(0);
        World.Record = Record();
        Manager = new SpawnManager(Session, Origin, Bridge, Old) { ReturningAircraftRecord = () => World.Record };
        Manager.OnPlayerSpawned += aircraft => SpawnEvents++;
        FlightGame.Instance = Flight; Flight.PlayerAircraft = Old; Flight.PlayerInput.FlightInput = Input;
        Flight.PlayerInput.IsEjectHeld = true; Flight.PlayerInput.EjectPower = .7f; Flight.PlayerInput.EjectHoldTime = .4f;
        Flight.PlayerInput.WeaponInput.IsFiring = true;
        Flight.PlayerInput.WeaponInput.IsFlareFiring = true; Flight.PlayerInput.WeaponInput.IsChaffFiring = true;
        Runner = new PluginRunner(Session, World, Manager, Connection);
    }
    internal WorldRecord Record(uint version = 10, uint epoch = 3, uint life = 7, bool alive = true, string type = "CANONICAL-TYPE")
    {
        var actor = new WorldActorState { Alive = alive, LoadoutEpoch = epoch, Loadout = "CANONICAL-LOADOUT",
            AmmoBelt = "CANONICAL-BELT", AmmoBeltCursor = 17, GunAmmo = 19, Flares = 7, Chaff = 3,
            Motion = new AircraftStatePacket { PlayerId = 2, PosX = 104444, PosY = 205555, PosZ = -293334,
                RotW = 1, VelX = 208, VelY = -8, VelZ = 13, AngVelX = .4f, AngVelY = .5f, AngVelZ = .6f,
                GearDown = false, IsNavMode = true } };
        return new WorldRecord(new WorldScope(Session.SessionId, Session.MatchId), 41, version, WorldObjectKind.Aircraft,
            Session.LocalPeerId, life, type, actor.Serialize());
    }
    internal void Request() => Check.True(Runner.Request(World.Record, Old), "request accepted");
    internal UniAircraft Create()
    { Request(); Runner.Tick(); Check.True(Runner.Repair?.Committed == true, "factory committed"); return Manager.LocalAircraft; }
    internal void Restore()
    {
        // Explicit adapter boundary, not an implementation of actual world repair.
        Manager.LocalAircraft.HitPoints = 263; Manager.LocalAircraft.FireControl.Gun.Ammo = 19;
        World.Restored = true; Time.frameCount++; Runner.Tick();
    }
    internal bool Current(SpawnManager.LocalAircraftRepair repair, UniAircraft root) =>
        SpawnManager.IsSameLifeRepairCurrent(Session, repair.Record, World.Record, repair.Continuity.Epoch)
        && Manager.OwnsLocalAircraftReference(repair.Record, root);
    internal SpawnManager.LocalAircraftRepair Prepare()
    { Check.True(Manager.TryPrepareLocalAircraftRepair(World.Record, Old, out var repair), "prepare accepted"); return repair; }
    internal void UnchangedSortie()
    {
        Check.Equal(0, SpawnEvents, "no OnPlayerSpawned"); Check.Equal(7u, Session.Player.LifeId, "same life");
        Check.Equal(3u, Session.Player.LoadoutEpoch, "same epoch"); Check.Equal(12, Session.Player.Kills, "kills retained");
        Check.Equal(4, Session.Player.Deaths, "deaths retained"); Check.Equal(19, Session.Player.TeamScore, "team score retained");
        Check.Equal("QUEUED-NEXT-TYPE", Session.Player.SelectedAircraft, "next aircraft untouched");
        Check.Equal("QUEUED-NEXT-LOADOUT", Session.Player.SelectedLoadout, "next loadout untouched");
        Check.Equal("QUEUED-NEXT-BELT", Session.Player.SelectedBelt, "next belt untouched");
    }
}
internal static class Check
{
    internal static int Assertions;
    internal static void True(bool value, string message) { Assertions++; if (!value) throw new Exception(message); }
    internal static void False(bool value, string message) => True(!value, message);
    internal static void Equal<T>(T expected, T actual, string message)
    { Assertions++; if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{message}: expected {expected}, actual {actual}"); }
    internal static void Same(object expected, object actual, string message) => True(ReferenceEquals(expected, actual), message);
    internal static void Frozen(UniAircraft aircraft)
    { False(aircraft.enabled, "candidate disabled"); True(aircraft.Rigidbody.isKinematic, "candidate kinematic"); False(aircraft.Rigidbody.detectCollisions, "candidate collisions disabled"); }
    internal static void Fuel(UniAircraft aircraft, float amount = 37.25f)
    {
        Equal(amount, aircraft.Fuel.CurrentFuelWeightKg, "consumed internal fuel retained");
        Equal(-.125f, aircraft.Fuel.ExternalTanks[0].CurrentFuelWeightKg, "negative empty tank retained");
        Equal(12.5f, aircraft.Fuel.ExternalTanks[1].CurrentFuelWeightKg, "first equal-capacity tank retained");
        Equal(2.25f, aircraft.Fuel.ExternalTanks[2].CurrentFuelWeightKg, "second equal-capacity tank retained");
        Equal(-1f, aircraft.Fuel.ExternalTanks[3].CurrentFuelWeightKg, "unmatched tank is empty");
        False(aircraft.Fuel.ExternalTanks[0].HasFuel, "negative fuel stays empty");
        False(aircraft.Fuel.ExternalTanks[3].HasFuel, "unmatched tank does not get extra fuel tick");
    }
}
internal static class Fixture
{
    private static readonly List<(string Name, Action Test)> Cases = new List<(string, Action)>();
    private static void Add(string name, Action test) => Cases.Add((name, test));
    private static void Register()
    {
        Add("owner continuity and transactional release after strict readback", () => {
            var s = new Scenario(); var weaponInput = s.Flight.PlayerInput.WeaponInput; int callbacks = 0; weaponInput.OnWeaponReleased += () => callbacks++;
            s.Request(); Check.True(s.Flight.PlayerInput.IsInputBlockedFromGame, "input blocked on request");
            Check.Same(null, s.Flight.PlayerAircraft, "FlightGame releases broken root"); Check.Frozen(s.Old);
            Check.Equal(1, s.Flight.PlayerInput.Resets, "latches reset once"); Check.False(s.Flight.PlayerInput.IsEjectHeld, "eject latch cleared");
            Check.Equal(0f, s.Flight.PlayerInput.EjectPower, "eject power cleared"); Check.Equal(0f, s.Flight.PlayerInput.EjectHoldTime, "eject hold time cleared");
            Check.False(weaponInput.IsFiring || weaponInput.IsFlareFiring || weaponInput.IsChaffFiring, "weapon latches cleared");
            s.Runner.Tick(); var a = s.Manager.LocalAircraft; var repair = s.Runner.Repair;
            Check.True(repair.Committed, "factory committed"); Check.True(s.Old.Dead, "old root retired after commit");
            Check.Frozen(a); Check.Fuel(a); Check.Equal("Aircraft/_UnifiedAircraft", Resources.RequestedPath, "native prefab path");
            Check.Equal("CANONICAL-TYPE", a.InitializedType, "canonical type used"); Check.True(a.InitializedAirStart, "air factory preserves pose");
            Check.Equal("CANONICAL-LOADOUT", a.Stores.LastLoadoutName, "canonical loadout used");
            Check.Equal("CANONICAL-BELT", a.Stores.LastAmmoBelt, "canonical ammo belt used");
            Check.False(a.Stores.InitializeWithLoadout, "late Start cannot refill loadout");
            Check.Equal(new Vector3(11, 22, 33), a.transform.position, "surviving owner pose beats host pose");
            s.World.Restored = true; s.Runner.Tick(); Check.False(repair.Completed, "same frame cannot complete");
            s.World.Restored = false; Time.frameCount++; s.Runner.Tick(); Check.Frozen(a);
            Check.True(s.Flight.PlayerInput.IsInputBlockedFromGame, "not restored means no controls");
            // Simulate native stores rebuilding/refilling during canonical adapter application.
            a.Stores.LoadLoadout("CANONICAL-LOADOUT"); s.Restore();
            Check.True(repair.Completed, "transaction completed"); Check.False(s.Runner.Pending, "repair gate released");
            Check.Same(a, s.Flight.PlayerAircraft, "native player attached"); Check.True(a.enabled, "owner behaviour resumed");
            Check.False(a.Rigidbody.isKinematic, "owner dynamics resumed"); Check.True(a.Rigidbody.detectCollisions, "collisions restored");
            Check.Equal(new Vector3(101, -2, 33), a.Rigidbody.velocity, "owner linear velocity retained");
            Check.Equal(new Vector3(.1f, -.2f, .3f), a.Rigidbody.angularVelocity, "owner angular velocity retained");
            Check.Equal(s.Old.Rigidbody.constraints, a.Rigidbody.constraints, "constraints retained");
            Check.Equal(s.Input, a.FlightControls, "full owner flight controls retained");
            Check.Equal(s.Input, s.Flight.PlayerInput.FlightInput, "native input continues same flight controls");
            Check.Same(weaponInput, s.Flight.PlayerInput.WeaponInput, "persistent input event object retained");
            weaponInput.OnWeaponReleased(); Check.Equal(1, callbacks, "input callbacks retained");
            Check.False(a.WeaponControls.IsFiring, "old trigger not replayed"); Check.False(s.Flight.PlayerInput.IsInputBlockedFromGame, "owned input released");
            Check.True(a.LandingGear.IsGearLowered, "owner gear retained"); Check.False(a.FireControl.IsNavMode, "owner combat mode retained");
            Check.Equal("AIM", a.FireControl.Selected, "selection survives group reorder");
            Check.Equal("2,1,7", string.Join(",", a.FireControl.Groups.Single(g => g.Name == "AIM").Launchers.Select(l => l.StationNumber)), "launcher order retained, new station last");
            Check.Fuel(a); Check.Equal(263, a.HitPoints, "canonical damage preserved"); Check.Equal(19, a.FireControl.Gun.Ammo, "canonical ammo preserved");
            Check.Equal(1, a.DestructionSubscribers, "one destruction handler"); s.Runner.Tick(); Check.Equal(1, s.Flight.Attachments, "no repeated native attach");
            Check.Equal(1, s.Manager.SpawnEventSubscriptions, "spawn-event tripwire armed");
            s.UnchangedSortie();
        });
        Add("signed negative internal fuel remains empty", () => {
            var s = new Scenario(); s.Old.Fuel.CurrentFuelWeightKg = -.03125f; var a = s.Create(); s.Restore();
            Check.Fuel(a, -.03125f); Check.False(a.Fuel.HasFuel, "zero must not replace negative empty internal fuel");
        });
        Add("prior input block and frozen owner flags retained", () => {
            var s = new Scenario(); s.Flight.PlayerInput.IsInputBlockedFromGame = true;
            s.Old.ForceFrozen = true; s.Old.IsPilotBypassed = true; s.Old.Rigidbody.isKinematic = true; s.Old.Rigidbody.detectCollisions = false;
            s.Old.enabled = false; var a = s.Create(); s.Restore();
            Check.True(s.Flight.PlayerInput.IsInputBlockedFromGame, "preexisting input owner retains block");
            Check.True(a.ForceFrozen && a.IsPilotBypassed, "owner bypass and freeze flags retained"); Check.Frozen(a);
        });
        Add("destroyed Unity wrapper uses host pose but cached fuel", () => {
            var s = new Scenario(); s.Runner.Tick(); s.Old.Dead = true; s.Old.NativeObject.Dead = true;
            Check.True(s.Old == null, "Unity fake null"); Check.False(ReferenceEquals(s.Old, null), "managed wrapper survives");
            var a = s.Create(); s.Restore();
            Check.Equal(new Vector3(4444, 5555, 6666), a.transform.position, "missing root canonical pose");
            Check.Equal(new Vector3(208, -8, 13), a.Rigidbody.velocity, "missing root canonical velocity");
            Check.False(a.LandingGear.IsGearLowered, "missing root canonical gear"); Check.True(a.FireControl.IsNavMode, "missing root canonical nav mode");
            Check.Fuel(a); s.UnchangedSortie();
        });
        Add("missing component retains owner pose and retires owned GameObject", () => {
            var s = new Scenario(); s.Runner.Tick(); s.Old.Rigidbody = null; s.Old.transform.position = new Vector3(48, 59, 70);
            var a = s.Create(); s.Restore(); Check.Equal(new Vector3(48, 59, 70), a.transform.position, "surviving owner transform sampled despite missing body");
            Check.True(s.Old.NativeObject.Dead, "owned old object retired"); Check.Fuel(a);
        });
        Add("destroyed component wrapper retires surviving owned GameObject", () => {
            var s = new Scenario(); s.Runner.Tick(); s.Old.Dead = true;
            var a = s.Create(); s.Restore(); Check.True(s.Old.NativeObject.Dead, "owned component-less GameObject retired"); Check.Fuel(a);
        });
        Add("origin shift between observation and creation preserves absolute position", () => {
            var s = new Scenario(); s.Request(); s.Origin.X += 500; s.Origin.Y -= 900; s.Origin.Z += 700;
            s.Runner.Tick(); var a = s.Manager.LocalAircraft; s.Restore();
            Check.Equal(new Vector3(-489, 922, -667), a.transform.position, "absolute owner pose after origin shift");
        });
        Add("missing root without a continuity sample is rejected", () => {
            var s = new Scenario(); s.Old.Dead = true;
            Check.False(s.Runner.Request(s.World.Record, s.Old), "no invented fuel observation");
            Check.Equal(0, Boundary.Allocations.Count, "no factory allocation");
        });
        Add("Unity fake null does not authorize a different expected wrapper", () => {
            var s = new Scenario(); s.Runner.Tick(); s.Old.Dead = true;
            Check.False(s.Manager.OwnsLocalAircraftReference(s.World.Record, null), "literal null is not owned wrapper");
            Check.False(s.Runner.Request(s.World.Record, null), "null expectation rejected");
        });
        Add("foreign live expected root rejected without suspending either aircraft", () => {
            var s = new Scenario(); var foreign = new UniAircraft();
            Check.False(s.Runner.Request(s.World.Record, foreign), "wrong expected reference rejected");
            Check.True(s.Old.enabled && foreign.enabled, "both preexisting roots untouched");
            Check.Equal(0, s.Flight.PlayerInput.Resets, "unowned input not reset");
        });
        Add("world admission denial does not suspend or allocate", () => {
            var s = new Scenario(); s.World.RepairAllowed = false;
            Check.False(s.Runner.Request(s.World.Record, s.Old), "world admission boundary respected");
            Check.True(s.Old.enabled, "owner not suspended"); Check.Equal(0, Boundary.Allocations.Count, "no candidate");
        });
        Add("duplicate repair request cannot replace an active transaction", () => {
            var s = new Scenario(); s.Request(); var repair = s.Runner.Repair;
            Check.False(s.Runner.Request(s.World.Record, s.Old), "duplicate rejected");
            Check.Same(repair, s.Runner.Repair, "original operation retained"); Check.Equal(1, s.Flight.PlayerInput.Resets, "input reset exactly once");
        });
        Add("newer actor version same life and epoch is accepted", () => {
            var s = new Scenario(); var request = s.World.Record; s.World.Record = s.Record(version: 11);
            Check.True(s.Runner.Request(request, s.Old), "newer version allowed"); s.Runner.Tick(); s.Restore(); s.UnchangedSortie();
        });
        Add("queued rearm before request rejects cached epoch", () => {
            var s = new Scenario(); s.Runner.Tick(); s.Session.Player.LoadoutEpoch = 4; s.World.Record = s.Record(epoch: 4);
            s.Old.Dead = true; Check.False(s.Runner.Request(s.World.Record, s.Old), "old continuity cannot refill new epoch");
        });
        foreach (var bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity }) {
            float value = bad;
            Add("nonfinite internal fuel rejected: " + value, () => {
                var s = new Scenario(); s.Old.Fuel.CurrentFuelWeightKg = value;
                Check.False(s.Runner.Request(s.World.Record, s.Old), "unusable internal fuel rejected");
            });
        }
        Add("nonfinite external fuel rejected", () => {
            var s = new Scenario(); s.Old.Fuel.ExternalTanks[1].CurrentFuelWeightKg = float.NaN;
            Check.False(s.Runner.Request(s.World.Record, s.Old), "unusable external fuel rejected");
        });
        Add("ejecting owner cannot be resurrected by native repair", () => {
            var s = new Scenario(); var controls = s.Old.FlightControls; controls.IsEjecting = true; s.Old.FlightControls = controls;
            Check.False(s.Runner.Request(s.World.Record, s.Old), "ejecting continuity rejected");
        });
        foreach (var missing in new[] { "type", "prefab" }) {
            string item = missing;
            Add("missing native " + item + " fails before allocation", () => {
                var s = new Scenario(); Boundary.HasType = item != "type"; Boundary.HasPrefab = item != "prefab";
                s.Request(); s.Runner.Tick(); Check.True(s.Runner.Failed, "operation fails closed");
                Check.Equal(0, Boundary.Allocations.Count, "no allocation"); Check.False(s.Old.Dead, "old object retained");
            });
        }
        foreach (var failure in new[] { "initialize", "loadout", "ammo-belt", "missing-body", "missing-fuel", "missing-stores" }) {
            string stage = failure;
            Add("factory failure retains old root and discards owned candidate: " + stage, () => {
                var s = new Scenario(); s.Request();
                Boundary.Callback = (step, a) => {
                    if (step != "initialize") return;
                    if (stage == "initialize") throw new InvalidOperationException("injected native initialization exception after allocation");
                    if (stage == "loadout") a.Stores.FailLoadout = true;
                    if (stage == "ammo-belt") a.Stores.FailBelt = true;
                    if (stage == "missing-body") a.Rigidbody = null;
                    if (stage == "missing-fuel") a.Fuel = null;
                    if (stage == "missing-stores") a.Stores = null;
                };
                s.Runner.Tick(); Check.True(s.Runner.Failed, "failed factory must fail operation");
                Check.Same(s.Old, s.Manager.LocalAircraft, "old reference not replaced by incomplete factory");
                Check.False(s.Old.Dead, "old object not destroyed on failed factory");
                Check.Equal(1, Boundary.Allocations.Count, "one owned allocation"); Check.True(Boundary.Allocations[0].Dead, "owned allocation discarded");
                Check.Equal(1, Boundary.Destructions.Count, "owned allocation discarded exactly once");
                Check.True(s.Flight.PlayerInput.IsInputBlockedFromGame, "failure stays input gated");
                s.Runner.Tick(); Check.Equal(1, s.Connection.Failures, "bounded single failure report"); s.UnchangedSortie();
            });
        }
        foreach (var boundary in new[] { "faction", "resources", "instantiate", "initialize", "loadout", "ammo-belt", "unsubscribe" }) {
            string stage = boundary;
            Add("same-life ownership change at " + stage + " cancels before old destruction", () => {
                var s = new Scenario(); var replacement = new UniAircraft(); s.Request(); bool fired = false;
                Boundary.Callback = (step, a) => { if (!fired && step == stage) { fired = true; s.Manager.Bind(replacement); } };
                s.Runner.Tick(); Check.True(fired, "callback reached"); Check.True(s.Runner.Failed, "ownership cancellation fails closed");
                Check.Same(replacement, s.Manager.LocalAircraft, "new owner reference preserved");
                Check.False(s.Old.Dead || replacement.Dead, "neither preexisting root destroyed");
                Check.True(Boundary.Allocations.All(a => a.Dead), "all uncommitted candidates discarded");
                Check.True(s.Flight.PlayerInput.IsInputBlockedFromGame, "no controls released"); s.UnchangedSortie();
            });
        }
        Add("suspend callback changing life prevents later body writes", () => {
            var s = new Scenario(); Boundary.Callback = (step, a) => { if (step == "disable" && ReferenceEquals(a, s.Old)) s.Session.Player.LifeId++; };
            Check.False(s.Runner.Request(s.World.Record, s.Old), "request cancelled in OnDisable boundary");
            Check.False(s.Old.Rigidbody.isKinematic, "new owner body not frozen after cancellation");
            Check.True(s.Old.Rigidbody.detectCollisions, "new owner collisions untouched"); Check.Equal(0, s.Connection.Failures, "new life not failed by stale operation");
        });
        Add("invalidated world callback cannot allocate for a changed epoch", () => {
            var s = new Scenario(); s.Request(); Boundary.Callback = (step, a) => { if (step == "invalidate") s.Session.Player.LoadoutEpoch++; };
            s.Runner.Tick(); Check.True(s.Runner.Failed, "changed epoch cancels"); Check.Equal(0, Boundary.Allocations.Count, "no stale allocation");
        });
        Add("foreign component on saved GameObject is never destroyed", () => {
            var s = new Scenario(); s.Request(); var foreign = new UniAircraft(); s.Old.NativeObject.Aircraft = foreign;
            s.Runner.Tick(); Check.True(s.Runner.Failed, "foreign old object fails closed");
            Check.False(s.Old.NativeObject.Dead || foreign.Dead, "foreign root preserved");
            Check.Same(s.Old, s.Manager.LocalAircraft, "factory did not commit before validating old native ownership");
            Check.True(Boundary.Allocations.All(a => a.Dead), "uncommitted candidate discarded");
            Check.Frozen(s.Manager.LocalAircraft); Check.True(s.Flight.PlayerInput.IsInputBlockedFromGame, "unsafe old ownership does not release controls");
        });
        Add("post-initialize cancellation prevents later candidate writes", () => {
            var s = new Scenario(); var repair = s.Prepare();
            Boundary.Callback = (step, a) => { if (step == "initialize") { s.Session.Player.LoadoutEpoch++; a.name = "native-initialized-name"; } };
            Check.False(s.Manager.CreateLocalAircraftRepair(repair, root => s.Current(repair, root)), "initialization callback cancelled factory");
            var candidate = Boundary.Allocations.Single();
            Check.True(candidate.NativeObject.DestroyScheduled, "uncommitted allocation queued for destruction");
            Check.False(candidate.Dead, "native destruction is deferred until frame end");
            Check.Equal("native-initialized-name", candidate.name, "no name overwrite after cancelled initialization");
            Check.True(candidate.enabled, "no behaviour write after cancelled initialization");
            Check.False(candidate.Rigidbody.isKinematic, "no body write after cancelled initialization");
            Check.False(s.Old.NativeObject.DestroyScheduled, "old object untouched");
            Boundary.EndFrame(); Check.True(candidate.Dead, "no leaked owned allocation after frame end");
        });
        Add("post-loadout cancellation prevents fuel and pose overwrite", () => {
            var s = new Scenario(); var repair = s.Prepare();
            Boundary.Callback = (step, a) => { if (step == "loadout") {
                s.Session.Player.LoadoutEpoch++; a.Fuel.CurrentFuelWeightKg = 91; a.transform.position = new Vector3(9, 8, 7);
            } };
            Check.False(s.Manager.CreateLocalAircraftRepair(repair, root => s.Current(repair, root)), "loadout callback cancelled factory");
            var candidate = Boundary.Allocations.Single();
            Check.Equal(91f, candidate.Fuel.CurrentFuelWeightKg, "no fuel mutation after loadout cancellation");
            Check.Equal(new Vector3(9, 8, 7), candidate.transform.position, "no pose mutation after loadout cancellation");
            Check.True(candidate.NativeObject.DestroyScheduled, "uncommitted allocation retired");
            Check.False(s.Old.NativeObject.DestroyScheduled, "old object untouched");
            Boundary.EndFrame(); Check.True(candidate.Dead, "no leaked owned allocation after frame end");
        });
        Add("cancellation after deferred old destruction occurs before commit", () => {
            var s = new Scenario(); var repair = s.Prepare(); var replacement = new UniAircraft(); bool cancelled = false;
            bool result = s.Manager.CreateLocalAircraftRepair(repair, root => {
                if (!cancelled && s.Old.NativeObject.DestroyScheduled) {
                    cancelled = true;
                    Check.Same(s.Old, s.Manager.LocalAircraft, "old reference still owned at destroy scheduling boundary");
                    Check.False(s.Old.Dead, "destroy does not immediately kill native wrapper");
                    s.Session.Player.LifeId++; s.Manager.Bind(replacement);
                }
                return s.Current(repair, root);
            });
            Check.True(cancelled, "post-destroy continuation was revalidated"); Check.False(result, "cancelled factory returns false");
            Check.False(repair.Committed, "cancellation did not commit");
            Check.Same(replacement, s.Manager.LocalAircraft, "new-life owner preserved");
            var candidate = Boundary.Allocations.Single(); Check.True(candidate.NativeObject.DestroyScheduled, "unused candidate discarded");
            Boundary.EndFrame(); Check.True(s.Old.Dead && candidate.Dead, "old allocation and unused candidate fully retired");
            Check.False(replacement.Dead, "new-life native root retained");
        });
        Add("successful factory commits while old Destroy remains deferred", () => {
            var s = new Scenario(); var repair = s.Prepare();
            Check.True(s.Manager.CreateLocalAircraftRepair(repair, root => s.Current(repair, root)), "factory succeeds before end-of-frame destruction");
            Check.True(repair.Committed, "replacement committed"); Check.True(s.Old.NativeObject.DestroyScheduled, "old retirement scheduled");
            Check.False(s.Old.Dead, "old component remains alive before frame end");
            Check.Same(repair.Aircraft, s.Manager.LocalAircraft, "candidate current reference");
            Boundary.EndFrame(); Check.True(s.Old.Dead, "old retired at frame end"); Check.False(repair.Aircraft.Dead, "candidate retained");
        });
        Add("gear callback cancellation cannot reorder or select weapons", () => {
            var s = new Scenario(); var a = s.Create(); bool cancelled = false;
            Boundary.Callback = (step, root) => { if (step == "gear") { cancelled = true; s.Session.Player.LoadoutEpoch++; } };
            s.Restore(); Check.True(cancelled, "gear callback reached");
            Check.Equal("BOMB", a.FireControl.Selected, "selection untouched after cancelled gear callback");
            Check.Equal("1,2,7", string.Join(",", a.FireControl.Groups.Single(g => g.Name == "AIM").Launchers.Select(l => l.StationNumber)), "launcher queues untouched after cancellation");
            Check.True(a.FireControl.IsNavMode, "nav mode untouched after cancelled gear callback"); Check.Frozen(a);
        });
        foreach (var boundary in new[] { "camera", "attach", "origin-reference", "gear", "combat-mode", "subscribe" }) {
            string stage = boundary;
            Add((stage == "subscribe" ? "synthetic subscription boundary" : "completion callback") + " changing life cannot release candidate: " + stage, () => {
                var s = new Scenario(); var a = s.Create(); var replacement = new UniAircraft(); bool fired = false;
                Boundary.Callback = (step, root) => { if (!fired && step == stage) {
                    fired = true; s.Session.Player.LifeId++; s.Manager.Bind(replacement); s.Flight.PlayerAircraft = replacement;
                } };
                s.Restore(); Check.True(fired, "callback reached"); Check.Frozen(a);
                Check.Same(replacement, s.Manager.LocalAircraft, "new-life owner retained");
                Check.Same(replacement, s.Flight.PlayerAircraft, "new-life native player retained");
                Check.True(s.Flight.PlayerInput.IsInputBlockedFromGame, "stale operation does not release input");
                Check.Equal(0, s.Connection.Failures, "stale operation does not fail new life");
            });
        }
        Add("native attachment invalidates strict readback and remains suspended", () => {
            var s = new Scenario(); var a = s.Create(); Boundary.Callback = (step, root) => { if (step == "attach") s.World.Restored = false; };
            s.Restore(); Check.Frozen(a); Check.True(s.Runner.Pending, "completion waits for fresh native readback");
            Check.True(s.Flight.PlayerInput.IsInputBlockedFromGame, "attachment alone cannot release input");
            Boundary.Callback = null; s.Restore(); Check.False(s.Runner.Pending, "later strict readback completes");
            Check.Equal(1, s.Flight.Attachments, "attachment not repeated");
        });
        foreach (var change in new[] { "session-object", "world-object", "manager-object", "flight-object", "match", "life", "lobby", "death", "epoch", "native-player" }) {
            string reason = change;
            Add("continuation rejects changed " + reason, () => {
                var s = new Scenario(); var a = s.Create(); var input = s.Flight.PlayerInput;
                switch (reason) {
                    case "session-object": s.Runner.ReplaceSession(new GameSession()); break;
                    case "world-object": s.Runner.ReplaceWorld(new NativeWorldReplication { Record = s.World.Record }); break;
                    case "manager-object": s.Runner.ReplaceManager(new SpawnManager(s.Session, s.Origin, s.Bridge, new UniAircraft())); break;
                    case "flight-object": FlightGame.Instance = new FlightGame(); break;
                    case "match": s.Session.MatchId++; break;
                    case "life": s.Session.Player.LifeId++; break;
                    case "lobby": s.Session.StateMachine.CurrentState = GameState.Lobby; break;
                    case "death": s.Session.Player.Alive = false; break;
                    case "epoch": s.Session.Player.LoadoutEpoch++; break;
                    case "native-player": s.Flight.PlayerAircraft = new UniAircraft(); break;
                }
                s.World.Restored = true; Time.frameCount++; s.Runner.Tick(); Check.Frozen(a);
                Check.True(input.IsInputBlockedFromGame, "stale continuation cannot unblock original input");
                Check.Equal(0, s.Flight.Attachments, "stale continuation never attaches");
            });
        }
        Add("timeout before allocation is bounded and fails closed", () => {
            var s = new Scenario(); s.Request(); Time.realtimeSinceStartup += 16; s.Runner.Tick(); s.Runner.Tick();
            Check.True(s.Runner.Failed, "timeout failed"); Check.Equal(0, Boundary.Allocations.Count, "no allocation after timeout");
            Check.Equal(1, s.Connection.Failures, "one failure report"); Check.True(s.Flight.PlayerInput.IsInputBlockedFromGame, "input remains blocked");
        });
        Add("timeout after commit keeps candidate disabled for teardown owner", () => {
            var s = new Scenario(); var a = s.Create(); Time.realtimeSinceStartup += 16; s.Runner.Tick();
            Check.True(s.Runner.Failed, "timeout failed"); Check.False(a.Dead, "committed candidate belongs to teardown"); Check.Frozen(a);
        });
        Add("discard respects current and dead-husk allocation ownership", () => {
            var s = new Scenario(); var repair = s.Prepare(); var candidate = new UniAircraft(); repair.Aircraft = candidate;
            s.Manager.Bind(candidate); s.Manager.DiscardUncommittedLocalAircraftRepair(repair); Check.False(candidate.Dead, "current root retained");
            s.Manager.Bind(s.Old); s.Manager.SetDeadHusk(candidate); s.Manager.DiscardUncommittedLocalAircraftRepair(repair); Check.False(candidate.Dead, "dead husk retained");
            s.Manager.SetDeadHusk(null); s.Manager.DiscardUncommittedLocalAircraftRepair(repair);
            Check.True(candidate.NativeObject.DestroyScheduled, "unowned factory candidate scheduled for discard");
            Check.False(candidate.Dead, "discard is deferred"); Boundary.EndFrame(); Check.True(candidate.Dead, "unowned factory candidate discarded");
            s.Manager.DiscardUncommittedLocalAircraftRepair(repair); Check.Equal(1, Boundary.Destructions.Count, "idempotent discard");
        });
        Add("disposed manager rejects native reference ownership", () => {
            var s = new Scenario(); s.Manager.MarkDisposed(); Check.False(s.Runner.Request(s.World.Record, s.Old), "disposed owner rejected");
        });
    }
    public static int Main()
    {
        Register(); int failed = 0;
        Console.WriteLine("Boundary: exact production repair/factory/runner and codecs; explicit engine/session/world-readback doubles. No native game execution.");
        foreach (var item in Cases) {
            int before = Check.Assertions;
            try { item.Test(); Console.WriteLine($"PASS {item.Name} ({Check.Assertions - before} checks)"); }
            catch (Exception ex) { failed++; Console.WriteLine($"FAIL {item.Name}: {ex.GetType().Name}: {ex.Message}"); Console.WriteLine(ex.StackTrace); }
        }
        Console.WriteLine($"RESULT cases={Cases.Count} passed={Cases.Count - failed} failed={failed} assertions={Check.Assertions}");
        return failed == 0 ? 0 : 1;
    }
}
#endif
