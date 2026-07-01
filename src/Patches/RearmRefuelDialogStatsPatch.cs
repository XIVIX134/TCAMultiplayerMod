using System;
using System.Reflection;
using Falcon.Game2.UI;
using HarmonyLib;
using TMPro;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Patches
{
    /// <summary>
    /// The native map loadout selector's stats preview
    /// (RearmRefuelDialog.UpdateStatsTextPredictive) dereferences aircraft, gun,
    /// loadout and per-store weapon data with no null checks. A custom/modded
    /// aircraft whose loadout references a weapon/store this machine doesn't have
    /// installed (e.g. AIM120C5, AIM9M) makes the very first call — fired when the
    /// loadout selector opens — throw partway through. The panel is then left
    /// blank/stale, so it looks like "the loadout didn't load" even though the
    /// loadout itself applies fine on spawn.
    ///
    /// Prefix: write a safe summary (aircraft + loadout + ammo) into the Stats
    /// text BEFORE the native method runs. If the native method completes it
    /// overwrites this with the full breakdown (no visible change for stock
    /// aircraft). If it throws on missing data, the finalizer swallows it and our
    /// summary stays on screen instead of a blank panel.
    /// </summary>
    [HarmonyPatch]
    internal static class RearmRefuelDialogStatsPatch
    {
        private static readonly FieldInfo StatsField =
            AccessTools.Field(typeof(RearmRefuelDialog), "Stats");

        [HarmonyPatch(typeof(RearmRefuelDialog), "UpdateStatsTextPredictive")]
        [HarmonyPrefix]
        static void SeedStatsFallback(RearmRefuelDialog __instance,
            string aircraftType, string lastLoadoutName, string lastAmmoBeltName)
        {
            try
            {
                if (!(StatsField?.GetValue(__instance) is TextMeshProUGUI stats))
                    return;

                string ammo = string.IsNullOrEmpty(lastAmmoBeltName)
                    ? ""
                    : $"Ammo Belt >\n  <color=white>{lastAmmoBeltName}</color>\n";

                // Keep every line short (≤ the native stat lines). The dialog
                // shares its width between the button column and this panel, so a
                // long line here widens the panel and squeezes the buttons until
                // their labels overflow. Short lines in the native "Label >\n value"
                // style keep the layout stable and read cleanly.
                stats.text =
                    $"Aircraft >\n  <color=white>{aircraftType}</color>\n" +
                    $"Loadout >\n  <color=white>{lastLoadoutName}</color>\n" +
                    ammo +
                    "Gun >\n  <color=white>N/A</color>\n" +
                    "Stores >\n  <color=white>N/A</color>\n\n" +
                    "<color=#FFB000>Weapon data for\nthis aircraft\nisn't installed.</color>";
            }
            catch
            {
                // The preview is cosmetic; never let it block the loadout dialog.
            }
        }

        [HarmonyPatch(typeof(RearmRefuelDialog), "UpdateStatsTextPredictive")]
        [HarmonyFinalizer]
        static Exception SuppressStatsNre(Exception __exception)
        {
            if (__exception != null)
                // Include type + top stack frame so a genuine native regression is
                // distinguishable from the expected missing-weapon-data NRE.
                Log.Warning("LOADOUT",
                    "Loadout stats preview incomplete (modded aircraft references missing weapon/store data): "
                    + $"{__exception.GetType().Name}: {__exception.Message} @ {__exception.StackTrace?.Split('\n')[0]?.Trim()}");
            return null; // swallow so the loadout dialog (and our seeded summary) stays alive
        }
    }
}
