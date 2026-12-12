using System;
using System.Collections.Generic;
using System.Linq;
using Falcon;
using Falcon.Game2.Arena2;
using Falcon.Stores;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using Falcon.Weapons;
using HarmonyLib;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using UnityEngine;
using Object = UnityEngine.Object;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        private uint _pendingRearm;
        private double _rearmRequestedAt;
        private WorldScope _pendingRearmScope;
        private uint _pendingRearmLife, _pendingRearmEpoch;
        private AmmoBeltRearmRequest _pendingRearmOperation;
        private AmmoBeltRearmRequest _queuedRearm;
        internal Func<bool> LocalLoadoutEditing;
        private WorldScope _queuedRearmScope;
        private uint _queuedRearmLife;
        private static readonly System.Reflection.FieldInfo LauncherWeapons = AccessTools.Field(typeof(Launcher), "Weapons");
        private static readonly System.Reflection.FieldInfo NativeWeaponGroups = AccessTools.Field(typeof(FireControl), "weaponGroups");
        private static readonly System.Reflection.FieldInfo SelectedWeaponGroup = AccessTools.Field(typeof(FireControl), "selectedGroupIndex");

        internal void SubmitRearm(string loadout)
        {
            if (string.IsNullOrEmpty(loadout) || loadout.Length > 256) return;
            string belt = null;
            var player = _session.GetLocalPlayer();
            if (player != null)
            {
                var record = World.Objects.Values.FirstOrDefault(r => r.Kind == WorldObjectKind.Aircraft
                    && r.Owner == _session.LocalPeerId && r.Life == player.LifeId);
                belt = record != null ? ReadCachedActor(record)?.AmmoBelt : null;
            }
            if (string.IsNullOrEmpty(belt))
                belt = _localAircraft()?.FireControl?.Gun?.AmmoBelt?.GetName() ?? "";
            SubmitLoadoutOperation(new AmmoBeltRearmRequest { Loadout = loadout, Belt = belt });
        }

        private void SubmitLoadoutOperation(AmmoBeltRearmRequest request)
        {
            if (!Active) return;
            var player = _session.GetLocalPlayer();
            if (player == null) return;
            if (RearmPending)
            {
                // A belt selection and full loadout rearm can happen back-to-back while the
                // rearm dialog is open or a prior request is in flight. Merge them instead of
                // letting one overwrite the other against stale local gun/loadout state.
                bool sameQueuedLife = _queuedRearm != null && Scope.Equals(_queuedRearmScope) && _queuedRearmLife == player.LifeId;
                var pendingOp = _pendingRearm != 0 && Scope.Equals(_pendingRearmScope) && _pendingRearmLife == player.LifeId
                    ? _pendingRearmOperation : null;
                _queuedRearm = MergeQueuedRearm(pendingOp, sameQueuedLife ? _queuedRearm : null, request);
                _queuedRearmScope = Scope; _queuedRearmLife = player.LifeId;
                return;
            }
            _pendingRearmScope = Scope; _pendingRearmLife = player.LifeId; _pendingRearmEpoch = player.LoadoutEpoch;
            _pendingRearmOperation = request;
            _rearmRequestedAt = _inputs.HostTime;
            _pendingRearm = _inputs.Submit(WorldInputKind.Rearm, request.Serialize());
        }

        internal static AmmoBeltRearmRequest MergeQueuedRearm(
            AmmoBeltRearmRequest pending,
            AmmoBeltRearmRequest existingQueued,
            AmmoBeltRearmRequest incoming)
        {
            if (incoming == null) return existingQueued;
            if (!incoming.BeltOnly)
            {
                string preferredBelt = (existingQueued != null && existingQueued.BeltOnly && !string.IsNullOrEmpty(existingQueued.Belt))
                    ? existingQueued.Belt
                    : ((pending != null && pending.BeltOnly && !string.IsNullOrEmpty(pending.Belt)) ? pending.Belt : incoming.Belt);
                return new AmmoBeltRearmRequest
                {
                    BeltOnly = false,
                    Loadout = incoming.Loadout ?? "",
                    Belt = preferredBelt ?? ""
                };
            }
            if (existingQueued != null && !existingQueued.BeltOnly)
            {
                return new AmmoBeltRearmRequest
                {
                    BeltOnly = false,
                    Loadout = existingQueued.Loadout ?? "",
                    Belt = incoming.Belt ?? ""
                };
            }
            string targetLoadout = (pending != null && !pending.BeltOnly && !string.IsNullOrEmpty(pending.Loadout))
                ? pending.Loadout
                : (incoming.Loadout ?? "");
            return new AmmoBeltRearmRequest
            {
                BeltOnly = true,
                Loadout = targetLoadout,
                Belt = incoming.Belt ?? ""
            };
        }

        internal static AmmoBeltRearmRequest PrepareQueuedRearmForDispatch(
            AmmoBeltRearmRequest queued,
            string canonicalLoadout,
            string canonicalBelt,
            string localGunBelt)
        {
            if (queued == null) return null;
            if (queued.BeltOnly)
            {
                string loadout = !string.IsNullOrEmpty(canonicalLoadout) ? canonicalLoadout : queued.Loadout;
                return new AmmoBeltRearmRequest { BeltOnly = true, Loadout = loadout ?? "", Belt = queued.Belt ?? "" };
            }
            string belt = !string.IsNullOrEmpty(queued.Belt)
                ? queued.Belt
                : (!string.IsNullOrEmpty(canonicalBelt) ? canonicalBelt : (localGunBelt ?? ""));
            return new AmmoBeltRearmRequest { BeltOnly = false, Loadout = queued.Loadout ?? "", Belt = belt };
        }

        private bool RearmPending => !_session.IsHost && (LocalLoadoutEditing?.Invoke() == true || (_pendingRearm != 0 && Scope.Equals(_pendingRearmScope)
            && _session.GetLocalPlayer()?.LifeId == _pendingRearmLife && _session.GetLocalPlayer()?.LoadoutEpoch == _pendingRearmEpoch
            && _inputs.HostTime - _rearmRequestedAt < 3));

        private void AcceptRearm(ulong peer, WorldInput input)
        {
            var request = AmmoBeltRearmRequest.Deserialize(input.Payload);
            if (request == null) { _inputs.Reject(peer, input, WorldInputRejection.Invalid); return; }
            string name = request.Loadout;
            var player = _session.GetPlayer(peer);
            var aircraft = GetPlayerAircraft(peer);
            if (player == null || aircraft?.Stores == null || !_playerObjects.TryGetValue(peer, out ulong id) || !World.Objects.TryGetValue(id, out var record))
            { _inputs.Reject(peer, input, WorldInputRejection.NotReady); return; }
            // AtAirfield is not always populated on remote native replicas.
            bool atAirfield = aircraft.AtAirfield != null || Physics.OverlapSphere(aircraft.transform.position,
                Mathf.Max(1, aircraft.Wingspan * .5f), ~0, QueryTriggerInteraction.Collide)
                .Any(c => c.isTrigger && c.GetComponentInParent<StrategicTarget2>()?.Airfield != null);
            var rejection = ValidateRearm(Scope, peer, player, record, input, request,
                aircraft.Data?.Name, atAirfield, out var actor);
            if (rejection != WorldInputRejection.None)
            { _inputs.Reject(peer, input, rejection); return; }
            var gun = aircraft.FireControl?.Gun;
            Falcon.Weapons.AmmoBelt belt = null;
            if ((gun == null ? request.Belt.Length != 0 || request.BeltOnly
                    : !AmmoBeltState.TryCreate(aircraft.Data.Name, gun, request.Belt, out belt))
                || (request.BeltOnly && name != actor.Loadout))
            { _inputs.Reject(peer, input, WorldInputRejection.Invalid); return; }
            try
            {
                // Snapshot pre-rearm canonical counts BEFORE LoadLoadout/CaptureAmmo refills them.
                // Works identically for Host and Client across stock and modded aircraft!
                int preGun = actor.GunAmmo;
                int preFlares = actor.Flares;
                int preChaff = actor.Chaff;
                int preStores = CountLoadedStores(actor);
                float preFuelRatio = ReadAircraftFuelRatio(aircraft);
                float preHpRatio = ReadAircraftHpRatio(aircraft);

                // Native belt selection resets progression, but never replenishes
                // stores/fuel/ammo. A regular rearm leaves the current cursor intact.
                int cursor = AmmoBeltState.RearmCursor(actor, request.Belt, request.BeltOnly);
                if (gun != null && !InstallAmmoBelt(peer, belt, cursor))
                    throw new InvalidOperationException("Cannot install canonical ammo belt");
                if (!request.BeltOnly && peer != _session.LocalPeerId) aircraft.Stores.LoadLoadout(name);
                ApplyAcceptedRearmSelection(player, record.Archetype, actor, request);
                CaptureAmmo(peer, actor);
                CaptureAmmoBelt(peer, actor);
                _states.SendRecordReliably(World.Update(id, actor.Serialize()));
                bool ammoOrStoresReplenished = !request.BeltOnly && (
                    (preGun >= 0 && actor.GunAmmo > preGun)
                    || (preFlares >= 0 && actor.Flares > preFlares)
                    || (preChaff >= 0 && actor.Chaff > preChaff)
                    || CountLoadedStores(actor) > preStores);
                if (!request.BeltOnly && Airmanship.TryAwardRearm(peer, player.LifeId, ammoOrStoresReplenished, preFuelRatio, preHpRatio))
                    _scores?.AwardPoints(peer, Game.ScorePoints.RefuelAndRearm, "Refuel & Rearm");
                Core.Log.Info("WORLD-COMBAT", $"Rearmed peer={peer} life={player.LifeId} epoch={player.LoadoutEpoch} loadout={name}");
            }
            catch (Exception ex)
            {
                Core.Log.Warning("WORLD-COMBAT", "Rearm failed: " + ex.Message);
                _inputs.Reject(peer, input, WorldInputRejection.NativeFailure);
            }
        }

        private static int CountLoadedStores(WorldActorState actor)
        {
            if (actor?.Stores == null) return 0;
            int total = 0;
            for (int i = 0; i < actor.Stores.Length; i++)
                total += actor.Stores[i].Count;
            return total;
        }

        // Native boundaries are explicit: the materialized aircraft's data identity,
        // an actual airfield/trigger observation, and the game's loaded catalog.
        // Player selections describe a future flight and cannot authorize this one.
        internal static WorldInputRejection ValidateRearm(WorldScope scope, ulong peer, PlayerInfo player,
            WorldRecord record, WorldInput input, AmmoBeltRearmRequest request, string nativeAircraft,
            bool atAirfield, out WorldActorState actor)
        {
            actor = null;
            if (player == null || record == null || input == null || request == null) return WorldInputRejection.NotReady;
            if (!scope.IsValid || !scope.Equals(input.Scope) || !scope.Equals(record.Scope)
                || record.Kind != WorldObjectKind.Aircraft || record.Owner != peer || player.PeerId != peer
                || input.Life == 0 || record.Life != input.Life || player.LifeId != input.Life
                || !player.IsAlive || player.IsAwaitingRespawn) return WorldInputRejection.Loadout;
            actor = WorldActorState.Deserialize(record.Payload);
            if (actor == null || !actor.Alive || actor.Motion.PlayerId != peer || input.LoadoutEpoch == 0
                || actor.LoadoutEpoch != input.LoadoutEpoch || player.LoadoutEpoch != input.LoadoutEpoch)
                return WorldInputRejection.Loadout;
            if (string.IsNullOrWhiteSpace(record.Archetype) || string.IsNullOrWhiteSpace(nativeAircraft)
                || !string.Equals(record.Archetype, nativeAircraft, StringComparison.OrdinalIgnoreCase))
                return WorldInputRejection.NotReady;
            var motion = actor.Motion;
            float speed2 = motion.VelX * motion.VelX + motion.VelY * motion.VelY + motion.VelZ * motion.VelZ;
            // Positive comparisons also reject NaN at the native eligibility boundary.
            if (!motion.IsWeightOnWheels || !(speed2 < 1) || !(motion.Throttle < .05f) || !atAirfield
                || (request.BeltOnly ? request.Loadout != actor.Loadout
                    : request.Loadout != "Clean" && !GameDataLoadouts.IsLoadoutOnAircraft(nativeAircraft, request.Loadout))
                || player.LoadoutEpoch == uint.MaxValue) return WorldInputRejection.Invalid;
            return WorldInputRejection.None;
        }

        // Keep the usual rearm-as-future-default behavior only while the selection
        // still follows the current loadout. Preserve a separately queued choice,
        // including a different loadout on the same aircraft. Belt selection never
        // changes the loadout preference or requests a full refill.
        internal static void ApplyAcceptedRearmSelection(PlayerInfo player, string aircraft,
            WorldActorState actor, AmmoBeltRearmRequest request)
        {
            if (!request.BeltOnly) UpdateRearmDefault(player, aircraft, actor.Loadout, request.Loadout);
            player.LoadoutEpoch++;
            actor.Loadout = request.Loadout; actor.LoadoutEpoch = player.LoadoutEpoch;
            actor.BeltOnlyEpoch = request.BeltOnly;
            if (!request.BeltOnly) actor.StoreReserves = null;
            // Request numbering continues within this life. The input channel
            // seals old-epoch gaps after this accepted rearm; resetting coverage
            // here would strand the first new shot behind all previous numbers.
        }

        // Replica metadata follows the same accepted decision. This does not mark
        // a native view applied or authorize a refill. A later belt-only snapshot
        // may carry a full rearm whose earlier snapshot was lost.
        internal static void ObserveRearmSelection(PlayerInfo player, WorldRecord previous, WorldRecord current)
        {
            if (player == null || previous == null || current == null || !player.IsAlive || player.IsAwaitingRespawn
                || previous.Id != current.Id || !previous.Scope.Equals(current.Scope)
                || previous.Kind != WorldObjectKind.Aircraft || current.Kind != WorldObjectKind.Aircraft
                || previous.Owner != current.Owner || current.Owner != player.PeerId
                || current.Life == 0 || previous.Life != current.Life || player.LifeId != current.Life
                || previous.Archetype != current.Archetype || !ReplicatedWorld.Newer(current.Version, previous.Version)) return;
            var before = WorldActorState.Deserialize(previous.Payload);
            var after = WorldActorState.Deserialize(current.Payload);
            if (before == null || after == null || !before.Alive || !after.Alive
                || before.Motion.PlayerId != player.PeerId || after.Motion.PlayerId != player.PeerId
                || before.LoadoutEpoch == 0 || after.LoadoutEpoch <= before.LoadoutEpoch) return;
            UpdateRearmDefault(player, current.Archetype, before.Loadout, after.Loadout);
        }

        private static void UpdateRearmDefault(PlayerInfo player, string aircraft, string previousLoadout, string loadout)
        {
            if (string.Equals(player.SelectedAircraft, aircraft, StringComparison.OrdinalIgnoreCase)
                && string.Equals(player.SelectedLoadout, previousLoadout, StringComparison.Ordinal))
                player.SelectedLoadout = loadout;
        }

        private WorldStoreSlot[] CaptureStores(ulong peer)
        {
            var aircraft = GetPlayerAircraft(peer);
            var stations = aircraft?.Stores?.StationToLaunchers;
            if (stations == null || stations.Count == 0) return Array.Empty<WorldStoreSlot>();
            var slots = new WorldStoreSlot[stations.Count];
            int idx = 0;
            foreach (var pair in stations)
            {
                slots[idx++] = new WorldStoreSlot
                {
                    Station = pair.Key,
                    Count = pair.Value.LoadedWeaponCount,
                    Type = pair.Value.PeekNextWeapon()?.Data?.Name ?? pair.Value.LoadedWeaponName ?? ""
                };
            }
            return slots;
        }

        private void ObserveAcceptedNativeRearm(View view, WorldActorState state, bool newEpoch)
        {
            if (view == null || !newEpoch || view.Record.Owner != _session.LocalPeerId) return;
            // SubmitRearm is the native completion callback. An exact response
            // acknowledges that owner's already-performed refill, including fuel
            // burned while its request was in flight. Do not perform it twice.
            if (_pendingRearm != 0 && _pendingRearmOperation != null && !_pendingRearmOperation.BeltOnly
                && !state.BeltOnlyEpoch && _pendingRearmScope.Equals(Scope) && _pendingRearmLife == view.Record.Life
                && _pendingRearmEpoch != uint.MaxValue && state.LoadoutEpoch == _pendingRearmEpoch + 1
                && _pendingRearmOperation.Loadout == state.Loadout)
                view.NativeLoadoutEpoch = state.LoadoutEpoch;
            _pendingRearm = 0; _pendingRearmOperation = null;
        }

        private bool HasQueuedNativeRearm(uint life)
            => _queuedRearm != null && _queuedRearmScope.Equals(Scope) && _queuedRearmLife == life;

        private static Queue<Munition> LoadedWeapons(Launcher launcher)
            => launcher == null ? null : LauncherWeapons?.GetValue(launcher) as Queue<Munition>;

        private static bool LiveLoadedWeapon(UniAircraft aircraft, Munition weapon, string type)
            => weapon != null && !weapon.IsLaunched && !weapon.IsJettisoned && !weapon.HasExploded
                && weapon.gameObject.activeInHierarchy && weapon.transform.IsChildOf(aircraft.transform)
                && weapon.Data != null && weapon.Data.Name == type;

        [ThreadStatic]
        private static HashSet<Launcher> _storesMatchSeen;

        private static bool StoresMatch(UniAircraft aircraft, WorldActorState state, bool checkGroups = true)
        {
            var stores = aircraft?.Stores;
            var stations = stores?.StationToLaunchers;
            if (aircraft == null || stores == null || stations == null) return false;
            if (!string.Equals(stores.LastLoadoutName, state.Loadout, StringComparison.Ordinal)) return false;
            if (stations.Count != state.Stores.Length) return false;
            var groups = aircraft.FireControl == null ? null : aircraft.FireControl.GetAllWeaponGroups();
            for (int s = 0; s < state.Stores.Length; s++)
            {
                var wanted = state.Stores[s];
                if (!stations.TryGetValue(wanted.Station, out var launcher)) return false;
                var weapons = LoadedWeapons(launcher);
                if (launcher == null || weapons == null || weapons.Count != wanted.Count || launcher.GetIsOrphaned()
                    || launcher.StationNumber != wanted.Station) return false;
                foreach (var w in weapons)
                    if (!LiveLoadedWeapon(aircraft, w, wanted.Type)) return false;
                if (wanted.Count > 0)
                {
                    if (launcher.LoadedWeaponName != wanted.Type) return false;
                    if (checkGroups)
                    {
                        if (groups == null) return false;
                        int matchingGroups = 0;
                        foreach (var g in groups)
                        {
                            if (g != null && g.Name == wanted.Type && g.Launchers != null && g.Launchers.Contains(launcher))
                                matchingGroups++;
                        }
                        if (matchingGroups != 1) return false;
                    }
                }
            }
            if (!checkGroups || groups == null) return true;
            var seen = _storesMatchSeen ?? (_storesMatchSeen = new HashSet<Launcher>());
            foreach (var group in groups)
            {
                var launchers = group?.Launchers;
                if (launchers == null) return false;
                seen.Clear();
                foreach (var launcher in launchers)
                {
                    if (launcher == null || !seen.Add(launcher) || launcher.LoadedWeaponCount == 0
                        || launcher.LoadedWeaponName != group.Name)
                        return false;
                    bool belongsToStation = false;
                    foreach (var st in stations.Values)
                        if (ReferenceEquals(st, launcher)) { belongsToStation = true; break; }
                    if (!belongsToStation) return false;
                }
            }
            return true;
        }

        private static bool RepairWeaponGroups(UniAircraft aircraft)
        {
            if (aircraft.FireControl == null) return aircraft.Stores.StationToLaunchers.Values.All(l => l.LoadedWeaponCount == 0);
            var groups = NativeWeaponGroups?.GetValue(aircraft.FireControl) as List<WeaponGroup>;
            if (groups == null) return false;
            var used = new HashSet<Launcher>();
            foreach (var group in groups)
            {
                if (group?.Launchers == null) return false;
                // Preserve order of every legitimate queue; append only a missing
                // member. Selected group/index is deliberately not an authority field.
                var keep = group.Launchers.Where(l => l != null && l.LoadedWeaponCount > 0
                    && !l.GetIsOrphaned() && l.LoadedWeaponName == group.Name
                    && aircraft.Stores.StationToLaunchers.Values.Contains(l) && used.Add(l)).ToArray();
                if (keep.Length != group.Launchers.Count)
                { group.Launchers.Clear(); foreach (var launcher in keep) group.Launchers.Enqueue(launcher); }
            }
            foreach (var launcher in aircraft.Stores.StationToLaunchers.Values.OrderBy(l => l.FireOrder))
            {
                if (launcher.LoadedWeaponCount == 0 || used.Contains(launcher)) continue;
                var group = groups.FirstOrDefault(g => g.Name == launcher.LoadedWeaponName);
                if (group == null) { group = new WeaponGroup(); groups.Add(group); }
                group.AddLauncher(launcher); used.Add(launcher);
            }
            return true;
        }

        // Native UnloadAllStores/Clear dereference every queued wrapper. Remove
        // dead references first, but refuse to destroy a live object belonging to
        // another aircraft or an already launched weapon through corrupt bookkeeping.
        private static bool PrepareStoreRebuild(UniAircraft aircraft)
        {
            foreach (var list in aircraft.Stores.StationToSpawnedStore.Values)
            {
                if (list == null) return false;
                foreach (var store in list)
                    if (store != null && (!store.transform.IsChildOf(aircraft.transform)
                        || (store is Munition m && (m.IsLaunched || m.IsJettisoned)))) return false;
            }
            foreach (var launcher in aircraft.Stores.StationToLaunchers.Values)
            {
                var weapons = LoadedWeapons(launcher);
                if (weapons == null || (launcher.Model != null && !launcher.Model.transform.IsChildOf(aircraft.transform))) return false;
                foreach (var weapon in weapons)
                    if (weapon != null && (!weapon.transform.IsChildOf(aircraft.transform) || weapon.IsLaunched || weapon.IsJettisoned)) return false;
            }
            foreach (var list in aircraft.Stores.StationToSpawnedStore.Values) list.RemoveAll(s => s == null);
            foreach (var launcher in aircraft.Stores.StationToLaunchers.Values)
            {
                var weapons = LoadedWeapons(launcher);
                var live = weapons.Where(w => w != null).ToArray();
                if (live.Length == weapons.Count) continue;
                weapons.Clear(); foreach (var weapon in live) weapons.Enqueue(weapon);
            }
            return true;
        }

        private Launcher _refillingStation;
        internal bool ApplyingStoreRefill => _refillingStation != null;

        // Only an already-authorized count increase on a live, empty station can
        // take this path. The normal reconciliation below trims and verifies it.
        private void RefillEmptyStations(UniAircraft aircraft, WorldActorState state)
        {
            if (_refillingStation != null || aircraft.Stores.LastLoadoutName != state.Loadout) return;
            foreach (var desired in state.Stores)
            {
                if (desired.Count <= 0 || !aircraft.Stores.StationToLaunchers.TryGetValue(desired.Station, out var launcher)
                    || launcher == null || launcher.GetIsOrphaned() || launcher.LoadedWeaponCount != 0
                    || launcher.LoadedWeaponName != desired.Type || launcher.StationNumber != desired.Station
                    || launcher.NumberOfMounts < desired.Count || !ReferenceEquals(LauncherOwner(launcher), aircraft.Target)) continue;
                var loaded = new List<Store>();
                _refillingStation = launcher;
                try { launcher.ReloadLauncher(ref loaded); }
                finally { _refillingStation = null; }
                foreach (var store in loaded)
                    if (store != null) aircraft.Stores.AddStoreToStation(desired.Station, store);
                launcher.ReloadsLeft = 0;
            }
        }

        private bool ApplyStores(ulong peer, WorldActorState state, bool newEpoch, View view = null)
        {
            var aircraft = GetPlayerAircraft(peer);
            if (aircraft == null || aircraft.Stores == null || aircraft.Fuel == null) return false;
            if (peer == _session.LocalPeerId && LocalLoadoutEditing?.Invoke() == true)
                return view != null && DeferNativeApplication(view);
            if (!IsAircraftInputCoverageSatisfied(peer, state)) return view != null && DeferNativeApplication(view);
            if (peer == _session.LocalPeerId && RearmPending && !newEpoch) return view != null && DeferNativeApplication(view);
            ObserveAcceptedNativeRearm(view, state, newEpoch);
            if (peer == _session.LocalPeerId && newEpoch) _pendingRearm = 0;
            if (peer == _session.LocalPeerId && HasQueuedNativeRearm(_session.GetLocalPlayer()?.LifeId ?? 0))
                return view != null && DeferNativeApplication(view);
            if (peer == _session.LocalPeerId && _predictedMunitions.Values.Any(p =>
                PredictionUsesBudget(p.Life, p.State.Epoch, _session.GetLocalPlayer()?.LifeId ?? 0, state.LoadoutEpoch)
                    && !InputSequenceCovered(p.State.Request, state.ReleaseInputSequence)))
                return view != null && DeferNativeApplication(view);
            bool refill = newEpoch && !state.BeltOnlyEpoch && (view == null || view.NativeLoadoutEpoch != state.LoadoutEpoch);
            if (StoresMatch(aircraft, state) && !refill) return true;
            if (view != null) MarkNativeMismatch(view);
            if (!newEpoch && state.StoreReserves != null) RefillEmptyStations(aircraft, state);
            bool rebuild = refill || !string.Equals(aircraft.Stores.LastLoadoutName, state.Loadout, StringComparison.Ordinal) || state.Stores.Any(wanted =>
            {
                if (!aircraft.Stores.StationToLaunchers.TryGetValue(wanted.Station, out var launcher)) return true;
                var weapons = LoadedWeapons(launcher);
                return weapons == null || launcher.GetIsOrphaned() || weapons.Count < wanted.Count
                    || (wanted.Count > 0 && launcher.LoadedWeaponName != wanted.Type)
                    || weapons.Any(w => !LiveLoadedWeapon(aircraft, w, launcher.LoadedWeaponName));
            }) || aircraft.Stores.StationToLaunchers.Values.Any(l => LoadedWeapons(l) == null
                || LoadedWeapons(l).Any(w => !LiveLoadedWeapon(aircraft, w, l.LoadedWeaponName)));
            if (rebuild)
            {
                if (!PrepareStoreRebuild(aircraft)) return false;
                var definition = GameDataLoadouts.GetByAircraftAndName(aircraft.Data.Name, state.Loadout);
                if (definition == null) return false;
                float fuel = aircraft.Fuel.CurrentFuelWeightKg;
                var externalFuel = aircraft.Fuel.ExternalTanks.Select(t => (t.MaxFuelWeightKg, t.CurrentFuelWeightKg)).ToArray();
                var oldGroups = aircraft.FireControl?.GetAllWeaponGroups().ToArray() ?? Array.Empty<WeaponGroup>();
                int selected = aircraft.FireControl == null || SelectedWeaponGroup == null ? -1 : (int)SelectedWeaponGroup.GetValue(aircraft.FireControl);
                string selectedName = selected >= 0 && selected < oldGroups.Length ? oldGroups[selected].Name : null;
                var queueOrder = oldGroups.Where(g => g != null && g.Launchers != null).GroupBy(g => g.Name)
                    .ToDictionary(g => g.Key, g => g.SelectMany(x => x.Launchers).Where(l => l != null).Select(l => l.StationNumber).Distinct().ToArray());
                bool loaded = false;
                try
                {
                    aircraft.Stores.LoadLoadout(definition);
                    loaded = true;
                    // Consume the full-rearm side effect before later facets can
                    // defer. A same-epoch retry must not refill fuel again.
                    if (view != null && refill) view.NativeLoadoutEpoch = state.LoadoutEpoch;
                }
                finally
                {
                    if (!refill || !loaded)
                    {
                        aircraft.Fuel.CurrentFuelWeightKg = fuel;
                        var remaining = externalFuel.ToList();
                        foreach (var tank in aircraft.Fuel.ExternalTanks)
                        {
                            int index = remaining.FindIndex(t => t.MaxFuelWeightKg == tank.MaxFuelWeightKg);
                            // Native HasFuel includes zero; an unknown new tank
                            // must stay empty during a repair, not gain a frame of fuel.
                            tank.CurrentFuelWeightKg = index < 0 ? -1 : remaining[index].CurrentFuelWeightKg;
                            if (index >= 0) remaining.RemoveAt(index);
                        }
                    }
                    // LoadLoadout refills these even if a later callback throws.
                    // Restore the canonical consumed budget on every exit path.
                    ApplyAmmo(peer, state);
                    if (aircraft.FireControl != null)
                    {
                        var groups = aircraft.FireControl.GetAllWeaponGroups().ToArray();
                        foreach (var group in groups)
                            if (queueOrder.TryGetValue(group.Name, out var order))
                            {
                                var launchers = group.Launchers.OrderBy(l => { int i = Array.IndexOf(order, l.StationNumber); return i < 0 ? int.MaxValue : i; }).ToArray();
                                group.Launchers.Clear(); foreach (var launcher in launchers) group.Launchers.Enqueue(launcher);
                            }
                        int index = Array.FindIndex(groups, g => g.Name == selectedName);
                        if (index >= 0) SelectedWeaponGroup?.SetValue(aircraft.FireControl, index);
                    }
                }
            }
            foreach (var pair in aircraft.Stores.StationToLaunchers.ToArray())
            {
                var desired = state.Stores.FirstOrDefault(s => s.Station == pair.Key);
                int count = desired?.Count ?? 0;
                if (count > pair.Value.LoadedWeaponCount || (count > 0 && pair.Value.PeekNextWeapon()?.Data?.Name != desired.Type))
                    throw new InvalidOperationException("Native loadout differs from host at station " + pair.Key);
                while (pair.Value.LoadedWeaponCount > count)
                {
                    var removed = pair.Value.ReleaseNextWeapon();
                    if (removed == null) throw new InvalidOperationException("Native launcher count disagrees with its stores");
                    aircraft.Stores.RemoveStoreFromStation(removed);
                    Object.Destroy(removed.gameObject);
                }
                if (desired == null)
                {
                    aircraft.Stores.StationToLaunchers.Remove(pair.Key);
                    aircraft.Stores.StationToSpawnedStore.Remove(pair.Key);
                }
            }
            return RepairWeaponGroups(aircraft) && StoresMatch(aircraft, state);
        }

        internal bool HostTryInitializeStoreReserves(ulong peer, uint life, uint epoch, Dictionary<string, int> totals)
        {
            if (!_session.IsHost || !Active || !TryGetCurrentAircraftRecord(peer, out var record, out var actor)
                || record.Life != life || actor.LoadoutEpoch != epoch || actor.StoreReserves != null
                || IsNativeActorRestoring(peer) || totals == null || totals.Count > 64) return false;
            var definition = GameDataLoadouts.GetByAircraftAndName(record.Archetype, actor.Loadout);
            if (definition?.Stores == null) return false;
            // Subtract the starting load, even if the first native release preceded this tick.
            var loaded = definition.GetStoreCounts();
            var reserves = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var slot in actor.Stores)
            {
                if (string.IsNullOrEmpty(slot.Type)) continue;
                if (!totals.TryGetValue(slot.Type, out int total) || total < 0 || total > 100000
                    || !loaded.TryGetValue(slot.Type, out int startingCount) || startingCount < 0) return false;
                reserves[slot.Type] = Math.Max(0, total - startingCount);
            }
            actor.StoreReserves = reserves;
            byte[] payload = actor.Serialize();
            if (payload.Length > 16384) return false;
            World.UpdateOwned(record.Id, payload, _inputs.HostTime, actor);
            return true;
        }

        // Called on a private copy. The decrement and the new station count are
        // published in the same version, only after native readback succeeds.
        internal static bool TrySpendStoreReserve(WorldActorState actor, string type, int current, ref int target)
        {
            if (actor.StoreReserves == null || target <= current) return true;
            if (!actor.StoreReserves.TryGetValue(type, out int remaining) || remaining <= 0) return false;
            int granted = Math.Min(target - current, remaining);
            actor.StoreReserves = new Dictionary<string, int>(actor.StoreReserves, StringComparer.Ordinal)
                { [type] = remaining - granted };
            target = current + granted;
            return true;
        }

        /// <summary>
        /// Host-authoritative single-station store refill through TCAMP's unified
        /// <see cref="ApplyStores"/> + canonical <see cref="WorldActorState"/> pipeline.
        /// Clamps <paramref name="desiredCount"/> to the active loadout's station capacity,
        /// preserves fuel, gun ammo, countermeasures, weapon group selection, and every other
        /// station's current count, and replicates reliably to all clients.
        /// </summary>
        internal bool HostTryRefillStation(ulong peerId, int stationNumber, int desiredCount)
        {
            if (!Active || !_session.IsHost || peerId == 0 || desiredCount < 0)
                return false;
            var player = _session.GetPlayer(peerId);
            if (player == null || !player.IsAlive || player.IsAwaitingRespawn || player.LifeId == 0)
                return false;
            if (IsNativeActorRestoring(peerId))
                return false;
            if (!_playerObjects.TryGetValue(peerId, out ulong id) || !World.Objects.TryGetValue(id, out var record)
                || record.Kind != WorldObjectKind.Aircraft || record.Owner != peerId || record.Life != player.LifeId)
                return false;
            var aircraft = GetPlayerAircraft(peerId);
            if (ReferenceEquals(aircraft, null) || aircraft == null || aircraft.Data == null
                || aircraft.Stores?.StationToLaunchers == null)
                return false;
            if (!aircraft.Stores.StationToLaunchers.TryGetValue(stationNumber, out var launcher)
                || launcher == null || launcher.GetIsOrphaned())
                return false;

            string weaponName = launcher.PeekNextWeapon()?.Data?.Name ?? launcher.LoadedWeaponName;
            if (string.IsNullOrEmpty(weaponName))
                return false;

            var existing = ReadCachedActor(record);
            if (existing == null || !existing.Alive || existing.LoadoutEpoch != player.LoadoutEpoch
                || (peerId == _session.LocalPeerId && LocalLoadoutEditing?.Invoke() == true))
                return false;

            var definition = GameDataLoadouts.GetByAircraftAndName(aircraft.Data.Name, existing.Loadout);
            if (definition == null || definition.Stores == null)
                return false;

            int loadoutMax = 0;
            for (int i = 0; i < definition.Stores.Length; i++)
            {
                if (definition.Stores[i].Station == stationNumber && definition.Stores[i].Name == weaponName)
                    loadoutMax += definition.Stores[i].Count;
            }
            if (launcher.NumberOfMounts > 0 && loadoutMax > launcher.NumberOfMounts)
                loadoutMax = launcher.NumberOfMounts;
            if (loadoutMax <= 0)
                return false;

            int targetCount = Math.Min(desiredCount, loadoutMax);
            var actor = existing.ShallowClone();
            CaptureAmmo(peerId, actor);
            if (actor.Stores == null)
                return false;

            int slotIndex = -1;
            for (int i = 0; i < actor.Stores.Length; i++)
            {
                if (actor.Stores[i].Station == stationNumber)
                {
                    slotIndex = i;
                    break;
                }
            }
            if (slotIndex < 0)
                return false;
            var before = actor.ShallowClone();
            if (!TrySpendStoreReserve(actor, weaponName, actor.Stores[slotIndex].Count, ref targetCount))
                return false;
            if (actor.Stores[slotIndex].Count == targetCount
                && string.Equals(actor.Stores[slotIndex].Type, weaponName, StringComparison.Ordinal))
                return true;

            var updatedStores = new WorldStoreSlot[actor.Stores.Length];
            for (int i = 0; i < actor.Stores.Length; i++)
            {
                var s = actor.Stores[i];
                updatedStores[i] = i == slotIndex
                    ? new WorldStoreSlot { Station = s.Station, Count = targetCount, Type = weaponName }
                    : new WorldStoreSlot { Station = s.Station, Count = s.Count, Type = s.Type };
            }
            actor.Stores = updatedStores;

            bool applied = false;
            try
            {
                applied = ApplyStores(peerId, actor, newEpoch: false);
            }
            catch (Exception ex)
            {
                Log.Warning("WORLD-COMBAT", $"HostTryRefillStation failed peer={peerId} station={stationNumber}: {ex.Message}");
            }
            if (!applied)
            {
                // A native callback can fail after mounting stores. Never capture a
                // partial increase as a free refill on the following host tick.
                try
                {
                    if (StoresMatch(aircraft, before) || ApplyStores(peerId, before, newEpoch: false)) return false;
                }
                catch (Exception ex) { Log.Warning("WORLD-COMBAT", "Could not roll back station: " + ex.Message); }
                var saved = World.UpdateOwned(id, before.Serialize(), _inputs.HostTime, before);
                if (peerId == _session.LocalPeerId) RebuildLivingLocalAircraft?.Invoke(saved, aircraft);
                else _remotes.RemovePeerForLife(peerId, record.Life);
                return false;
            }

            CaptureAmmo(peerId, actor);
            _states.SendRecordReliably(World.UpdateOwned(id, actor.Serialize(), _inputs.HostTime, actor));
            return true;
        }

        /// <summary>
        /// Host-authoritative gun/flare/chaff counter update through TCAMP's unified
        /// canonical <see cref="WorldActorState"/> pipeline.
        /// </summary>
        internal bool HostTrySetAmmo(ulong peerId, int? gunAmmo, int? flares, int? chaff)
        {
            if (!Active || !_session.IsHost || peerId == 0)
                return false;
            if (!gunAmmo.HasValue && !flares.HasValue && !chaff.HasValue)
                return false;
            if ((gunAmmo.HasValue && gunAmmo.Value < 0)
                || (flares.HasValue && flares.Value < 0)
                || (chaff.HasValue && chaff.Value < 0))
                return false;

            var player = _session.GetPlayer(peerId);
            if (player == null || !player.IsAlive || player.IsAwaitingRespawn || player.LifeId == 0)
                return false;
            if (IsNativeActorRestoring(peerId))
                return false;
            if (!_playerObjects.TryGetValue(peerId, out ulong id) || !World.Objects.TryGetValue(id, out var record)
                || record.Kind != WorldObjectKind.Aircraft || record.Owner != peerId || record.Life != player.LifeId)
                return false;
            var aircraft = GetPlayerAircraft(peerId);
            if (ReferenceEquals(aircraft, null) || aircraft == null)
                return false;

            var existing = ReadCachedActor(record);
            if (existing == null || !existing.Alive)
                return false;

            bool mutated = false;
            if (gunAmmo.HasValue && aircraft.FireControl?.Gun != null)
            {
                int clampedGun = Math.Min(gunAmmo.Value, 100000);
                aircraft.FireControl.Gun.Ammo = clampedGun;
                mutated = true;
            }
            if (aircraft.Countermeasures != null)
            {
                if (flares.HasValue)
                {
                    FlareAmmo(aircraft.Countermeasures) = Math.Min(flares.Value, 10000);
                    mutated = true;
                }
                if (chaff.HasValue)
                {
                    ChaffAmmo(aircraft.Countermeasures) = Math.Min(chaff.Value, 10000);
                    mutated = true;
                }
            }
            if (!mutated)
                return false;

            var actor = existing.ShallowClone();
            CaptureAmmo(peerId, actor);
            _states.SendRecordReliably(World.UpdateOwned(id, actor.Serialize(), _inputs.HostTime, actor));
            return true;
        }
    }
}
