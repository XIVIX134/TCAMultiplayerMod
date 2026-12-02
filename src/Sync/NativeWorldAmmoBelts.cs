using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Falcon.Stores;
using Falcon.Weapons;
using TCAMultiplayer.Patches;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        private bool _applyingAmmoBelt;
        private static readonly FieldInfo NativeBeltContents = typeof(AmmoBelt).GetField("Data", BindingFlags.Instance | BindingFlags.NonPublic);

        private void InitializeAmmoBelts()
        {
            AmmoBeltPatch.Select = RequestAmmoBeltSelection;
            AmmoBeltPatch.Fired = CaptureFiredAmmoBelt;
        }

        private void ResetAmmoBelts()
        {
            _pendingRearm = 0; _rearmRequestedAt = 0; _pendingRearmScope = default;
            _pendingRearmLife = 0; _pendingRearmEpoch = 0; _applyingAmmoBelt = false;
            _pendingRearmOperation = null;
            _queuedRearm = null; _queuedRearmScope = default; _queuedRearmLife = 0;
        }

        private void DisposeAmmoBelts()
        {
            AmmoBeltPatch.Select = null; AmmoBeltPatch.Fired = null;
            ResetAmmoBelts();
        }

        private byte[] CreateAmmoBeltAircraftInput(AircraftStatePacket motion)
            => AmmoBeltAircraftRequest.Serialize(motion, _localAircraft()?.FireControl?.Gun?.AmmoBelt?.GetName() ?? "");

        private bool InitializeAircraftAmmoBelt(ulong peer, string name)
        {
            var aircraft = GetPlayerAircraft(peer);
            if (aircraft == null) return false;
            var gun = aircraft.FireControl?.Gun;
            if (gun == null) return name == "";
            if (!AmmoBeltState.TryCreate(aircraft.Data.Name, gun, name, out var belt)) return false;
            if (peer == _session.LocalPeerId)
                return AmmoBeltState.TryRead(gun.AmmoBelt, out var current, out _) && current == name;
            // First admitted owner pose chooses identity only. No owner cursor or
            // rounds-used value can initialize host ammunition/progression.
            return InstallAmmoBelt(peer, belt, 0);
        }

        private bool RequestAmmoBeltSelection(StoresManagement stores, string beltName)
        {
            if (!Active || _applyingAmmoBelt || !ReferenceEquals(stores, _localAircraft()?.Stores)) return true;
            var player = _session.GetLocalPlayer();
            var record = World.Objects.Values.FirstOrDefault(r => r.Kind == WorldObjectKind.Aircraft
                && r.Owner == _session.LocalPeerId && r.Life == player?.LifeId);
            if (record == null) return true; // Native spawn initialization is sent with the first scoped pose.
            if (!player.IsAlive || beltName == null || beltName.Length == 0 || beltName.Length > 256) return false;
            var current = WorldActorState.Deserialize(record.Payload);
            if (current == null || !current.Alive || !record.Scope.Equals(Scope)
                || current.Motion.PlayerId != player.PeerId || current.LoadoutEpoch != player.LoadoutEpoch) return false;
            SubmitLoadoutOperation(new AmmoBeltRearmRequest { BeltOnly = true, Loadout = current.Loadout, Belt = beltName });
            // Both host and owner apply only the accepted canonical belt. Rejected
            // selections cannot mutate a native belt or refill ammo speculatively.
            return false;
        }

        private bool InstallAmmoBelt(ulong peer, AmmoBelt belt, int cursor, int predictedShots = 0)
        {
            var aircraft = GetPlayerAircraft(peer);
            var gun = aircraft?.FireControl?.Gun;
            if (gun == null || !AmmoBeltState.TrySetCursor(belt, cursor, predictedShots)) return false;
            _applyingAmmoBelt = true;
            try
            {
                // Keep Stores.LastAmmoBeltName (native selector's current value)
                // consistent as well as the actual native gun belt.
                if (belt.GetName().Length > 0) aircraft.Stores.LoadAmmoBelt(belt.GetName());
                gun.AmmoBelt = belt;
            }
            finally { _applyingAmmoBelt = false; }
            return BeltsAgree(gun.AmmoBelt, belt, aircraft.Stores.LastAmmoBeltName);
        }

        // Reading the actual sequence also detects a same-name/same-cursor belt
        // with different projectiles. Never advance the live belt to inspect it.
        internal static bool BeltsAgree(AmmoBelt actual, AmmoBelt expected, string selector)
        {
            if (!AmmoBeltState.TryRead(actual, out var name, out int cursor)
                || !AmmoBeltState.TryRead(expected, out var wanted, out int wantedCursor)
                || name != wanted || cursor != wantedCursor
                || (wanted.Length > 0 && selector != wanted) || NativeBeltContents == null) return false;
            var data = NativeBeltContents.GetValue(actual) as List<BulletData>;
            var canonical = NativeBeltContents.GetValue(expected) as List<BulletData>;
            return data != null && canonical != null && data.Count == canonical.Count
                && data.Zip(canonical, (a, b) => a != null && ReferenceEquals(a, b)).All(equal => equal);
        }

        private bool AmmoBeltMatches(ulong peer, WorldActorState state)
        {
            var aircraft = GetPlayerAircraft(peer);
            if (aircraft == null) return false;
            var gun = aircraft.FireControl?.Gun;
            if (gun == null) return state.AmmoBeltCursor == -1 && state.AmmoBelt.Length == 0;
            if (aircraft.Stores == null || !AmmoBeltState.TryCreate(aircraft.Data.Name, gun, state.AmmoBelt, out var expected)) return false;
            uint life = _session.GetPlayer(peer)?.LifeId ?? 0;
            int pending = peer == _session.LocalPeerId ? _predictedBullets.Values.Count(p =>
                PredictionUsesBudget(p.Life, p.State.Epoch, life, state.LoadoutEpoch)
                    && !InputSequenceCovered(p.State.Request, state.GunInputSequence)) : 0;
            return AmmoBeltState.TrySetCursor(expected, state.AmmoBeltCursor, pending)
                && BeltsAgree(gun.AmmoBelt, expected, aircraft.Stores.LastAmmoBeltName);
        }

        private void CaptureAmmoBelt(ulong peer, WorldActorState state)
        {
            var gun = GetPlayerAircraft(peer)?.FireControl?.Gun;
            if (gun != null)
            {
                if (!AmmoBeltState.TryRead(gun.AmmoBelt, out var name, out var cursor))
                    throw new InvalidOperationException("Native gun has no valid ammo belt");
                state.AmmoBelt = name; state.AmmoBeltCursor = cursor;
            }
            if (_playerObjects.TryGetValue(peer, out ulong id) && World.Objects.TryGetValue(id, out var record)
                && record.Life == _session.GetPlayer(peer)?.LifeId)
            {
                var previous = WorldActorState.Deserialize(record.Payload);
                if (previous != null && previous.LoadoutEpoch == state.LoadoutEpoch) state.BeltOnlyEpoch = previous.BeltOnlyEpoch;
            }
        }

        private bool ApplyAmmoBelt(ulong peer, WorldActorState state)
        {
            var aircraft = GetPlayerAircraft(peer);
            if (aircraft == null || !IsAircraftInputCoverageSatisfied(peer, state)) return false;
            var gun = aircraft.FireControl?.Gun;
            if (gun == null) return state.AmmoBeltCursor == -1 && state.AmmoBelt.Length == 0;
            if (peer == _session.LocalPeerId && RearmPending) return false;
            if (AmmoBeltMatches(peer, state)) return true;
            if (!AmmoBeltState.TryCreate(aircraft.Data.Name, gun, state.AmmoBelt, out var belt)) return false;
            var player = _session.GetPlayer(peer);
            int pending = peer == _session.LocalPeerId ? _predictedBullets.Values.Count(p =>
                PredictionUsesBudget(p.Life, p.State.Epoch, player?.LifeId ?? 0, state.LoadoutEpoch)
                    && !InputSequenceCovered(p.State.Request, state.GunInputSequence)) : 0;
            return InstallAmmoBelt(peer, belt, state.AmmoBeltCursor, pending);
        }

        // Native finalizer: FireBullet has already consumed its native belt entry
        // and ammo. Publication uses the existing actor record, never a second ledger.
        private void CaptureFiredAmmoBelt(Gun2 gun)
        {
            if (!Active || !_session.IsHost || gun == null) return;
            ulong peer = _playerObjects.Keys.FirstOrDefault(p => ReferenceEquals(GetPlayerAircraft(p)?.FireControl?.Gun, gun));
            if (IsNativeActorRestoring(peer)) return;
            if (peer == 0 || !_playerObjects.TryGetValue(peer, out ulong id) || !World.Objects.TryGetValue(id, out var record)) return;
            var player = _session.GetPlayer(peer);
            var state = WorldActorState.Deserialize(record.Payload);
            if (state == null || record.Life != player?.LifeId || state.LoadoutEpoch != player.LoadoutEpoch || !player.IsAlive) return;
            CaptureAmmoBelt(peer, state); state.GunAmmo = gun.Ammo;
            World.Update(id, state.Serialize());
        }

        private bool AmmoBeltPredictionMatches(Bullet2 prediction, string canonicalArchetype)
            => AmmoBeltState.PredictionMatches(prediction, canonicalArchetype);

        private void UpdateAmmoBelts()
        {
            if (!Active || _session.IsHost) return;
            var player = _session.GetLocalPlayer();
            if (player == null) return;
            if (_queuedRearm != null && !RearmPending)
            {
                var queued = _queuedRearm; _queuedRearm = null;
                if (Scope.Equals(_queuedRearmScope) && player.LifeId == _queuedRearmLife)
                {
                    var record = World.Objects.Values.FirstOrDefault(r => r.Kind == WorldObjectKind.Aircraft
                        && r.Owner == _session.LocalPeerId && r.Life == player.LifeId);
                    var canonical = record != null ? ReadCachedActor(record) : null;
                    string localBelt = _localAircraft()?.FireControl?.Gun?.AmmoBelt?.GetName() ?? "";
                    var request = PrepareQueuedRearmForDispatch(queued, canonical?.Loadout, canonical?.AmmoBelt, localBelt);
                    if (request != null) SubmitLoadoutOperation(request);
                }
            }
            // The bounded shared view loop now revisits the same actor after
            // prediction settlement, including observer belts and actual contents.
        }
    }
}
