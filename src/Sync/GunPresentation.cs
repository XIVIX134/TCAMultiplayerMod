using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Falcon.Weapons;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Sync
{
    // Only cosmetic native calls belong here. Shot acceptance, ammo and bullet
    // identities must continue even when a muzzle effect or audio emitter fails.
    internal sealed class GunPresentation
    {
        private sealed class Playback
        {
            internal Barrel2 Barrel;
            internal float LastShot;
        }

        private sealed class Failures
        {
            internal bool Muzzle;
            internal bool Audio;
            internal bool Unavailable;
            internal bool Reported;
        }

        private readonly Dictionary<Gun2, Playback> _playing = new Dictionary<Gun2, Playback>();
        // Quarantine broken effects for this native barrel's lifetime without
        // keeping removed aircraft alive or retrying a fault on every new shot.
        private readonly ConditionalWeakTable<Barrel2, Failures> _failures = new ConditionalWeakTable<Barrel2, Failures>();
        private readonly Func<Gun2, Barrel2, bool> _canPresent;
        private readonly Action<Gun2, Barrel2> _fire;
        private readonly Action<Barrel2> _start;
        private readonly Action<Barrel2> _stop;
        private readonly Action<string, Exception> _report;
        private bool _sourceFailureReported;

        internal GunPresentation(Func<Gun2, Barrel2, bool> canPresent, Action<Gun2, Barrel2> fire,
            Action<Barrel2> start, Action<Barrel2> stop, Action<string, Exception> report)
        {
            _canPresent = canPresent;
            _fire = fire;
            _start = start;
            _stop = stop;
            _report = report;
        }

        internal int PlayingCount => _playing.Count;

        private static Barrel2 Barrel(Gun2 gun, int index) =>
            gun?.Barrels != null && index >= 0 && index < gun.Barrels.Count ? gun.Barrels[index] : null;

        internal void PlaySource(WorldRecord bullet, WorldMotionState shot, ulong localPeer,
            Func<ulong, WorldRecord> findSource, Func<WorldRecord, int, Gun2> resolveGun, float now)
        {
            if (bullet == null || shot == null || shot.Source == 0 || shot.GunIndex < 0 || shot.BarrelIndex < 0) return;
            try
            {
                var source = findSource(shot.Source);
                if (source == null || source.Id != shot.Source || !source.Scope.Equals(bullet.Scope)
                    || source.Life != bullet.Life || (source.Kind != WorldObjectKind.Aircraft
                    && source.Kind != WorldObjectKind.CampaignAircraft && source.Kind != WorldObjectKind.Vehicle)) return;
                // Publication ownership is not the emitting actor. In particular,
                // a host-owned campaign gun must never resolve to the host pilot.
                if (source.Kind == WorldObjectKind.Aircraft && source.Owner == localPeer) return;
                Play(resolveGun(source, shot.GunIndex), shot.BarrelIndex, now);
            }
            catch (Exception ex)
            {
                if (_sourceFailureReported) return;
                _sourceFailureReported = true;
                try { _report?.Invoke("source lookup", ex); }
                catch (Exception) { /* Source cosmetics cannot block bullet application. */ }
            }
        }

        internal void Play(Gun2 gun, int barrelIndex, float now)
        {
            var primary = Barrel(gun, 0);
            if (gun != null && _playing.TryGetValue(gun, out var previous)
                && (!ReferenceEquals(previous.Barrel, primary) || !CanPresent(gun, primary)))
                Retire(gun, previous);
            var barrel = Barrel(gun, barrelIndex);
            if (barrel == null) return;

            var failures = _failures.GetValue(barrel, _ => new Failures());
            if (!failures.Muzzle && CanPresent(gun, barrel))
            {
                try { _fire(gun, barrel); }
                catch (Exception ex)
                {
                    failures.Muzzle = true;
                    Report(failures, "muzzle", ex);
                }
            }
            if (!CanPresent(gun, primary)) return;
            var audioFailures = _failures.GetValue(primary, _ => new Failures());
            if (audioFailures.Audio) return;

            // Gun2 owns looping audio on barrel 0, even on multi-barrel guns.
            // Remember that exact barrel before starting: a failed start can
            // already have started an emitter and still needs one cleanup attempt.
            if (!_playing.TryGetValue(gun, out var playback))
                _playing[gun] = playback = new Playback { Barrel = primary };
            playback.LastShot = now;
            try { _start(primary); }
            catch (Exception ex)
            {
                audioFailures.Audio = true;
                Report(audioFailures, "audio start", ex);
                Retire(gun, playback);
            }
        }

        internal void Update(float now)
        {
            foreach (var pair in _playing.ToArray())
                if (now - pair.Value.LastShot > .2f
                    || !ReferenceEquals(Barrel(pair.Key, 0), pair.Value.Barrel)
                    || !CanPresent(pair.Key, pair.Value.Barrel))
                    Retire(pair.Key, pair.Value);
        }

        internal void Reset()
        {
            var pending = _playing.ToArray();
            _playing.Clear();
            foreach (var pair in pending) Stop(pair.Value.Barrel);
            _sourceFailureReported = false;
        }

        private void Retire(Gun2 gun, Playback playback)
        {
            // Remove first. Native cleanup must never leave an every-frame retry.
            _playing.Remove(gun);
            Stop(playback.Barrel);
        }

        private void Stop(Barrel2 barrel)
        {
            try { _stop(barrel); }
            catch (Exception ex)
            {
                var failures = _failures.GetValue(barrel, _ => new Failures());
                failures.Audio = true;
                Report(failures, "audio stop", ex);
            }
        }

        private bool CanPresent(Gun2 gun, Barrel2 barrel)
        {
            if (barrel == null) return false;
            var failures = _failures.GetValue(barrel, _ => new Failures());
            if (failures.Unavailable) return false;
            try { return _canPresent(gun, barrel); }
            catch (Exception ex)
            {
                failures.Unavailable = true;
                Report(failures, "availability", ex);
                return false;
            }
        }

        private void Report(Failures failures, string operation, Exception ex)
        {
            if (failures.Reported) return;
            failures.Reported = true;
            try { _report?.Invoke(operation, ex); }
            catch (Exception) { /* Cosmetic diagnostics must not block combat either. */ }
        }
    }

    // Mirror only the native call's current barrel choice. This is a scoped
    // presentation context, not a firing counter or an authority decision.
    internal static class GunFiringContext
    {
        internal struct Frame
        {
            internal Gun2 Gun;
            internal int Next, End;
        }

        [ThreadStatic] private static Frame _current;

        internal static Frame Begin(Gun2 gun, int activeBarrel, bool sequential)
        {
            var previous = _current;
            _current = new Frame { Gun = gun, Next = activeBarrel,
                End = sequential ? activeBarrel + 1 : (gun?.Barrels?.Count ?? 0) };
            return previous;
        }

        internal static void End(Frame previous) => _current = previous;

        internal static int Take(Gun2 gun)
        {
            if (gun == null || !ReferenceEquals(_current.Gun, gun) || _current.Next < 0
                || _current.Next >= _current.End || gun.Barrels == null || _current.Next >= gun.Barrels.Count) return -1;
            return _current.Next++;
        }
    }
}
