using System;
using System.Linq;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        // This is a native application check, not a new combat authority. The
        // host calls it only while restoring a missing replica, before capture.
        private bool EnsureAircraftSystems(View view, WorldActorState state, bool newEpoch)
        {
            ulong peer = view.Record.Owner;
            var player = _session.GetPlayer(peer);
            var aircraft = GetPlayerAircraft(peer);
            if (player == null || player.LifeId != view.Record.Life || aircraft == null
                || !ReferenceEquals(view.Native, aircraft) || state.LoadoutEpoch != player.LoadoutEpoch) return false;
            if (!HasRequiredAircraftStructure(view.Record, state, aircraft))
            {
                MarkNativeMismatch(view);
                // The owner's fresh radar intent is deliberately not replayed,
                // but its required native sensor must still belong to this root.
                // Missing helpers need the existing same-life factory, not an
                // absent-capability payload or a synthetic replacement helper.
                if (peer == _session.LocalPeerId) RebuildLivingLocalAircraft?.Invoke(view.Record, aircraft);
                else _remotes.RemovePeerForLife(peer, view.Record.Life);
                return false;
            }
            if (!IsAircraftInputCoverageSatisfied(peer, state)) return DeferNativeApplication(view);
            if (peer == _session.LocalPeerId && LocalLoadoutEditing?.Invoke() == true) return DeferNativeApplication(view);
            if (peer == _session.LocalPeerId && RearmPending && !newEpoch)
                return DeferNativeApplication(view);
            ObserveAcceptedNativeRearm(view, state, newEpoch);
            if (peer == _session.LocalPeerId && newEpoch) _pendingRearm = 0;
            if (peer == _session.LocalPeerId && HasQueuedNativeRearm(view.Record.Life)) return DeferNativeApplication(view);

            bool releasePending = peer == _session.LocalPeerId && _predictedMunitions.Values.Any(p =>
                PredictionUsesBudget(p.Life, p.State.Epoch, view.Record.Life, state.LoadoutEpoch)
                    && !InputSequenceCovered(p.State.Request, state.ReleaseInputSequence));
            bool shotsPending = peer == _session.LocalPeerId && (_predictedBullets.Values.Any(p =>
                PredictionUsesBudget(p.Life, p.State.Epoch, view.Record.Life, state.LoadoutEpoch)
                    && !InputSequenceCovered(p.State.Request, state.GunInputSequence))
                || _predictedCountermeasures.Values.Any(p =>
                    PredictionUsesBudget(p.Life, p.State.Epoch, view.Record.Life, state.LoadoutEpoch)
                        && !InputSequenceCovered(p.State.Request, state.CountermeasureInputSequence)));
            // A release can overlap a snapshot including that release. Until its
            // existing prediction settles, neither queue shape is authoritative.
            if (releasePending || shotsPending) return DeferNativeApplication(view);
            if (!ApplyStores(peer, state, newEpoch, view)) return false;
            if (!AmmoMatches(peer, state))
            {
                MarkNativeMismatch(view);
                if (!ApplyAmmo(peer, state)) return false;
            }
            if (!AmmoBeltMatches(peer, state))
            {
                MarkNativeMismatch(view);
                if (!ApplyAmmoBelt(peer, state)) return false;
            }
            // Owner radar intent is an input stream. Reapplying an older actor
            // snapshot would erase a fresh local lock before host acceptance.
            if (peer != _session.LocalPeerId)
            {
                bool terminal = IsCanonicalTargetTerminal(state.RadarTarget);
                var target = terminal ? null : ResolveTarget(state.RadarTarget);
                if (state.RadarTarget != 0 && target == null && !terminal) return DeferNativeApplication(view);
                if (!Combat.RadarSyncSystem.NativeRadarMatches(aircraft.Radar, aircraft.Target, target, state.RadarActive))
                    MarkNativeMismatch(view);
                if (RadarState == null || !RadarState.Invoke(peer, target, state.RadarActive)) return false;
            }
            view.NativeLoadoutEpoch = state.LoadoutEpoch;
            return AmmoMatches(peer, state) && AmmoBeltMatches(peer, state);
        }

        internal static bool PredictionUsesBudget(uint predictionLife, uint predictionEpoch, uint life, uint epoch)
            => life != 0 && epoch != 0 && predictionLife == life && predictionEpoch == epoch;

        private void ExpectedAmmo(ulong peer, WorldActorState state, out int gun, out int flares, out int chaff)
        {
            gun = state.GunAmmo; flares = state.Flares; chaff = state.Chaff;
            if (peer != _session.LocalPeerId) return;
            uint life = _session.GetPlayer(peer)?.LifeId ?? 0;
            if (gun >= 0) gun = Math.Max(0, gun - _predictedBullets.Values.Count(p =>
                PredictionUsesBudget(p.Life, p.State.Epoch, life, state.LoadoutEpoch)
                    && !InputSequenceCovered(p.State.Request, state.GunInputSequence)));
            foreach (var pending in _predictedCountermeasures.Values)
                if (PredictionUsesBudget(pending.Life, pending.State.Epoch, life, state.LoadoutEpoch)
                    && !InputSequenceCovered(pending.State.Request, state.CountermeasureInputSequence))
                { if (pending.Flare) flares--; else chaff--; }
            if (state.Flares >= 0) flares = Math.Max(0, flares);
            if (state.Chaff >= 0) chaff = Math.Max(0, chaff);
        }

        private bool AmmoMatches(ulong peer, WorldActorState state)
        {
            var aircraft = GetPlayerAircraft(peer);
            if (aircraft == null) return false;
            ExpectedAmmo(peer, state, out int gun, out int flares, out int chaff);
            return (state.GunAmmo < 0 || (aircraft.FireControl?.Gun != null && aircraft.FireControl.Gun.Ammo == gun))
                && (state.Flares < 0 || (aircraft.Countermeasures != null && FlareAmmo(aircraft.Countermeasures) == flares))
                && (state.Chaff < 0 || (aircraft.Countermeasures != null && ChaffAmmo(aircraft.Countermeasures) == chaff));
        }

        private bool ApplyAmmo(ulong peer, WorldActorState state)
        {
            var aircraft = GetPlayerAircraft(peer);
            if (aircraft == null || !IsAircraftInputCoverageSatisfied(peer, state)) return false;
            ApplyOnlineAmmoLimits(aircraft);
            if (peer == _session.LocalPeerId && RearmPending) return false;
            ExpectedAmmo(peer, state, out int gun, out int flares, out int chaff);
            if (state.GunAmmo >= 0 && aircraft.FireControl?.Gun != null)
                aircraft.FireControl.Gun.Ammo = gun;
            if (aircraft.Countermeasures != null)
            {
                if (state.Flares >= 0) FlareAmmo(aircraft.Countermeasures) = flares;
                if (state.Chaff >= 0) ChaffAmmo(aircraft.Countermeasures) = chaff;
            }
            return AmmoMatches(peer, state);
        }
    }
}
