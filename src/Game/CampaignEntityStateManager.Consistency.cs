using System;
using System.Collections.Generic;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using HarmonyLib;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using UnityEngine;

namespace TCAMultiplayer.Game
{
    public sealed partial class CampaignEntityStateManager
    {
        // Native cleanup receipts for the existing terminal lifetime, not another
        // authority/life ledger. Keep the exact owned instance until Unity has
        // actually removed it; dropping a dictionary entry is not native proof.
        private sealed class TerminalClientReplica
        {
            internal CampaignEntityStatePacket Packet;
            internal UniAircraft Aircraft;
            internal JVehicle2 Vehicle;
            internal GameObject Root;
            internal bool OwnsAircraft, OwnsVehicle;
            internal bool VehicleDiscoveryPending;
        }

        private readonly Dictionary<uint, TerminalClientReplica> _terminalClientReplicas =
            new Dictionary<uint, TerminalClientReplica>();

        private const float ClientVehiclePlacementTolerance = 2f;
        private static readonly AccessTools.FieldRef<CampaignVehiclePuppetController, InterpolationBuffer> VehicleBuffer =
            AccessTools.FieldRefAccess<CampaignVehiclePuppetController, InterpolationBuffer>("_buffer");
        private static readonly AccessTools.FieldRef<CampaignVehiclePuppetController, JVehicle2> ControllerVehicle =
            AccessTools.FieldRefAccess<CampaignVehiclePuppetController, JVehicle2>("_vehicle");
        private static readonly AccessTools.FieldRef<RemoteAircraftController, InterpolationBuffer> AircraftBuffer =
            AccessTools.FieldRefAccess<RemoteAircraftController, InterpolationBuffer>("_buffer");
        private static readonly AccessTools.FieldRef<RemoteAircraftController, UniAircraft> ControllerAircraft =
            AccessTools.FieldRefAccess<RemoteAircraftController, UniAircraft>("_aircraft");

        private static bool VehicleIdentityMatches(JVehicle2 vehicle, ClientVehicleState state)
        {
            return vehicle != null && vehicle.Target != null
                && vehicle.Target.GetComponentInParent<JVehicle2>() == vehicle
                && string.Equals(vehicle.Data?.Name, state.DataName, StringComparison.OrdinalIgnoreCase)
                && FactionMatches(vehicle.Target, state.FactionName, state.Coalition);
        }

        private static bool FactionMatches(Target target, string faction, byte coalition) => target != null
            && !string.IsNullOrWhiteSpace(faction) && string.Equals(target.Faction, faction, StringComparison.Ordinal)
            && (byte)target.Coalition == coalition;

        private bool AircraftIdentityMatches(ClientEntityState state)
        {
            var aircraft = state.Aircraft;
            return aircraft != null && _spawner.GetCampaignAircraft(state.EntityId) == aircraft
                && _clientAircraftByInstance.TryGetValue(aircraft, out uint owner) && owner == state.EntityId
                && aircraft.Target != null && ReferenceEquals(aircraft.Target, state.BoundTarget)
                && aircraft.Target.GetComponentInParent<UniAircraft>() == aircraft
                && string.Equals(aircraft.Data?.Name, state.DataName, StringComparison.OrdinalIgnoreCase)
                && FactionMatches(aircraft.Target, state.FactionName, state.Coalition);
        }

        private bool VehicleBindingMatches(ClientVehicleState state) => VehicleIdentityMatches(state.Vehicle, state)
            && ReferenceEquals(state.Vehicle, state.BoundVehicle) && ReferenceEquals(state.Vehicle.Target, state.BoundTarget)
            && _boundClientVehicles.TryGetValue(state.Vehicle, out uint owner) && owner == state.EntityId;

        private void RememberTerminalAircraft(CampaignEntityStatePacket packet)
        {
            var owned = _spawner.GetCampaignAircraft(packet.EntityId);
            if (owned == null)
                foreach (var pair in _clientAircraftByInstance)
                    if (pair.Value == packet.EntityId && pair.Key != null) { owned = pair.Key; break; }
            _terminalClientReplicas[packet.EntityId] = new TerminalClientReplica
            {
                Packet = packet, Aircraft = owned, Root = _spawner.GetCampaignAircraftRoot(packet.EntityId),
                // The spawner owns allocations even if controller initialization
                // failed before the manager could register the reverse lookup.
                OwnsAircraft = !ReferenceEquals(_spawner.GetCampaignAircraftRoot(packet.EntityId), null)
                    && (ReferenceEquals(owned, null) || !_clientAircraftByInstance.TryGetValue(owned, out uint owner) || owner == packet.EntityId)
            };
        }

        private bool RememberTerminalVehicle(CampaignEntityStatePacket packet, ClientVehicleState state)
        {
            var terminal = new TerminalClientReplica
            { Packet = packet, Vehicle = state.BoundVehicle, Root = state.BoundRoot, VehicleDiscoveryPending = true };
            _terminalClientReplicas[packet.EntityId] = terminal;
            CompleteTerminalVehicleDiscovery(terminal, state);
            return !terminal.VehicleDiscoveryPending;
        }

        private void CompleteTerminalVehicleDiscovery(TerminalClientReplica terminal, ClientVehicleState state)
        {
            var packet = terminal.Packet;
            // A late join may already have the matching scene vehicle. Bind only
            // an unambiguous existing native; never spawn a live actor from death.
            try
            {
                if (ReferenceEquals(state.BoundVehicle, null) && HasUsableVehiclePose(packet))
                {
                    if (!TryFindMatchingClientVehicle(state,
                        _originService.AbsoluteToLocal(packet.PosX, packet.PosY, packet.PosZ), out var existing)) return;
                    if (existing != null)
                    {
                        BindClientVehicle(state, existing);
                        state.IsSpawnedPuppet = ReferenceEquals(state.BoundVehicle, existing);
                    }
                }
                terminal.VehicleDiscoveryPending = false;
            }
            finally
            {
                terminal.Vehicle = state.BoundVehicle;
                terminal.Root = state.BoundRoot;
                terminal.OwnsVehicle = !ReferenceEquals(state.BoundVehicle, null)
                    && _boundClientVehicles.TryGetValue(state.BoundVehicle, out uint owner) && owner == state.EntityId;
            }
        }

        private bool TryGetTerminalClientReplica(CampaignEntityStatePacket packet, out TerminalClientReplica terminal)
        {
            terminal = null;
            if (_disposed || _session.IsHost || packet.IsAlive || packet.EntityId == 0
                || _session.GameMode != TCAMultiplayer.Core.MultiplayerGameMode.CampaignPvE
                || !_endedEntityTombstones.Contains(packet.EntityId)
                || !_terminalClientReplicas.TryGetValue(packet.EntityId, out terminal)) return false;
            var accepted = terminal.Packet;
            return accepted.EntityType == packet.EntityType && accepted.SequenceNumber == packet.SequenceNumber
                && accepted.Destroyed == packet.Destroyed && accepted.Coalition == packet.Coalition
                && string.Equals(accepted.DataName, packet.DataName, StringComparison.Ordinal)
                && string.Equals(accepted.FactionName, packet.FactionName, StringComparison.Ordinal);
        }

        private bool TerminalVehicleMatches(TerminalClientReplica terminal)
        {
            if (terminal.VehicleDiscoveryPending) return false;
            uint id = terminal.Packet.EntityId;
            if (terminal.Vehicle == null)
                return terminal.Root == null && (!_clientVehicles.TryGetValue(id, out var absent)
                    || (absent.BoundRoot == null && absent.BoundVehicle == null && absent.Vehicle == null));
            if (!terminal.Packet.Destroyed || !_clientVehicles.TryGetValue(id, out var state)
                || !state.IsEnded || !state.IsDestroyed || !ReferenceEquals(state.BoundVehicle, terminal.Vehicle)
                || !VehicleBindingMatches(state)) return false;
            var vehicle = terminal.Vehicle;
            if (vehicle.enabled || vehicle.Target == null || !vehicle.Target.IsDestroyed
                || vehicle.Damage == null || !vehicle.Damage.IsDestroyed
                || vehicle.Damage.GetComponentInParent<JVehicle2>() != vehicle) return false;
            foreach (var puppet in vehicle.GetComponentsInChildren<CampaignVehiclePuppetController>(true))
                if (puppet != null && (puppet.enabled || ControllerVehicle(puppet) != vehicle)) return false;
            foreach (var component in vehicle.GetComponentsInChildren<Component>(true))
                if (component != null && component.GetType().FullName == "UnityEngine.AI.NavMeshAgent"
                    && component is Behaviour behaviour && behaviour.enabled) return false;
            return true;
        }

        internal bool TerminalClientReplicaMatches(CampaignEntityStatePacket packet)
        {
            if (!TryGetTerminalClientReplica(packet, out var terminal)) return false;
            if (packet.EntityType == CampaignEntityStatePacket.EntityTypeAircraft)
                return terminal.Root == null && terminal.Aircraft == null && _spawner.GetCampaignAircraft(packet.EntityId) == null
                    && _spawner.GetCampaignAircraftRoot(packet.EntityId) == null
                    && !_clientAircraft.ContainsKey(packet.EntityId);
            return packet.EntityType == CampaignEntityStatePacket.EntityTypeVehicle && TerminalVehicleMatches(terminal);
        }

        internal bool EnsureTerminalClientReplica(CampaignEntityStatePacket packet)
        {
            if (!TryGetTerminalClientReplica(packet, out var terminal)) return false;
            if (TerminalClientReplicaMatches(packet)) return true;
            if (packet.EntityType == CampaignEntityStatePacket.EntityTypeAircraft)
            {
                var owned = terminal.Aircraft;
                var current = _spawner.GetCampaignAircraft(packet.EntityId);
                if (current != null && !ReferenceEquals(current, owned)) return false;
                var currentRoot = _spawner.GetCampaignAircraftRoot(packet.EntityId);
                if (currentRoot != null && !ReferenceEquals(currentRoot, terminal.Root)) return false;
                if (terminal.Root != null)
                {
                    if (!terminal.OwnsAircraft
                        || (!ReferenceEquals(owned, null) && _clientAircraftByInstance.TryGetValue(owned, out uint owner)
                            && owner != packet.EntityId)) return false;
                    if (owned != null) VehicleWeaponPresentation.DeactivateRadar(owned.Radar);
                    terminal.Root.SetActive(false);
                    UnityEngine.Object.Destroy(terminal.Root);
                }
                _spawner.DestroyCampaignAircraft(packet.EntityId);
                if (!ReferenceEquals(owned, null) && _clientAircraftByInstance.TryGetValue(owned, out uint knownOwner)
                    && knownOwner == packet.EntityId) _clientAircraftByInstance.Remove(owned);
                if (_clientAircraft.TryGetValue(packet.EntityId, out var state) && state.IsEnded)
                { DespawnClientEntity(packet.EntityId, state); _clientAircraft.Remove(packet.EntityId); }
            }
            else if (packet.EntityType == CampaignEntityStatePacket.EntityTypeVehicle)
            {
                if (terminal.VehicleDiscoveryPending)
                {
                    if (!_clientVehicles.TryGetValue(packet.EntityId, out var pending)) return false;
                    CompleteTerminalVehicleDiscovery(terminal, pending);
                    if (terminal.VehicleDiscoveryPending) return false;
                    if (packet.Destroyed) MarkClientVehicleDestroyed(pending);
                    if (TerminalClientReplicaMatches(packet)) return true;
                }
                var owned = terminal.Vehicle;
                if (terminal.Root != null)
                {
                    if (!terminal.OwnsVehicle
                        || (_boundClientVehicles.TryGetValue(owned, out uint owner) && owner != packet.EntityId)) return false;
                    // A failed death effect or corrupted wreck is repaired by
                    // removing our allocation, never replaying native kill events.
                    terminal.Root.SetActive(false);
                    UnityEngine.Object.Destroy(terminal.Root);
                }
                if (_clientVehicles.TryGetValue(packet.EntityId, out var state)
                    && ReferenceEquals(state.BoundVehicle, owned))
                {
                    DespawnClientVehicle(state);
                    _clientVehicles.Remove(packet.EntityId);
                }
            }
            return TerminalClientReplicaMatches(packet);
        }

        internal bool ClientReplicaMatches(uint id)
        {
            if (_disposed || _session.IsHost || _endedEntityTombstones.Contains(id)) return false;
            if (_clientAircraft.TryGetValue(id, out var aircraft))
                return !aircraft.IsEnded && aircraft.IsSpawned && AircraftIdentityMatches(aircraft)
                    && aircraft.Controller != null && aircraft.Controller.enabled && aircraft.Aircraft.gameObject.activeInHierarchy
                    && aircraft.Controller.gameObject == aircraft.Aircraft.gameObject
                    && ReferenceEquals(AircraftBuffer(aircraft.Controller), aircraft.Buffer)
                    && ControllerAircraft(aircraft.Controller) == aircraft.Aircraft;
            if (_clientVehicles.TryGetValue(id, out var vehicle))
                return !vehicle.IsEnded && !vehicle.IsDestroyed && VehicleBindingMatches(vehicle)
                    && vehicle.Controller != null && vehicle.Controller.enabled && !vehicle.Vehicle.enabled
                    && vehicle.Vehicle.gameObject.activeInHierarchy && vehicle.Controller.gameObject == vehicle.Vehicle.gameObject
                    && ReferenceEquals(VehicleBuffer(vehicle.Controller), vehicle.Buffer)
                    && ControllerVehicle(vehicle.Controller) == vehicle.Vehicle;
            return false;
        }

        private void ValidateCurrentReplicaBinding(uint id)
        {
            if (_clientAircraft.TryGetValue(id, out var aircraft) && aircraft.IsSpawned)
            {
                if (!AircraftIdentityMatches(aircraft))
                {
                    // The spawner owns the native instance by entity ID. Never
                    // destroy a possibly swapped state.Aircraft reference.
                    ReleaseAircraftForRepair(aircraft);
                }
                else if (!ClientReplicaMatches(id))
                {
                    aircraft.Aircraft.gameObject.SetActive(true);
                    aircraft.Controller = aircraft.Aircraft.GetComponent<RemoteAircraftController>()
                        ?? aircraft.Aircraft.gameObject.AddComponent<RemoteAircraftController>();
                    aircraft.Controller.Initialize(aircraft.Buffer, _originService);
                    aircraft.Controller.enabled = true;
                }
            }
            if (_clientVehicles.TryGetValue(id, out var vehicle) && !ReferenceEquals(vehicle.Vehicle, null))
            {
                if (!VehicleBindingMatches(vehicle)) ReleaseVehicleForRepair(vehicle);
                else if (!ClientReplicaMatches(id))
                {
                    vehicle.Vehicle.gameObject.SetActive(true);
                    MakeVehiclePuppet(vehicle, vehicle.Vehicle);
                }
            }
        }

        // Temporary native invalidation is deliberately separate from terminal
        // RemoveClientReplica. Accepted sequence, world identity and lifetime
        // survive; no kill, mission event or tombstone is generated.
        internal bool InvalidateClientReplicaForRepair(uint id, Target expectedTarget)
        {
            if (_disposed || _session.IsHost || _endedEntityTombstones.Contains(id)) return false;
            if (_clientAircraft.TryGetValue(id, out var aircraft) && !aircraft.IsEnded
                && aircraft.LastPacket.IsAlive
                && ReferenceEquals(aircraft.BoundTarget, expectedTarget))
            { ReleaseAircraftForRepair(aircraft); return true; }
            if (_clientVehicles.TryGetValue(id, out var vehicle) && !vehicle.IsEnded && !vehicle.IsDestroyed
                && vehicle.LastPacket.IsAlive && ReferenceEquals(vehicle.BoundTarget, expectedTarget))
            { ReleaseVehicleForRepair(vehicle); return true; }
            return false;
        }

        private void ReleaseAircraftForRepair(ClientEntityState state)
        {
            var owned = _spawner.GetCampaignAircraft(state.EntityId);
            if (owned != null)
            {
                VehicleWeaponPresentation.DeactivateRadar(owned.Radar);
                owned.gameObject.SetActive(false);
            }
            if (!ReferenceEquals(owned, null)) _clientAircraftByInstance.Remove(owned);
            _spawner.DestroyCampaignAircraft(state.EntityId);
            state.Aircraft = null; state.BoundTarget = null; state.Controller = null; state.IsSpawned = false;
            // Preserve interpolation and the accepted packet. Existing spawn
            // throttling and queue budget govern the replacement.
        }

        private void ReleaseVehicleForRepair(ClientVehicleState state)
        {
            var owned = state.BoundVehicle;
            if (!ReferenceEquals(owned, null) && _boundClientVehicles.TryGetValue(owned, out uint owner) && owner == state.EntityId)
            {
                _boundClientVehicles.Remove(owned);
                if (state.BoundRoot != null) { state.BoundRoot.SetActive(false); UnityEngine.Object.Destroy(state.BoundRoot); }
            }
            state.Vehicle = null; state.BoundVehicle = null; state.BoundTarget = null;
            state.BoundRoot = null;
            state.Controller = null; state.IsSpawnedPuppet = false;
        }
    }
}
