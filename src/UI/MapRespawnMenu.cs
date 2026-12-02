using System;
using System.Text;
using Cysharp.Threading.Tasks;
using Falcon.Constants;
using Falcon.Game2.Arena2;
using Falcon.Game2.Arena2.UI;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace TCAMultiplayer.UI
{
    /// <summary>
    /// Dogfight (FFA/team) death screen presented on the native Arena briefing
    /// menu — the same map view Campaign PvE uses between sorties — instead of
    /// the mod's custom respawn overlay:
    ///   TAKE OFF  -> "Respawn >>>" (enabled once the respawn cooldown elapses)
    ///   LOADOUT   -> the mod's aircraft + loadout selector
    ///   MAIN MENU -> "Return to Lobby"/"Leave Session" with the same Yes/No
    ///                confirmation as the in-game pause menu
    /// The menu prefab lives in the game's Arena scene, which dogfight modes
    /// never load — so it's additively preloaded at match start. If it isn't
    /// available when the player dies, the caller falls back to the legacy
    /// respawn overlay.
    /// </summary>
    internal sealed class MapRespawnMenu
    {
        private const string Tag = "MAP-RESPAWN";

        private readonly GameSession _session;
        private readonly RespawnManager _respawnManager;
        private readonly LobbyManager _lobby;
        private readonly Action _onExitConfirmed;

        private bool _arenaSceneRequested;
        private bool _showing;
        private bool _respawnReady;
        private bool _selectorOpen;
        private bool _mapCamSeeded; // first open focuses the spawn airfield; after that the map keeps its last position (native behaviour)

        /// <summary>True while the map respawn menu owns the screen (used to
        /// suppress the score/killfeed HUD).</summary>
        public bool IsShowing => _showing;

        public MapRespawnMenu(GameSession session, RespawnManager respawnManager,
            LobbyManager lobby, Action onExitConfirmed)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _respawnManager = respawnManager;
            _lobby = lobby;
            _onExitConfirmed = onExitConfirmed;
        }

        // ── Arena scene (hosts the native menu prefab) ───────────────

        /// <summary>The runner owns this load and waits for it before releasing scene ownership.</summary>
        public async UniTask<bool> PreloadArenaScene(Func<bool> isCurrent)
        {
            _arenaSceneRequested = true;
            try
            {
                if (!SceneManager.GetSceneByName(GameScenes.G2Arena).isLoaded)
                    await SceneManager.LoadSceneAsync(GameScenes.G2Arena, LoadSceneMode.Additive).ToUniTask();
                if (!isCurrent()) return false;

                float timeout = Time.realtimeSinceStartup + 10f;
                while (ArenaGame.Instance == null && Time.realtimeSinceStartup < timeout && isCurrent())
                    await UniTask.Yield();
                if (!isCurrent()) return false;

                // The scene's UI defaults to visible (native arena mode shows it
                // immediately); hide everything until a death actually needs it.
                HideArenaSceneUi();

                Log.Info(Tag, ArenaGame.Instance != null
                    ? "Arena menu scene ready for the map respawn menu"
                    : "Arena menu scene timed out; deaths fall back to the legacy respawn screen");
                return ArenaGame.Instance != null;
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Arena menu scene load failed: {ex.Message}");
                return false;
            }
        }

        // The freshly loaded arena scene shows its briefing menu (objectives,
        // summary, buttons), attrition bars, and tutorial/help panels by default —
        // none of which belong over the dogfight cockpit. Hide them all; TryShow
        // re-enables only what the respawn menu needs.
        private static void HideArenaSceneUi()
        {
            try
            {
                var arenaGame = ArenaGame.Instance;
                if (arenaGame == null)
                    return;
                arenaGame.MenuUI?.Show(false);
                if (arenaGame.MenuUI != null)
                    MapMenuUI.SetObjectivesVisible(arenaGame.MenuUI, false);
                if (arenaGame.AttritionDisplay != null)
                    arenaGame.AttritionDisplay.gameObject.SetActive(false);
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to hide arena scene UI: {ex.Message}");
            }

            // Tutorial/help overlays aren't referenced by ArenaGame, so find them
            // by name inside the arena scene and switch them off.
            try
            {
                var scene = SceneManager.GetSceneByName(GameScenes.G2Arena);
                if (!scene.isLoaded)
                    return;
                foreach (var root in scene.GetRootGameObjects())
                {
                    Log.Info(Tag, $"Arena scene root: {root.name} (active={root.activeSelf})");
                    foreach (var t in root.GetComponentsInChildren<Transform>(true))
                    {
                        string n = t.name.ToLowerInvariant();
                        if ((n.Contains("tutorial") || n.Contains("hint") || n.Contains("instruction")
                             || n.Contains("howto") || n.Contains("help") || n.Contains("tip"))
                            && t.gameObject.activeSelf)
                        {
                            t.gameObject.SetActive(false);
                            Log.Info(Tag, $"Hid arena tutorial/help object: {t.name}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Tutorial scan failed: {ex.Message}");
            }
        }

        // ── Show / hide ──────────────────────────────────────────────

        /// <summary>
        /// Present the map respawn menu for a local dogfight death. Returns
        /// false (without side effects) when unavailable so the caller can fall
        /// back to the legacy respawn overlay.
        /// </summary>
        public bool TryShow()
        {
            // Campaign has its own briefing flow (CampaignPvEManager).
            if (_session.IsCampaignPvE)
                return false;

            var menu = ArenaGame.Instance?.MenuUI;
            if (menu == null)
            {
                return false;
            }

            try
            {
                _respawnReady = false;
                _selectorOpen = false;

                // First open: focus the map on the player's spawn airfield (the
                // camera otherwise starts at 0,0). Later opens keep the native
                // behaviour of remembering the last map position.
                if (!_mapCamSeeded)
                {
                    _mapCamSeeded = true;
                    SeedMapCameraToSpawnAirfield();
                }

                MapMenuUI.SwitchToMapCamera();
                MapMenuUI.ShowArenaIcons(true);

                // Defensive: keep the campaign-only attrition bars off while the
                // dogfight menu owns the screen.
                if (ArenaGame.Instance?.AttritionDisplay != null)
                    ArenaGame.Instance.AttritionDisplay.gameObject.SetActive(false);

                menu.OnTakeOffPressed = HandleTakeOffPressed;
                menu.Show(true);
                // AFTER Show(true): the native menu's OnEnable re-adds its own
                // LOADOUT listener, which assumes an arena mission is loaded and
                // breaks in dogfight — replace it with the mod's selector.
                MapMenuUI.WireLoadoutButton(menu, OpenAircraftSelector);
                menu.ShowMissionCompleteText(false);
                menu.ShowMissionFailedText(false);
                MapMenuUI.SetObjectivesVisible(menu, false); // no objectives in dogfight
                RefreshSummary(menu);
                MapMenuUI.SetTakeOffState(menu, false, "Preparing Respawn...");
                MapMenuUI.WireExitWithConfirm(menu,
                    _session.IsHost ? "Return to Lobby" : "Leave Session",
                    _onExitConfirmed);

                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
                _showing = true;
                Log.Info(Tag, "Map respawn menu shown");
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to show map respawn menu: {ex.Message}");
                _showing = false;
                return false;
            }
        }

        /// <summary>Respawn cooldown elapsed. Returns true when this menu is
        /// showing and handled it (else the caller updates the legacy screen).</summary>
        public bool NotifyRespawnReady()
        {
            _respawnReady = true;
            if (!_showing)
                return false;

            var menu = ArenaGame.Instance?.MenuUI;
            if (menu == null)
                return false;
            MapMenuUI.SetTakeOffState(menu, true, "Respawn >>>");
            return true;
        }

        public void Hide()
        {
            _showing = false;
            _selectorOpen = false;
            MapMenuUI.CloseConfirmDialog();
            try
            {
                ArenaGame.Instance?.MenuUI?.Show(false);
            }
            catch { }
        }

        /// <summary>Hide the menu; the runner awaits Arena and FlightGame teardown together.</summary>
        public void CleanupForLobbyReturn()
        {
            Hide();
            _mapCamSeeded = false;
            if (!_arenaSceneRequested)
                return;
            _arenaSceneRequested = false;
        }

        public void Dispose() => CleanupForLobbyReturn();

        // ── Map camera ───────────────────────────────────────────────

        // Point the map at the player's spawn airport (their lobby-selected
        // airfield, or the deterministic default the spawner would use).
        private void SeedMapCameraToSpawnAirfield()
        {
            try
            {
                var local = _session.GetLocalPlayer();
                string airfieldName = local?.SelectedAirfield;
                object airfieldObject = null;
                if (string.IsNullOrWhiteSpace(airfieldName))
                    AirfieldHelper.TryGetDeterministicLoadedAirfield(out airfieldName, out airfieldObject);
                if (string.IsNullOrWhiteSpace(airfieldName))
                    return;

                Vector3 position;
                Quaternion _;
                bool found = airfieldObject != null
                    ? AirfieldHelper.TryGetSpawnPoint(airfieldObject, Core.LobbySpawnType.Runway, out position, out _)
                    : AirfieldHelper.TryGetSpawnPoint(airfieldName, Core.LobbySpawnType.Runway, out position, out _);
                if (!found)
                    return;

                // Small horizontal offset avoids placing the map cursor directly at
                // (dx=0, dz=0) over the airfield target, which causes native
                // ArenaMapCursorArrow to pass Vector3.zero into Quaternion.LookRotation.
                MapMenuUI.SetMapCameraFocus(position + new Vector3(10f, 0f, 10f), 20000f);
                Log.Info(Tag, $"Map camera seeded to spawn airfield '{airfieldName}'");
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to seed map camera: {ex.Message}");
            }
        }

        // ── Buttons ──────────────────────────────────────────────────

        private void HandleTakeOffPressed()
        {
            if (!_showing || !_respawnReady || _selectorOpen)
                return;

            Hide();
            Log.Info(Tag, "Respawn requested from map menu");
            _respawnManager?.RequestRespawn();
        }

        // Same selector + persistence flow as the legacy respawn screen: the
        // choice is stored on the session player (clone spawning reads it) and
        // remembered in the mod config for the next session.
        private void OpenAircraftSelector()
        {
            if (_selectorOpen)
                return;

            var local = _session.GetLocalPlayer();
            string curAircraft = local?.SelectedAircraft ?? ModConfig.LastAircraft?.Value ?? "F-16C";
            string curLoadout = local?.SelectedLoadout ?? ModConfig.LastLoadout?.Value ?? "Clean";
            var aircraftNames = LoadoutHelper.GetAircraftNames();
            if (aircraftNames == null || aircraftNames.Count == 0)
            {
                Log.Warning(Tag, "No aircraft names available for selector");
                return;
            }
            curAircraft = LoadoutHelper.ResolveAvailableAircraft(curAircraft, "F-16C");
            curLoadout = LoadoutHelper.ResolveLoadoutForAircraft(curAircraft, curLoadout);

            _selectorOpen = true;
            UIFactory.ShowNativeLoadoutSelector(curAircraft, aircraftNames, curLoadout, "",
                (aircraft, loadout, ammoBelt) =>
                {
                    _selectorOpen = false;

                    if (!string.IsNullOrEmpty(aircraft))
                    {
                        _lobby?.SetAircraft(aircraft);
                        if (ModConfig.LastAircraft != null) ModConfig.LastAircraft.Value = aircraft;
                    }
                    if (!string.IsNullOrEmpty(loadout))
                    {
                        _lobby?.SetLoadout(loadout);
                        if (ModConfig.LastLoadout != null) ModConfig.LastLoadout.Value = loadout;
                    }

                    var menu = ArenaGame.Instance?.MenuUI;
                    if (_showing && menu != null)
                        RefreshSummary(menu);

                    var pl = _session.GetLocalPlayer();
                    Log.Info(Tag, $"Next-life selection: {pl?.SelectedAircraft} / {pl?.SelectedLoadout}");
                },
                () => _selectorOpen = false);
        }

        // ── Summary panel ────────────────────────────────────────────

        // Native-styled summary for dogfight: pilot, next-life aircraft/loadout
        // and the local score (replaces the campaign mission summary).
        private void RefreshSummary(ArenaMenuUI menu)
        {
            var local = _session.GetLocalPlayer();
            int points = local?.Points ?? 0;
            string pointsHex = points < 0 ? UIFactory.DangerHex : UIFactory.GoldHex;
            var sb = new StringBuilder();
            sb.AppendLine("SORTIE SUMMARY");
            sb.AppendLine();
            sb.AppendLine("Pilot:");
            sb.AppendFormat("<color=#D5EBDD>{0}</color>\n", local?.PlayerName ?? "Unknown");
            sb.AppendLine("Aircraft:");
            sb.AppendFormat("<color=#D5EBDD>{0}</color>\n",
                string.IsNullOrEmpty(local?.SelectedAircraft) ? "F-16C" : local.SelectedAircraft);
            sb.AppendLine("Loadout:");
            sb.AppendFormat("<color=#D5EBDD>{0}</color>\n",
                string.IsNullOrEmpty(local?.SelectedLoadout) ? "Clean" : local.SelectedLoadout);
            sb.AppendLine("Points:");
            sb.AppendFormat("<color={0}><b>{1}</b></color>\n", pointsHex, points);
            sb.AppendLine("K / A / D:");
            sb.AppendFormat("<color=#00FF64>{0:D2}</color> / <color=#54C8FF>{1:D2}</color> / <color=#FF5850>{2:D2}</color>\n",
                local?.Kills ?? 0, local?.Assists ?? 0, local?.Deaths ?? 0);
            MapMenuUI.SetSummaryText(menu, sb.ToString());
        }
    }
}
