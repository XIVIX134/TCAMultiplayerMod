using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Falcon;
using Falcon.Game2.Arena2;
using Falcon.UniversalAircraft;
using Falcon.Factions;
using Falcon.Utilities;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using MultiplayerGameMode = TCAMultiplayer.Core.MultiplayerGameMode;
using LobbySpawnType = TCAMultiplayer.Core.LobbySpawnType;

namespace TCAMultiplayer.Game
{
    /// <summary>
    /// Manages LOCAL player aircraft spawning using direct game APIs.
    /// For remote aircraft, see <see cref="AircraftSpawner"/>.
    /// NO REFLECTION — uses GameDataAircraft.SpawnAircraft() directly.
    /// </summary>
    public class SpawnManager : IDisposable
    {
        private const string Tag = "SPAWN-MGR";
        private const string DefaultAircraftType = "F-16C";

        private static readonly Vector3 AirSpawnDefault = new Vector3(0f, 1000f, 0f);
        private static readonly Quaternion AirSpawnRotation = new Quaternion(0f, 0f, 0f, 1f);

        private readonly GameSession _session;
        private readonly AircraftSpawner _spawner;
        private readonly FloatingOriginService _originService;
        private readonly GameEventBridge _eventBridge;
        private readonly CampaignPvEManager _campaignPvE;
        private JFaction _localFaction; // lazy-initialized in EnsureLocalFaction()
        private object _factionMap;

        private UniAircraft _localAircraft;
        private UniAircraft _deadHusk; // previous life's airframe (lingers after ejection)
        private readonly List<Falcon.Vehicles.PilotProxy> _ejectedPilots = new List<Falcon.Vehicles.PilotProxy>();
        private (uint Match, uint Life) _localAircraftIdentity, _deadHuskIdentity;
        private (uint Match, uint Life) _notifiedLocalLoss;
        private bool _disposed;

        /// <summary>Fired after the local player's aircraft is spawned and configured.</summary>
        public event Action<UniAircraft> OnPlayerSpawned;

        /// <summary>Fired when the local player's aircraft is destroyed.</summary>
        public event Action OnPlayerDied;

        /// <summary>The local player's currently active aircraft, or null.</summary>
        public UniAircraft LocalAircraft => _localAircraft;

        internal UniAircraft GetLocalAircraftForLife(uint lifeId)
        {
            if (_disposed || lifeId == 0 || _session.GetLocalPlayer()?.LifeId != lifeId) return null;
            var identity = (_session.MatchId, lifeId);
            if (_localAircraftIdentity == identity && !ReferenceEquals(_localAircraft, null)) return _localAircraft;
            return _deadHuskIdentity == identity ? _deadHusk : null;
        }

        // Bound by PluginRunner to the existing world. A returning living pilot
        // must recreate that life, independently of the queued next selection.
        internal Func<WorldRecord> ReturningAircraftRecord { get; set; }
        internal Func<bool> UseCanonicalLossConfirmation { get; set; }

        // Continuity of the owner's flight, not another world/combat ledger. Fuel
        // is not on the wire; retain only the last observation of this exact root.
        private LocalAircraftContinuity _repairContinuity;
        private static readonly System.Reflection.FieldInfo RepairSelectedWeaponGroup =
            HarmonyLib.AccessTools.Field(typeof(Falcon.Vehicles.FireControl), "selectedGroupIndex");

        internal sealed class LocalAircraftContinuity
        {
            internal WorldScope Scope;
            internal ulong Actor;
            internal uint Life, Epoch;
            internal UniAircraft Root;
            internal GameObject NativeRoot;
            internal double X, Y, Z;
            internal Quaternion Rotation;
            internal Vector3 Velocity, AngularVelocity;
            internal Falcon.Controls.FlightInput FlightInput;
            internal bool Enabled, PilotBypassed, Kinematic, Collisions, ForceFrozen;
            internal bool GearDown, NavMode;
            internal string SelectedWeapon;
            internal readonly Dictionary<string, List<int>> LauncherOrder = new Dictionary<string, List<int>>();
            internal RigidbodyConstraints Constraints;
            internal float Fuel;
            internal readonly List<(float Capacity, float Fuel)> ExternalFuel = new List<(float, float)>();
        }

        internal sealed class LocalAircraftRepair
        {
            internal WorldRecord Record;
            internal UniAircraft ExpectedRoot, Aircraft;
            internal LocalAircraftContinuity Continuity;
            internal bool Committed, Completed;
        }

        // Called before every destructive factory step and on every continuation.
        // A newer version of this actor is allowed; a different epoch/life is not.
        internal static bool IsSameLifeRepairCurrent(GameSession session, WorldRecord requested,
            WorldRecord current, uint epoch)
        {
            if (session == null || requested == null || current == null || epoch == 0
                || session.RestoreAircraftOnJoin || session.StateMachine.CurrentState != GameState.InGame
                || !requested.Scope.IsValid || !requested.Scope.Equals(new WorldScope(session.SessionId, session.MatchId))
                || !current.Scope.Equals(requested.Scope) || requested.Id != current.Id
                || requested.Kind != WorldObjectKind.Aircraft || current.Kind != WorldObjectKind.Aircraft
                || current.Owner != session.LocalPeerId || requested.Owner != current.Owner
                || requested.Life != current.Life || ReplicatedWorld.Newer(requested.Version, current.Version)
                || string.IsNullOrWhiteSpace(current.Archetype) || current.Archetype != requested.Archetype) return false;
            var player = session.GetLocalPlayer();
            if (player == null || !player.IsConnected || player.IsJoiningMission || player.AwaitingFirstAircraft
                || player.ParticipatedMatch != requested.Scope.Match || player.LoadoutEpoch != epoch
                || !session.IsCurrentLiveLife(player.PeerId, requested.Life)) return false;
            var actor = WorldActorState.Deserialize(current.Payload);
            var original = WorldActorState.Deserialize(requested.Payload);
            return actor != null && original != null && original.Alive && actor.Alive
                && original.LoadoutEpoch == epoch && actor.LoadoutEpoch == epoch
                && original.Motion.PlayerId == player.PeerId && actor.Motion.PlayerId == player.PeerId;
        }

        internal bool OwnsLocalAircraftReference(WorldRecord record, UniAircraft expectedRoot)
            => !_disposed && record != null && record.Scope.Equals(new WorldScope(_session.SessionId, _session.MatchId))
                && _localAircraftIdentity == (record.Scope.Match, record.Life)
                && ReferenceEquals(_localAircraft, expectedRoot);

        internal void RememberLocalAircraftContinuity(WorldRecord record)
        {
            uint epoch = _session.GetLocalPlayer()?.LoadoutEpoch ?? 0;
            if (!IsSameLifeRepairCurrent(_session, record, record, epoch)
                || !OwnsLocalAircraftReference(record, _localAircraft) || _localAircraft == null
                || _localAircraft.Rigidbody == null || _localAircraft.Fuel == null) return;
            var aircraft = _localAircraft;
            var sample = _repairContinuity ?? (_repairContinuity = new LocalAircraftContinuity());
            if (!ReferenceEquals(sample.Root, aircraft) || !sample.Scope.Equals(record.Scope)
                || sample.Life != record.Life || sample.Epoch != epoch) sample.LauncherOrder.Clear();
            sample.Scope = record.Scope; sample.Actor = record.Id; sample.Life = record.Life; sample.Epoch = epoch;
            sample.Root = aircraft; sample.NativeRoot = aircraft.gameObject;
            _originService.LocalToAbsolute(aircraft.transform.position, out sample.X, out sample.Y, out sample.Z);
            sample.Rotation = aircraft.transform.rotation;
            sample.Velocity = aircraft.Rigidbody.velocity; sample.AngularVelocity = aircraft.Rigidbody.angularVelocity;
            sample.FlightInput = aircraft.FlightControls;
            sample.GearDown = aircraft.LandingGear?.IsGearLowered ?? false;
            sample.NavMode = aircraft.FireControl?.IsNavMode ?? true;
            if (aircraft.FireControl != null)
            {
                int selected = RepairSelectedWeaponGroup == null ? -1 : (int)RepairSelectedWeaponGroup.GetValue(aircraft.FireControl);
                int groupIndex = 0;
                sample.SelectedWeapon = null;
                foreach (var group in aircraft.FireControl.GetAllWeaponGroups())
                {
                    if (group == null) { groupIndex++; continue; }
                    if (groupIndex++ == selected) sample.SelectedWeapon = group.Name;
                    if (!sample.LauncherOrder.TryGetValue(group.Name, out var stations))
                        sample.LauncherOrder[group.Name] = stations = new List<int>();
                    stations.Clear();
                    foreach (var launcher in group.Launchers)
                        if (launcher != null) stations.Add(launcher.StationNumber);
                }
            }
            sample.Enabled = aircraft.enabled; sample.PilotBypassed = aircraft.IsPilotBypassed;
            sample.Kinematic = aircraft.Rigidbody.isKinematic; sample.Constraints = aircraft.Rigidbody.constraints;
            sample.Collisions = aircraft.Rigidbody.detectCollisions; sample.ForceFrozen = aircraft.ForceFrozen;
            sample.Fuel = aircraft.Fuel.CurrentFuelWeightKg;
            sample.ExternalFuel.Clear();
            foreach (var tank in aircraft.Fuel.ExternalTanks)
                sample.ExternalFuel.Add((tank.MaxFuelWeightKg, tank.CurrentFuelWeightKg));
        }

        internal bool TryPrepareLocalAircraftRepair(WorldRecord record, UniAircraft expectedRoot,
            out LocalAircraftRepair repair)
        {
            repair = null;
            uint epoch = _session.GetLocalPlayer()?.LoadoutEpoch ?? 0;
            if (!IsSameLifeRepairCurrent(_session, record, ReturningAircraftRecord?.Invoke(), epoch)
                || !OwnsLocalAircraftReference(record, expectedRoot)) return false;
            RememberLocalAircraftContinuity(record);
            var sample = _repairContinuity;
            if (sample == null || !sample.Scope.Equals(record.Scope) || sample.Actor != record.Id
                || sample.Life != record.Life || sample.Epoch != epoch || !ReferenceEquals(sample.Root, expectedRoot)
                || sample.FlightInput.IsEjecting || !FiniteRepairFuel(sample.Fuel)
                || sample.ExternalFuel.Any(tank => !FiniteRepairFuel(tank.Fuel) || !FiniteRepairFuel(tank.Capacity))) return false;
            // A vanished root has no current owner pose. Only the host's current
            // position is authoritative in that case; cached fuel still belongs to it.
            if (expectedRoot == null)
            {
                var motion = WorldActorState.Deserialize(record.Payload).Motion;
                sample.X = motion.PosX; sample.Y = motion.PosY; sample.Z = motion.PosZ;
                sample.Rotation = new Quaternion(motion.RotX, motion.RotY, motion.RotZ, motion.RotW);
                sample.Velocity = new Vector3(motion.VelX, motion.VelY, motion.VelZ);
                sample.AngularVelocity = new Vector3(motion.AngVelX, motion.AngVelY, motion.AngVelZ);
                sample.GearDown = motion.GearDown; sample.NavMode = motion.IsNavMode;
            }
            else
            {
                // A missing rigidbody can prevent a complete new sample while
                // its surviving transform still has the owner's actual pose.
                _originService.LocalToAbsolute(expectedRoot.transform.position, out sample.X, out sample.Y, out sample.Z);
                sample.Rotation = expectedRoot.transform.rotation;
            }
            repair = new LocalAircraftRepair { Record = record, ExpectedRoot = expectedRoot, Continuity = sample };
            return true;
        }

        internal bool HoldLocalAircraftForRepair(LocalAircraftRepair repair, Func<UniAircraft, bool> current)
        {
            if (repair == null || !current(repair.ExpectedRoot)
                || !OwnsLocalAircraftReference(repair.Record, repair.ExpectedRoot)) return false;
            if (repair.ExpectedRoot == null) return true;
            repair.ExpectedRoot.enabled = false;
            if (!current(repair.ExpectedRoot)) return false;
            if (repair.ExpectedRoot.Rigidbody != null)
            {
                repair.ExpectedRoot.Rigidbody.isKinematic = true;
                repair.ExpectedRoot.Rigidbody.detectCollisions = false;
            }
            return true;
        }

        // Explicit same-life factory. It deliberately bypasses airfield selection,
        // life grants, dead-husk cleanup and OnPlayerSpawned (a new-sortie event).
        internal bool CreateLocalAircraftRepair(LocalAircraftRepair repair, Func<UniAircraft, bool> current)
        {
            if (repair == null || repair.Committed || !current(repair.ExpectedRoot)
                || !OwnsLocalAircraftReference(repair.Record, repair.ExpectedRoot)) return false;
            try
            {
                EnsureLocalFaction();
                if (!current(repair.ExpectedRoot)) return false;
                var saved = repair.Continuity;
                // Air-start bypasses the native terrain/spawn-offset adjustment.
                // GameDataAircraft.SpawnAircraft allocates before initializing and
                // loses its reference if initialization throws. Use those same
                // verified native factory steps with explicit allocation ownership.
                var data = GameDataAircraft.GetByName(repair.Record.Archetype);
                var prefab = Resources.Load<UniAircraft>("Aircraft/_UnifiedAircraft");
                if (data == null || prefab == null || !current(repair.ExpectedRoot)) return false;
                var repairSpawnContext = new Api.TcampAircraftSpawnContext(
                    repair.Record.Owner,
                    repair.Record.Archetype,
                    isLocal: true,
                    isSameLifeRebuild: true,
                    lifeId: repair.Record.Life);
                UniAircraft notifiedRepairAircraft = null;
                Api.TcampApi.NotifyBeforePlayerAircraftSpawn(repairSpawnContext);
                try
                {
                    repair.Aircraft = UnityEngine.Object.Instantiate(prefab,
                        _originService.AbsoluteToLocal(saved.X, saved.Y, saved.Z), saved.Rotation);
                    if (!current(repair.ExpectedRoot)) return false;
                    repair.Aircraft.InitializeAircraft(data, ResolveLocalFaction(), PilotSkill.Ace, true);
                    if (!current(repair.ExpectedRoot)) return false;
                    var aircraft = repair.Aircraft;
                    if (aircraft == null || aircraft.Rigidbody == null || aircraft.Fuel == null || aircraft.Stores == null) return false;
                    aircraft.name = $"MP_Local_{repair.Record.Archetype}";
                    aircraft.enabled = false;
                    aircraft.IsPilotBypassed = true;
                    aircraft.WeaponControls = new Falcon.Controls.WeaponInput();
                    aircraft.Rigidbody.isKinematic = true;
                    aircraft.Rigidbody.detectCollisions = false;
                    if (aircraft.Stores != null) aircraft.Stores.InitializeWithLoadout = false;
                    if (!current(repair.ExpectedRoot)) return false;
                    var actor = WorldActorState.Deserialize(ReturningAircraftRecord().Payload);
                    if (!ApplyLoadout(aircraft, actor.Loadout, actor.AmmoBelt)) return false;
                    if (!current(repair.ExpectedRoot)) return false;
                    ApplyRepairFuel(aircraft, saved);
                    ApplyRepairPose(aircraft, saved);
                    if (!current(repair.ExpectedRoot) || !OwnsLocalAircraftReference(repair.Record, repair.ExpectedRoot)) return false;
                    if (!ReferenceEquals(repair.ExpectedRoot, null))
                    {
                        repair.ExpectedRoot.OnAircraftDestroyed -= HandleAircraftDestroyed;
                        repair.ExpectedRoot.OnEjectingStarted -= HandleLocalPilotEjecting;
                        _eventBridge.UnsubscribeFromAircraft(repair.ExpectedRoot);
                    }
                    if (!current(repair.ExpectedRoot)) return false;
                    var oldObject = saved.NativeRoot;
                    if (oldObject != null)
                    {
                        // Never call DespawnLocalPlayer here: it could destroy a
                        // different/new life and would clear the host-issued identity.
                        var actualRoot = oldObject.GetComponent<UniAircraft>();
                        if (actualRoot != null && !ReferenceEquals(actualRoot, repair.ExpectedRoot)) return false;
                        if (repair.ExpectedRoot != null)
                        {
                            Api.TcampApi.NotifyPlayerAircraftDespawning(repairSpawnContext, repair.ExpectedRoot);
                            if (!current(repair.ExpectedRoot)) return false;
                            repair.ExpectedRoot.enabled = false;
                        }
                        if (!current(repair.ExpectedRoot)) return false;
                        UnityEngine.Object.Destroy(oldObject);
                    }
                    if (!current(repair.ExpectedRoot)) return false;
                    _localAircraft = aircraft;
                    repair.Committed = true;
                    notifiedRepairAircraft = aircraft;
                    if (!current(aircraft)) return false;
                    Log.Info(Tag, $"Created same-life native replacement actor={repair.Record.Id} life={repair.Record.Life}");
                    return true;
                }
                finally
                {
                    Api.TcampApi.NotifyAfterPlayerAircraftSpawn(repairSpawnContext, notifiedRepairAircraft);
                }
            }
            finally
            {
                // Only an uncommitted factory object is ours to discard here.
                // A current aircraft or terminal husk belongs to the normal flow.
                DiscardUncommittedLocalAircraftRepair(repair);
            }
        }

        private void ApplyRepairPose(UniAircraft aircraft, LocalAircraftContinuity saved)
        {
            var position = _originService.AbsoluteToLocal(saved.X, saved.Y, saved.Z);
            aircraft.transform.SetPositionAndRotation(position, saved.Rotation);
            aircraft.Rigidbody.position = position; aircraft.Rigidbody.rotation = saved.Rotation;
        }

        private static void ApplyRepairFuel(UniAircraft aircraft, LocalAircraftContinuity saved)
        {
            // Native HasFuel uses >= 0 and draining permits negative quantities.
            // Raising an empty tank to zero would grant another tick of fuel.
            aircraft.Fuel.CurrentFuelWeightKg = saved.Fuel;
            var remaining = new List<(float Capacity, float Fuel)>(saved.ExternalFuel);
            foreach (var tank in aircraft.Fuel.ExternalTanks)
            {
                int index = remaining.FindIndex(value => value.Capacity == tank.MaxFuelWeightKg);
                tank.CurrentFuelWeightKg = index < 0 ? -1f : remaining[index].Fuel;
                if (index >= 0) remaining.RemoveAt(index);
            }
        }

        private static bool FiniteRepairFuel(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private static bool ApplyRepairControls(UniAircraft aircraft, LocalAircraftContinuity saved,
            Func<UniAircraft, bool> current)
        {
            if (!current(aircraft)) return false;
            aircraft.LandingGear?.ForceGearLowered(saved.GearDown);
            if (!current(aircraft)) return false;
            var fireControl = aircraft.FireControl;
            if (fireControl == null) return true;
            int index = 0;
            foreach (var group in fireControl.GetAllWeaponGroups())
            {
                if (saved.LauncherOrder.TryGetValue(group.Name, out var order))
                {
                    var launchers = group.Launchers.OrderBy(launcher => {
                        int slot = order.IndexOf(launcher.StationNumber); return slot < 0 ? int.MaxValue : slot;
                    }).ToArray();
                    if (!current(aircraft)) return false;
                    group.Launchers.Clear();
                    foreach (var launcher in launchers) group.Launchers.Enqueue(launcher);
                }
                if (group.Name == saved.SelectedWeapon) RepairSelectedWeaponGroup?.SetValue(fireControl, index);
                index++;
            }
            if (!current(aircraft)) return false;
            if (saved.NavMode) fireControl.SwitchToNavMode(); else fireControl.SwitchToCombatMode();
            return current(aircraft);
        }

        internal bool CompleteLocalAircraftRepair(LocalAircraftRepair repair, Func<UniAircraft, bool> current)
        {
            if (repair == null || !repair.Committed || repair.Completed || !current(repair.Aircraft)
                || !OwnsLocalAircraftReference(repair.Record, repair.Aircraft) || repair.Aircraft == null) return false;
            var aircraft = repair.Aircraft;
            var saved = repair.Continuity;
            ApplyRepairPose(aircraft, saved);
            // The candidate never simulated while canonical adapters restored it.
            // Store rebuilds preserve this already-consumed fuel, not a new refill.
            ApplyRepairFuel(aircraft, saved);
            if (!ApplyRepairControls(aircraft, saved, current)) return false;
            if (!current(aircraft)) return false;
            aircraft.OnAircraftDestroyed += HandleAircraftDestroyed;
            aircraft.OnEjectingStarted += HandleLocalPilotEjecting;
            _eventBridge.SubscribeToAircraft(aircraft);
            if (!current(aircraft)) return false;
            aircraft.FlightControls = saved.FlightInput;
            aircraft.WeaponControls = new Falcon.Controls.WeaponInput();
            aircraft.IsPilotBypassed = saved.PilotBypassed;
            aircraft.ForceFrozen = saved.ForceFrozen;
            aircraft.Rigidbody.isKinematic = false;
            aircraft.Rigidbody.velocity = saved.Velocity; aircraft.Rigidbody.angularVelocity = saved.AngularVelocity;
            aircraft.Rigidbody.constraints = saved.Constraints;
            aircraft.Rigidbody.isKinematic = saved.Kinematic;
            aircraft.Rigidbody.detectCollisions = saved.Collisions;
            aircraft.enabled = saved.Enabled;
            repair.Completed = true;
            _repairContinuity = null;
            return true;
        }

        internal void DiscardUncommittedLocalAircraftRepair(LocalAircraftRepair repair)
        {
            if (repair == null || repair.Committed || ReferenceEquals(repair.Aircraft, null)
                || ReferenceEquals(repair.Aircraft, _localAircraft) || ReferenceEquals(repair.Aircraft, _deadHusk)) return;
            if (repair.Aircraft != null) UnityEngine.Object.Destroy(repair.Aircraft.gameObject);
            repair.Aircraft = null;
        }

        public SpawnManager(
            GameSession session,
            AircraftSpawner spawner,
            FloatingOriginService originService,
            GameEventBridge eventBridge,
            CampaignPvEManager campaignPvE = null)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _spawner = spawner ?? throw new ArgumentNullException(nameof(spawner));
            _originService = originService ?? throw new ArgumentNullException(nameof(originService));
            _eventBridge = eventBridge ?? throw new ArgumentNullException(nameof(eventBridge));
            _campaignPvE = campaignPvE;
            Log.Info(Tag, "Initialized");
        }

        private void EnsureLocalFaction()
        {
            var loadedMap = Falcon.Game2.GameLogic.Instance?.LoadedMap;
            if (!ReferenceEquals(_factionMap, loadedMap))
            {
                _localFaction = null;
                _factionMap = loadedMap;
            }
            if (_localFaction != null) return;
            try
            {
                var mapName = loadedMap?.MapName;
                if (!string.IsNullOrEmpty(mapName))
                {
                    var mapData = GameDataMaps.GetByName(mapName);
                    if (mapData != null)
                    {
                        _localFaction = mapData.GetPrimaryBlueFaction();
                        if (_localFaction != null)
                            Log.Info(Tag, $"Using map faction: {_localFaction.DisplayName} ({_localFaction.Name})");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Map faction lookup failed: {ex.Message}");
            }
            if (_localFaction == null)
            {
                string[] fallbackNames = { "USMC", "US", "USA", "NATO", "Blue", "Player", "Ally" };
                foreach (var name in fallbackNames)
                {
                    _localFaction = GameDataFactions.GetByName(name);
                    if (_localFaction != null) { Log.Info(Tag, $"Using fallback faction: {name}"); break; }
                }
            }
            if (_localFaction == null)
                Log.Error(Tag, "No faction found — spawn will fail!");
        }

        // ── Public API ──────────────────────────────────────────────────────

        /// <summary>
        /// Spawn the local player's aircraft using session settings.
        /// Reads aircraft type, loadout, and airfield from <see cref="GameSession.GetLocalPlayer"/>.
        /// </summary>
        /// <returns>Spawned aircraft, or null on failure.</returns>
        public UniAircraft SpawnLocalPlayer()
        {
            ThrowIfDisposed();
            EnsureLocalFaction();

            // Clean up any existing local aircraft first
            DespawnLocalPlayer();
            DestroyDeadHusk();

            var player = _session.GetLocalPlayer();
            if (player == null)
            {
                Log.Error(Tag, "Cannot spawn — local player not registered in session");
                return null;
            }
            if (player.LifeId == 0 || !player.IsAlive || player.IsAwaitingRespawn)
            {
                Log.Error(Tag, "Cannot spawn without an active host-issued aircraft life");
                return null;
            }

            bool restoring = _session.RestoreAircraftOnJoin;
            if (!TryResolveAircraftSelection(_session, restoring ? ReturningAircraftRecord?.Invoke() : null,
                out string aircraftType, out string preferredLoadout, out string returningBelt))
            {
                Log.Error(Tag, "Cannot restore local aircraft without matching canonical life state");
                return null;
            }
            string loadoutName = preferredLoadout;
            bool useCampaignMissionDefaults = _session.GameMode == MultiplayerGameMode.CampaignPvE
                && !_session.CampaignAllowCustomLoadouts;
            // Normal new lives resolve the queued choice and mission defaults.
            // A same-life return must use the host's exact aircraft/loadout.
            if (!restoring)
            {
                if (useCampaignMissionDefaults && _campaignPvE != null)
                {
                    string campaignAircraft = _campaignPvE.GetRecommendedAircraft(aircraftType);
                    if (!string.IsNullOrWhiteSpace(campaignAircraft))
                        aircraftType = campaignAircraft;
                }
                if (string.IsNullOrEmpty(aircraftType))
                    aircraftType = ModConfig.LastAircraft?.Value;
                if (string.IsNullOrEmpty(aircraftType))
                {
                    var allAircraft = LoadoutHelper.GetAircraftNames();
                    aircraftType = allAircraft.Count > 0 ? allAircraft[0] : "F16C";
                    Log.Warning(Tag, $"No aircraft selected — using first available: {aircraftType}");
                }
                string resolvedAircraft = LoadoutHelper.ResolveAvailableAircraft(aircraftType, DefaultAircraftType);
                if (!string.Equals(aircraftType, resolvedAircraft, StringComparison.Ordinal))
                {
                    Log.Warning(Tag, $"Selected aircraft '{aircraftType}' unavailable, using '{resolvedAircraft}'");
                    aircraftType = resolvedAircraft;
                    player.SelectedAircraft = resolvedAircraft;
                }
                if (useCampaignMissionDefaults && _campaignPvE != null)
                {
                    string campaignLoadout = _campaignPvE.GetRecommendedLoadout();
                    if (string.IsNullOrWhiteSpace(campaignLoadout))
                        campaignLoadout = _campaignPvE.GetFallbackLoadout(aircraftType, preferredLoadout);
                    if (!string.IsNullOrWhiteSpace(campaignLoadout))
                        preferredLoadout = campaignLoadout;
                }
                loadoutName = LoadoutHelper.ResolveLoadoutForAircraft(aircraftType, preferredLoadout);
                if (!string.Equals(player.SelectedLoadout, loadoutName, StringComparison.Ordinal))
                {
                    Log.Warning(Tag, $"Selected loadout '{player.SelectedLoadout}' unavailable for '{aircraftType}', using '{loadoutName}'");
                    player.SelectedLoadout = loadoutName;
                }
            }
            string selectedAirfield = player.SelectedAirfield;
            object selectedAirfieldObject = null;
            if (_session.GameMode == MultiplayerGameMode.CampaignPvE && _campaignPvE != null)
            {
                string homeBase = _campaignPvE.GetHomeBase();
                string campaignAirfield = string.IsNullOrWhiteSpace(homeBase)
                    ? selectedAirfield
                    : homeBase;
                if (!string.IsNullOrWhiteSpace(campaignAirfield))
                {
                    selectedAirfield = ResolveAirfieldForSpawn(campaignAirfield, out selectedAirfieldObject, logResolution: true);
                    player.SelectedAirfield = selectedAirfield;
                    if (!string.Equals(selectedAirfield, campaignAirfield, StringComparison.Ordinal))
                        Log.Info(Tag, $"Resolved campaign home base '{campaignAirfield}' to airfield '{selectedAirfield}'");
                }
            }
            else if (_session.GameMode != MultiplayerGameMode.CampaignPvE)
            {
                selectedAirfield = ResolveAirfieldForSpawn(selectedAirfield, out selectedAirfieldObject, logResolution: true);
            }
            Log.Info(Tag, $"Spawning aircraft: {aircraftType}, airfield: {selectedAirfield}, spawn: {_session.EffectiveSpawnType}");

            // Resolve spawn position from airfield or session spawn type
            // (EffectiveSpawnType: campaign sorties always launch from the runway).
            bool isAirStart = _session.EffectiveSpawnType == LobbySpawnType.InAir;
            Vector3 position;
            Quaternion rotation;
            int spawnSlot = GetSpawnSlot(player.PeerId, selectedAirfield);
            int spawnCount = GetSpawnSlotCount(selectedAirfield);
            if (!TryGetSpawnPosition(selectedAirfield, selectedAirfieldObject, isAirStart, spawnSlot, spawnCount, out position, out rotation))
            {
                Log.Error(Tag, $"Cannot spawn on ground: no native spawn point for airfield '{selectedAirfield}'");
                return null;
            }

            if (isAirStart)
                ApplyMultiplayerSpawnOffset(player.PeerId, spawnSlot, ref position, rotation);

            // Spawn via direct game API
            uint lifeId = player.LifeId;
            var primarySpawnContext = new Api.TcampAircraftSpawnContext(
                player.PeerId,
                aircraftType,
                isLocal: true,
                isSameLifeRebuild: false,
                lifeId: lifeId);
            UniAircraft aircraft = null;
            string spawnedAircraftType = aircraftType;
            Api.TcampApi.NotifyBeforePlayerAircraftSpawn(primarySpawnContext);
            try
            {
                aircraft = TrySpawn(aircraftType, position, rotation, isAirStart);
                if (aircraft != null)
                {
                    // Apply loadout post-spawn before notifying After spawn so skins/stores are ready
                    ApplyLoadout(aircraft, loadoutName, restoring ? returningBelt : _session.GameMode == MultiplayerGameMode.CampaignPvE
                        ? _campaignPvE?.GetRecommendedAmmoBelt(aircraftType)
                        : null);
                }
            }
            finally
            {
                Api.TcampApi.NotifyAfterPlayerAircraftSpawn(primarySpawnContext, aircraft);
            }

            // Fallback to default type if requested type unavailable
            if (!restoring && aircraft == null && aircraftType != DefaultAircraftType)
            {
                Log.Warning(Tag, $"Aircraft type '{aircraftType}' unavailable, falling back to {DefaultAircraftType}");
                spawnedAircraftType = DefaultAircraftType;
                var fallbackSpawnContext = new Api.TcampAircraftSpawnContext(
                    player.PeerId,
                    DefaultAircraftType,
                    isLocal: true,
                    isSameLifeRebuild: false,
                    lifeId: lifeId);
                Api.TcampApi.NotifyBeforePlayerAircraftSpawn(fallbackSpawnContext);
                try
                {
                    aircraft = TrySpawn(DefaultAircraftType, position, rotation, isAirStart);
                    if (aircraft != null)
                    {
                        ApplyLoadout(aircraft, loadoutName, _session.GameMode == MultiplayerGameMode.CampaignPvE
                            ? _campaignPvE?.GetRecommendedAmmoBelt(DefaultAircraftType)
                            : null);
                    }
                }
                finally
                {
                    Api.TcampApi.NotifyAfterPlayerAircraftSpawn(fallbackSpawnContext, aircraft);
                }
            }

            if (aircraft == null)
            {
                Log.Error(Tag, "Failed to spawn local player aircraft");
                return null;
            }

            // Subscribe to destruction event for death detection
            aircraft.OnAircraftDestroyed += HandleAircraftDestroyed;
            aircraft.OnEjectingStarted += HandleLocalPilotEjecting;
            _eventBridge.SubscribeToAircraft(aircraft);

            _localAircraft = aircraft;
            _localAircraftIdentity = (_session.MatchId, lifeId);

            Log.Info(Tag, $"Spawned local player: {spawnedAircraftType} at {position} life={lifeId}");
            OnPlayerSpawned?.Invoke(aircraft);

            return aircraft;
        }

        internal static bool TryResolveAircraftSelection(GameSession session, WorldRecord returningRecord,
            out string aircraft, out string loadout, out string ammoBelt)
        {
            aircraft = null; loadout = null; ammoBelt = null;
            var player = session.GetLocalPlayer();
            if (player == null || player.LifeId == 0 || !player.IsAlive || player.IsAwaitingRespawn) return false;
            if (!session.RestoreAircraftOnJoin)
            {
                aircraft = player.SelectedAircraft; loadout = player.SelectedLoadout;
                return true;
            }
            if (returningRecord == null || !returningRecord.Scope.Equals(new WorldScope(session.SessionId, session.MatchId))
                || returningRecord.Kind != WorldObjectKind.Aircraft || returningRecord.Owner != player.PeerId
                || returningRecord.Life != player.LifeId || string.IsNullOrWhiteSpace(returningRecord.Archetype)) return false;
            var actor = WorldActorState.Deserialize(returningRecord.Payload);
            if (actor == null || !actor.Alive || actor.Motion.PlayerId != player.PeerId) return false;
            aircraft = returningRecord.Archetype; loadout = actor.Loadout; ammoBelt = actor.AmmoBelt;
            return true;
        }

        /// <summary>
        /// Remove the local plane and any leftover dead husk when the session
        /// returns to the lobby (unlike SpawnLocalPlayer, no new spawn follows).
        /// </summary>
        public void CleanupForLobbyReturn()
        {
            DespawnLocalPlayer();
            DestroyDeadHusk();
        }

        /// <summary>
        /// Destroy the local player's current aircraft.
        /// Cleans up subscriptions and nulls the reference.
        /// </summary>
        public void DespawnLocalPlayer()
        {
            if (_localAircraft == null) return;

            var despawnCtx = new Api.TcampAircraftSpawnContext(
                _session.LocalPeerId,
                _localAircraft.Data?.Name ?? "",
                isLocal: true,
                isSameLifeRebuild: false,
                lifeId: _localAircraftIdentity.Life);
            Api.TcampApi.NotifyPlayerAircraftDespawning(despawnCtx, _localAircraft);

            // Unsubscribe before destroying
            _localAircraft.OnAircraftDestroyed -= HandleAircraftDestroyed;
            _localAircraft.OnEjectingStarted -= HandleLocalPilotEjecting;
            _eventBridge.UnsubscribeFromAircraft(_localAircraft);

            if (_localAircraft.gameObject != null)
            {
                UnityEngine.Object.Destroy(_localAircraft.gameObject);
            }

            _localAircraft = null;
            _localAircraftIdentity = default;
            Log.Info(Tag, "Despawned local player aircraft");
        }

        /// <summary>
        /// Destroy the previous life's airframe. After an ejection the pilotless
        /// plane keeps flying (the mod only nulls its reference on death), so
        /// without this the old husk survives into the next life. Remote peers
        /// already despawn our clone on death — this aligns the local view.
        /// Explosion wrecks that finished their native death sequence are already
        /// destroyed and compare as null, so this is a no-op for them.
        /// </summary>
        private void HandleLocalPilotEjecting(Falcon.Vehicles.PilotProxy pilot)
        {
            if (pilot != null && !_ejectedPilots.Contains(pilot))
                _ejectedPilots.Add(pilot);
        }

        private void DestroyDeadHusk()
        {
            // Detached PilotProxy GameObjects outlive the aircraft and keep
            // Viewable enabled until ground collision. Clean them up before the
            // next life or lobby return so they never pollute camera cycling.
            for (int i = 0; i < _ejectedPilots.Count; i++)
            {
                var pilot = _ejectedPilots[i];
                if (pilot != null && pilot.gameObject != null)
                    UnityEngine.Object.Destroy(pilot.gameObject);
            }
            _ejectedPilots.Clear();

            if (_deadHusk == null) return;

            Api.TcampApi.NotifyPlayerAircraftDespawning(new Api.TcampAircraftSpawnContext(
                _session.LocalPeerId, _deadHusk.Data?.Name ?? "", true, false, _deadHuskIdentity.Life), _deadHusk);
            _deadHusk.OnEjectingStarted -= HandleLocalPilotEjecting;
            _eventBridge.UnsubscribeFromAircraft(_deadHusk);
            if (_deadHusk.gameObject != null)
            {
                UnityEngine.Object.Destroy(_deadHusk.gameObject);
                Log.Info(Tag, "Destroyed previous life's aircraft husk");
            }
            _deadHusk = null;
            _deadHuskIdentity = default;
        }

        // ── Spawn position resolution ───────────────────────────────────────

        private bool TryGetSpawnPosition(
            string airfieldName,
            object airfieldObject,
            bool isAirStart,
            int spawnSlot,
            int spawnCount,
            out Vector3 position,
            out Quaternion rotation)
        {
            // Use AirfieldHelper to resolve real airfield positions from game scene data.
            // This finds the actual Airfield2 component and uses native runway/ramp slots.
            var spawnType = _session.EffectiveSpawnType;
            string loadedMap = AirfieldHelper.GetCurrentMapName();
            if (!string.Equals(loadedMap, _session.MapName, StringComparison.Ordinal))
            {
                Log.Warning(Tag, $"Cannot resolve spawn for '{_session.MapName}' while native map is '{loadedMap}'");
                position = Vector3.zero;
                rotation = Quaternion.identity;
                return false;
            }

            if (airfieldObject == null)
            {
                string resolvedAirfield = ResolveAirfieldForSpawn(airfieldName, out airfieldObject, logResolution: true);
                if (airfieldObject != null && !string.Equals(resolvedAirfield, airfieldName, StringComparison.Ordinal))
                    airfieldName = resolvedAirfield;
            }

            if (airfieldObject != null)
            {
                try
                {
                    if (AirfieldHelper.TryGetSpawnPoint(
                            airfieldObject,
                            spawnType,
                            spawnSlot,
                            spawnCount,
                            out var pos,
                            out var rot))
                    {
                        position = pos;
                        rotation = rot;
                        Log.Info(Tag, $"Resolved native airfield object '{airfieldName}' slot {spawnSlot + 1}/{spawnCount} → pos={position}, rot={rotation.eulerAngles}");
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning(Tag, $"Native airfield object spawn failed for '{airfieldName}': {ex.Message}");
                }

                if (_session.GameMode == MultiplayerGameMode.CampaignPvE)
                {
                    Log.Warning(Tag, $"Campaign airfield object '{airfieldName}' had no usable {spawnType} spawn point");
                    if (AirfieldHelper.TryGetDeterministicSpawnPoint(
                            spawnType,
                            spawnSlot,
                            spawnCount,
                            out var fallbackName,
                            out var fallbackPos,
                            out var fallbackRot))
                    {
                        position = fallbackPos;
                        rotation = fallbackRot;
                        Log.Info(Tag, $"Resolved campaign fallback airfield '{fallbackName}' for '{airfieldName}' slot {spawnSlot + 1}/{spawnCount} → pos={position}, rot={rotation.eulerAngles}");
                        return true;
                    }
                }
            }

            if (_session.GameMode == MultiplayerGameMode.CampaignPvE)
            {
                if (isAirStart)
                {
                    position = AirSpawnDefault;
                    rotation = AirSpawnRotation;
                    return true;
                }

                Log.Warning(Tag, $"Could not resolve campaign native ground spawn for airfield '{airfieldName}'");
                position = Vector3.zero;
                rotation = Quaternion.identity;
                return false;
            }

            if (!string.IsNullOrEmpty(airfieldName))
            {
                try
                {
                    if (AirfieldHelper.TryGetSpawnPoint(
                            airfieldName,
                            spawnType,
                            spawnSlot,
                            spawnCount,
                            out var pos,
                            out var rot))
                    {
                        position = pos;
                        rotation = rot;
                        // NOTE: AirfieldHelper.GetSpawnPoint already applies InAir offset (+300m up, -2000m back)
                        // Do NOT apply it again here — was previously causing double offset

                        Log.Info(Tag, $"Resolved airfield '{airfieldName}' slot {spawnSlot + 1}/{spawnCount} → pos={position}, rot={rotation.eulerAngles}");
                        return true;
                    }
                }
                catch (System.Exception ex)
                {
                    Log.Warning(Tag, $"AirfieldHelper failed for '{airfieldName}': {ex.Message}");
                }
            }

            if (isAirStart)
            {
                position = AirSpawnDefault;
                rotation = AirSpawnRotation;
                return true;
            }

            Log.Warning(Tag, $"Could not resolve native ground spawn for airfield '{airfieldName}'");
            position = Vector3.zero;
            rotation = Quaternion.identity;
            return false;
        }

        private void ApplyMultiplayerSpawnOffset(
            ulong peerId,
            int slot,
            ref Vector3 position,
            Quaternion rotation)
        {
            if (slot == 0)
                return;

            float side = (slot % 2 == 0) ? -1f : 1f;
            int row = (slot + 1) / 2;
            const float lateralSpacing = 250f;
            const float trailSpacing = 450f;

            Vector3 right = rotation * Vector3.right;
            Vector3 back = -(rotation * Vector3.forward);
            position += (right * side * lateralSpacing * row) + (back * trailSpacing * row);
            Log.Info(Tag, $"Applied spawn slot {slot} offset for peer {peerId}: pos={position}");
        }

        private int GetSpawnSlot(ulong peerId, string airfieldName)
        {
            var peerIds = GetSpawnPeerIdsForAirfield(airfieldName);
            peerIds.Sort();
            int slot = peerIds.IndexOf(peerId);
            return slot >= 0 ? slot : 0;
        }

        private int GetSpawnSlotCount(string airfieldName)
        {
            int count = GetSpawnPeerIdsForAirfield(airfieldName).Count;
            return Mathf.Max(1, count);
        }

        private List<ulong> GetSpawnPeerIdsForAirfield(string airfieldName)
        {
            var peerIds = GetSpawnPeerIdsForAirfield(_session.Players.Values, airfieldName,
                selected => ResolveAirfieldForSpawn(selected, out _));
            if (peerIds.Count == 0)
                peerIds.Add(_session.LocalPeerId);
            return peerIds;
        }

        internal static List<ulong> GetSpawnPeerIdsForAirfield(IEnumerable<PlayerInfo> players,
            string airfieldName, Func<string, string> resolveAirfield)
        {
            var peers = new List<ulong>();
            string resolved = NormalizeAirfieldName(resolveAirfield(airfieldName));
            foreach (var player in players)
                if (player != null && NormalizeAirfieldName(resolveAirfield(player.SelectedAirfield)) == resolved)
                    peers.Add(player.PeerId);
            peers.Sort();
            return peers;
        }

        private string ResolveAirfieldForSpawn(string airfieldName, out object airfieldObject, bool logResolution = false)
        {
            airfieldObject = null;
            if (_session.GameMode != MultiplayerGameMode.CampaignPvE)
            {
                string mapChoice = MapHelper.ResolveAirfieldSelection(_session.MapName, airfieldName);
                airfieldObject = ResolveDogfightAirfield(airfieldName, mapChoice,
                    MapHelper.GetDefaultAirfieldName(_session.MapName), AirfieldHelper.GetAirfield,
                    () => AirfieldHelper.TryGetDeterministicLoadedAirfield(out _, out var native) ? native : null);
                string selectedName = AirfieldHelper.GetAirfieldName(airfieldObject);
                if (airfieldObject != null && !string.IsNullOrWhiteSpace(selectedName))
                {
                    if (logResolution && !string.Equals(airfieldName, selectedName, StringComparison.Ordinal))
                        Log.Warning(Tag, $"Airfield '{airfieldName}' on '{_session.MapName}' resolved to loaded airfield '{selectedName}' (metadata choice '{mapChoice}')");
                    return selectedName;
                }
                return mapChoice;
            }

            string homeBase = _campaignPvE?.GetHomeBase() ?? "";
            if (string.IsNullOrWhiteSpace(homeBase))
                homeBase = airfieldName;

            object arenaHomeAirfield = _campaignPvE?.GetHomeBaseAirfieldObject();
            string arenaHomeAirfieldName = AirfieldHelper.GetAirfieldName(arenaHomeAirfield);
            if (arenaHomeAirfield != null && !string.IsNullOrWhiteSpace(arenaHomeAirfieldName))
            {
                airfieldObject = arenaHomeAirfield;
                if (logResolution && string.Equals(airfieldName, homeBase, StringComparison.OrdinalIgnoreCase))
                    Log.Info(Tag, $"Resolved campaign home base '{homeBase}' through ArenaGame.HomeBase to native airfield '{arenaHomeAirfieldName}'");
                return arenaHomeAirfieldName;
            }

            try
            {
                // Resolve the mission's home base by its known name first, then any
                // friendly-faction airfield. This avoids the deterministic fallback
                // below ever landing on the ENEMY airfield when ArenaGame.HomeBase
                // isn't populated yet on a given client (the cause of players
                // spawning at the enemy base).
                if ((TryResolveCampaignStrategicTarget(homeBase, out var homeTarget)
                        || TryResolveCampaignStrategicTarget(airfieldName, out homeTarget))
                    && homeTarget?.Airfield != null)
                {
                    airfieldObject = homeTarget.Airfield;
                    string resolved = AirfieldHelper.GetAirfieldName(homeTarget.Airfield) ?? homeTarget.Airfield.name;
                    if (logResolution)
                        Log.Info(Tag, $"Resolved campaign home base '{homeBase}' to native airfield '{resolved}'");
                    return resolved;
                }

                var friendlyAirfield = GetPlayerFactionAirfieldObject();
                if (friendlyAirfield != null)
                {
                    airfieldObject = friendlyAirfield;
                    string resolved = AirfieldHelper.GetAirfieldName(friendlyAirfield) ?? "";
                    if (logResolution)
                        Log.Warning(Tag, $"Home base '{homeBase}' airfield not directly available; using friendly-faction airfield '{resolved}'");
                    if (!string.IsNullOrWhiteSpace(resolved))
                        return resolved;
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Campaign home base airfield lookup failed for '{airfieldName}': {ex.Message}");
            }

            if (AirfieldHelper.TryResolveLoadedAirfieldName(airfieldName, out var loadedName, out var loadedAirfield)
                && loadedAirfield != null)
            {
                airfieldObject = loadedAirfield;
                if (logResolution)
                    Log.Info(Tag, $"Resolved campaign airfield '{airfieldName}' to loaded native airfield '{loadedName}'");
                return loadedName ?? airfieldName;
            }

            object loadedDefaultAirfieldObject = GetDeterministicLoadedAirfieldObject();
            if (loadedDefaultAirfieldObject != null)
            {
                airfieldObject = loadedDefaultAirfieldObject;
                string fallbackName = AirfieldHelper.GetAirfieldName(loadedDefaultAirfieldObject) ?? airfieldName;
                if (logResolution)
                    Log.Warning(Tag, $"Campaign home base '{airfieldName}' did not resolve to a native airfield; using deterministic loaded airfield '{fallbackName}'");
                return fallbackName;
            }

            if (AirfieldHelper.TryGetDeterministicLoadedAirfield(out var deterministicName, out var deterministicObject)
                && deterministicObject != null)
            {
                airfieldObject = deterministicObject;
                if (logResolution)
                    Log.Warning(Tag, $"Campaign home base '{airfieldName}' did not resolve to a native airfield; using deterministic loaded airfield '{deterministicName}'");
                return deterministicName ?? airfieldName;
            }

            return airfieldName;
        }

        internal static T ResolveDogfightAirfield<T>(string requested, string mapChoice, string mapDefault,
            Func<string, T> lookup, Func<T> deterministicFallback) where T : class
        {
            // Preserve valid individual bases before recovering an unavailable selection.
            // Lookup must be strict: a missing name cannot alias the first native object.
            return lookup(requested) ?? lookup(mapChoice) ?? lookup(mapDefault) ?? deterministicFallback();
        }

        private static bool TryResolveCampaignStrategicTarget(string name, out StrategicTarget2 target)
        {
            target = null;
            if (string.IsNullOrWhiteSpace(name))
                return false;

            if (StrategicTarget2.AllLoadedTargetsByMapName != null
                && StrategicTarget2.AllLoadedTargetsByMapName.TryGetValue(name, out target)
                && target != null)
            {
                return true;
            }

            string normalized = NormalizeAirfieldName(name);
            foreach (var entry in StrategicTarget2.AllLoadedTargetsByMapName ?? new Dictionary<string, StrategicTarget2>())
            {
                var candidate = entry.Value;
                if (candidate == null)
                    continue;

                string airfieldName = AirfieldHelper.GetAirfieldName(candidate.Airfield);
                if (NormalizeAirfieldName(entry.Key) == normalized
                    || NormalizeAirfieldName(candidate.name) == normalized
                    || NormalizeAirfieldName(candidate.DisplayName) == normalized
                    || NormalizeAirfieldName(candidate.HudName) == normalized
                    || NormalizeAirfieldName(airfieldName) == normalized)
                {
                    target = candidate;
                    return true;
                }
            }

            foreach (var candidate in StrategicTarget2.AllLoadedTarget ?? new List<StrategicTarget2>())
            {
                if (candidate == null)
                    continue;

                string airfieldName = AirfieldHelper.GetAirfieldName(candidate.Airfield);
                if (NormalizeAirfieldName(candidate.name) == normalized
                    || NormalizeAirfieldName(candidate.DisplayName) == normalized
                    || NormalizeAirfieldName(candidate.HudName) == normalized
                    || NormalizeAirfieldName(airfieldName) == normalized)
                {
                    target = candidate;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Returns the airfield of the player-faction home base, or failing that any
        /// loaded strategic target on the player's faction that owns an airfield
        /// (deterministic by map name). Never returns an enemy airfield, so all
        /// players spawn on the friendly side even when ArenaGame.HomeBase is not
        /// yet populated.
        /// </summary>
        private object GetPlayerFactionAirfieldObject()
        {
            try
            {
                string playerFaction = _campaignPvE?.GetPlayerFaction() ?? "";
                var targets = StrategicTarget2.AllLoadedTarget;
                if (targets == null)
                    return null;

                StrategicTarget2 best = null;
                foreach (var target in targets)
                {
                    if (target == null || target.Airfield == null)
                        continue;
                    if (!string.IsNullOrWhiteSpace(playerFaction)
                        && !string.Equals(target.Faction?.Name, playerFaction, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (best == null || string.CompareOrdinal(target.name, best.name) < 0)
                        best = target;
                }

                return best?.Airfield;
            }
            catch
            {
                return null;
            }
        }

        private static object GetDeterministicLoadedAirfieldObject()
        {
            return AirfieldHelper.TryGetDeterministicLoadedAirfield(out _, out var airfield) ? airfield : null;
        }

        private static string NormalizeAirfieldName(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            var chars = new List<char>(value.Length);
            foreach (char c in value)
            {
                if (char.IsWhiteSpace(c) || c == '_' || c == '-') continue;
                chars.Add(char.ToLowerInvariant(c));
            }
            return new string(chars.ToArray());
        }

        // ── Private helpers ─────────────────────────────────────────────────

        /// <summary>
        /// Direct call to GameDataAircraft.SpawnAircraft — no reflection.
        /// Returns null on failure instead of throwing.
        /// </summary>
        private UniAircraft TrySpawn(string aircraftType, Vector3 position,
            Quaternion rotation, bool isAirStart)
        {
            try
            {
                string name = $"MP_Local_{aircraftType}";
                Vector3 spawnPosition = GetNativeSpawnPosition(aircraftType, position, isAirStart);

                UniAircraft aircraft = GameDataAircraft.SpawnAircraft(
                    name,
                    aircraftType,
                    ResolveLocalFaction(),
                    PilotSkill.Ace,
                    spawnPosition,
                    rotation,
                    isAirStart
                );

                if (aircraft != null && !isAirStart)
                    ApplyNativeGroundSpawnState(aircraft);

                return aircraft;
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"SpawnAircraft threw for '{aircraftType}': {ex.Message}");
                return null;
            }
        }

        private static Vector3 GetNativeSpawnPosition(string aircraftType, Vector3 position, bool isAirStart)
        {
            if (isAirStart)
                return position;

            var aircraftData = GameDataAircraft.GetByName(aircraftType);
            if (aircraftData == null)
                return position;

            position.y = TerrainTools.GetTerrainHeightAtPosition(position);
            position.y -= aircraftData.SpawnOffset;
            return position;
        }

        private static void ApplyNativeGroundSpawnState(UniAircraft aircraft)
        {
            if (aircraft == null)
                return;

            try
            {
                if (aircraft.Data != null)
                    aircraft.transform.Rotate(Vector3.right * (0f - aircraft.Data.SpawnRotation), Space.Self);
                if (aircraft.Rigidbody != null)
                    aircraft.Rigidbody.velocity = Vector3.zero;
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to apply native ground spawn state: {ex.Message}");
            }
        }

        /// <summary>
        /// Apply a loadout to the spawned aircraft via Stores.LoadLoadout.
        /// </summary>
        private JFaction ResolveLocalFaction()
        {
            if (_session.GameMode == MultiplayerGameMode.CampaignPvE && _campaignPvE != null)
            {
                string campaignFaction = _campaignPvE.GetPlayerFaction();
                if (!string.IsNullOrWhiteSpace(campaignFaction))
                {
                    var faction = GameDataFactions.GetByName(campaignFaction);
                    if (faction != null)
                        return faction;
                }
            }

            return _localFaction;
        }

        private static bool ApplyLoadout(UniAircraft aircraft, string loadoutName, string ammoBeltName = null)
        {
            if (aircraft?.Stores == null) return true;

            try
            {
                if (!string.IsNullOrEmpty(loadoutName))
                    aircraft.Stores.LoadLoadout(loadoutName);
                ApplyResolvedAmmoBelt(aircraft, ammoBeltName);
                if (!string.IsNullOrEmpty(loadoutName))
                    Log.Info(Tag, $"Applied loadout '{loadoutName}'");
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to apply loadout '{loadoutName}': {ex.Message}");
            }
            return false;
        }

        private static void ApplyResolvedAmmoBelt(UniAircraft aircraft, string requestedBelt)
        {
            if (aircraft?.Stores == null || aircraft.FireControl?.Gun == null)
                return;

            string aircraftName = aircraft.Data?.Name ?? "";
            string resolvedBelt = AmmoBeltState.ResolveBeltNameForAircraft(aircraftName, requestedBelt);
            if (string.IsNullOrEmpty(resolvedBelt))
            {
                if (!string.IsNullOrWhiteSpace(requestedBelt))
                    Log.Info(Tag, $"Ammo belt '{requestedBelt}' unavailable for '{aircraftName}'; using native default gun belt");
                return;
            }

            aircraft.Stores.LoadAmmoBelt(resolvedBelt);
            if (!string.IsNullOrWhiteSpace(requestedBelt) && !string.Equals(resolvedBelt, requestedBelt, StringComparison.Ordinal))
                Log.Info(Tag, $"Ammo belt '{requestedBelt}' unavailable for '{aircraftName}'; applied default '{resolvedBelt}'");
            else
                Log.Info(Tag, $"Applied ammo belt '{resolvedBelt}'");
        }

        /// <summary>
        /// Complete native/UI cleanup for an already ended, host-confirmed local life.
        /// Returns true for an accepted confirmation, including a repeated confirmation.
        /// No score report or aircraft life is created here. A missing native aircraft
        /// still raises the existing OnPlayerDied route to RespawnManager.
        /// </summary>
        internal bool ConfirmLocalAircraftLoss(uint lifeId)
        {
            if (_disposed || _session.StateMachine.CurrentState != GameState.InGame || lifeId == 0) return false;
            var player = _session.GetLocalPlayer();
            if (player == null || player.LifeId != lifeId || player.IsAlive || !player.IsAwaitingRespawn) return false;
            CompleteLocalAircraftLoss(GetLocalAircraftForLife(lifeId), lifeId);
            return true;
        }

        internal static bool ShouldCompleteLocalLossDirectly(AircraftLossKind lossKind, bool useCanonicalLossConfirmation)
        {
            // Critical burn is NOT a finished life: keep the pilot in the cockpit so
            // they can still fly or eject, and never open a respawn screen while the
            // host has not yet confirmed loss.
            if (lossKind == AircraftLossKind.Undetermined)
                return false;
            // When unified world replication is active, the host's canonical loss
            // confirmation (ConfirmLocalAircraftLoss) owns transitioning out of flight
            // so IsLossConfirmed and Campaign pilot counts are guaranteed up to date
            // before START SORTIE / Respawn is presented.
            return !useCanonicalLossConfirmation;
        }

        /// <summary>
        /// Handles native UniAircraft.OnAircraftDestroyed. Native fires this on
        /// critical burn (HP &gt; 0, pilot still aboard), ejection (before setting
        /// ArePilotsEjected), and final destruction. Defer one frame and classify
        /// via DeathClassifier so critical burn never yanks the player out of the
        /// cockpit or opens START SORTIE before host loss confirmation.
        /// </summary>
        private void HandleAircraftDestroyed(UniAircraft aircraft)
        {
            if (_disposed) return;

            // Only handle our own aircraft
            if (ReferenceEquals(aircraft, null) || !ReferenceEquals(aircraft, _localAircraft)) return;
            var player = _session.GetLocalPlayer();
            if (player == null || _localAircraftIdentity != (_session.MatchId, player.LifeId)) return;

            HandleAircraftDestroyedDeferred(aircraft, _session.MatchId, player.LifeId).Forget();
        }

        private async Cysharp.Threading.Tasks.UniTaskVoid HandleAircraftDestroyedDeferred(
            UniAircraft aircraft,
            uint matchId,
            uint lifeId)
        {
            await Cysharp.Threading.Tasks.UniTask.Yield();
            if (_disposed || _session.MatchId != matchId || _notifiedLocalLoss == (matchId, lifeId)) return;

            var player = _session.GetLocalPlayer();
            if (player == null || player.LifeId != lifeId
                || !ReferenceEquals(_localAircraft, aircraft)
                || _localAircraftIdentity != (matchId, lifeId))
                return;

            bool aircraftAlive = aircraft != null;
            bool pilotsEjected = aircraftAlive && aircraft.ArePilotsEjected;
            bool hullDestroyed = !aircraftAlive
                || aircraft.Damage == null
                || aircraft.Damage.IsDestroyed;
            var lossKind = DeathClassifier.Classify(pilotsEjected, aircraftAlive, hullDestroyed, finalDestroyEvent: false);
            bool useCanonical = UseCanonicalLossConfirmation?.Invoke() == true;

            if (lossKind == AircraftLossKind.Undetermined)
            {
                Log.Info(Tag, $"Local player aircraft entered critical burn life={lifeId} — staying in flight until ejection or final destruction");
                if (!useCanonical)
                    WatchCriticalBurnLossFallback(aircraft, matchId, lifeId).Forget();
                return;
            }

            if (!ShouldCompleteLocalLossDirectly(lossKind, useCanonical))
            {
                Log.Debug(Tag, $"Local aircraft loss ({lossKind}) life={lifeId} awaiting host canonical loss confirmation");
                return;
            }

            Log.Info(Tag, $"Local player aircraft destroyed ({lossKind})");
            uint endedLife = _session.EndPlayerLife(player.PeerId);
            CompleteLocalAircraftLoss(aircraft, endedLife);
        }

        private async Cysharp.Threading.Tasks.UniTaskVoid WatchCriticalBurnLossFallback(
            UniAircraft aircraft,
            uint matchId,
            uint lifeId)
        {
            while (!_disposed && _session.MatchId == matchId && _notifiedLocalLoss != (matchId, lifeId))
            {
                var player = _session.GetLocalPlayer();
                if (player == null || player.LifeId != lifeId
                    || !ReferenceEquals(_localAircraft, aircraft)
                    || _localAircraftIdentity != (matchId, lifeId))
                    return;

                bool aircraftAlive = aircraft != null;
                bool pilotsEjected = aircraftAlive && aircraft.ArePilotsEjected;
                bool hullDestroyed = !aircraftAlive
                    || aircraft.Damage == null
                    || aircraft.Damage.IsDestroyed;
                var lossKind = DeathClassifier.Classify(pilotsEjected, aircraftAlive, hullDestroyed, finalDestroyEvent: false);
                if (lossKind != AircraftLossKind.Undetermined)
                {
                    if (ShouldCompleteLocalLossDirectly(lossKind, UseCanonicalLossConfirmation?.Invoke() == true))
                    {
                        Log.Info(Tag, $"Local player aircraft destroyed ({lossKind})");
                        uint endedLife = _session.EndPlayerLife(player.PeerId);
                        CompleteLocalAircraftLoss(aircraft, endedLife);
                    }
                    return;
                }

                await Cysharp.Threading.Tasks.UniTask.Yield();
            }
        }

        private void CompleteLocalAircraftLoss(UniAircraft aircraft, uint lifeId)
        {
            var identity = (_session.MatchId, lifeId);
            if (_notifiedLocalLoss == identity) return;
            _notifiedLocalLoss = identity;

            // Unsubscribe our own handler, but keep the GameEventBridge attached:
            // this first event can be critical damage or ejection. Native
            // subscribers must still see the later final destruction event.
            // The unified damage adapter captures that destruction on the host
            // and applies its canonical state to every peer; death notification
            // alone is not proof that the native airframe has exploded.
            // The bridge is detached in
            // DestroyDeadHusk/DespawnLocalPlayer once the airframe is gone.
            // Removing a managed event subscription is safe even if Unity has already
            // destroyed the native object. Do not dereference its transform/gameObject.
            if (!ReferenceEquals(aircraft, null))
            {
                aircraft.OnAircraftDestroyed -= HandleAircraftDestroyed;
                aircraft.OnEjectingStarted -= HandleLocalPilotEjecting;
            }

            // Keep a handle on the dead airframe so the next spawn can remove it
            // (an ejected husk keeps flying; see DestroyDeadHusk)
            if (!ReferenceEquals(aircraft, null) && ReferenceEquals(aircraft, _localAircraft))
            {
                _deadHusk = aircraft;
                _deadHuskIdentity = _localAircraftIdentity;
                _localAircraft = null;
                _localAircraftIdentity = default;
            }

            Log.Info(Tag, $"Local player aircraft life ended life={lifeId}");
            OnPlayerDied?.Invoke();
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SpawnManager));
        }

        // ── Dispose ─────────────────────────────────────────────────────────

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            DespawnLocalPlayer();
            DestroyDeadHusk();

            OnPlayerSpawned = null;
            OnPlayerDied = null;
            ReturningAircraftRecord = null;
            UseCanonicalLossConfirmation = null;

            Log.Info(Tag, "Disposed");
        }
    }
}
