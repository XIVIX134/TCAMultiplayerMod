using System;
using System.Reflection;
using Falcon.Game2;
using Falcon.Game2.Arena2.UI;
using HarmonyLib;
using TCAMultiplayer.Core;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace TCAMultiplayer.UI
{
    /// <summary>
    /// Shared helpers for presenting the native Arena briefing menu (the "map
    /// menu") outside its stock single-player flow: relabelling its buttons,
    /// swapping the LOADOUT action, writing custom summary text, and routing the
    /// exit button through a Yes/No confirmation like the in-game pause menu.
    /// Used by both the Campaign PvE briefing and the dogfight map-respawn menu.
    /// </summary>
    internal static class MapMenuUI
    {
        private const string Tag = "MAP-MENU";

        private static readonly FieldInfo ExitButtonField =
            AccessTools.Field(typeof(ArenaMenuUI), "ExitArenaButton");
        private static readonly FieldInfo TakeOffButtonField =
            AccessTools.Field(typeof(ArenaMenuUI), "TakeOffButton");
        private static readonly FieldInfo LoadoutButtonField =
            AccessTools.Field(typeof(ArenaMenuUI), "LoadoutButton");
        private static readonly FieldInfo SummaryTextField =
            AccessTools.Field(typeof(ArenaMenuUI), "SummaryText");
        private static readonly FieldInfo ObjectivesDisplayField =
            AccessTools.Field(typeof(ArenaMenuUI), "ObjectivesDisplay");
        private static readonly FieldInfo MenuCanvasField =
            AccessTools.Field(typeof(ArenaMenuUI), "Canvas");

        // The active exit-confirmation overlay (mod-built, native-styled). Child
        // of the arena menu canvas, so it hides/dies with the menu.
        private static GameObject _confirmOverlay;

        /// <summary>Switch to the strategic map camera.</summary>
        public static void SwitchToMapCamera()
        {
            try
            {
                var cameras = FlightGame.Instance?.Cameras;
                if (cameras == null)
                    return;
                var method = cameras.GetType().GetMethod("SwitchToMapCamera");
                if (method == null)
                    return;
                var pars = method.GetParameters();
                object arg = pars.Length == 1 ? Activator.CreateInstance(pars[0].ParameterType) : null;
                method.Invoke(cameras, pars.Length == 1 ? new[] { arg } : null);
            }
            catch { }
        }

        /// <summary>Point the strategic map camera at a world position (e.g. the
        /// player's spawn airfield the first time the map menu opens).</summary>
        public static void SetMapCameraFocus(Vector3 position, float height)
        {
            try
            {
                var cameras = FlightGame.Instance?.Cameras;
                if (cameras == null)
                    return;
                cameras.GetType().GetMethod("SetMapCameraPosition")?.Invoke(cameras, new object[] { position });
                cameras.GetType().GetMethod("SetMapCameraHeight")?.Invoke(cameras, new object[] { height });
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to focus map camera: {ex.Message}");
            }
        }

        /// <summary>Force the in-world strategic-target labels/icons on or off
        /// (shown on the map view, hidden in the cockpit).</summary>
        public static void ShowArenaIcons(bool show)
        {
            try
            {
                var flightGame = FlightGame.Instance;
                if (flightGame == null)
                    return;
                var method = typeof(FlightGame).GetMethod("SetArenaIconsVisible",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                method?.Invoke(flightGame, new object[] { show, true });
            }
            catch { }
        }

        /// <summary>
        /// Replace the LOADOUT button's click action. Must run AFTER menu.Show(true):
        /// the native menu's OnEnable re-adds its own listener (which assumes an
        /// arena mission is loaded and breaks outside one).
        /// </summary>
        public static void WireLoadoutButton(ArenaMenuUI menu, Action onClick)
        {
            var button = GetButton(LoadoutButtonField, menu);
            if (button == null || onClick == null)
                return;
            try
            {
                button.onClick.RemoveAllListeners();
                button.onClick.AddListener(() => onClick());
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to wire LOADOUT button: {ex.Message}");
            }
        }

        /// <summary>Set the TAKE OFF button's enabled state and label directly
        /// (bypasses native EnableSorties, whose labels are campaign-specific).</summary>
        public static void SetTakeOffState(ArenaMenuUI menu, bool interactable, string label)
        {
            var button = GetButton(TakeOffButtonField, menu);
            if (button == null)
                return;
            button.interactable = interactable;
            SetButtonLabel(button, label);
        }

        /// <summary>Write custom text into the menu's mission-summary panel.</summary>
        public static void SetSummaryText(ArenaMenuUI menu, string text)
        {
            try
            {
                if (SummaryTextField?.GetValue(menu) is TextMeshProUGUI summary)
                    summary.text = text ?? "";
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to set summary text: {ex.Message}");
            }
        }

        /// <summary>Show/hide the objectives panel (it reads campaign mission data
        /// and has nothing to display in dogfight modes).</summary>
        public static void SetObjectivesVisible(ArenaMenuUI menu, bool visible)
        {
            try
            {
                if (ObjectivesDisplayField?.GetValue(menu) is Component objectives
                    && objectives != null && objectives.gameObject != null)
                {
                    objectives.gameObject.SetActive(visible);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to toggle objectives display: {ex.Message}");
            }
        }

        /// <summary>
        /// Relabel the menu's exit button (natively "MAIN MENU") and route it
        /// through a Yes/No confirmation — like the in-game pause menu — before
        /// invoking <paramref name="onConfirmed"/>.
        /// </summary>
        public static void WireExitWithConfirm(ArenaMenuUI menu, string exitLabel, Action onConfirmed)
        {
            if (menu == null)
                return;
            SetButtonLabel(GetButton(ExitButtonField, menu), exitLabel);
            menu.OnExitArenaPressed = () => ShowConfirmDialog(menu, exitLabel, onConfirmed);
        }

        /// <summary>Dismiss any open exit-confirmation overlay (call whenever the
        /// menu is hidden so a stale dialog can't reappear next time).</summary>
        public static void CloseConfirmDialog()
        {
            if (_confirmOverlay != null)
            {
                UnityEngine.Object.Destroy(_confirmOverlay);
                _confirmOverlay = null;
            }
        }

        // Native-styled Yes/No modal built with the mod's UIFactory on the arena
        // menu canvas. (The pause menu's own ModalConfirmDialog lives under the
        // inactive pause root and can't be shown while the pause menu is closed.)
        private static void ShowConfirmDialog(ArenaMenuUI menu, string title, Action onConfirmed)
        {
            try
            {
                var canvas = MenuCanvasField?.GetValue(menu) as Canvas;
                if (canvas == null)
                {
                    Log.Warning(Tag, "No menu canvas for confirmation; proceeding");
                    onConfirmed?.Invoke();
                    return;
                }

                CloseConfirmDialog();

                // Full-screen dim + click blocker
                _confirmOverlay = new GameObject("TCAMP_ExitConfirm", typeof(RectTransform));
                _confirmOverlay.transform.SetParent(canvas.transform, false);
                var rect = _confirmOverlay.GetComponent<RectTransform>();
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.offsetMin = Vector2.zero;
                rect.offsetMax = Vector2.zero;
                var dim = _confirmOverlay.AddComponent<Image>();
                dim.color = new Color(0f, 0f, 0f, 0.6f);
                dim.raycastTarget = true;
                _confirmOverlay.transform.SetAsLastSibling();

                // Centered native-styled panel
                var panel = UIFactory.CreateNativePanel(_confirmOverlay.transform, 24, 18);
                var prect = panel.GetComponent<RectTransform>();
                prect.anchorMin = prect.anchorMax = new Vector2(0.5f, 0.5f);
                prect.pivot = new Vector2(0.5f, 0.5f);
                prect.anchoredPosition = Vector2.zero;
                prect.sizeDelta = new Vector2(460f, 170f);

                UIFactory.CreateNativeText($"{title}?", panel.transform, 26);

                var row = UIFactory.CreateHorizontalRow(panel.transform, 56, 18);
                var yes = UIFactory.CreateNativeButton("Yes", row.transform, 56);
                var no = UIFactory.CreateNativeButton("No", row.transform, 56);
                // The row packs children at their preferred (text) width by
                // default; stretch both buttons to split the row evenly.
                if (yes != null)
                {
                    UIFactory.SetFlexible(yes.gameObject, 1f);
                    yes.onClick.AddListener(() =>
                    {
                        CloseConfirmDialog();
                        onConfirmed?.Invoke();
                    });
                }
                if (no != null)
                {
                    UIFactory.SetFlexible(no.gameObject, 1f);
                    no.onClick.AddListener(CloseConfirmDialog);
                }
            }
            catch (Exception ex)
            {
                // Never trap the player in the menu because a dialog failed.
                Log.Warning(Tag, $"Exit confirmation failed ({ex.Message}); proceeding");
                CloseConfirmDialog();
                onConfirmed?.Invoke();
            }
        }

        private static Button GetButton(FieldInfo field, ArenaMenuUI menu)
        {
            try
            {
                return menu != null ? field?.GetValue(menu) as Button : null;
            }
            catch
            {
                return null;
            }
        }

        private static void SetButtonLabel(Button button, string text)
        {
            try
            {
                var tmp = button?.GetComponentInChildren<TextMeshProUGUI>(true);
                if (tmp != null)
                    tmp.text = text;
            }
            catch { /* label is cosmetic */ }
        }
    }
}
