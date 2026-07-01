using System;
using System.Reflection;
using Cysharp.Threading.Tasks;
using Falcon.Game2.UI;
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

        private static readonly FieldInfo PauseFinishBtn =
            AccessTools.Field(typeof(PauseMenu), "FinishMissionButton");

        private static readonly FieldInfo PauseExitGameBtn =
            AccessTools.Field(typeof(PauseMenu), "ExitGameButton");

        private static readonly FieldInfo PauseResumeBtn =
            AccessTools.Field(typeof(PauseMenu), "ResumeButton");

        private static readonly FieldInfo RearmEndBtn =
            AccessTools.Field(typeof(RearmRefuelDialog), "EndSortieButton");

        [HarmonyPatch(typeof(PauseMenu), nameof(PauseMenu.ShowPauseMenu))]
        [HarmonyPostfix]
        static void PausePostfix(PauseMenu __instance, ref UniTask<PauseMenu.Result> __result)
        {
            if (IsMultiplayerSession?.Invoke() != true) return;
            __result = WrapPause(__instance, __result);
        }

        [HarmonyPatch(typeof(RearmRefuelDialog), nameof(RearmRefuelDialog.RunLoadoutSelector))]
        [HarmonyPostfix]
        static void RearmPostfix(RearmRefuelDialog __instance,
            ref UniTask<RearmRefuelDialog.RearmResult> __result)
        {
            if (IsMultiplayerSession?.Invoke() != true) return;
            __result = WrapRearm(__instance, __result);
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
            RearmRefuelDialog dialog, UniTask<RearmRefuelDialog.RearmResult> original)
        {
            bool host = IsHost?.Invoke() ?? false;
            bool canEnd = CanEndSortie?.Invoke() ?? false;
            // In campaign the rearm dialog's End Sortie ends just THIS player's
            // sortie (stats -> briefing map), exactly like the pause-menu button —
            // offer it to everyone. Outside campaign keep the legacy host-only
            // "leave match" behaviour.
            SetButtonActive(RearmEndBtn, dialog, canEnd || host);

            var result = await original;
            if (result.Action != RearmRefuelDialog.Action.EndSortie) return result;

            result.Action = RearmRefuelDialog.Action.Resume;

            if (canEnd)
            {
                // The native rearm caller (FlightGame.OpenRearmMenu) re-locks the
                // cursor and unblocks input the instant we return, assuming a
                // return to flight. Defer the end-sortie one frame so that runs
                // first, then our despawn -> results -> briefing takes over cleanly.
                RunDeferredEndSortie().Forget();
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

        private static async UniTaskVoid RunDeferredEndSortie()
        {
            await UniTask.Yield(PlayerLoopTiming.Update);
            OnEndSortie?.Invoke();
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
