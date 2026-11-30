using System;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using TCAMultiplayer.UI;
using Falcon.Game2;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Patches
{
    /// <summary>
    /// Injects a Multiplayer button into the main menu, placed after the Arena button.
    /// </summary>
    [HarmonyPatch(typeof(MainMenu))]
    internal static class MainMenuPatch
    {
        private static GameObject _buttonGo;

        /// <summary>Called when the Multiplayer button is clicked. Receives the MainMenu instance.</summary>
        public static Action<MainMenu> OnMultiplayerClicked;

        /// <summary>
        /// Late catalog-approved bootstrap can install patches after MainMenu.Awake
        /// has already run; adopt any live MainMenu so UIFactory and the button exist.
        /// </summary>
        internal static void AdoptExisting()
        {
            try
            {
                var field = AccessTools.Field(typeof(MainMenu), "ArenaButton");
                foreach (var menu in UnityEngine.Object.FindObjectsByType<MainMenu>(FindObjectsSortMode.None))
                {
                    if (menu == null) continue;
                    AwakePostfix(menu, field?.GetValue(menu) as Button);
                }
            }
            catch (Exception ex)
            {
                Log.Warning("MENU", $"Failed adopting existing MainMenu: {ex.Message}");
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch("Awake")]
        static void AwakePostfix(MainMenu __instance, Button ___ArenaButton)
        {
            if (___ArenaButton == null)
            {
                Log.Warning("MENU", "ArenaButton not found — cannot inject Multiplayer button");
                return;
            }

            // Unity-safe null check: destroyed objects pass C# null but not Unity's operator
            if (_buttonGo != null && _buttonGo) return;
            _buttonGo = null; // clear stale reference

            // Initialize UIFactory with game's native prefabs
            UIFactory.Initialize(__instance);

            try
            {
                _buttonGo = UnityEngine.Object.Instantiate(
                    ___ArenaButton.gameObject, ___ArenaButton.transform.parent);
                _buttonGo.name = "MultiplayerButton";

                int idx = ___ArenaButton.transform.GetSiblingIndex();
                _buttonGo.transform.SetSiblingIndex(idx + 1);

                var text = _buttonGo.GetComponentInChildren<TextMeshProUGUI>();
                if (text != null) text.text = "MULTIPLAYER";

                var btn = _buttonGo.GetComponent<Button>();
                btn.onClick.RemoveAllListeners();
                btn.onClick.AddListener(() =>
                {
                    Log.Info("MENU", "Multiplayer button clicked");
                    OnMultiplayerClicked?.Invoke(__instance);
                });

                if (TCAMultiplayer.Compatibility.ModProfileRuntime.IsProfileActive)
                {
                    var restoreGo = UnityEngine.Object.Instantiate(___ArenaButton.gameObject, ___ArenaButton.transform.parent);
                    restoreGo.name = "TCAMP_ReturnNormalMods";
                    restoreGo.transform.SetSiblingIndex(idx + 2);
                    var label = restoreGo.GetComponentInChildren<TextMeshProUGUI>();
                    if (label != null) label.text = "NORMAL MODS";
                    var restore = restoreGo.GetComponent<Button>();
                    restore.onClick.RemoveAllListeners();
                    restore.onClick.AddListener(() => UIFactory.ShowConfirmDialog("LOBBY MOD SETUP ACTIVE",
                        "Restart using your normal mods? The downloaded lobby mods remain cached for future visits.",
                        "RESTART", "CANCEL",
                        () => { if (!TCAMultiplayer.Compatibility.ModProfileRuntime.RestartWith(null, null, out var error)) Log.Warning("MOD-PROFILE", error); },
                        () => { },
                        destructive: false));
                }

                Log.Info("MENU", "Injected Multiplayer button into main menu");
            }
            catch (Exception ex)
            {
                Log.Error("MENU", $"Failed to inject button: {ex.Message}");
            }
        }
    }
}
