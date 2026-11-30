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
    /// Native Tiny Combat Arena respawn / mission-failed / spectate screen.
    /// Shows live Points, Kills, Assists, and Deaths in avionics stat cards,
    /// clean next-life aircraft/loadout selection, and an anchored footer action bar.
    /// </summary>
    public class RespawnScreen : MonoBehaviour
    {
        private const string Tag = "RESPAWN-UI";

        private RespawnManager _respawnManager;
        private SpawnManager _spawnManager;
        private GameSession _session;
        private LobbyManager _lobby;

        private GameObject _canvas;
        private GameObject _contentRoot;
        private TextMeshProUGUI _pointsValueText;
        private TextMeshProUGUI _killsValueText;
        private TextMeshProUGUI _assistsValueText;
        private TextMeshProUGUI _deathsValueText;
        private Button _respawnButton;
        private Button _aircraftButton;

        private bool _active;
        private bool _selectorOpen;
        private bool _campaignMissionFailed;
        private bool _builtRespawnAllowed;

        // ── Initialization ──────────────────────────────────────────────

        public void Init(RespawnManager respawnManager, SpawnManager spawnManager,
                         GameSession session, LobbyManager lobby)
        {
            _respawnManager = respawnManager;
            _spawnManager = spawnManager;
            _session = session;
            _lobby = lobby;
            _campaignMissionFailed = false;
        }

        // ── Show / Hide ─────────────────────────────────────────────────

        public void Show()
        {
            _campaignMissionFailed = false;
            Show(respawnAllowed: true);
        }

        public void ShowSpectateOnly()
        {
            _campaignMissionFailed = false;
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
            if (_canvas != null && _builtRespawnAllowed != respawnAllowed)
                Hide(lockCursorForFlight: false);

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

        public void HideForSessionEnd() => Hide(lockCursorForFlight: false);

        private void Hide(bool lockCursorForFlight)
        {
            _active = false;

            if (_canvas != null)
            {
                UnityEngine.Object.Destroy(_canvas);
                _canvas = null;
                _contentRoot = null;
                _pointsValueText = null;
                _killsValueText = null;
                _assistsValueText = null;
                _deathsValueText = null;
                _respawnButton = null;
                _aircraftButton = null;
                _selectorOpen = false;

                Cursor.lockState = lockCursorForFlight
                    ? CursorLockMode.Locked
                    : CursorLockMode.None;
                Cursor.visible = true;

                Log.Info(Tag, $"Hidden respawn screen (lockCursor={lockCursorForFlight})");
            }
        }

        // ── Update ──────────────────────────────────────────────────────

        private void Update()
        {
            if (!_active || _canvas == null) return;

            var state = _session?.StateMachine?.CurrentState;
            if (state != GameState.Respawning)
            {
                Log.Info(Tag, $"Session state {state?.ToString() ?? "<none>"} — dismissing respawn screen");
                Hide(lockCursorForFlight: false);
                return;
            }

            if (Cursor.lockState != CursorLockMode.None || !Cursor.visible)
                UnlockCursor();

            RefreshScore();

            if (IsRespawnInputPressed())
                DoRespawn();
        }

        private static bool IsRespawnInputPressed()
        {
            if (Input.GetKeyDown(KeyCode.R)) return true;
            if (Input.GetKeyDown(KeyCode.JoystickButton0)) return true;

            try
            {
                if (Input.GetButtonDown("Submit")) return true;
            }
            catch { }

            return false;
        }

        private static void UnlockCursor()
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        // ── Actions ─────────────────────────────────────────────────────

        private void DoRespawn()
        {
            if (_selectorOpen) return;
            if (!_builtRespawnAllowed) return;
            if (_respawnButton != null && !_respawnButton.interactable) return;

            Log.Info(Tag, "Respawn requested");
            _respawnManager?.RequestRespawn();
            Hide();
        }

        private static string GetAircraftValueText(string aircraft, string loadout)
        {
            if (string.IsNullOrEmpty(aircraft)) aircraft = "F-16C";
            if (string.IsNullOrEmpty(loadout)) loadout = "Clean";
            return $"{aircraft}  —  {loadout}";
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
                        UIFactory.SetButtonText(_aircraftButton, GetAircraftValueText(pl?.SelectedAircraft, pl?.SelectedLoadout));
                    Log.Info(Tag, $"Next-life selection: {pl?.SelectedAircraft} / {pl?.SelectedLoadout}");
                },
                () =>
                {
                    _selectorOpen = false;
                    if (_canvas != null && _active) _canvas.SetActive(true);
                });
        }

        public void EnableRespawnButton()
        {
            if (_respawnButton != null)
            {
                UIFactory.SetButtonText(_respawnButton, "RESPAWN [R] >>>");
                UIFactory.SetButtonInteractable(_respawnButton, true, ButtonStyle.Primary);
            }
            Log.Info(Tag, "Respawn available");
        }

        // ── Live Stat Refresh ───────────────────────────────────────────

        private void RefreshScore()
        {
            var local = _session?.GetLocalPlayer();
            int points = local?.Points ?? 0;
            int kills = local?.Kills ?? 0;
            int assists = local?.Assists ?? 0;
            int deaths = local?.Deaths ?? 0;

            if (_pointsValueText != null)
            {
                _pointsValueText.text = points.ToString();
                _pointsValueText.color = points < 0 ? UIFactory.DangerColor : UIFactory.GoldColor;
            }
            if (_killsValueText != null) _killsValueText.text = kills.ToString("00");
            if (_assistsValueText != null) _assistsValueText.text = assists.ToString("00");
            if (_deathsValueText != null) _deathsValueText.text = deaths.ToString("00");
        }

        // ── UI Construction ─────────────────────────────────────────────

        private void BuildUI(bool respawnAllowed)
        {
            _builtRespawnAllowed = respawnAllowed;
            _canvas = new GameObject("RespawnScreen_Canvas", typeof(RectTransform));
            UnityEngine.Object.DontDestroyOnLoad(_canvas);
            _canvas.hideFlags = HideFlags.HideAndDontSave;

            var canvas = _canvas.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 1000;

            var scaler = _canvas.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;

            _canvas.AddComponent<GraphicRaycaster>();

            var bg = new GameObject("Background", typeof(RectTransform), typeof(Image));
            bg.transform.SetParent(_canvas.transform, false);
            bg.GetComponent<Image>().color = UIFactory.BackdropColor;
            var bgRect = bg.GetComponent<RectTransform>();
            bgRect.anchorMin = Vector2.zero;
            bgRect.anchorMax = Vector2.one;
            bgRect.sizeDelta = Vector2.zero;

            string title = respawnAllowed
                ? "AIRCRAFT DESTROYED"
                : (_campaignMissionFailed ? "MISSION FAILED" : "SPECTATING");

            var frame = UIFactory.CreateWindowFrame(
                _canvas.transform,
                width: 740f,
                height: respawnAllowed ? 405f : 375f,
                title: title,
                includeFooter: true,
                headerHeight: 56f,
                footerHeight: 66f,
                bodyPadH: 24,
                bodyPadV: 18,
                bodySpacing: 14f);
            _contentRoot = frame.Root;

            // Header badge
            if (_campaignMissionFailed)
            {
                frame.TitleText.color = UIFactory.DangerColor;
                UIFactory.AddNativeBorder(frame.Root, 1f, UIFactory.DangerColor);
                UIFactory.CreateBadge(frame.HeaderRight, "DEFEAT",
                    new Color(0.26f, 0.04f, 0.04f, 0.95f), UIFactory.DangerColor, UIFactory.DangerColor);
            }
            else if (respawnAllowed)
            {
                UIFactory.CreateBadge(frame.HeaderRight, "SHOT DOWN",
                    new Color(0.24f, 0.05f, 0.04f, 0.95f), UIFactory.DangerColor, UIFactory.DangerColor);
            }
            else
            {
                UIFactory.CreateBadge(frame.HeaderRight, "NO LIVES",
                    new Color(0.20f, 0.14f, 0.02f, 0.95f), UIFactory.AmberColor, UIFactory.AmberColor);
            }

            // 4 Avionics Stat Cards (POINTS | KILLS | ASSISTS | DEATHS)
            UIFactory.CreateSectionHeader(frame.Body, "SORTIE PERFORMANCE");

            var statsRow = UIFactory.CreateHorizontalGroup(frame.Body, 10f);
            statsRow.GetComponent<HorizontalLayoutGroup>().childForceExpandWidth = true;
            var statsLe = statsRow.GetComponent<LayoutElement>();
            statsLe.minHeight = 76f;
            statsLe.preferredHeight = 76f;
            statsLe.flexibleHeight = 0f;

            _pointsValueText = CreateStatCard(statsRow.transform, "POINTS", UIFactory.GoldColor);
            _killsValueText = CreateStatCard(statsRow.transform, "KILLS", UIFactory.NativeGreen);
            _assistsValueText = CreateStatCard(statsRow.transform, "ASSISTS", UIFactory.CyanColor);
            _deathsValueText = CreateStatCard(statsRow.transform, "DEATHS", UIFactory.DangerColor);
            RefreshScore();

            if (respawnAllowed)
            {
                UIFactory.CreateSectionHeader(frame.Body, "NEXT SORTIE");
                var local = _session?.GetLocalPlayer();
                _aircraftButton = UIFactory.CreateLabeledButton(
                    "AIRCRAFT / LOADOUT:",
                    GetAircraftValueText(local?.SelectedAircraft, local?.SelectedLoadout),
                    frame.Body,
                    OpenAircraftSelector,
                    height: 44f,
                    labelWidth: 245f);

                UIFactory.CreateSpacer(frame.Body, 4f, 1f);

                var hint = UIFactory.CreateWrappedText("Press [R] or click Respawn once cleared.",
                    frame.Footer, 14.5f, TextAlignmentOptions.MidlineLeft, UIFactory.SectionLabelColor, useBodyFont: true);
                UIFactory.SetFlexible(hint.gameObject, 1f);

                _respawnButton = UIFactory.CreateStyledButton(
                    "PREPARING RESPAWN...",
                    frame.Footer,
                    ButtonStyle.Primary,
                    48f,
                    fontSize: 18f,
                    interactable: false);
                UIFactory.SetLayoutWidth(_respawnButton.gameObject, 265f, 285f);
                _respawnButton.onClick.AddListener(DoRespawn);
            }
            else
            {
                _aircraftButton = null;
                _respawnButton = null;

                var noteCard = UIFactory.CreateCard(frame.Body, 16, 14, 6f,
                    new Color(0.02f, 0.06f, 0.04f, 0.90f), 0.50f,
                    _campaignMissionFailed ? UIFactory.DangerColor : UIFactory.RuleColor);
                UIFactory.CreateWrappedText(
                    _campaignMissionFailed
                        ? "All squadron aircraft were lost and the campaign mission has failed. The host can retry this mission or return everyone to the lobby."
                        : "You have no remaining lives for this sortie. You are spectating until the mission concludes or the host takes action.",
                    noteCard.transform, 16f, TextAlignmentOptions.TopLeft, UIFactory.LightBodyColor, useBodyFont: true);

                UIFactory.CreateSpacer(frame.Body, 4f, 1f);

                if (_session?.IsHost == true && _campaignMissionFailed)
                {
                    var lobbyButton = UIFactory.CreateStyledButton("<<< RETURN TO LOBBY", frame.Footer, ButtonStyle.Secondary, 46f, fontSize: 17f);
                    UIFactory.SetLayoutWidth(lobbyButton.gameObject, 275f, 290f);
                    lobbyButton.onClick.AddListener(() => _lobby?.ReturnToLobby());

                    UIFactory.CreateHorizontalSpacer(frame.Footer, 12f, 1f);

                    var retryButton = UIFactory.CreateStyledButton("RETRY MISSION >>>", frame.Footer, ButtonStyle.Primary, 46f, fontSize: 17f);
                    UIFactory.SetLayoutWidth(retryButton.gameObject, 265f, 280f);
                    retryButton.onClick.AddListener(() => _lobby?.RetryCampaignMission());
                }
                else
                {
                    var wait = UIFactory.CreateWrappedText("Waiting for host action...",
                        frame.Footer, 15.5f, TextAlignmentOptions.Center, UIFactory.AmberColor, useBodyFont: true);
                    UIFactory.SetFlexible(wait.gameObject, 1f);
                }
            }

            if (EventSystem.current != null)
                EventSystem.current.SetSelectedGameObject(null);
        }

        private static TextMeshProUGUI CreateStatCard(Transform parent, string label, Color accent)
        {
            var card = UIFactory.CreateCard(parent, 10, 8, 2f,
                new Color(accent.r * 0.09f, accent.g * 0.09f, accent.b * 0.09f, 0.90f),
                0.65f, accent);

            var lbl = UIFactory.CreateNativeText(label, card.transform, 13f, TextAlignmentOptions.Center);
            lbl.color = UIFactory.SectionLabelColor;
            lbl.GetComponent<LayoutElement>().minHeight = 18f;

            var val = UIFactory.CreateNativeText("0", card.transform, 28f, TextAlignmentOptions.Center);
            UIFactory.ApplyNativeFont(val, bodyFont: false, bold: true);
            val.fontStyle = FontStyles.Bold;
            val.color = accent;
            val.GetComponent<LayoutElement>().minHeight = 34f;
            return val;
        }

        private void ConfigureForRespawnAllowed(bool respawnAllowed)
        {
            if (_respawnButton != null)
                _respawnButton.gameObject.SetActive(respawnAllowed);
            if (_aircraftButton != null)
                _aircraftButton.gameObject.SetActive(respawnAllowed);
        }

        // ── Cleanup ─────────────────────────────────────────────────────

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
