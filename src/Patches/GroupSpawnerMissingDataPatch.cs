using Falcon;
using Falcon.Game2.Arena2;
using HarmonyLib;

namespace TCAMultiplayer.Patches
{
    /// <summary>
    /// Stops a campaign base from endlessly "producing" a vehicle type whose data
    /// is missing on this machine (a mod/content mismatch). Native SpawnGroup
    /// still instantiates the generic "Vehicles/_Vehicle2" prefab, but
    /// InitializeVehicle finds no data, leaves the unit broken ("_Vehicle2(Clone)"
    /// with no Data), and a broken unit never counts toward the spawner's
    /// production cap — so the base produces forever. Thousands of them accumulate
    /// and grind the native sim to ~6 FPS (measured: 8,800+ vehicles, +40/sec).
    ///
    /// We can't load the missing data, so block production for any spawner whose
    /// vehicle type isn't in the loaded data. Uses HasData (a silent ContainsKey)
    /// rather than GetData, which would log an error on every check. Spawners with
    /// valid vehicle data are completely unaffected.
    /// </summary>
    [HarmonyPatch]
    internal static class GroupSpawnerMissingDataPatch
    {
        // One-time diagnostic: if the guard itself throws (native API drift), the
        // patch silently degrades to a no-op and the runaway-production perf bug
        // returns — make that visible in the log instead of invisible.
        private static bool _guardFailureLogged;

        [HarmonyPatch(typeof(GroupSpawner), nameof(GroupSpawner.CanProduceNewGroup))]
        [HarmonyPrefix]
        static bool BlockMissingVehicle(GroupSpawner __instance, ref bool __result)
        {
            try
            {
                string type = __instance?.Data?.VehicleType;
                if (!string.IsNullOrWhiteSpace(type)
                    && GameData.Core != null
                    && GameData.Core.Vehicles != null
                    && !GameData.Core.Vehicles.HasData(type))
                {
                    __result = false;   // its data isn't loaded — never produce it
                    return false;       // skip the original
                }
            }
            catch (System.Exception ex)
            {
                // Never let a profiling/guard patch break native production.
                if (!_guardFailureLogged)
                {
                    _guardFailureLogged = true;
                    TCAMultiplayer.Core.Log.Warning("GROUP-SPAWNER",
                        $"missing-data guard failed (guard disabled, runaway production possible): {ex}");
                }
            }
            return true; // run the original
        }
    }
}
