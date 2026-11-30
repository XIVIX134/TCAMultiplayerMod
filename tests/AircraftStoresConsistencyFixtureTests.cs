// Compiles unmodified production stores/ammo methods with bounded native
// boundaries. The script records every extracted source/hash. No game runs.
#if AIRCRAFT_STORES_FIXTURE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Falcon;
using Falcon.Stores;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using Falcon.Weapons;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using UnityEngine;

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
        public Component Owner; public bool activeInHierarchy = true;
        public Transform transform => Owner.transform;
    }
    public class Component : Object
    {
        private GameObject _object;
        public readonly Transform transform = new Transform();
        public GameObject gameObject
        {
            get { if (Dead) throw new InvalidOperationException("fake-null wrapper dereferenced"); return _object ?? (_object = new GameObject { Owner = this }); }
        }
    }
}
namespace HarmonyLib
{
    public static class AccessTools
    {
        public static FieldInfo Field(Type t, string name) => t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    }
}
namespace Falcon.Targeting { public class Target : Component { } public class CountermeasureLauncher { public int Flares, Chaff; } }
namespace TCAMultiplayer.Combat
{
    internal static class RadarSyncSystem
    {
        // Radar has its own complete production-method fixture.
        internal static bool NativeRadarMatches(object radar, object owner, object target, bool active) => true;
    }
}
namespace Falcon.Stores
{
    public class StoreData { public string Name; }
    public class Store : Component { public StoreData Data; }
    public class Munition : Store { public bool IsLaunched, IsJettisoned, HasExploded; }
    public class Loadout { public string Name = "fixture"; public Action<StoresManagement> Build; }
    public class StoresManagement : Component
    {
        public UniAircraft Own;
        public string LastLoadoutName = "fixture";
        public SortedDictionary<int, Launcher> StationToLaunchers = new SortedDictionary<int, Launcher>();
        public SortedDictionary<int, List<Store>> StationToSpawnedStore = new SortedDictionary<int, List<Store>>();
        public int Loads; public bool FailAfterRefill;
        public void LoadLoadout(string name) => LoadLoadout(GameDataLoadouts.GetByAircraftAndName("fixture", name));
        public void LoadLoadout(Loadout definition)
        {
            Loads++;
            // Exact native failure boundary: unload dereferences queued stores
            // and launchers, then load refills all ammunition and fuel.
            foreach (var list in StationToSpawnedStore.Values) foreach (var store in list) { var ignored = store.gameObject; }
            foreach (var launcher in StationToLaunchers.Values) launcher.CheckUnload();
            StationToLaunchers.Clear(); StationToSpawnedStore.Clear();
            Own.Fuel.CurrentFuelWeightKg = 100;
            Own.Fuel.ExternalTanks.Clear(); Own.Fuel.ExternalTanks.Add(new UniFuelTank { MaxFuelWeightKg = 50, CurrentFuelWeightKg = 50 });
            Own.FireControl.Gun.Ammo = 300; Own.Countermeasures.Flares = 150; Own.Countermeasures.Chaff = 30;
            if (FailAfterRefill) throw new InvalidOperationException("injected load completion failure");
            definition.Build(this); LastLoadoutName = definition.Name; Own.FireControl.ResetWeapons();
        }
        public void AddStation(int station, int count, string type = "AIM")
        {
            var launcher = new Launcher { StationNumber = station, FireOrder = station, LoadedWeaponName = type };
            var stores = new List<Store>();
            for (int i = 0; i < count; i++)
            {
                var weapon = new Munition { Data = new StoreData { Name = type } };
                weapon.transform.Parent = Own.transform; stores.Add(weapon); launcher.Add(weapon);
            }
            StationToLaunchers[station] = launcher; StationToSpawnedStore[station] = stores;
        }
        public void RemoveStoreFromStation(Store store)
        { foreach (var list in StationToSpawnedStore.Values) if (list.Remove(store)) break; }
    }
}
namespace Falcon.Weapons
{
    public class Gun2 { public int Ammo; }
    public class Launcher
    {
        private readonly Queue<Munition> Weapons = new Queue<Munition>();
        public int StationNumber, FireOrder; public bool Orphaned; public GameObject Model;
        public string LoadedWeaponName;
        public int LoadedWeaponCount => Weapons.Count;
        public bool GetIsOrphaned() => Orphaned;
        public Munition PeekNextWeapon() => Weapons.Count == 0 ? null : Weapons.Peek();
        public Munition ReleaseNextWeapon() => Weapons.Count == 0 ? null : Weapons.Dequeue();
        public void Add(Munition weapon) => Weapons.Enqueue(weapon);
        public void CheckUnload() { foreach (var weapon in Weapons) { var ignored = weapon.gameObject; } }
    }
}
namespace Falcon.Vehicles
{
    public class WeaponGroup
    {
        public Queue<Launcher> Launchers = new Queue<Launcher>(); public string Name;
        public void AddLauncher(Launcher launcher) { Name = launcher.LoadedWeaponName; Launchers.Enqueue(launcher); }
    }
    public class FireControl : Component
    {
        public Gun2 Gun = new Gun2(); public StoresManagement Stores;
        private readonly List<WeaponGroup> weaponGroups = new List<WeaponGroup>();
        private int selectedGroupIndex;
        public IEnumerable<WeaponGroup> GetAllWeaponGroups() => weaponGroups;
        public void Select(int index) => selectedGroupIndex = index;
        public string Selected => selectedGroupIndex >= 0 && selectedGroupIndex < weaponGroups.Count ? weaponGroups[selectedGroupIndex].Name : null;
        public void ResetWeapons()
        {
            weaponGroups.Clear(); selectedGroupIndex = 0;
            foreach (var l in Stores.StationToLaunchers.Values)
            {
                var g = weaponGroups.FirstOrDefault(x => x.Name == l.LoadedWeaponName);
                if (g == null) { g = new WeaponGroup(); weaponGroups.Add(g); }
                g.AddLauncher(l);
            }
        }
    }
}
namespace Falcon.UniversalAircraft
{
    public class UniFuelTank
    {
        public float CurrentFuelWeightKg, MaxFuelWeightKg;
        public List<UniFuelTank> ExternalTanks = new List<UniFuelTank>();
    }
    public class UniAircraft : Component
    {
        public object Radar; public Falcon.Targeting.Target Target;
        public StoresManagement Stores; public FireControl FireControl = new FireControl();
        public UniFuelTank Fuel = new UniFuelTank(); public StoreData Data = new StoreData { Name = "fixture" };
        public Falcon.Targeting.CountermeasureLauncher Countermeasures = new Falcon.Targeting.CountermeasureLauncher();
    }
}
namespace Falcon
{
    public static class GameDataLoadouts
    {
        public static Loadout Definition;
        public static Loadout GetByAircraftAndName(string aircraft, string loadout) => Definition;
    }
}
namespace TCAMultiplayer.Protocol
{
    internal sealed class WorldActorState
    {
        internal uint LoadoutEpoch = 3; internal bool BeltOnlyEpoch; internal string Loadout = "fixture";
        internal WorldStoreSlot[] Stores; internal int GunAmmo = 37, Flares = 11, Chaff = 7;
        internal ulong RadarTarget; internal bool RadarActive;
        internal uint GunInputSequence, CountermeasureInputSequence, ReleaseInputSequence;
    }
    internal sealed class WorldStoreSlot { internal int Station, Count; internal string Type; }
    internal class WorldRecord { internal ulong Owner = 2; internal uint Life = 7; }
    internal class AmmoBeltRearmRequest { internal bool BeltOnly; internal string Loadout; }
}
namespace TCAMultiplayer.Sync
{
    internal class FixturePlayer { internal uint LifeId = 7, LoadoutEpoch = 3; }
    internal class FixtureSession
    {
        internal ulong LocalPeerId = 2;
        internal bool IsHost;
        internal readonly FixturePlayer Player = new FixturePlayer();
        internal FixturePlayer GetPlayer(ulong peer) => Player;
        internal FixturePlayer GetLocalPlayer() => Player;
    }
    internal class FixtureInputs { internal double HostTime = 100; }
    internal class FixtureRemotes { internal void RemovePeerForLife(ulong peer, uint life) => throw new InvalidOperationException("unexpected structural recovery boundary"); }
    internal class FixturePredictionState { internal uint Epoch; internal uint Request = 1; }
    internal class FixturePrediction { internal uint Life; internal FixturePredictionState State = new FixturePredictionState(); internal bool Flare; }
    internal sealed partial class NativeWorldReplication
    {
        private sealed class View { internal WorldRecord Record = new WorldRecord(); internal Component Native; internal uint NativeLoadoutEpoch; }
        private readonly FixtureSession _session = new FixtureSession();
        private readonly FixtureInputs _inputs = new FixtureInputs();
        private readonly FixtureRemotes _remotes = new FixtureRemotes();
        private readonly Dictionary<uint, FixturePrediction> _predictedMunitions = new Dictionary<uint, FixturePrediction>();
        private readonly Dictionary<uint, FixturePrediction> _predictedBullets = new Dictionary<uint, FixturePrediction>();
        private readonly Dictionary<uint, FixturePrediction> _predictedCountermeasures = new Dictionary<uint, FixturePrediction>();
        private uint _pendingRearm;
        private string Scope = "fixture", _pendingRearmScope;
        private uint _pendingRearmLife, _pendingRearmEpoch;
        private AmmoBeltRearmRequest _pendingRearmOperation;
        private AmmoBeltRearmRequest _queuedRearm;
        private string _queuedRearmScope;
        private uint _queuedRearmLife;
        private double _rearmRequestedAt;
        internal Func<bool> LocalLoadoutEditing;
        // Structural recovery, radar and belts are explicit external boundaries.
        // Their full adapters execute in their dedicated fixtures, not here.
        private static bool HasRequiredAircraftStructure(WorldRecord record, WorldActorState state, UniAircraft aircraft) => true;
        private Action<WorldRecord, UniAircraft> RebuildLivingLocalAircraft = (record, aircraft) => { throw new InvalidOperationException("unexpected structural recovery boundary"); };
        private static bool IsCanonicalTargetTerminal(ulong target) => false;
        private bool HasPendingMunitionRelease => _predictedMunitions.Count > 0;
        internal bool CoverageSatisfied = true;
        private bool IsAircraftInputCoverageSatisfied(ulong peer, WorldActorState state) => CoverageSatisfied;
        private static bool InputSequenceCovered(uint request, uint covered)
            => request != 0 && covered != 0 && unchecked((int)(covered - request)) >= 0;
        private static bool DeferNativeApplication(View view) => false;
        private static void MarkNativeMismatch(View view) { }
        private readonly View _view = new View();
        private Func<ulong, Falcon.Targeting.Target, bool, bool> RadarState = (peer, target, active) => true;
        private Falcon.Targeting.Target ResolveTarget(ulong id) => null;
        private bool ApplyAmmoBelt(ulong peer, WorldActorState state) => true;
        private bool AmmoBeltMatches(ulong peer, WorldActorState state) => true;
        private static void ApplyOnlineAmmoLimits(UniAircraft aircraft) { }
        private static ref int FlareAmmo(Falcon.Targeting.CountermeasureLauncher launcher) => ref launcher.Flares;
        private static ref int ChaffAmmo(Falcon.Targeting.CountermeasureLauncher launcher) => ref launcher.Chaff;
        private UniAircraft GetPlayerAircraft(ulong peer) => Aircraft;
        internal readonly UniAircraft Aircraft = new UniAircraft();
        internal WorldActorState State = new WorldActorState { Stores = new[] { new WorldStoreSlot { Station = 1, Type = "AIM", Count = 1 } } };
        internal NativeWorldReplication()
        {
            Aircraft.Stores = new StoresManagement { Own = Aircraft }; Aircraft.FireControl.Stores = Aircraft.Stores;
            Aircraft.Stores.AddStation(1, 1); Aircraft.FireControl.ResetWeapons();
            Aircraft.FireControl.Gun.Ammo = 37; Aircraft.Countermeasures.Flares = 11; Aircraft.Countermeasures.Chaff = 7;
            Aircraft.Fuel.CurrentFuelWeightKg = 23;
            Aircraft.Fuel.ExternalTanks.Add(new UniFuelTank { MaxFuelWeightKg = 50, CurrentFuelWeightKg = 13 });
            _view.Native = Aircraft;
            GameDataLoadouts.Definition = new Loadout { Build = stores => stores.AddStation(1, 2) };
        }
        internal bool RepairStores(bool newEpoch = false)
        {
            var method = typeof(NativeWorldReplication).GetMethod("ApplyStores", BindingFlags.Instance | BindingFlags.NonPublic);
            return (bool)method.Invoke(this, method.GetParameters().Length == 3
                ? new object[] { 2UL, State, newEpoch } : new object[] { 2UL, State, newEpoch, _view });
        }
        internal void Budget() => ApplyAmmo(2, State);
        internal bool Systems(bool newEpoch = false)
        {
            var method = typeof(NativeWorldReplication).GetMethod("EnsureAircraftSystems", BindingFlags.Instance | BindingFlags.NonPublic);
            if (method != null) return (bool)method.Invoke(this, new object[] { _view, State, newEpoch });
            // Historical before-source has no combined verification method.
            // Invoke its actual stores/ammo methods; never synthesize verification.
            bool stores = RepairStores(newEpoch); Budget(); return stores;
        }
        internal void Pending(string kind, uint life, uint epoch)
        {
            var prediction = new FixturePrediction { Life = life, State = new FixturePredictionState { Epoch = epoch }, Flare = kind == "flare" };
            if (kind == "bullet") _predictedBullets[1] = prediction;
            else if (kind == "store") _predictedMunitions[1] = prediction;
            else _predictedCountermeasures[1] = prediction;
        }
        internal void SetPendingRearm()
        {
            _pendingRearm = 1; _pendingRearmScope = Scope; _pendingRearmLife = _session.Player.LifeId;
            _pendingRearmEpoch = _session.Player.LoadoutEpoch; _rearmRequestedAt = _inputs.HostTime;
            _pendingRearmOperation = new AmmoBeltRearmRequest { Loadout = Aircraft.Stores.LastLoadoutName };
        }
        internal void SelectNativeClean()
        {
            // Selecting the native menu must not replace the catalog definition
            // for the old canonical name. An old audit must be able to exhibit
            // the real failure: loading that previous definition over Clean.
            Aircraft.Stores.LoadLoadout(new Loadout { Name = "Clean", Build = stores => { } });
        }
        internal void CanonicalClean(uint epoch)
        {
            State.Loadout = "Clean"; State.Stores = Array.Empty<WorldStoreSlot>();
            State.LoadoutEpoch = epoch; _session.Player.LoadoutEpoch = epoch;
            GameDataLoadouts.Definition = new Loadout { Name = "Clean", Build = stores => { } };
        }
        internal void SetPeerRole(bool host, bool local)
        { _session.IsHost = host; _session.LocalPeerId = local ? 2UL : 9UL; }
        internal void AlreadyRearmedOwner()
        {
            _pendingRearm = 1; _pendingRearmScope = Scope; _pendingRearmLife = 7; _pendingRearmEpoch = 2;
            _pendingRearmOperation = new AmmoBeltRearmRequest { Loadout = State.Loadout };
        }
        internal void QueueRearm()
        { _queuedRearm = new AmmoBeltRearmRequest { Loadout = "next choice" }; _queuedRearmScope = Scope; _queuedRearmLife = 7; }
    }
}
public static class AircraftStoresConsistencyFixtureTests
{
    private static void Require(bool condition, string reason) { if (!condition) throw new InvalidOperationException(reason); }
    private static void ConsumedBudget(NativeWorldReplication r)
    {
        Require(r.Aircraft.Fuel.CurrentFuelWeightKg == 23 && r.Aircraft.Fuel.ExternalTanks[0].CurrentFuelWeightKg == 13, "name-only repair refilled fuel");
        Require(r.Aircraft.FireControl.Gun.Ammo == 37 && r.Aircraft.Countermeasures.Flares == 11 && r.Aircraft.Countermeasures.Chaff == 7, "name-only repair refilled consumed ammo");
    }
    private static void Observe(string phase, NativeWorldReplication r, bool result)
        => Console.WriteLine($"MEASURE {phase} result={result} native={r.Aircraft.Stores.LastLoadoutName} canonical={r.State.Loadout} loads={r.Aircraft.Stores.Loads} stations={r.Aircraft.Stores.StationToLaunchers.Count} fuel={r.Aircraft.Fuel.CurrentFuelWeightKg} gun={r.Aircraft.FireControl.Gun.Ammo} CM={r.Aircraft.Countermeasures.Flares}/{r.Aircraft.Countermeasures.Chaff}");
    public static int Main(string[] args)
    {
        var tests = new Dictionary<string, Action> {
            ["UnchangedStoreShapeWrongLoadoutNameMustRepairOnce"] = () => {
                var r = new NativeWorldReplication(); r.Aircraft.Stores.LastLoadoutName = "AirSuperiority";
                bool repaired = r.RepairStores(); Observe("same-shape-name-drift", r, repaired);
                Require(repaired, "name-only repair incomplete");
                Require(r.Aircraft.Stores.LastLoadoutName == r.State.Loadout && r.Aircraft.Stores.Loads == 1, "matching store counts hid stale loadout name");
                ConsumedBudget(r);
                Require(r.Aircraft.Stores.StationToLaunchers[1].LoadedWeaponCount == 1, "name-only repair restored spent missile");
                for (int i = 0; i < 4; i++) Require(r.Systems(), "stable repaired state did not verify");
                Require(r.Aircraft.Stores.Loads == 1, "stable name-only repair reloaded again"); ConsumedBudget(r);
            },
            ["UnchangedEmptyCleanWithOldNameCannotVerifyWithoutRepair"] = () => {
                var r = new NativeWorldReplication(); r.CanonicalClean(3);
                r.Aircraft.Stores.StationToLaunchers.Clear(); r.Aircraft.Stores.StationToSpawnedStore.Clear(); r.Aircraft.FireControl.ResetWeapons();
                r.Aircraft.Stores.LastLoadoutName = "AirSuperiority";
                bool repaired = r.Systems(); Observe("empty-Clean-name-drift", r, repaired);
                Require(repaired, "empty Clean name repair incomplete");
                Require(r.Aircraft.Stores.LastLoadoutName == "Clean" && r.Aircraft.Stores.Loads == 1, "empty stores falsely verified with AirSuperiority metadata");
                Require(r.Aircraft.Stores.StationToLaunchers.Count == 0, "Clean repair gained stores"); ConsumedBudget(r);
            },
            ["LoadoutNameComparisonIsExact"] = () => {
                var r = new NativeWorldReplication(); r.Aircraft.Stores.LastLoadoutName = "FIXTURE";
                Require(r.RepairStores() && r.Aircraft.Stores.LastLoadoutName == "fixture" && r.Aircraft.Stores.Loads == 1, "case-only mismatch bypassed exact catalog identity");
                ConsumedBudget(r);
            },
            ["WrongCatalogNameRemainsUnverifiedAfterNativeLoad"] = () => {
                var r = new NativeWorldReplication(); r.Aircraft.Stores.LastLoadoutName = "AirSuperiority";
                GameDataLoadouts.Definition.Name = "wrong catalog result";
                Require(!r.RepairStores(), "native load completion was mistaken for matching loadout identity");
                ConsumedBudget(r);
            },
            ["IncompleteLocalDialogDefersSameEpochWithoutRewritingChoice"] = () => {
                foreach (bool systems in new[] { false, true }) {
                    var r = new NativeWorldReplication(); r.SelectNativeClean(); r.LocalLoadoutEditing = () => true;
                    bool completed = systems ? r.Systems() : r.RepairStores(); Observe("incomplete-dialog-same-epoch-systems=" + systems, r, completed);
                    Require(!completed, "unfinished native menu claimed application completion");
                    Require(r.Aircraft.Stores.LastLoadoutName == "Clean" && r.Aircraft.Stores.StationToLaunchers.Count == 0 && r.Aircraft.Stores.Loads == 1, "old snapshot rewrote in-dialog Clean choice");
                    Require(r.Aircraft.FireControl.Gun.Ammo == 300 && r.Aircraft.Fuel.CurrentFuelWeightKg == 100, "audit changed unfinished native choice budget");
                }
            },
            ["IncompleteLocalDialogDefersEvenNewEpochWithoutRewritingChoice"] = () => {
                foreach (bool systems in new[] { false, true }) {
                    var r = new NativeWorldReplication(); r.SelectNativeClean(); r.LocalLoadoutEditing = () => true;
                    bool completed = systems ? r.Systems(true) : r.RepairStores(true); Observe("incomplete-dialog-new-epoch-systems=" + systems, r, completed);
                    Require(!completed, "new epoch bypassed unfinished native menu");
                    Require(r.Aircraft.Stores.LastLoadoutName == "Clean" && r.Aircraft.Stores.Loads == 1 && r.Aircraft.Stores.StationToLaunchers.Count == 0, "new epoch overwrote in-dialog selection");
                }
            },
            ["IncompleteHostLocalDialogAlsoDefersStoresAndSystems"] = () => {
                foreach (bool systems in new[] { false, true }) {
                    var r = new NativeWorldReplication(); r.SetPeerRole(true, true); r.SelectNativeClean(); r.LocalLoadoutEditing = () => true;
                    Require(!(systems ? r.Systems(true) : r.RepairStores(true)), "host local native menu bypassed explicit editing guard");
                    Require(r.Aircraft.Stores.LastLoadoutName == "Clean" && r.Aircraft.Stores.Loads == 1, "host dialog choice overwritten");
                }
            },
            ["LocalDialogGuardDoesNotBlockRemoteReplicaRepair"] = () => {
                var r = new NativeWorldReplication(); r.SetPeerRole(false, false); r.LocalLoadoutEditing = () => true;
                r.Aircraft.Stores.StationToLaunchers.Clear();
                Require(r.Systems() && r.Aircraft.Stores.StationToLaunchers[1].LoadedWeaponCount == 1, "local dialog suppressed unrelated remote repair"); ConsumedBudget(r);
            },
            ["ClosedDialogWithoutPendingRequestPermitsCanonicalRepair"] = () => {
                var r = new NativeWorldReplication(); bool editing = true; r.LocalLoadoutEditing = () => editing;
                r.Aircraft.Stores.LastLoadoutName = "AirSuperiority";
                Require(!r.Systems() && r.Aircraft.Stores.Loads == 0, "open dialog allowed rewrite");
                editing = false; Require(r.Systems() && r.Aircraft.Stores.LastLoadoutName == r.State.Loadout, "closed menu permanently blocked repair"); ConsumedBudget(r);
            },
            ["ClosedCompletedDialogDefersOldActorUntilAckThenNeverRearmsTwice"] = () => {
                var r = new NativeWorldReplication(); bool editing = true; r.LocalLoadoutEditing = () => editing; r.SelectNativeClean();
                Require(!r.Systems(true), "unfinished selection verified before close");
                editing = false; r.SetPendingRearm();
                Require(!r.Systems() && !r.RepairStores(), "old actor overwrote completed native selection awaiting ack");
                r.CanonicalClean(4); r.Aircraft.Fuel.CurrentFuelWeightKg = 91; r.Aircraft.Fuel.ExternalTanks[0].CurrentFuelWeightKg = 41;
                r.State.GunAmmo = 299; r.State.Flares = 149; r.State.Chaff = 29;
                Require(r.Systems(true), "accepted epoch did not release rearm deferral");
                for (int i = 0; i < 4; i++) Require(r.Systems(true), "duplicate accepted epoch failed");
                Require(r.Aircraft.Stores.Loads == 1 && r.Aircraft.Stores.LastLoadoutName == "Clean" && r.Aircraft.Stores.StationToLaunchers.Count == 0, "ack or repeated actor executed native rearm again");
                Require(r.Aircraft.Fuel.CurrentFuelWeightKg == 91 && r.Aircraft.Fuel.ExternalTanks[0].CurrentFuelWeightKg == 41, "ack refilled fuel burned after native completion");
                Require(r.Aircraft.FireControl.Gun.Ammo == 299 && r.Aircraft.Countermeasures.Flares == 149 && r.Aircraft.Countermeasures.Chaff == 29, "ack lost consumed canonical budget");
            },
            ["DeadQueuedWeaponCannotPassEqualCountCheck"] = () => {
                var r = new NativeWorldReplication(); r.Aircraft.Stores.StationToLaunchers[1].PeekNextWeapon().Dead = true;
                Require(r.RepairStores(), "safe dead-wrapper repair did not complete");
                Require(r.Aircraft.Stores.StationToLaunchers[1].PeekNextWeapon() != null, "dead queued weapon accepted as live");
                Require(r.Aircraft.Stores.Loads == 1, "unexpected reload count");
            },
            ["MissingFireControlMembershipRepairsWithoutReload"] = () => {
                var r = new NativeWorldReplication(); var g = r.Aircraft.FireControl.GetAllWeaponGroups().Single(); g.Launchers.Clear();
                Require(r.RepairStores() && g.Launchers.Count == 1, "usable weapon queue stayed empty");
                Require(r.Aircraft.Stores.Loads == 0, "membership-only repair reloaded stores");
            },
            ["MissingStationAfterNativeLoadCannotVerify"] = () => {
                var r = new NativeWorldReplication(); r.Aircraft.Stores.StationToLaunchers.Clear();
                GameDataLoadouts.Definition.Build = stores => { };
                Require(!r.RepairStores(), "incomplete rebuild accepted without reverse station check");
                Require(r.Aircraft.FireControl.Gun.Ammo == 37, "incomplete rebuild granted free ammo");
            },
            ["FailureAfterNativeRefillRestoresFuelAndConsumedAmmo"] = () => {
                var r = new NativeWorldReplication(); r.Aircraft.Stores.StationToLaunchers.Clear(); r.Aircraft.Stores.FailAfterRefill = true;
                try { r.RepairStores(); } catch (TargetInvocationException) { }
                Require(r.Aircraft.Fuel.CurrentFuelWeightKg == 23 && r.Aircraft.Fuel.ExternalTanks[0].CurrentFuelWeightKg == 13, "failed rebuild refilled fuel");
                Require(r.Aircraft.FireControl.Gun.Ammo == 37 && r.Aircraft.Countermeasures.Flares == 11 && r.Aircraft.Countermeasures.Chaff == 7, "failed rebuild refilled ammunition");
            },
            ["SameEpochRebuildPreservesFuelAndConsumedBudgets"] = () => {
                var r = new NativeWorldReplication(); r.Aircraft.Stores.StationToLaunchers.Clear();
                Require(r.RepairStores(), "rebuild failed"); r.Budget();
                Require(r.Aircraft.Fuel.CurrentFuelWeightKg == 23 && r.Aircraft.Fuel.ExternalTanks[0].CurrentFuelWeightKg == 13, "repair refueled");
                Require(r.Aircraft.FireControl.Gun.Ammo == 37 && r.Aircraft.Countermeasures.Flares == 11, "repair refilled ammunition");
                Require(r.Aircraft.Stores.StationToLaunchers[1].LoadedWeaponCount == 1, "consumed store restored");
            },
            ["RepeatedHealthyCheckDoesNotReloadOrChangeSelection"] = () => {
                var r = new NativeWorldReplication(); for (int i = 0; i < 5; i++) Require(r.RepairStores(), "healthy check failed");
                Require(r.Aircraft.Stores.Loads == 0 && r.Aircraft.FireControl.Selected == "AIM", "healthy check changed selection/loadout");
            },
            ["OldEpochPredictionsCannotConsumeRearmedAmmo"] = () => {
                var r = new NativeWorldReplication(); r.Pending("bullet", 7, 2); r.Pending("flare", 7, 2); r.Budget();
                Require(r.Aircraft.FireControl.Gun.Ammo == 37 && r.Aircraft.Countermeasures.Flares == 11, "old epoch deducted from new budget");
            },
            ["OldLifePredictionsCannotConsumeNewLifeAmmo"] = () => {
                var r = new NativeWorldReplication(); r.Pending("bullet", 6, 3); r.Pending("chaff", 6, 3); r.Budget();
                Require(r.Aircraft.FireControl.Gun.Ammo == 37 && r.Aircraft.Countermeasures.Chaff == 7, "old life deducted from new budget");
            },
            ["CurrentPredictionsStillReduceExpectedBudget"] = () => {
                var r = new NativeWorldReplication(); r.Pending("bullet", 7, 3); r.Pending("flare", 7, 3); r.Budget();
                Require(r.Aircraft.FireControl.Gun.Ammo == 36 && r.Aircraft.Countermeasures.Flares == 10, "current predictions lost their budget");
            },
            ["PendingRearmCannotClaimNativeCompletion"] = () => {
                var r = new NativeWorldReplication(); r.SetPendingRearm(); Require(!r.Systems(), "pending rearm stamped verified");
            },
            ["PendingReleaseCannotClaimNativeCompletion"] = () => {
                var r = new NativeWorldReplication(); r.Pending("store", 7, 3); Require(!r.Systems(), "pending release stamped verified");
            },
            ["MissingRequiredAmmoComponentCannotVerify"] = () => {
                var r = new NativeWorldReplication(); r.Aircraft.Countermeasures = null; Require(!r.Systems(), "missing CM component stamped verified");
            },
            ["ConsumedSurplusCanTrimWithoutReload"] = () => {
                var r = new NativeWorldReplication(); r.Aircraft.Stores.AddStation(1, 2); r.Aircraft.FireControl.ResetWeapons();
                Require(r.RepairStores(), "trim failed"); Require(r.Aircraft.Stores.Loads == 0, "trim reloaded aircraft");
                Require(r.Aircraft.Stores.StationToLaunchers[1].LoadedWeaponCount == 1, "surplus store survived");
            },
            ["ForeignAttachedObjectIsNeverBlindlyDestroyed"] = () => {
                var r = new NativeWorldReplication(); var weapon = r.Aircraft.Stores.StationToLaunchers[1].PeekNextWeapon();
                weapon.transform.Parent = new Transform();
                Require(!r.RepairStores() && !weapon.Dead && r.Aircraft.Stores.Loads == 0, "foreign weapon accepted or destroyed");
            },
            ["ConfirmedPredictionCoveredByActorIsNotDeductedTwice"] = () => {
                var r = new NativeWorldReplication(); r.Pending("bullet", 7, 3); r.Pending("flare", 7, 3);
                r.State.GunInputSequence = r.State.CountermeasureInputSequence = 1; r.Budget();
                Require(r.Aircraft.FireControl.Gun.Ammo == 37 && r.Aircraft.Countermeasures.Flares == 11, "covered prediction deducted twice");
            },
            ["ConfirmationBeforeActorCannotRefillOrVerifyOldBudget"] = () => {
                var r = new NativeWorldReplication(); r.CoverageSatisfied = false;
                r.Aircraft.FireControl.Gun.Ammo = 36; r.Budget();
                Require(r.Aircraft.FireControl.Gun.Ammo == 36 && !r.Systems(), "stale actor refilled after confirmed projectile");
                r.CoverageSatisfied = true; r.State.GunAmmo = 36;
                Require(r.Systems() && r.Aircraft.FireControl.Gun.Ammo == 36, "covering actor did not finish application");
            },
            ["FullRearmFuelSideEffectIsConsumedOnceAcrossFacetRetries"] = () => {
                var r = new NativeWorldReplication();
                Require(r.RepairStores(true), "full rearm failed");
                Require(r.Aircraft.Fuel.CurrentFuelWeightKg == 100, "full rearm did not refuel");
                r.Aircraft.Fuel.CurrentFuelWeightKg = 91;
                Require(r.RepairStores(true), "repeat after other-facet deferral failed");
                Require(r.Aircraft.Stores.Loads == 1 && r.Aircraft.Fuel.CurrentFuelWeightKg == 91, "same epoch refueled twice");
            },
            ["BeltOnlyEpochNeverAuthorizesFuelOrStoreRefill"] = () => {
                var r = new NativeWorldReplication(); r.State.BeltOnlyEpoch = true;
                Require(r.RepairStores(true), "belt-only application failed");
                Require(r.Aircraft.Stores.Loads == 0 && r.Aircraft.Fuel.CurrentFuelWeightKg == 23, "belt epoch refilled stores/fuel");
            },
            ["AcceptedOwnerNativeRearmDoesNotRefillFuelTwice"] = () => {
                var r = new NativeWorldReplication(); r.AlreadyRearmedOwner(); r.Aircraft.Fuel.CurrentFuelWeightKg = 91;
                Require(r.RepairStores(true), "owner rearm response failed");
                Require(r.Aircraft.Stores.Loads == 0 && r.Aircraft.Fuel.CurrentFuelWeightKg == 91, "owner was refilled again after native rearm completion");
            },
            ["QueuedNativeRearmRemainsDeferredWithoutOverwritingItsStores"] = () => {
                var r = new NativeWorldReplication(); r.QueueRearm(); r.Aircraft.Stores.AddStation(1, 2);
                Require(!r.Systems() && r.Aircraft.Stores.StationToLaunchers[1].LoadedWeaponCount == 2, "queued native operation was overwritten");
            },
            ["RebuildPreservesSelectedWeaponAndValidStationQueueOrder"] = () => {
                var r = new NativeWorldReplication(); r.Aircraft.Stores.AddStation(2, 1); r.Aircraft.Stores.AddStation(3, 1, "BOMB");
                r.Aircraft.FireControl.ResetWeapons(); r.Aircraft.FireControl.Select(1);
                var group = r.Aircraft.FireControl.GetAllWeaponGroups().First();
                group.Launchers.Enqueue(group.Launchers.Dequeue());
                r.State.Stores = new[] { new WorldStoreSlot { Station = 1, Count = 1, Type = "AIM" }, new WorldStoreSlot { Station = 2, Count = 1, Type = "AIM" }, new WorldStoreSlot { Station = 3, Count = 1, Type = "BOMB" } };
                r.Aircraft.Stores.StationToLaunchers.Remove(3);
                GameDataLoadouts.Definition.Build = stores => { stores.AddStation(1, 2); stores.AddStation(2, 2); stores.AddStation(3, 2, "BOMB"); };
                Require(r.RepairStores(), "rebuild failed");
                Require(r.Aircraft.FireControl.Selected == "BOMB", "repair changed owner's weapon selection");
                Require(r.Aircraft.FireControl.GetAllWeaponGroups().First().Launchers.Select(l => l.StationNumber).SequenceEqual(new[] { 2, 1 }), "repair reordered valid launcher choices");
            }
        };
        var selected = tests.Where(test => args.Length == 0 || System.Text.RegularExpressions.Regex.IsMatch(test.Key, args[0])).ToArray();
        if (selected.Length == 0) { Console.WriteLine("No cases matched the requested pattern."); return 2; }
        int failed = 0;
        foreach (var test in selected)
        {
            try { test.Value(); Console.WriteLine("PASS " + test.Key); }
            catch (Exception error) { failed++; Console.WriteLine("FAIL " + test.Key + ": " + (error.InnerException?.Message ?? error.Message)); }
        }
        Console.WriteLine($"{selected.Length - failed} passed; {failed} failed; {selected.Length} cases. Native boundary doubled; no game execution.");
        return failed == 0 ? 0 : 1;
    }
}
#endif
