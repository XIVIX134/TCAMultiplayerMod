using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using TCAMultiplayer.Api;

namespace TCAMP.RuntimeProbe
{
    public sealed partial class RuntimeProbe
    {
        private static SyncedValue<int> _probeScore;
        private static IDisposable _probeChannel;
        private static int _probeDeliveries;

        private static void ReleaseModApiProbe()
        {
            _probeChannel?.Dispose();
            _probeScore?.Dispose();
            _probeChannel = null;
            _probeScore = null;
            _probeDeliveries = 0;
        }

        // Exercise the public mod surface from the local test command queue.
        // Never edit native counters or world records to manufacture a pass.
        private static object ModApiProbe(JObject command)
        {
            ulong peer = (ulong)command["peer"];
            if (!TcampApi.TryGetPlayer(peer, out var player)) return new { ready = false };
            if (_probeScore == null)
            {
                _probeScore = TcampApi.RegisterSyncedValue("probe.score", 0);
                _probeChannel = TcampApi.RegisterChannel("probe.ready", (from, bytes) =>
                {
                    if (from == 2 && bytes.Length == 1 && bytes[0] == 7) ++_probeDeliveries;
                }, SyncScope.Loadout);
            }
            var aircraft = TcampApi.GetPlayerAircraft(peer);
            if (aircraft == null || aircraft.Damage == null || aircraft.Stores?.StationToLaunchers == null)
                return new { ready = false };

            switch ((string)command["op"])
            {
                case "set": return _probeScore.TrySet((int)command["value"]);
                case "send": return TcampApi.SendToHost("probe.ready", new byte[] { 7 });
                case "damage": return TcampApi.HostApplyDamage(player.Aircraft, 5, 1, "Probe") == TcampRequestResult.Success;
                case "repair": return TcampApi.HostRepairAircraft(player.Aircraft) == TcampRequestResult.Success;
                case "init":
                    var totals = Falcon.GameDataLoadouts.GetByAircraftAndName(aircraft.Data.Name,
                        aircraft.Stores.LastLoadoutName).GetStoreCounts();
                    foreach (string key in totals.Keys.ToArray()) totals[key]++;
                    return TcampApi.HostInitializeStoreReserves(player.Aircraft, totals) == TcampRequestResult.Success;
                case "count":
                    return TcampApi.HostRefillStation(player.Aircraft, (int)command["station"], (int)command["count"]) == TcampRequestResult.Success;
                case "read":
                    bool hasSnapshot = TcampApi.TryGetAircraftSnapshot(peer, out var snapshot);
                    var reserves = new Dictionary<string, int>();
                    bool initialized = TcampApi.TryGetStoreReserves(player.Aircraft, reserves);
                    return new
                    {
                        ready = hasSnapshot && TcampApi.IsWorldActive && player.IsAlive && player.LoadoutEpoch != 0,
                        score = _probeScore.Value, deliveries = _probeDeliveries,
                        damageParts = snapshot?.Damage.Count,
                        snapshotStores = snapshot?.Stores.Select(x => new { station = x.Station, type = x.Type, count = x.Count }).ToArray(),
                        life = player.LifeId, epoch = player.LoadoutEpoch,
                        hp = aircraft.Damage.HitPoints, recentHit = aircraft.Damage.MostRecentDamage.IsCausedByWeapon,
                        initialized, reserves,
                        stores = aircraft.Stores.StationToLaunchers.Select(entry => new
                        {
                            station = entry.Key, type = entry.Value.LoadedWeaponName, count = entry.Value.LoadedWeaponCount
                        }).ToArray()
                    };
                default: throw new ArgumentException("Unknown mod API probe operation");
            }
        }
    }
}
