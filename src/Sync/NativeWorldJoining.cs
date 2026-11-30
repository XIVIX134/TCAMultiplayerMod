using System.Linq;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using UnityEngine;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        internal uint? GetAircraftInputStream(ulong peer)
        {
            var player = _session.GetPlayer(peer);
            if (!Active || !Scope.Equals(new WorldScope(_session.SessionId, _session.MatchId))
                || player == null || !player.IsConnected || !player.IsAlive || player.IsJoiningMission
                || player.IsAwaitingRespawn || _pendingAircraftStreams.Contains((peer, player.LifeId))) return null;
            WorldRecord record = null;
            if (_playerObjects.TryGetValue(peer, out ulong id)) World.Objects.TryGetValue(id, out record);
            if (record == null || record.Kind != WorldObjectKind.Aircraft || record.Owner != peer || record.Life != player.LifeId)
                record = World.Objects.Values.FirstOrDefault(r => r.Kind == WorldObjectKind.Aircraft
                    && r.Owner == peer && r.Life == player.LifeId);
            var actor = record == null ? null : WorldActorState.Deserialize(record.Payload);
            return actor != null && actor.Alive ? (uint?)actor.Motion.SequenceNumber : null;
        }

        internal bool CanObserveLocalNativeRadar()
        {
            if (LocalRepairPending?.Invoke() == true) return false;
            var player = _session.GetLocalPlayer();
            var record = GetLocalAircraftRecord();
            if (player == null || !player.IsAlive || record == null) return true;
            var state = WorldActorState.Deserialize(record.Payload);
            return state != null && HasRequiredAircraftStructure(record, state, _localAircraft());
        }

        private WorldInventory _joinBaseline;
        internal void ResetReturningInput(ulong peer)
        {
            // LobbySessionFlow invokes this only after validating the scoped Ready
            // operation and committing entry. Failed/cancelled joins must not reset it.
            var player = _session.GetPlayer(peer);
            if (!Active || !_session.IsHost || player == null || !player.IsConnected
                || player.IsJoiningMission || player.ParticipatedMatch != Scope.Match) return;
            _inputs.SealPeer(peer);
            _inputs.ResetPeer(peer);
            if (player.IsAlive && _playerObjects.TryGetValue(peer, out ulong actorId)
                && World.Objects.TryGetValue(actorId, out var actor) && actor.Life == player.LifeId)
                _pendingAircraftStreams.Add((peer, player.LifeId));
            _remotes.ResetReturningMotion(peer, player.LifeId);
        }
        internal byte[] CaptureJoinBaseline(ulong peer)
        { _inputs.SealPeer(peer); CaptureScoreState(); return _states.CaptureJoinBaseline(peer); }
        internal void AcceptJoinBaseline(byte[] frame)
        {
            var inventory = WorldCodec.ReadInventory(frame);
            if (inventory == null || !inventory.Scope.Equals(Scope)) return;
            _joinBaseline = inventory;
            _states.AcceptJoinBaseline(frame);
            foreach (var item in inventory.Objects)
                if (_views.TryGetValue(item.Id, out var view))
                { view.Application.Invalidate(); _viewSchedule.Changed(item.Id, view.Record.Kind); }
        }

        internal bool JoinBaselineApplied()
        {
            if (_joinBaseline == null || !_joinBaseline.Scope.Equals(Scope) || !_inputs.HasClock) return false;
            foreach (var item in _joinBaseline.Objects)
            {
                if (World.IsRetired(item.Id)) continue;
                if (!World.Objects.TryGetValue(item.Id, out var record) || ReplicatedWorld.Newer(item.Version, record.Version)) return false;
                // A returning local aircraft is restored after the host's enter grant.
                // All other required objects must have actually passed their native adapter.
                if (IsLocalAircraftRecord(record)) continue;
                // Map content outside this peer's distance-loader range cannot be verified
                // until it loads; its deferred record applies then and does not block entry.
                if (record.Kind == WorldObjectKind.MapChange && _views.TryGetValue(item.Id, out var map)
                    && map.Application.Deferred && map.Application.LastAttemptVersion == record.Version) continue;
                if (!_views.TryGetValue(item.Id, out var view) || view.AppliedVersion == 0
                    || ReplicatedWorld.Newer(item.Version, view.AppliedVersion)
                    || !view.Application.IsVerified(record.Version)) return false;
            }
            return true;
        }

        private bool IsLocalAircraftRecord(WorldRecord record)
        {
            if (record.Kind == WorldObjectKind.Aircraft) return record.Owner == _session.LocalPeerId;
            if (record.Kind != WorldObjectKind.Damage) return false;
            var damage = WorldDamageState.Deserialize(record.Payload);
            return damage != null && World.Objects.TryGetValue(damage.Actor, out var actor)
                && actor.Kind == WorldObjectKind.Aircraft && actor.Owner == _session.LocalPeerId;
        }

        internal string ValidateMissionEntry(ulong peer)
        {
            if (_session.IsCampaignPvE && _campaignRuntime.Runtime?.IsMissionComplete == true)
                return "This mission has finished. Wait for the host to choose the next mission.";
            var player = _session.GetPlayer(peer);
            if (player == null) return "The player is no longer in this lobby.";
            if (player.ParticipatedMatch == _session.MatchId && player.IsAlive && !player.AwaitingFirstAircraft
                && (!_playerObjects.TryGetValue(peer, out var id) || !World.Objects.ContainsKey(id)))
                return "Your previous aircraft is still being recovered. Try joining again shortly.";
            if (player.ParticipatedMatch != _session.MatchId && _session.IsCampaignPvE && _campaignRuntime.PilotsAvailable <= 0)
                return "No pilots remain in this mission. Wait for the next mission.";
            return null;
        }

        internal WorldRecord GetLocalAircraftRecord()
        {
            var player = _session.GetLocalPlayer();
            return Active && Scope.Equals(new WorldScope(_session.SessionId, _session.MatchId)) && player != null
                ? World.Objects.Values.FirstOrDefault(r => r.Kind == WorldObjectKind.Aircraft && r.Owner == player.PeerId
                    && r.Life == player.LifeId && r.Scope.Equals(Scope)) : null;
        }

        internal bool RestoreLocalAircraftPose()
        {
            var aircraft = _localAircraft();
            var record = GetLocalAircraftRecord();
            if (aircraft == null || record == null
                || !string.Equals(aircraft.Data?.Name, record.Archetype, System.StringComparison.OrdinalIgnoreCase)) return false;
            var actor = WorldActorState.Deserialize(record.Payload);
            if (actor == null || !actor.Alive) return false;
            var m = actor.Motion;
            var position = _origin.AbsoluteToLocal(m.PosX, m.PosY, m.PosZ);
            var rotation = new Quaternion(m.RotX, m.RotY, m.RotZ, m.RotW);
            aircraft.transform.SetPositionAndRotation(position, rotation);
            var body = aircraft.GetComponent<Rigidbody>();
            if (body != null)
            {
                body.position = position; body.rotation = rotation;
                body.velocity = new Vector3(m.VelX, m.VelY, m.VelZ);
                body.angularVelocity = new Vector3(m.AngVelX, m.AngVelY, m.AngVelZ);
            }
            return true;
        }

        internal bool EnsureLocalAircraftRestored()
        {
            var player = _session.GetLocalPlayer();
            if (player == null || !_session.IsCurrentLiveLife(player.PeerId, player.LifeId)) return false;
            var aircraft = GetLocalAircraftRecord();
            var actor = aircraft == null ? null : WorldActorState.Deserialize(aircraft.Payload);
            if (actor == null || !actor.Alive || actor.Motion.PlayerId != player.PeerId) return false;
            if (!_inputs.HasClock || !_views.TryGetValue(aircraft.Id, out var actorView)
                || !ApplyAndVerify(actorView, ReadNativeAuditTime()) || actorView.Native == null) return false;
            bool hasDamage = false;
            foreach (var record in World.Objects.Values.ToArray())
            {
                if (record.Kind != WorldObjectKind.Damage || record.Life != player.LifeId || !record.Scope.Equals(Scope)
                    || WorldDamageState.Deserialize(record.Payload)?.Actor != aircraft.Id) continue;
                hasDamage = true;
                if (!_views.TryGetValue(record.Id, out var view) || !ApplyAndVerify(view, ReadNativeAuditTime()) || view.Native == null) return false;
            }
            if (!hasDamage || !_session.IsCurrentLiveLife(player.PeerId, player.LifeId) || !aircraft.Scope.Equals(Scope)) return false;
            if (LocalRepairPending?.Invoke() == true || _session.RestoreAircraftOnJoin)
            {
                bool terminal = IsCanonicalTargetTerminal(actor.RadarTarget);
                var target = terminal ? null : ResolveTarget(actor.RadarTarget);
                if (actor.RadarTarget != 0 && target == null && !terminal) return false;
                if (LocalRadarRestore?.Invoke(target, actor.RadarActive) != true) return false;
            }
            return LocalAircraftRestored() && FinishLocalNativeRepair();
        }

        // Passive query used by admission/probes. Repair transactions explicitly
        // call EnsureLocalAircraftRestored; observing status never runs adapters.
        internal bool LocalAircraftRestored()
        {
            var player = _session.GetLocalPlayer();
            if (player == null || !_session.IsCurrentLiveLife(player.PeerId, player.LifeId)) return false;
            var record = GetLocalAircraftRecord();
            var state = record == null ? null : WorldActorState.Deserialize(record.Payload);
            if (state == null || !state.Alive || state.Motion.PlayerId != player.PeerId || !_inputs.HasClock
                || !_views.TryGetValue(record.Id, out var view) || !view.Application.IsVerified(record.Version)) return false;
            return LocalAircraftNativeMatches(record, state, view);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private bool LocalAircraftNativeMatches(WorldRecord record, WorldActorState state, View view)
        {
            var native = _localAircraft();
            if (!HasRequiredAircraftStructure(record, state, native) || !ReferenceEquals(view.Native, native) || native.Target == null || native.Damage == null
                || native.Damage.IsDestroyed || !string.Equals(native.Data?.Name, record.Archetype, System.StringComparison.OrdinalIgnoreCase)
                || !IsAircraftInputCoverageSatisfied(record.Owner, state) || !StoresMatch(native, state)
                || !AmmoMatches(record.Owner, state) || !AmmoBeltMatches(record.Owner, state)) return false;
            bool hasDamage = false;
            foreach (var damageRecord in World.Objects.Values)
            {
                if (damageRecord.Kind != WorldObjectKind.Damage || damageRecord.Life != record.Life || damageRecord.Owner != record.Owner) continue;
                var damage = WorldDamageState.Deserialize(damageRecord.Payload);
                if (damage == null || damage.Actor != record.Id) continue;
                hasDamage = true;
                if (!_views.TryGetValue(damageRecord.Id, out var damageView) || !damageView.Application.IsVerified(damageRecord.Version)
                    || !_damageBodies.TryGetValue(record.Id, out var body) || !ReferenceEquals(body.Root, native)
                    || !ReferenceEquals(body.Target, native.Target) || damage.Parts.Length != body.Parts.Length
                    || damage.Parts.Any(p => !body.ByKey.ContainsKey(p.Key)) || !DamageMatches(body, damage, false, out _)) return false;
            }
            return hasDamage;
        }
    }
}
