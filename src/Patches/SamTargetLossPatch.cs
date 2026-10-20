using System;
using Falcon.Vehicles;
using HarmonyLib;

namespace TCAMultiplayer.Patches
{
    [HarmonyPatch(typeof(Turret2), nameof(Turret2.Update))]
    internal static class SamTargetLossPatch
    {
        public static Func<bool> IsHostCampaign;

        [HarmonyPostfix]
        private static void Postfix(Turret2 __instance)
        {
            // 0.18.2.1T returns from the idle radar turret before visiting its shared
            // ActiveMissiles list because Launcher is null. Mirror the native armed
            // missile cleanup here; externally controlled launchers own no such list.
            if (IsHostCampaign?.Invoke() != true || __instance.Launcher != null
                || !(__instance.Targeting is Turret2TargetingRadar controller)
                || __instance.Mode != Turret2.AimingMode.Idle) return;
            for (int i = controller.ActiveMissiles.Count - 1; i >= 0; i--)
            {
                var missile = controller.ActiveMissiles[i];
                if (missile == null || missile.HasExploded) continue;
                missile.SetTarget(null);
                if (missile.IsArmed())
                    missile.Explode(missile.transform.position, inflictDamage: true, isAirburst: true);
            }
        }
    }
}
