using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Api
{
    /// <summary>Capture this with the intent, including when scheduling a delayed action.</summary>
    public readonly struct TcampAircraftId
    {
        public readonly ulong SessionId, PeerId;
        public readonly uint MatchId, LifeId, LoadoutEpoch;

        internal TcampAircraftId(ulong session, uint match, ulong peer, uint life, uint epoch)
        { SessionId = session; MatchId = match; PeerId = peer; LifeId = life; LoadoutEpoch = epoch; }
    }

    public enum TcampRequestResult
    {
        Success, NoSession, NotHost, StaleSession, StaleMatch, UnknownPlayer, Disconnected,
        StaleLife, NotAlive, StaleLoadout, WorldUnavailable, Restoring, InvalidArgument,
        UnknownStation, NoReserve, AlreadyInitialized, NativeRejected
    }

    public readonly struct TcampStore
    {
        public readonly int Station, Count;
        public readonly string Type;
        internal TcampStore(WorldStoreSlot s) { Station = s.Station; Count = s.Count; Type = s.Type; }
    }

    public readonly struct TcampDamagePart
    {
        public readonly string Key;
        public readonly int HitPoints;
        public readonly bool Destroyed, Detached;
        internal TcampDamagePart(WorldDamageState.Part part)
        { Key = part.Key; HitPoints = part.Hp; Destroyed = part.Destroyed; Detached = part.Detached; }
    }

    /// <summary>Immutable copy of the currently replicated aircraft. Missing damage data is unknown.</summary>
    public sealed class TcampAircraftSnapshot
    {
        public readonly TcampAircraftId Id;
        public readonly string Aircraft, Loadout, AmmoBelt;
        public readonly int GunAmmo, Flares, Chaff;
        public readonly uint Version;
        public readonly IReadOnlyList<TcampStore> Stores;
        public readonly IReadOnlyDictionary<string, int> StoreReserves;
        public readonly IReadOnlyList<TcampDamagePart> Damage;
        public readonly bool HasDamageSnapshot, HasStoreReserves;

        internal TcampAircraftSnapshot(WorldRecord record, WorldActorState actor, WorldDamageState damage)
        {
            Id = new TcampAircraftId(record.Scope.Session, record.Scope.Match, record.Owner, record.Life, actor.LoadoutEpoch);
            Aircraft = record.Archetype;
            Version = record.Version;
            Loadout = actor.Loadout;
            AmmoBelt = actor.AmmoBelt;
            GunAmmo = actor.GunAmmo;
            Flares = actor.Flares;
            Chaff = actor.Chaff;
            Stores = Array.AsReadOnly(Array.ConvertAll(actor.Stores, slot => new TcampStore(slot)));
            HasStoreReserves = actor.StoreReserves != null;
            StoreReserves = new ReadOnlyDictionary<string, int>(actor.StoreReserves == null
                ? new Dictionary<string, int>() : new Dictionary<string, int>(actor.StoreReserves, StringComparer.Ordinal));
            HasDamageSnapshot = damage?.Parts != null && damage.Actor == record.Id;
            Damage = Array.AsReadOnly(HasDamageSnapshot
                ? Array.ConvertAll(damage.Parts, part => new TcampDamagePart(part)) : Array.Empty<TcampDamagePart>());
        }
    }

    public static partial class TcampApi
    {
        public static bool TryGetAircraftSnapshot(ulong peerId, out TcampAircraftSnapshot snapshot)
        {
            snapshot = null;
            if (!TryGetPlayer(peerId, out var player)
                || CheckAircraft(player.Aircraft, false, out var record, out var actor) != TcampRequestResult.Success) return false;
            WorldDamageState damage = null;
            foreach (var candidate in _world.World.Objects.Values)
            {
                if (candidate.Kind != WorldObjectKind.Damage || candidate.Owner != peerId
                    || candidate.Life != record.Life || !candidate.Scope.Equals(record.Scope)) continue;
                var parsed = candidate.CachedParsed as WorldDamageState ?? WorldDamageState.Deserialize(candidate.Payload);
                if (parsed?.Actor == record.Id) { damage = parsed; break; }
            }
            snapshot = new TcampAircraftSnapshot(record, actor, damage);
            return true;
        }

        private static TcampRequestResult CheckAircraft(TcampAircraftId id, bool write,
            out WorldRecord record, out WorldActorState actor)
        {
            record = null;
            actor = null;
            if (!InSession) return TcampRequestResult.NoSession;
            if (write && !IsHost) return TcampRequestResult.NotHost;
            if (id.SessionId == 0 || id.SessionId != SessionId) return TcampRequestResult.StaleSession;
            if (id.MatchId == 0 || id.MatchId != MatchId || Phase <= TcampPhase.Lobby) return TcampRequestResult.StaleMatch;
            var player = _session.GetPlayer(id.PeerId);
            if (player == null) return TcampRequestResult.UnknownPlayer;
            if (!player.IsConnected) return TcampRequestResult.Disconnected;
            if (id.LifeId == 0 || id.LifeId != player.LifeId) return TcampRequestResult.StaleLife;
            if (!player.IsAlive || player.IsAwaitingRespawn) return TcampRequestResult.NotAlive;
            if (id.LoadoutEpoch == 0 || id.LoadoutEpoch != player.LoadoutEpoch) return TcampRequestResult.StaleLoadout;
            if (!IsWorldActive || !_world.Scope.Equals(new WorldScope(id.SessionId, id.MatchId))
                || !_world.TryGetCurrentAircraftRecord(id.PeerId, out record, out actor)
                || actor.LoadoutEpoch != id.LoadoutEpoch) return TcampRequestResult.WorldUnavailable;
            if (write && _world.IsNativeActorRestoring(id.PeerId)) return TcampRequestResult.Restoring;
            return TcampRequestResult.Success;
        }

        private static TcampRequestResult Applied(bool success)
            => success ? TcampRequestResult.Success : TcampRequestResult.NativeRejected;

        public static bool TryGetStoreReserves(TcampAircraftId id, Dictionary<string, int> destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            destination.Clear();
            if (CheckAircraft(id, false, out _, out var actor) != TcampRequestResult.Success || actor.StoreReserves == null)
                return false;
            foreach (var pair in actor.StoreReserves) destination.Add(pair.Key, pair.Value);
            return true;
        }

        public static TcampRequestResult HostInitializeStoreReserves(TcampAircraftId id, Dictionary<string, int> totals)
        {
            var result = CheckAircraft(id, true, out _, out var actor);
            if (result != TcampRequestResult.Success) return result;
            if (actor.StoreReserves != null) return TcampRequestResult.AlreadyInitialized;
            if (totals == null || totals.Count > 64) return TcampRequestResult.InvalidArgument;
            return Applied(_world.HostTryInitializeStoreReserves(id.PeerId, id.LifeId, id.LoadoutEpoch, totals));
        }

        public static TcampRequestResult HostRefillStation(TcampAircraftId id, int stationNumber, int desiredCount)
        {
            var result = CheckAircraft(id, true, out _, out var actor);
            if (result != TcampRequestResult.Success) return result;
            if (desiredCount < 0) return TcampRequestResult.InvalidArgument;
            var slot = Array.Find(actor.Stores, s => s.Station == stationNumber);
            if (slot == null || string.IsNullOrEmpty(slot.Type)) return TcampRequestResult.UnknownStation;
            if (desiredCount > slot.Count && actor.StoreReserves != null
                && (!actor.StoreReserves.TryGetValue(slot.Type, out var available) || available <= 0))
                return TcampRequestResult.NoReserve;
            return Applied(_world.HostTryRefillStation(id.PeerId, stationNumber, desiredCount));
        }

        public static TcampRequestResult HostSetAmmo(TcampAircraftId id, int? gunAmmo = null, int? flares = null, int? chaff = null)
        {
            var result = CheckAircraft(id, true, out _, out _);
            if (result != TcampRequestResult.Success) return result;
            if ((gunAmmo == null && flares == null && chaff == null) || gunAmmo < 0 || flares < 0 || chaff < 0)
                return TcampRequestResult.InvalidArgument;
            return Applied(_world.HostTrySetAmmo(id.PeerId, gunAmmo, flares, chaff));
        }

        public static TcampRequestResult HostRepairAircraft(TcampAircraftId id, bool allowStructuralRebuild = true)
        {
            var result = CheckAircraft(id, true, out _, out _);
            return result == TcampRequestResult.Success ? Applied(_world.HostTryRepairAircraft(id.PeerId, allowStructuralRebuild)) : result;
        }

        public static TcampRequestResult HostApplyDamage(TcampAircraftId id, int damageAmount, ulong attackerPeerId = 0, string weaponName = "Mod")
        {
            var result = CheckAircraft(id, true, out _, out _);
            if (result != TcampRequestResult.Success) return result;
            if (damageAmount <= 0 || (attackerPeerId != 0 && _session.GetPlayer(attackerPeerId) == null))
                return TcampRequestResult.InvalidArgument;
            return Applied(_world.HostTryApplyDamage(id.PeerId, damageAmount, attackerPeerId, weaponName));
        }
    }
}
