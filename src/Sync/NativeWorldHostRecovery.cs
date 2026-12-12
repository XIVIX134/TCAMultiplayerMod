using System;
using Falcon;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        // Presence/ownership only: healthy host ammunition, fuel, locks and
        // damage remain native authority, even when the last snapshot is older.
        private static bool HasRequiredAircraftStructure(WorldRecord record, WorldActorState state, UniAircraft aircraft)
        {
            if (record == null || state == null || ReferenceEquals(aircraft, null) || aircraft == null || aircraft.Data == null
                || !string.Equals(aircraft.Data.Name, record.Archetype, StringComparison.OrdinalIgnoreCase)
                || aircraft.Target == null || !ReferenceEquals(aircraft.Target.GetComponentInParent<UniAircraft>(), aircraft)
                || aircraft.Damage == null || !ReferenceEquals(aircraft.Damage.GetComponentInParent<UniAircraft>(), aircraft)
                || aircraft.Rigidbody == null || !ReferenceEquals(aircraft.Rigidbody.GetComponentInParent<UniAircraft>(), aircraft)
                || aircraft.Fuel == null || aircraft.WeaponControls == null
                || aircraft.FireControl == null || !ReferenceEquals(aircraft.FireControl.OwnShip, aircraft)
                || aircraft.Stores == null || !ReferenceEquals(aircraft.Stores.OwnShip, aircraft)
                || aircraft.Stores.StationToLaunchers == null || aircraft.Stores.StationToSpawnedStore == null
                || aircraft.Countermeasures == null || !ReferenceEquals(aircraft.Countermeasures.Ownship, aircraft)
                || aircraft.Radar == null
                || !ReferenceEquals(aircraft.Radar.OwnTarget, aircraft.Target)) return false;
            // Both helpers are always created by UniAircraft, including unarmed
            // types. Only the gun is optional; a consumed canonical gun budget
            // or the native catalog can require it independently of its count.
            var gun = aircraft.FireControl.Gun;
            if ((state.GunAmmo >= 0 || state.AmmoBeltCursor >= 0 || GameDataAircraft.HasGun(record.Archetype)) && gun == null)
                return false;
            if (gun != null && !ReferenceEquals(gun.OwnTarget, aircraft.Target)) return false;
            foreach (var launcher in aircraft.Stores.StationToLaunchers.Values)
                if (launcher == null) return false;
            return true;
        }

        internal bool TryGetCurrentAircraftRecord(ulong peer, out WorldRecord record, out WorldActorState state)
        {
            record = null; state = null;
            var player = _session.GetPlayer(peer);
            if (player == null) return false;
            WorldRecord current = null;
            if (_playerObjects.TryGetValue(peer, out ulong id)) World.Objects.TryGetValue(id, out current);
            // Clients receive canonical aircraft records without the host's
            // player-object index. Their same-life repair marker still owns the
            // current record and must not depend on that host-only index.
            if (current == null && !_session.IsHost)
                foreach (var candidate in World.Objects.Values)
                    if (candidate.Kind == WorldObjectKind.Aircraft && candidate.Owner == peer
                        && candidate.Life == player.LifeId && candidate.Scope.Equals(Scope))
                    { current = candidate; break; }
            if (current == null || !current.Scope.Equals(Scope)
                || current.Kind != WorldObjectKind.Aircraft || current.Owner != peer || current.Life == 0 || current.Life != player.LifeId)
                return false;
            record = current; state = WorldActorState.Deserialize(current.Payload);
            return state != null && state.Motion.PlayerId == peer && state.Alive;
        }

        // This narrower predicate is also suitable for damage-baseline capture:
        // detecting a broken helper must not prevent the first damage snapshot
        // needed to admit a non-destructive same-life repair.
        private bool IsNativeActorRestorePending(ulong peer)
        {
            if (peer == _session.LocalPeerId && LocalRepairPending?.Invoke() == true) return true;
            if (!TryGetCurrentAircraftRecord(peer, out var record, out _)) return false;
            return (_restoringActors != null && _restoringActors.ContainsKey(record.Id))
                || (_damageBodies != null && _damageBodies.TryGetValue(record.Id, out var body) && body.RestorePending);
        }

        // Called before dispatch, including rearm. Refusal still reaches input
        // coverage publication; IsNativeActorRestoring protects its old budgets.
        private bool IsNativeAircraftCommandReady(ulong peer, WorldInput input)
        {
            if (!Active || !_session.IsHost || input == null || !input.Scope.Equals(Scope)
                || !TryGetCurrentAircraftRecord(peer, out var record, out var state)
                || record.Life != input.Life || state.LoadoutEpoch != input.LoadoutEpoch
                || _session.GetPlayer(peer).LoadoutEpoch != input.LoadoutEpoch
                || !_session.IsCurrentLiveLife(peer, input.Life)) return false;
            return !IsNativeActorRestoring(peer);
        }
    }
}
