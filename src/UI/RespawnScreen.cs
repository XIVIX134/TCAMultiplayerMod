using System;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;
using TMPro;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;

namespace TCAMultiplayer.UI
{
    /// <summary>
    /// Native Canvas+TextMeshPro respawn screen shown when the player dies.
    /// Uses UIFactory for native game look: quiet dark panel, native text, and
    /// the same button clone style used by the game's pause/loadout dialogs.
    /// </summary>
    public class RespawnScreen : MonoBehaviour
    {
        private const string Tag = "RESPAWN-UI";
        private const string Green = "#00FF40";

        private RespawnManager _respawnManager;
        private SpawnManager _spawnManager;
        private GameSession _session;
        private LobbyManager _lobby;

        private GameObject _canvas;
        private GameObject _contentRoot;
        private TextMeshProUGUI _scoreText;
        private Button _respawnButton;
        private Button _aircraftButton;

        private bool _active;
        private bool _selectorOpen;
        private bool _campaignMissionFailed;
        private bool _builtRespawnAllowed; // what the current canvas was built for

        // ── Initialization ──────────────────────────────────────────

        public void Init(RespawnManager respawnManager, SpawnManager spawnManager,
                         GameSession session, LobbyManager lobby)
        {
            _respawnManager = respawnManager;
            _spawnManager = spawnManager;
            _session = session;
            _lobby = lobby;
            // Reset per-session: this component is reused across missions, so a
            // stale mission-failed flag must not leak into the next mission.
            _campaignMissionFailed = false;

            // Death/respawn events are routed by the Plugin: the native map
            // respawn menu is preferred, and this legacy overlay is the fallback
            // when the arena menu isn't available.
        }

        // ── Show / Hide ─────────────────────────────────────────────

        public void Show()
        {
            _campaignMissionFailed = false; // a normal respawn is never a mission-failed screen
            Show(respawnAllowed: true);
        }

        public void ShowSpectateOnly()
        {
            _campaignMissionFailed = false; // plain spectate, not the mission-failed screen
            Show(respawnAllowed: false);
        }

        public void ShowCampaignMissionFailed()
        {
            _campaignMissionFailed = true;
            if (_canvas != null)
                Hide(lockCursorForFlight: false);
            Show(respawnAllowed: false);
        }

        private void Show(bool respawnAllowed)
        {
            // A canvas built without the respawn/aircraft buttons can't grow them
            // later (ConfigureForRespawnAllowed only toggles existing ones) — if
            // the requested mode differs from what was built, rebuild from scratch.
            if (_canvas != null && _builtRespawnAllowed != respawnAllowed)
                Hide(lockCursorForFlight: false);

            // If canvas exists, just re-show with refreshed data
            if (_canvas != null)
            {
                _canvas.SetActive(true);
                RefreshScore();
                ConfigureForRespawnAllowed(respawnAllowed);
                UnlockCursor();
                _active = true;
                return;
            }

            Log.Info(Tag, respawnAllowed
                ? "Showing native respawn screen"
                : (_campaignMissionFailed ? "Showing Campaign PvE mission failed screen" : "Showing Campaign PvE spectate screen"));

            UnlockCursor();
            BuildUI(respawnAllowed);
            _active = true;
        }

        public void Hide() => Hide(lockCursorForFlight: true);

        /// <summary>
        /// Dismiss the screen when the session leaves gameplay (return to lobby,
        /// disconnect). Leaves the cursor unlocked — we're heading to menus.
        /// </summary>
        public void HideForSessionEnd() => Hide(lockCursorForFlight: false);

        private void Hide(bool lockCursorForFlight)
        {
            _active = false;

            if (_canvas != null)
            {
                UnityEngine.Object.Destroy(_canvas);
                _canvas = null;
                _contentRoot = null;
                _scoreText = null;
                _respawnButton = null;
                _aircraftButton = null;
                _selectorOpen = false;

                // Native pattern: only the lock state changes; Cursor.visible stays
                // true (Locked hides the pointer by itself). Setting visible=false
                // here used to leave the cursor invisible in every menu afterwards.
                Cursor.lockState = lockCursorForFlight
                    ? CursorLockMode.Locked
                    : CursorLockMode.None;
                Cursor.visible = true;

                Log.Info(Tag, $"Hidden respawn screen (lockCursor={lockCursorForFlight})");
            }
        }

        public bool IsVisible => _canvas != null && _active;

        // ── Update ──────────────────────────────────────────────────

        private void Update()
        {
            if (!_active || _canvas == null) return;

            // Auto-dismiss when the session leaves gameplay underneath us
            // (host returned everyone to lobby, or the session ended) so the
            // overlay and its cursor-unlock loop don't leak into the next match.
            var state = _session?.StateMachine?.CurrentState;
            if (state != GameState.Respawning)
            {
                Log.Info(Tag, $"Session state {state?.ToString() ?? "<none>"} — dismissing respawn screen");
                Hide(lockCursorForFlight: false);
                return;
            }

            // Force cursor visible while respawn screen is up (game may re-lock it)
            if (Cursor.lockState != CursorLockMode.None || !Cursor.visible)
            {
                UnlockCursor();
            }
            RefreshScore();

            // Respawn shortcut: keyboard R or controller submit (Xbox A / PlayStation X)
            if (IsRespawnInputPressed())
            {
                DoRespawn();
            }
        }

        private static bool IsRespawnInputPressed()
        {
            if (Input.GetKeyDown(KeyCode.R)) return true;

            // Legacy Unity mapping: JoystickButton0 is controller submit on common layouts
            if (Input.GetKeyDown(KeyCode.JoystickButton0)) return true;

            // Fallback to Input Manager "Submit" binding if available
            try
            {
                if (Input.GetButtonDown("Submit")) return true;
            }
            catch { }

            return false;
        }

        // ── Cursor Management ───────────────────────────────────────

        private static void UnlockCursor()
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        // ── Respawn Action ──────────────────────────────────────────

        private void DoRespawn()
        {
            if (_selectorOpen) return;
            if (_respawnButton != null && !_respawnButton.interactable) return;

            Log.Info(Tag, "Respawn requested");
            _respawnManager?.RequestRespawn();
            Hide();
        }

        // ── Aircraft / Loadout Selection ────────────────────────────

        private static string GetAircraftButtonText(string aircraft, string loadout)
        {
            if (string.IsNullOrEmpty(aircraft)) aircraft = "F-16C";
            if (string.IsNullOrEmpty(loadout)) loadout = "Clean";
            return $"CHANGE AIRCRAFT > {aircraft} - {loadout}";
        }

        private void OpenAircraftSelector()
        {
            if (_selectorOpen) return;

            var local = _session?.GetLocalPlayer();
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

            // Hide the respawn overlay while the native selector is up so the
            // dialog isn't buried under this canvas (sortingOrder 1000)
            _selectorOpen = true;
            _canvas?.SetActive(false);

            UIFactory.ShowNativeLoadoutSelector(curAircraft, aircraftNames, curLoadout, "",
                (aircraft, loadout, ammoBelt) =>
                {
                    _selectorOpen = false;
                    if (_canvas != null && _active) _canvas.SetActive(true);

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

                    var pl = _session?.GetLocalPlayer();
                    if (_aircraftButton != null)
                    {
                        var label = _aircraftButton.GetComponentInChildren<TextMeshProUGUI>();
                        if (label != null)
                            label.text = GetAircraftButtonText(pl?.SelectedAircraft, pl?.SelectedLoadout);
                    }
                    Log.Info(Tag, $"Next-life selection: {pl?.SelectedAircraft} / {pl?.SelectedLoadout}");
                });
        }

        public void EnableRespawnButton()
        {
            if (_respawnButton != null) _respawnButton.interactable = true;
            Log.Info(Tag, "Respawn available");
        }

        // ── Score Refresh ───────────────────────────────────────────

        private void RefreshScore()
        {
            var local = _session?.GetLocalPlayer();
            if (local != null && _scoreText != null)
            {
                _scoreText.text = $"Kills > <color={Green}>{local.Kills}</color>    Deaths > <color={Green}>{local.Deaths}</color>";
            }
        }

        // ── UI Construction ─────────────────────────────────────────

        private void BuildUI(bool respawnAllowed)
        {
            // Create Canvas (DontDestroyOnLoad, above everything)
            _builtRespawnAllowed = respawnAllowed;
            _canvas = new GameObject("RespawnScreen_Canvas", typeof(RectTransform));
            UnityEngine.Object.DontDestroyOnLoad(_canvas);
            _canvas.hideFlags = HideFlags.HideAndDontSave;

            var canvas = _canvas.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 1000; // Above everything

            var scaler = _canvas.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;

            _canvas.AddComponent<GraphicRaycaster>();

            // Full-screen dark overlay background
            var bg = new GameObject("Background", typeof(RectTransform), typeof(Image));
            bg.transform.SetParent(_canvas.transform, false);
            bg.GetComponent<Image>().color = new Color(0, 0, 0, 0.64f);
            var bgRect = bg.GetComponent<RectTransform>();
            bgRect.anchorMin = Vector2.zero;
            bgRect.anchorMax = Vector2.one;
            bgRect.sizeDelta = Vector2.zero;

            // Centered content panel
            _contentRoot = new GameObject("Content", typeof(RectTransform));
            _contentRoot.transform.SetParent(_canvas.transform, false);
            var contentRect = _contentRoot.GetComponent<RectTransform>();
            contentRect.anchorMin = new Vector2(0.5f, 0.5f);
            contentRect.anchorMax = new Vector2(0.5f, 0.5f);
            contentRect.pivot = new Vector2(0.5f, 0.5f);
            contentRect.sizeDelta = new Vector2(560, respawnAllowed ? 350 : 390);

            // VerticalLayoutGroup
            var layout = _contentRoot.AddComponent<VerticalLayoutGroup>();
            layout.childControlHeight = true;
            layout.childControlWidth = true;
            layout.childForceExpandHeight = false;
            layout.childForceExpandWidth = true;
            layout.spacing = 12;
            layout.padding = new RectOffset(40, 40, 40, 40);
            layout.childAlignment = TextAnchor.UpperCenter;

            // Panel background (native QMB style)
            var panelBg = _contentRoot.AddComponent<Image>();
            panelBg.color = UIFactory.GetPanelFillColor();
            UIFactory.AddNativeBorder(_contentRoot);

            UIFactory.CreateNativeText(
                respawnAllowed ? "AIRCRAFT DESTROYED >" : (_campaignMissionFailed ? "MISSION FAILED >" : "SPECTATING >"),
                _contentRoot.transform, 30, TextAlignmentOptions.Left);

            // Spacer
            CreateSpacer(_contentRoot.transform, 8);

            // Score display (kills / deaths)
            var local = _session?.GetLocalPlayer();
            string scoreStr = local != null
                ? $"Kills > <color={Green}>{local.Kills}</color>    Deaths > <color={Green}>{local.Deaths}</color>"
                : $"Kills > <color={Green}>0</color>    Deaths > <color={Green}>0</color>";
            _scoreText = UIFactory.CreateNativeText(scoreStr, _contentRoot.transform, 20, TextAlignmentOptions.Left);

            // Spacer
            CreateSpacer(_contentRoot.transform, 16);

            if (respawnAllowed)
            {
                // Aircraft / loadout for the next life (native selector dialog)
                var local2 = _session?.GetLocalPlayer();
                _aircraftButton = UIFactory.CreateNativeButton(
                    GetAircraftButtonText(local2?.SelectedAircraft, local2?.SelectedLoadout),
                    _contentRoot.transform, 40);
                if (_aircraftButton != null)
                    _aircraftButton.onClick.AddListener(OpenAircraftSelector);
            }
            else
            {
                _aircraftButton = null;
                UIFactory.CreateNativeText(
                    _campaignMissionFailed
                        ? "<color=#00FF40>Mission lost. Host can retry or return to lobby.</color>"
                        : "<color=#00FF40>Out of pilots. Spectating until the mission ends or host action.</color>",
                    _contentRoot.transform, 18, TextAlignmentOptions.Left);
            }

            CreateSpacer(_contentRoot.transform, 8);

            // Respawn button (big, green)
            if (respawnAllowed)
            {
                _respawnButton = UIFactory.CreateNativeButton("RESPAWN >>>", _contentRoot.transform, 60);
                if (_respawnButton != null)
                {
                    _respawnButton.onClick.AddListener(DoRespawn);
                    _respawnButton.interactable = false; // Disabled until cooldown elapses

                    // Auto-select for controller support
                    if (EventSystem.current != null)
                    {
                        EventSystem.current.SetSelectedGameObject(null);
                        EventSystem.current.SetSelectedGameObject(_respawnButton.gameObject);
                    }
                }
            }
            else
            {
                _respawnButton = null;
                if (_session?.IsHost == true)
                {
                    if (_campaignMissionFailed)
                    {
                        var retryButton = UIFactory.CreateNativeButton("RETRY MISSION >>>", _contentRoot.transform, 52);
                        if (retryButton != null)
                            retryButton.onClick.AddListener(() => _lobby?.RetryCampaignMission());

                        var lobbyButton = UIFactory.CreateNativeButton("RETURN TO LOBBY >", _contentRoot.transform, 52);
                        if (lobbyButton != null)
                            lobbyButton.onClick.AddListener(() => _lobby?.ReturnToLobby());
                    }
                    else
                    {
                        UIFactory.CreateNativeText(
                            "<color=#00FF40>Waiting for host...</color>",
                            _contentRoot.transform, 18, TextAlignmentOptions.Left);
                    }
                }
                else
                {
                    UIFactory.CreateNativeText(
                        "<color=#00FF40>Waiting for host...</color>",
                        _contentRoot.transform, 18, TextAlignmentOptions.Left);
                }
            }
        }

        private void ConfigureForRespawnAllowed(bool respawnAllowed)
        {
            if (_respawnButton != null)
                _respawnButton.gameObject.SetActive(respawnAllowed);
            if (_aircraftButton != null)
                _aircraftButton.gameObject.SetActive(respawnAllowed);
        }

        private static void CreateSpacer(Transform parent, float height)
        {
            var spacer = new GameObject("Spacer", typeof(RectTransform), typeof(LayoutElement));
            spacer.transform.SetParent(parent, false);
            spacer.GetComponent<LayoutElement>().minHeight = height;
            spacer.GetComponent<LayoutElement>().preferredHeight = height;
        }

        // ── Cleanup ─────────────────────────────────────────────────

        private void OnDestroy()
        {
            if (_respawnManager != null)
            {
                _respawnManager.OnDeathDetected -= Show;
                _respawnManager.OnSpectateOnlyDeath -= ShowSpectateOnly;
                _respawnManager.OnRespawnReady -= EnableRespawnButton;
            }
            if (_canvas != null) UnityEngine.Object.Destroy(_canvas);
        }
    }
}
