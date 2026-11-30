using System;
using HarmonyLib;
using UnityEngine;
using Falcon.Vehicles;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Patches
{
    /// <summary>
    /// Keeps remote aircraft clones from firing through their native FireControl.
    /// Remote weapon fire is presented from host-accepted world records instead.
    /// </summary>
    [HarmonyPatch(typeof(FireControl), "Update")]
    internal static class FireControlPatch
    {
        /// <summary>
        /// Return true if this FireControl belongs to a remote aircraft clone.
        /// </summary>
        public static Func<FireControl, bool> IsRemote;

        [HarmonyPrefix]
        static bool Prefix(FireControl __instance)
        {
            try
            {
                // Local aircraft — let original Update run unmodified
                if (IsRemote?.Invoke(__instance) != true)
                    return true;

                if (__instance.Gun == null)
                    return false; // no gun initialized yet, skip

                __instance.Gun.IsFiring = false;
                __instance.Gun.Update(Time.timeAsDouble, Time.deltaTime);

                return false; // skip original Update for remote aircraft
            }
            catch (Exception ex)
            {
                Log.Error("FIRE-CTL", $"Remote fire control error: {ex.Message}");
                return true; // fallback to original on error
            }
        }
    }
}
