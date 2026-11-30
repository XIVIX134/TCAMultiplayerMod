using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        private readonly NativeInputCoverage _nativeInputCoverage = new NativeInputCoverage();

        private static bool InputSequenceCovered(uint request, uint covered) => NativeInputCoverage.Covers(request, covered);

        private bool IsAircraftInputCoverageSatisfied(ulong peer, WorldActorState state)
        {
            if (_session.IsHost || peer != _session.LocalPeerId || _nativeInputCoverage == null) return true;
            uint life = _session.GetLocalPlayer()?.LifeId ?? 0;
            return _nativeInputCoverage.Satisfied(Scope, life, state);
        }

        private void ObserveAuthoritativeInputCoverage(WorldRecord record)
        {
            if (_session.IsHost || record.Owner != _session.LocalPeerId) return;
            // Metadata-only adapter users have no input channel to seed.
            if (_inputs == null || _states == null) return;
            if (!record.Scope.Equals(Scope)) return;
            if (record.Kind == WorldObjectKind.Aircraft)
            {
                _inputs.ContinueSequences(Scope, record.Life, WorldActorState.Deserialize(record.Payload));
                return;
            }
            WorldInputKind kind;
            switch (record.Kind)
            {
                case WorldObjectKind.Bullet: kind = WorldInputKind.GunShot; break;
                case WorldObjectKind.Countermeasure: kind = WorldInputKind.Countermeasure; break;
                case WorldObjectKind.Munition: kind = WorldInputKind.MunitionRelease; break;
                default: return;
            }
            var motion = WorldMotionState.Deserialize(record.Payload);
            var player = _session.GetLocalPlayer();
            if (motion == null || motion.Request == 0 || player == null || record.Life != player.LifeId
                || motion.Epoch != player.LoadoutEpoch) return;
            _nativeInputCoverage.Observe(Scope, record.Life, motion.Epoch, kind, motion.Request);
            if (_views.TryGetValue(motion.Source, out var source) && source.Record.Kind == WorldObjectKind.Aircraft
                && source.Record.Owner == player.PeerId && source.Record.Life == player.LifeId)
            {
                var actor = WorldActorState.Deserialize(source.Record.Payload);
                if (!_nativeInputCoverage.Satisfied(Scope, player.LifeId, actor) && !source.Application.Pending)
                { source.Application.Invalidate(); _viewSchedule.Changed(source.Record.Id, source.Record.Kind); }
            }
        }

        private void PublishAircraftInputCoverage(ulong peer, WorldInput input)
        {
            if (!Active || !_session.IsHost || !Scope.Equals(input.Scope) || input.Sequence == 0
                || (input.Kind != WorldInputKind.GunShot && input.Kind != WorldInputKind.Countermeasure
                    && input.Kind != WorldInputKind.MunitionRelease)
                || !_playerObjects.TryGetValue(peer, out ulong id) || !World.Objects.TryGetValue(id, out var record)
                || record.Life != input.Life || record.Owner != peer || _session.GetPlayer(peer)?.LifeId != input.Life)
                return;
            var actor = WorldActorState.Deserialize(record.Payload);
            if (actor == null || actor.LoadoutEpoch != input.LoadoutEpoch) return;
            if (!actor.Alive) { _inputs.CoveragePublished(peer, input); return; }
            // The channel has finished the handler/refusal or permanently sealed
            // a missing request. Never publish the last (or greatest) arrival as
            // a prefix: lower requests may still be admissible and in flight.
            // Missing/restoring replicas retain their canonical budget. A pure
            // refusal/seal still has to publish its continuation barrier before
            // the join baseline, even when no native body is available to read.
            var aircraft = GetPlayerAircraft(peer);
            if (!ReferenceEquals(aircraft, null) && aircraft != null && !IsNativeActorRestoring(peer)) CaptureAmmo(peer, actor);
            actor.GunInputSequence = _inputs.CompletedSequence(peer, input.Life, WorldInputKind.GunShot);
            actor.CountermeasureInputSequence = _inputs.CompletedSequence(peer, input.Life, WorldInputKind.Countermeasure);
            actor.ReleaseInputSequence = _inputs.CompletedSequence(peer, input.Life, WorldInputKind.MunitionRelease);
            _states.SendRecordReliably(World.Update(id, actor.Serialize()));
            _inputs.CoveragePublished(peer, input);
        }
    }
}
