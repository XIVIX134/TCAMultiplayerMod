using System;
using Falcon.Stores;
using HarmonyLib;

namespace TCAMultiplayer.Patches
{
    [HarmonyPatch(typeof(Munition), nameof(Munition.Explode))]
    internal static class CampaignMissileExplosionPatch
    {
        public static Func<Munition, bool> HasNetworkReplica;
        private static int _depth;
        public static bool Active => _depth > 0;

        [HarmonyPrefix]
        private static void Prefix(Munition __instance, out bool __state)
        {
            __state = HasNetworkReplica?.Invoke(__instance) == true;
            if (__state) _depth++;
        }

        [HarmonyFinalizer]
        private static void Finalizer(bool __state)
        {
            if (__state) _depth--;
        }
    }
}
