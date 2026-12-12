using System;
using System.Collections.Generic;
using System.Linq;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        // Native restoration ownership only; canonical records retain all state.
        private readonly Dictionary<ulong, UniAircraft> _restoringActors = new Dictionary<ulong, UniAircraft>();
        internal Func<bool> LocalRepairPending;
        internal Func<Target, bool, bool> LocalRadarRestore;

        private bool IsCanonicalTargetTerminal(ulong id)
        {
            if (id == 0) return false;
            if (World.IsRetired(id)) return true;
            if (!World.Objects.TryGetValue(id, out var record)) return false;
            if (record.Kind == WorldObjectKind.Aircraft) return WorldActorState.Deserialize(record.Payload)?.Alive == false;
            if (record.Kind == WorldObjectKind.Vehicle || record.Kind == WorldObjectKind.CampaignAircraft)
                return !PacketSerializer.DeserializeCampaignEntityState(record.Payload).IsAlive;
            return false;
        }

        internal bool CanRepairLocalAircraft(WorldRecord actor)
        {
            var player = _session.GetLocalPlayer();
            if (!Active || actor == null || actor.Kind != WorldObjectKind.Aircraft || !actor.Scope.Equals(Scope)
                || actor.Owner != _session.LocalPeerId || player == null || actor.Life != player.LifeId
                || !_session.IsCurrentLiveLife(player.PeerId, actor.Life) || _session.RestoreAircraftOnJoin
                || _session.StateMachine.CurrentState != GameState.InGame || LocalLoadoutEditing?.Invoke() == true
                || RearmPending || _queuedRearm != null
                || !World.Objects.TryGetValue(actor.Id, out var current) || current.Life != actor.Life) return false;
            var state = WorldActorState.Deserialize(current.Payload);
            if (state == null || !state.Alive || state.LoadoutEpoch != player.LoadoutEpoch
                || !IsAircraftInputCoverageSatisfied(player.PeerId, state)
                || GetLocalAircraftRepairDamage(current) == null) return false;
            return !_predictedBullets.Values.Any(p => PredictionUsesBudget(p.Life, p.State.Epoch, actor.Life, state.LoadoutEpoch)
                    && !InputSequenceCovered(p.State.Request, state.GunInputSequence))
                && !_predictedCountermeasures.Values.Any(p => PredictionUsesBudget(p.Life, p.State.Epoch, actor.Life, state.LoadoutEpoch)
                    && !InputSequenceCovered(p.State.Request, state.CountermeasureInputSequence))
                && !_predictedMunitions.Values.Any(p => PredictionUsesBudget(p.Life, p.State.Epoch, actor.Life, state.LoadoutEpoch)
                    && !InputSequenceCovered(p.State.Request, state.ReleaseInputSequence));
        }

        // Admission requires a real canonical damage baseline before suspending
        // its native source. This pure record check is also rerun by invalidation
        // immediately before the factory; no view receipt or native access can
        // manufacture the missing first baseline.
        internal WorldRecord GetLocalAircraftRepairDamage(WorldRecord actor)
        {
            if (actor == null || actor.Kind != WorldObjectKind.Aircraft || actor.Owner != _session.LocalPeerId
                || !actor.Scope.Equals(Scope) || !World.Objects.TryGetValue(actor.Id, out var current)
                || current.Kind != actor.Kind || current.Owner != actor.Owner || current.Life != actor.Life
                || !current.Scope.Equals(actor.Scope) || current.Archetype != actor.Archetype) return null;
            WorldRecord required = null;
            foreach (var record in World.Objects.Values)
            {
                if (record.Kind != WorldObjectKind.Damage || record.Owner != actor.Owner || record.Life != actor.Life
                    || !record.Scope.Equals(actor.Scope) || record.Archetype != actor.Archetype
                    || WorldDamageState.Deserialize(record.Payload)?.Actor != actor.Id) continue;
                // One native damage body has one canonical damage identity.
                // Conflicting identities are not a usable reconstruction source.
                if (required != null) return null;
                required = record;
            }
            return required;
        }

        internal bool InvalidateLocalNativeViewsForRepair(WorldRecord actor, UniAircraft expectedRoot)
        {
            if (!CanRepairLocalAircraft(actor) || !ReferenceEquals(_localAircraftForLife(actor.Life), expectedRoot)) return false;
            var current = World.Objects[actor.Id];
            _restoringActors[actor.Id] = expectedRoot;
            _targets.Remove(actor.Id); // Historical source-to-ID attribution remains.
            if (_damageBodies.TryGetValue(actor.Id, out var body)) body.RestorePending = true;
            InvalidateRepairView(current);
            foreach (var damage in World.Objects.Values.Where(r => r.Kind == WorldObjectKind.Damage && r.Owner == actor.Owner && r.Life == actor.Life).ToArray())
                if (WorldDamageState.Deserialize(damage.Payload)?.Actor == actor.Id) InvalidateRepairView(damage);
            return true;
        }

        private void InvalidateRepairView(WorldRecord record)
        {
            if (!_views.TryGetValue(record.Id, out var view))
            { _views[record.Id] = view = new View(); _viewSchedule.Register(record.Id); }
            view.Record = record; view.Native = null;
            if (record.Kind != WorldObjectKind.Damage) view.AppliedVersion = 0;
            view.NativeLoadoutEpoch = 0;
            view.Application.Invalidate(); _viewSchedule.Changed(record.Id, record.Kind);
        }

        internal bool IsNativeActorRestoring(ulong peer)
        {
            if (IsNativeActorRestorePending(peer)) return true;
            if (!_session.IsHost || !TryGetCurrentAircraftRecord(peer, out var record, out var state)) return false;
            // Once a peer's session life has ended (e.g. host entered critical burn or
            // ejected and SpawnManager moved LocalAircraft to _deadHusk), RestoreHostAircraft
            // no longer runs for this life. Treating _localAircraft == null as "restoring"
            // blocks all subsequent fire/impact/weapon damage on the burning husk and
            // permanently wedges IsLossConfirmed / respawn!
            if (!_session.IsCurrentLiveLife(peer, record.Life)) return false;
            var aircraft = GetPlayerAircraft(peer);
            // A pre-existing component failure is already unsafe to capture or
            // command before the next scheduled restoration pass detects it.
            return !HasRequiredAircraftStructure(record, state, aircraft)
                || !_damageBodies.TryGetValue(record.Id, out var body)
                || !ReferenceEquals(body.Root, aircraft) || !ReferenceEquals(body.Target, aircraft.Target);
        }

        private bool IsLocalNativeInputBlocked(Target source)
        {
            if (ReferenceEquals(source, null)) return false;
            bool blocked = LocalRepairPending?.Invoke() == true;
            if (!blocked && TryGetCurrentAircraftRecord(_session.LocalPeerId, out var localRecord, out var state))
                blocked = IsNativeActorRestoring(_session.LocalPeerId)
                    || !HasRequiredAircraftStructure(localRecord, state, _localAircraft());
            if (!blocked) return false;
            ulong id = ResolveTargetId(source);
            return (World.Objects.TryGetValue(id, out var actor) && actor.Kind == WorldObjectKind.Aircraft && actor.Owner == _session.LocalPeerId)
                || ReferenceEquals(_localAircraft()?.Target, source) || ReferenceEquals(UniAircraft.Player?.Target, source);
        }

        private bool FinishLocalNativeRepair()
        {
            if (_restoringActors == null) return true;
            foreach (ulong id in _restoringActors.Keys.ToArray())
            {
                if (!World.Objects.TryGetValue(id, out var actor) || actor.Owner != _session.LocalPeerId) continue;
                if (_damageBodies.TryGetValue(id, out var body)) body.RestorePending = false;
                _restoringActors.Remove(id);
            }
            return true;
        }
    }
}
