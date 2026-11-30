using System;
using System.Reflection;
using Cysharp.Threading.Tasks;
using Falcon.Game2.UI;
using Falcon.UniversalAircraft;
using HarmonyLib;
using UnityEngine.UI;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Patches
{
    /// <summary>
    /// Intercepts sortie-end actions in MP. In the pause menu the Finish button
    /// leaves the match (host returns everyone to the lobby, a client disconnects
    /// only themselves). Separately, while actively flying a campaign sortie, the
    /// otherwise-unused Exit-Game button is repurposed as "End Sortie" — ending
    /// just the local player's sortie (stats screen, then back to the briefing
    /// map to re-arm and re-launch) without leaving the match. In the rearm
    /// dialog only the host may end the sortie; clients see that button hidden.
    /// </summary>
    [HarmonyPatch]
    internal static class SortieEndPatch
    {
        /// <summary>Returns true when in an active multiplayer session.</summary>
        public static Func<bool> IsMultiplayerSession;

        /// <summary>Returns true when the local player is host.</summary>
        public static Func<bool> IsHost;

        /// <summary>Called when the host confirms returning to lobby. Arg = source name.</summary>
        public static Action<string> OnRequestReturnToLobby;

        /// <summary>Called when a client confirms leaving the session. Arg = source name.</summary>
        public static Action<string> OnRequestLeaveSession;

        /// <summary>True when an "End Sortie" button should be offered (campaign + actively flying).</summary>
        public static Func<bool> CanEndSortie;

        /// <summary>Called when the local player presses "End Sortie" in the pause menu.</summary>
        public static Action OnEndSortie;

        /// <summary>
        /// Called after a runway rearm dialog closes AND a rearm actually
        /// happened (Rearm/Refuel clicked for a same-loadout restock/refuel,
        /// the loadout selector was used, or the resulting loadout differs
        /// from the one at dialog open). Arg = RearmResult.Loadout. NOT fired
        /// on plain Resume/cancel: RearmResult carries no completed flag and
        /// its Loadout is pre-seeded with the current loadout, so a non-empty
        /// Loadout alone does not mean anything changed.
        /// </summary>
        public static Action<string> OnLoadoutRearmed;
        public static Func<UniAircraft, Func<bool>> CaptureRearmContinuation;
        private sealed class NativeRearmOperation
        {
            internal UniAircraft Aircraft;
            internal Func<bool> IsCurrent;
        }
        private static NativeRearmOperation _rearmOperation;
        internal static bool IsRearmOpenFor(UniAircraft aircraft)
            => !ReferenceEquals(aircraft, null) && ReferenceEquals(_rearmOperation?.Aircraft, aircraft)
                && _rearmOperation.IsCurrent?.Invoke() == true;

        private static readonly FieldInfo PauseFinishBtn =
            AccessTools.Field(typeof(PauseMenu), "FinishMissionButton");

        private static readonly FieldInfo PauseExitGameBtn =
            AccessTools.Field(typeof(PauseMenu), "ExitGameButton");

        private static readonly FieldInfo PauseResumeBtn =
            AccessTools.Field(typeof(PauseMenu), "ResumeButton");

        private static readonly FieldInfo RearmEndBtn =
            AccessTools.Field(typeof(RearmRefuelDialog), "EndSortieButton");

        private static readonly FieldInfo RearmRefuelBtn =
            AccessTools.Field(typeof(RearmRefuelDialog), "RearmRefuelButton");

        private static readonly FieldInfo RearmSelectLoadoutBtn =
            AccessTools.Field(typeof(RearmRefuelDialog), "SelectLoadoutButton");

        // These bind private game UI fields by string name; a game update
        // renaming one degrades sortie-end/rearm handling silently (all
        // lookups are null-guarded). Surface that at startup so field drift
        // is diagnosable from user logs instead.
        static SortieEndPatch()
        {
            WarnIfUnresolved(PauseFinishBtn, nameof(PauseMenu), "FinishMissionButton");
            WarnIfUnresolved(PauseExitGameBtn, nameof(PauseMenu), "ExitGameButton");
            WarnIfUnresolved(PauseResumeBtn, nameof(PauseMenu), "ResumeButton");
            WarnIfUnresolved(RearmEndBtn, nameof(RearmRefuelDialog), "EndSortieButton");
            WarnIfUnresolved(RearmRefuelBtn, nameof(RearmRefuelDialog), "RearmRefuelButton");
            WarnIfUnresolved(RearmSelectLoadoutBtn, nameof(RearmRefuelDialog), "SelectLoadoutButton");
        }

        private static void WarnIfUnresolved(FieldInfo field, string typeName, string fieldName)
        {
            if (field != null) return;
            Log.Warning("SORTIE", $"{typeName}.{fieldName} not found — a game update " +
                                  "likely renamed it; related sortie/rearm handling is degraded");
        }

        [HarmonyPatch(typeof(PauseMenu), nameof(PauseMenu.ShowPauseMenu))]
        [HarmonyPostfix]
        static void PausePostfix(PauseMenu __instance, ref UniTask<PauseMenu.Result> __result)
        {
            if (IsMultiplayerSession?.Invoke() != true) return;
            __result = WrapPause(__instance, __result);
        }

        [HarmonyPatch(typeof(RearmRefuelDialog), nameof(RearmRefuelDialog.RunLoadoutSelector))]
        [HarmonyPostfix]
        static void RearmPostfix(RearmRefuelDialog __instance, UniAircraft player,
            ref UniTask<RearmRefuelDialog.RearmResult> __result)
        {
            if (IsMultiplayerSession?.Invoke() != true) return;
            __result = WrapRearm(__instance, player, __result);
        }

        private static async UniTask<PauseMenu.Result> WrapPause(
            PauseMenu menu, UniTask<PauseMenu.Result> original)
        {
            bool host = IsHost?.Invoke() ?? false;
            // The Finish button always leaves the match: host -> lobby, client -> disconnect.
            SetButtonActive(PauseFinishBtn, menu, true);

            // Repurpose the Exit-Game button (quitting to desktop mid-session is
            // pointless) as a per-player "End Sortie" while flying a campaign
            // sortie. It ends only this player's sortie and returns them to the
            // briefing map; the match keeps running for everyone else.
            bool endSortieClicked = false;
            bool canEnd = CanEndSortie?.Invoke() ?? false;
            if (PauseExitGameBtn?.GetValue(menu) is Button exitBtn && exitBtn.gameObject != null)
            {
                if (canEnd)
                {
                    exitBtn.onClick.RemoveAllListeners(); // drop the native quit-to-desktop listener
                    SetButtonText(exitBtn, "End Sortie");
                    exitBtn.gameObject.SetActive(true);
                    exitBtn.interactable = true;
                    var resumeBtn = PauseResumeBtn?.GetValue(menu) as Button;
                    exitBtn.onClick.AddListener(() =>
                    {
                        endSortieClicked = true;
                        resumeBtn?.onClick.Invoke(); // close the pause menu (resolves ShowPauseMenu)
                    });
                }
                else
                {
                    // No quit-to-desktop from inside a session.
                    exitBtn.gameObject.SetActive(false);
                }
            }

            var result = await original;

            if (endSortieClicked)
            {
                OnEndSortie?.Invoke();
                return PauseMenu.Result.Resume;
            }

            if (result != PauseMenu.Result.FinishMission) return result;

            if (host)
                OnRequestReturnToLobby?.Invoke("PauseMenu");
            else
                OnRequestLeaveSession?.Invoke("PauseMenu");

            return PauseMenu.Result.Resume;
        }

        private static async UniTask<RearmRefuelDialog.RearmResult> WrapRearm(
            RearmRefuelDialog dialog, UniAircraft player,
            UniTask<RearmRefuelDialog.RearmResult> original)
        {
            bool host = IsHost?.Invoke() ?? false;
            bool canEnd = CanEndSortie?.Invoke() ?? false;
            // In campaign the rearm dialog's End Sortie ends just THIS player's
            // sortie (stats -> briefing map), exactly like the pause-menu button —
            // offer it to everyone. Outside campaign keep the legacy host-only
            // "leave match" behaviour.
            SetButtonActive(RearmEndBtn, dialog, canEnd || host);

            // RearmResult has no completed/cancelled flag and its Loadout is
            // pre-seeded with the current loadout, so a non-empty Loadout on
            // close does NOT imply a rearm happened (plain Resume also returns
            // it). Detect real rearms instead:
            //  - Rearm/Refuel click = same-loadout LoadLoadout (restocks
            //    stores/pylons/fuel/ammo; does NOT repair destroyed parts),
            //  - Select-Loadout click = LoadLoadout(selection) applied in-dialog,
            //  - loadout name differing from the one at dialog open.
            // The native postfix ran the dialog's synchronous setup already, so
            // the buttons exist and carry their native listeners; ours piggyback
            // and are dropped by the dialog's own RemoveAllListeners on close.
            string initialLoadout = null;
            try { initialLoadout = player != null ? player.Stores?.LastLoadoutName : null; }
            catch { /* dialog can outlive the aircraft */ }
            bool rearmApplied = false;
            AddClickFlag(RearmRefuelBtn, dialog, () => rearmApplied = true);
            AddClickFlag(RearmSelectLoadoutBtn, dialog, () => rearmApplied = true);

            // Native loadout selection takes effect before the dialog closes.
            // The owner must retain that local operation until its completion
            // callback submits the host request; ordinary old-budget audits defer.
            var operation = new NativeRearmOperation { Aircraft = player, IsCurrent = CaptureRearmContinuation?.Invoke(player) };
            _rearmOperation = operation;
            RearmRefuelDialog.RearmResult result;
            bool ownsContinuation;
            try { result = await original; ownsContinuation = ReferenceEquals(_rearmOperation, operation); }
            finally { if (ReferenceEquals(_rearmOperation, operation)) _rearmOperation = null; }
            if (!ownsContinuation || operation.IsCurrent?.Invoke() != true) return result;

            // The post-await block runs inside the game's own await of the
            // dialog — an exception here (subscriber code in
            // Plugin.HandleLocalLoadoutRearmed does hook refreshes + a network
            // broadcast) would propagate into the native rearm flow and could
            // break the pause menu. Contain it.
            try
            {
                bool loadoutChanged = !string.IsNullOrEmpty(result.Loadout)
                    && !string.Equals(result.Loadout, initialLoadout, StringComparison.Ordinal);

                // Runway rearm restocked/refueled or picked a loadout locally —
                // notify the session so remote clones can be re-armed to match.
                // Skip when the sortie is ending: the aircraft despawns and the
                // end-sortie/respawn flow re-announces the loadout on next spawn.
                if (result.Action != RearmRefuelDialog.Action.EndSortie
                    && (rearmApplied || loadoutChanged)
                    && !string.IsNullOrEmpty(result.Loadout))
                {
                    Log.Info("SORTIE", $"Rearm completed (loadout='{result.Loadout}', " +
                                       $"changed={loadoutChanged}, applied={rearmApplied})");
                    OnLoadoutRearmed?.Invoke(result.Loadout);
                }
                else
                {
                    Log.Info("SORTIE", $"Rearm dialog closed without rearm " +
                                       $"(action={result.Action}); no loadout sync");
                }
            }
            catch (Exception ex)
            {
                Log.Warning("SORTIE", $"Rearm notify failed: {ex.Message}");
            }

            if (result.Action != RearmRefuelDialog.Action.EndSortie) return result;

            result.Action = RearmRefuelDialog.Action.Resume;

            if (canEnd)
            {
                // The native rearm caller (FlightGame.OpenRearmMenu) re-locks the
                // cursor and unblocks input the instant we return, assuming a
                // return to flight. Defer the end-sortie one frame so that runs
                // first, then our despawn -> results -> briefing takes over cleanly.
                RunDeferredEndSortie(operation.IsCurrent).Forget();
            }
            else if (host)
            {
                OnRequestReturnToLobby?.Invoke("RearmRefuel");
            }
            else
            {
                Log.Info("SORTIE", "Client blocked from ending sortie (rearm dialog)");
            }

            return result;
        }

        private static async UniTaskVoid RunDeferredEndSortie(Func<bool> isCurrent)
        {
            await UniTask.Yield(PlayerLoopTiming.Update);
            if (isCurrent?.Invoke() == true) OnEndSortie?.Invoke();
        }

        /// <summary>
        /// Piggyback a flag-setting listener on a native dialog button. The
        /// dialog's own RemoveAllListeners on close drops it again, so the
        /// hook never outlives the dialog run it was added for.
        /// </summary>
        private static void AddClickFlag(FieldInfo field, object target, Action onClick)
        {
            try
            {
                if (field?.GetValue(target) is Button btn && btn.gameObject != null)
                    btn.onClick.AddListener(() => onClick());
            }
            catch { /* detection is best-effort; loadout diff still applies */ }
        }

        private static void SetButtonActive(FieldInfo field, object target, bool active)
        {
            try
            {
                if (field?.GetValue(target) is Button btn && btn.gameObject != null)
                {
                    btn.gameObject.SetActive(active);
                    btn.interactable = active;
                }
            }
            catch { /* UI hierarchy may shift during dialog init */ }
        }

        private static void SetButtonText(Button btn, string text)
        {
            try
            {
                var tmp = btn.GetComponentInChildren<TMPro.TextMeshProUGUI>(true);
                if (tmp != null) tmp.text = text;
            }
            catch { /* label is cosmetic */ }
        }
    }
}
