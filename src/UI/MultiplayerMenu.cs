using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Steamworks;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using TCAMultiplayer.Compatibility;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Transport;
using ConnectionManager = TCAMultiplayer.Core.ConnectionManager;

namespace TCAMultiplayer.UI
{
    /// <summary>
    /// Native Tiny Combat Arena multiplayer front-end.
    /// Follows TCA's bordered terminal window grammar (Header Bar, structured Body
    /// with Settings-style section rules and stepped controls, anchored Footer Bar).
    /// </summary>
    public class MultiplayerMenu : MonoBehaviour
    {
        private const string Tag = "MP-MENU";
        private const int DefaultDirectPort = 7777;
        private const string DefaultDirectPortText = "7777";
        private const string ModSyncWarning =
            "TCAMP will download only missing files into its own isolated cache and prepare a separate lobby setup.\n\n" +
            "Your normal mods, Steam Workshop items, BepInEx plugins, settings and saves remain untouched.\n\n" +
            "Restart and rejoin when preparation completes. Verified downloads stay cached for instant future joins.";

        private enum Screen { MainMenu, HostSetup, DirectConnect, SteamLobbyBrowser, Lobby, SessionProgress }
        private Screen _currentScreen = Screen.MainMenu;

        private ConnectionManager _connection;
        private LobbyManager _lobby;

        private Canvas _canvas;
        private GameObject _root;
        private GameObject _contentRoot;
        private TextMeshProUGUI _liveStatusText;
        private GameObject _liveStatusRoot;
        private bool _visible;
        private bool _isRefreshing;
        private bool _refreshPending;
        private bool _nativeDialogOpen;
        private CursorLockMode _previousCursorLockState;
        private string _statusMessage = "";
        private Func<string> _externalStatusProvider;
        private ModManifestCollector _modManifest;
        private ModManifestCollector.ModMismatchInfo _modMismatch;
        private bool _modSyncInProgress;
        private long _modSyncReceived;
        private long _modSyncTotal;
        private float _lastModSyncUiRefreshTime;
        private System.Threading.Tasks.Task<long> _cacheWork;
        private bool _cacheIsClearing;

        public Action OnMenuClosed;
        public bool IsVisible => _visible;

        // Private fields preserved for config persistence, tests and RuntimeProbe
        private string _username;
        private string _connectIP;
        private string _connectPort;
        private string _hostName;
        private string _hostPort;
        private bool _showJoinPortAdvanced;
        private bool _showHostPortAdvanced;
        private int _transportIdx;

        private Steamworks.Data.Lobby[] _lobbyResults;
        private bool _refreshingLobbies;

        // ── Lifecycle & Public API ──────────────────────────────────────

        public void Init(ConnectionManager connection)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _connection.OnStatusMessage -= OnConnectionStatusMessage;
            _connection.OnStatusMessage += OnConnectionStatusMessage;
            _statusMessage = _connection.StatusMessage ?? "";
            UIFactory.NativeDialogActiveChanged -= OnNativeDialogActiveChanged;
            UIFactory.NativeDialogActiveChanged += OnNativeDialogActiveChanged;
            Api.ModLobbyRegistry.Changed -= OnLobbyStateChanged;
            Api.ModLobbyRegistry.Changed += OnLobbyStateChanged;
        }

        public void SetLobby(LobbyManager lobby)
        {
            if (_lobby != null) _lobby.OnLobbyStateChanged -= OnLobbyStateChanged;
            _lobby = lobby;
            if (_lobby != null) _lobby.OnLobbyStateChanged += OnLobbyStateChanged;
        }

        public void SetExternalStatusProvider(Func<string> statusProvider)
        {
            _externalStatusProvider = statusProvider;
        }

        public void RefreshIfVisible()
        {
            if (!_visible) return;
            if (TryUpdateStatusBannerInPlace()) return;
            RefreshUI();
        }

        public void SetModManifest(ModManifestCollector modManifest)
        {
            if (_modManifest != null)
            {
                _modManifest.OnCompatibilityMismatch -= OnModCompatibilityMismatch;
                _modManifest.OnCompatibilityAccepted -= OnModCompatibilityAccepted;
                _modManifest.OnSyncStatus -= OnModSyncStatus;
                _modManifest.OnSyncProgress -= OnModSyncProgress;
            }

            _modManifest = modManifest;
            if (_modManifest != null)
            {
                _modManifest.OnCompatibilityMismatch += OnModCompatibilityMismatch;
                _modManifest.OnCompatibilityAccepted += OnModCompatibilityAccepted;
                _modManifest.OnSyncStatus += OnModSyncStatus;
                _modManifest.OnSyncProgress += OnModSyncProgress;
            }
        }

        public void HandleSessionEnded()
        {
            SetLobby(null);
            SetModManifest(null);
            _modMismatch = null;
            ResetModSyncState();
            _currentScreen = Screen.MainMenu;
            if (_canvas != null) _canvas.sortingOrder = 40;

            if (!_visible)
            {
                if (_contentRoot != null)
                    ClearChildren(_contentRoot.transform);
                return;
            }

            LoadDefaults();
            RefreshUI();
            Log.Info(Tag, "Session ended; reset to multiplayer menu");
        }

        public void ToggleMenu()
        {
            if (!_visible)
            {
                if (_canvas == null) SetupUI();
                LoadDefaults();
                _currentScreen = _connection != null && _connection.IsConnected ? Screen.Lobby : Screen.MainMenu;
                _canvas.sortingOrder = 40;
                _root.SetActive(true);
                _canvas.enabled = true;
                _visible = true;
                UnlockCursorForMenu();
                UIFactory.EnsureEventSystem();
                RefreshUI();
            }
            else
            {
                CloseMenu();
            }
        }

        public void ShowLobby()
        {
            if (_canvas == null) SetupUI();
            LoadDefaults();
            _currentScreen = Screen.Lobby;
            _canvas.sortingOrder = 40;
            _root.SetActive(true);
            _canvas.enabled = true;
            _visible = true;
            UnlockCursorForMenu();
            UIFactory.EnsureEventSystem();
            RefreshUI();
            Log.Info(Tag, "Showing lobby");
        }

        public void ShowSessionProgress()
        {
            ShowLobby();
            _currentScreen = Screen.SessionProgress;
            _canvas.sortingOrder = 1000;
            RefreshUI();
        }

        public void CloseMenu()
        {
            if (_root != null) _root.SetActive(false);
            if (_canvas != null)
            {
                _canvas.enabled = false;
                _canvas.sortingOrder = 40;
            }
            _visible = false;
            _currentScreen = _connection != null && _connection.IsConnected ? Screen.Lobby : Screen.MainMenu;
            RestoreCursor();
            OnMenuClosed?.Invoke();
        }

        // ── Update & Input ──────────────────────────────────────────────

        private void Update()
        {
            if (_cacheWork?.IsCompleted == true)
            {
                var task = _cacheWork;
                _cacheWork = null;
                try
                {
                    long size = task.GetAwaiter().GetResult();
                    if (_cacheIsClearing)
                    {
                        OnConnectionStatusMessage("Unused downloaded lobby mods cleared. Personal mods are unchanged.");
                    }
                    else
                    {
                        UIFactory.ShowConfirmDialog(
                            "GAME MOD CACHE",
                            "Cached lobby content: " + ModManifestCollector.FormatBytes(size) +
                            "\nStorage limit: " + (ModConfig.ModCacheLimitMiB?.Value ?? 8192) + " MiB\n\n" +
                            "Clear unused downloaded lobby setups? Active profiles, recovery files, personal mods and Steam Workshop items are preserved.",
                            "CLEAR UNUSED",
                            "CLOSE",
                            () => BeginCacheWork(true),
                            () => { },
                            destructive: true);
                    }
                }
                catch (Exception ex)
                {
                    OnConnectionStatusMessage("Cache operation stopped: " + ex.Message);
                }
            }

            if (!_visible) return;

            if (Cursor.lockState != CursorLockMode.None || !Cursor.visible)
                UnlockCursorForMenu(false);

            if (_nativeDialogOpen)
                return;

            if (Input.GetKeyDown(KeyCode.Escape))
            {
                // If user is currently typing in an input field, blur it instead of leaving the screen
                if (IsInputFieldFocused())
                {
                    EventSystem.current?.SetSelectedGameObject(null);
                    return;
                }

                if (_currentScreen == Screen.SessionProgress)
                {
                    if (_connection?.IsHost == true || _lobby?.IsMidSessionLoad == true)
                        _lobby?.CancelMissionJoin();
                    return;
                }

                if (_currentScreen == Screen.Lobby)
                {
                    RequestLeaveLobby();
                    return;
                }

                if (_currentScreen == Screen.MainMenu)
                    CloseMenu();
                else
                    SetScreen(Screen.MainMenu);
            }
        }

        private static bool IsInputFieldFocused()
        {
            var selected = EventSystem.current?.currentSelectedGameObject;
            if (selected == null) return false;
            var input = selected.GetComponent<TMP_InputField>();
            return input != null && input.isFocused;
        }

        private void OnDestroy()
        {
            if (_lobby != null) _lobby.OnLobbyStateChanged -= OnLobbyStateChanged;
            if (_connection != null) _connection.OnStatusMessage -= OnConnectionStatusMessage;
            UIFactory.NativeDialogActiveChanged -= OnNativeDialogActiveChanged;
            Api.ModLobbyRegistry.Changed -= OnLobbyStateChanged;
        }

        private void OnLobbyStateChanged()
        {
            if (_visible && _currentScreen == Screen.Lobby)
                RefreshUI();
        }

        private void OnConnectionStatusMessage(string message)
        {
            _statusMessage = message ?? "";
            if (!_visible) return;
            if (TryUpdateStatusBannerInPlace()) return;
            RefreshUI();
        }

        private bool TryUpdateStatusBannerInPlace()
        {
            // Never destroy an active TMP_InputField just to update a status line!
            bool formScreen = _currentScreen == Screen.MainMenu
                || _currentScreen == Screen.HostSetup
                || _currentScreen == Screen.DirectConnect;
            if (!formScreen) return false;
            if (!IsInputFieldFocused() && _liveStatusText == null) return false;

            string msg = ResolveDisplayStatusMessage();
            if (_liveStatusText != null && _liveStatusRoot != null)
            {
                bool hasMsg = !string.IsNullOrWhiteSpace(msg);
                _liveStatusRoot.SetActive(hasMsg);
                if (hasMsg) _liveStatusText.text = msg;
                return true;
            }
            return IsInputFieldFocused();
        }

        private void OnModCompatibilityMismatch(ModManifestCollector.ModMismatchInfo info)
        {
            _modMismatch = info;
            _modSyncInProgress = _modManifest?.IsSyncInProgress == true;
            _currentScreen = Screen.Lobby;
            ShowLobby();
        }

        private void OnModCompatibilityAccepted()
        {
            _modMismatch = null;
            ResetModSyncState();
            if (_visible) RefreshUI();
        }

        private void OnModSyncStatus(string message)
        {
            _statusMessage = message ?? "";
            _modSyncInProgress = _modManifest?.IsSyncInProgress == true;
            if (_visible) RefreshUI();
        }

        private void OnModSyncProgress(long received, long total)
        {
            _modSyncInProgress = true;
            _modSyncReceived = Math.Max(0L, received);
            _modSyncTotal = Math.Max(0L, total);

            if (_visible && Time.unscaledTime - _lastModSyncUiRefreshTime >= 0.2f)
            {
                _lastModSyncUiRefreshTime = Time.unscaledTime;
                RefreshUI();
            }
        }

        private void OnNativeDialogActiveChanged(bool active)
        {
            _nativeDialogOpen = active;
            if (_canvas != null)
            {
                _canvas.enabled = _visible && !active;
                var raycaster = _canvas.GetComponent<GraphicRaycaster>();
                if (raycaster != null)
                    raycaster.enabled = !active;
            }
        }

        private void LoadDefaults()
        {
            _username = ModConfig.Username?.Value ?? "Player";
            _connectIP = ModConfig.LastIP?.Value ?? "127.0.0.1";
            _connectPort = ModConfig.LastPort?.Value ?? DefaultDirectPortText;
            _hostName = ModConfig.HostServerName?.Value ?? "TCA Server";
            _hostPort = ModConfig.HostPort?.Value ?? DefaultDirectPortText;
            _showJoinPortAdvanced = IsCustomPort(_connectPort);
            _showHostPortAdvanced = IsCustomPort(_hostPort);
            _transportIdx = ModConfig.GetTransportType() == Core.TransportType.SteamLobby ? 1 : 0;
        }

        private void SetupUI()
        {
            _canvas = gameObject.GetComponent<Canvas>() ?? gameObject.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = 40;

            var scaler = gameObject.GetComponent<CanvasScaler>() ?? gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;

            if (gameObject.GetComponent<GraphicRaycaster>() == null)
                gameObject.AddComponent<GraphicRaycaster>();

            _root = new GameObject("MultiplayerMenuRoot", typeof(RectTransform));
            _root.transform.SetParent(transform, false);
            StretchRect(_root.GetComponent<RectTransform>());

            var overlay = new GameObject("Background", typeof(RectTransform), typeof(Image));
            overlay.transform.SetParent(_root.transform, false);
            StretchRect(overlay.GetComponent<RectTransform>());
            var overlayImage = overlay.GetComponent<Image>();
            overlayImage.color = UIFactory.BackdropColor;
            overlayImage.raycastTarget = true;

            _contentRoot = new GameObject("Content", typeof(RectTransform));
            _contentRoot.transform.SetParent(_root.transform, false);
            StretchRect(_contentRoot.GetComponent<RectTransform>());

            _root.SetActive(false);
            _canvas.enabled = false;
        }

        private static void StretchRect(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
        }

        private void SetScreen(Screen screen)
        {
            _currentScreen = screen;
            if (_canvas != null && screen != Screen.SessionProgress)
                _canvas.sortingOrder = 40;
            RefreshUI();
        }

        private void RefreshUI()
        {
            if (_contentRoot == null) return;
            if (_isRefreshing)
            {
                _refreshPending = true;
                return;
            }

            _isRefreshing = true;
            _refreshPending = false;
            _liveStatusText = null;
            _liveStatusRoot = null;

            bool completed = false;
            try
            {
                ClearChildren(_contentRoot.transform);

                switch (_currentScreen)
                {
                    case Screen.MainMenu: DrawMainMenu(); break;
                    case Screen.HostSetup: DrawHostSetup(); break;
                    case Screen.DirectConnect: DrawDirectConnect(); break;
                    case Screen.SteamLobbyBrowser: DrawSteamLobbyBrowser(); break;
                    case Screen.Lobby: DrawLobby(); break;
                    case Screen.SessionProgress: DrawSessionProgress(); break;
                }

                // Clear any stale EventSystem selection so buttons don't show spurious focus fills
                if (EventSystem.current != null)
                    EventSystem.current.SetSelectedGameObject(null);

                completed = true;
            }
            catch (Exception ex)
            {
                _refreshPending = false;
                Log.Error(Tag, $"UI refresh failed on {_currentScreen}: {ex.Message}");
            }
            finally
            {
                _isRefreshing = false;
            }

            if (completed && _refreshPending)
            {
                _refreshPending = false;
                RefreshUI();
            }
        }

        private static void ClearChildren(Transform parent)
        {
            var children = new List<GameObject>();
            foreach (Transform child in parent)
                children.Add(child.gameObject);
            foreach (var child in children)
            {
                child.transform.SetParent(null);
                Destroy(child);
            }
        }

        // ── Screen 1: Multiplayer Hub ───────────────────────────────────

        private void DrawMainMenu()
        {
            bool steamOnline = IsSteamOnline();
            bool hasReconnect = _connection?.CanReconnect == true;
            bool hasModProfile = ModProfileRuntime.IsProfileActive;
            float height = 590f + (hasReconnect ? 66f : 0f) + (hasModProfile ? 66f : 0f);

            var frame = UIFactory.CreateWindowFrame(
                _contentRoot.transform,
                width: 980f,
                height: Mathf.Min(height, 740f),
                title: "MULTIPLAYER",
                includeFooter: true,
                bodyPadH: 26,
                bodyPadV: 18,
                bodySpacing: 14f);

            // Header badges: Steam status + TCAMP version
            if (steamOnline)
            {
                UIFactory.CreateBadge(frame.HeaderRight, "STEAM ONLINE",
                    new Color(0.04f, 0.22f, 0.12f, 0.95f), UIFactory.NativeGreen, UIFactory.NativeGreen);
            }
            else
            {
                UIFactory.CreateBadge(frame.HeaderRight, "STEAM OFFLINE",
                    new Color(0.20f, 0.13f, 0.02f, 0.95f), UIFactory.AmberColor, UIFactory.AmberColor);
            }

            string modVer = PluginMetadata.Version;
            if (!string.IsNullOrEmpty(modVer))
            {
                UIFactory.CreateBadge(frame.HeaderRight, "v" + modVer,
                    new Color(0.03f, 0.08f, 0.06f, 0.90f), UIFactory.SectionLabelColor, UIFactory.RuleColor);
            }

            // Optional active status / reconnect / mod-profile banners
            DrawStatusBanner(frame.Body, includeExternalQuietly: false);

            if (hasModProfile)
            {
                var modCard = UIFactory.CreateCard(frame.Body, 14, 10, 8f,
                    new Color(0.18f, 0.12f, 0.02f, 0.90f), 0.75f, UIFactory.AmberColor);
                var modRow = UIFactory.CreateHorizontalRow(modCard.transform, 38f, 12f);
                var modLbl = UIFactory.CreateWrappedText(
                    "Lobby mod setup is active. Your personal Mods folder and Workshop items are preserved.",
                    modRow.transform, 15f, TextAlignmentOptions.MidlineLeft, new Color(1f, 0.87f, 0.58f, 1f), useBodyFont: true);
                UIFactory.SetFlexible(modLbl.gameObject, 1f);

                var restore = UIFactory.CreateStyledButton("NORMAL MODS", modRow.transform, ButtonStyle.Secondary, 38f, fontSize: 15f);
                UIFactory.SetLayoutWidth(restore.gameObject, 180f, 180f);
                restore.onClick.AddListener(() => UIFactory.ShowConfirmDialog(
                    "RETURN TO NORMAL MODS",
                    "Restart using your normal mod selection? Downloaded lobby mods remain cached for future visits.",
                    "RESTART",
                    "CANCEL",
                    () =>
                    {
                        if (!ModProfileRuntime.RestartWith(null, null, out var error))
                            OnConnectionStatusMessage(error);
                    },
                    () => { },
                    destructive: false));
            }

            if (hasReconnect)
            {
                var recCard = UIFactory.CreateCard(frame.Body, 14, 10, 8f,
                    new Color(0.04f, 0.16f, 0.10f, 0.92f), 0.85f, UIFactory.NativeGreen);
                var recRow = UIFactory.CreateHorizontalRow(recCard.transform, 40f, 12f);
                var recText = UIFactory.CreateWrappedText(
                    "Previous multiplayer session is still available for quick reconnection.",
                    recRow.transform, 15.5f, TextAlignmentOptions.MidlineLeft, UIFactory.LightBodyColor, useBodyFont: true);
                UIFactory.SetFlexible(recText.gameObject, 1f);

                var recBtn = UIFactory.CreateStyledButton("RECONNECT >>>", recRow.transform, ButtonStyle.Primary, 40f, fontSize: 16f);
                UIFactory.SetLayoutWidth(recBtn.gameObject, 210f, 210f);
                recBtn.onClick.AddListener(() =>
                {
                    _connection.Reconnect();
                    var local = _connection.Session?.GetLocalPlayer();
                    if (local != null && !string.IsNullOrWhiteSpace(_username))
                        local.PlayerName = _username;
                    ShowLobby();
                });
            }

            // Pilot Callsign Section
            UIFactory.CreateSectionHeader(frame.Body, "PILOT PROFILE", "Displayed in lobbies, HUD and scoreboard");
            UIFactory.CreateLabelInputRow("CALLSIGN:", _username, frame.Body, val =>
            {
                _username = val;
                if (ModConfig.Username != null) ModConfig.Username.Value = val;
            }, labelWidth: 165f, placeholderText: "Enter your pilot callsign...");

            // 2-Column Mode Selection Cards
            UIFactory.CreateSectionHeader(frame.Body, "PLAY MULTIPLAYER");

            var cardsRow = UIFactory.CreateHorizontalGroup(frame.Body, 16f);
            cardsRow.GetComponent<HorizontalLayoutGroup>().childForceExpandWidth = true;
            cardsRow.GetComponent<HorizontalLayoutGroup>().childForceExpandHeight = true;
            UIFactory.SetFlexible(cardsRow, 1f, 1f);

            // Left Card: Steam Multiplayer
            var steamCard = UIFactory.CreateCard(cardsRow.transform, 18, 16, 10f,
                borderAlpha: steamOnline ? 0.75f : 0.38f,
                borderColor: steamOnline ? UIFactory.NativeGreen : UIFactory.RuleColor);
            var steamHead = UIFactory.CreateHorizontalRow(steamCard.transform, 28f, 8f);
            var steamTitle = UIFactory.CreateNativeText("STEAM LOBBY", steamHead.transform, 20f, TextAlignmentOptions.MidlineLeft);
            UIFactory.SetFlexible(steamTitle.gameObject, 1f);
            UIFactory.CreateBadge(steamHead.transform, "P2P",
                new Color(0.03f, 0.13f, 0.16f, 0.90f), UIFactory.CyanColor, UIFactory.CyanColor, height: 24f, fontSize: 12f);

            UIFactory.CreateWrappedText(
                steamOnline
                    ? "Host or browse Steam lobbies with friends — automatic NAT traversal, no port forwarding required."
                    : "Launch Tiny Combat Arena through Steam to host or browse Steam P2P lobbies.",
                steamCard.transform, 15f, TextAlignmentOptions.TopLeft,
                steamOnline ? UIFactory.LightBodyColor : UIFactory.MutedTextColor, useBodyFont: true);

            UIFactory.CreateSpacer(steamCard.transform, 4f, 1f);

            var hostSteam = UIFactory.CreateStyledButton("HOST STEAM LOBBY >>>", steamCard.transform,
                steamOnline ? ButtonStyle.Primary : ButtonStyle.Standard, 46f, interactable: steamOnline);
            hostSteam.onClick.AddListener(() =>
            {
                _transportIdx = 1;
                _statusMessage = "";
                SetScreen(Screen.HostSetup);
            });

            var browseLobbies = UIFactory.CreateStyledButton("BROWSE STEAM LOBBIES", steamCard.transform,
                ButtonStyle.Standard, 44f, interactable: true);
            browseLobbies.onClick.AddListener(() =>
            {
                _transportIdx = 1;
                _statusMessage = "";
                SetScreen(Screen.SteamLobbyBrowser);
            });

            // Right Card: Direct IP / LAN
            var directCard = UIFactory.CreateCard(cardsRow.transform, 18, 16, 10f,
                borderAlpha: 0.75f, borderColor: UIFactory.NativeGreen);
            var directHead = UIFactory.CreateHorizontalRow(directCard.transform, 28f, 8f);
            var directTitle = UIFactory.CreateNativeText("DIRECT IP / LAN", directHead.transform, 20f, TextAlignmentOptions.MidlineLeft);
            UIFactory.SetFlexible(directTitle.gameObject, 1f);
            UIFactory.CreateBadge(directHead.transform, "UDP",
                new Color(0.18f, 0.14f, 0.02f, 0.90f), UIFactory.GoldColor, UIFactory.GoldColor, height: 24f, fontSize: 12f);

            UIFactory.CreateWrappedText(
                "Connect directly by IP address for local LAN games, VPN tunnels, or dedicated port-forwarded hosts.",
                directCard.transform, 15f, TextAlignmentOptions.TopLeft, UIFactory.LightBodyColor, useBodyFont: true);

            UIFactory.CreateSpacer(directCard.transform, 4f, 1f);

            var hostDirect = UIFactory.CreateStyledButton("HOST DIRECT SERVER >>>", directCard.transform,
                steamOnline ? ButtonStyle.Standard : ButtonStyle.Primary, 46f);
            hostDirect.onClick.AddListener(() =>
            {
                _transportIdx = 0;
                _statusMessage = "";
                SetScreen(Screen.HostSetup);
            });

            var directConnect = UIFactory.CreateStyledButton("JOIN BY IP ADDRESS", directCard.transform,
                ButtonStyle.Standard, 44f);
            directConnect.onClick.AddListener(() =>
            {
                _transportIdx = 0;
                _statusMessage = "";
                SetScreen(Screen.DirectConnect);
            });

            // Subtle footer update note (only if updater returned something, shown unobtrusively)
            string extStatus = _externalStatusProvider?.Invoke();
            if (!string.IsNullOrWhiteSpace(extStatus))
            {
                var extNote = UIFactory.CreateWrappedText(extStatus, frame.Body, 13.5f,
                    TextAlignmentOptions.MidlineLeft, UIFactory.MutedTextColor, useBodyFont: true);
                extNote.textWrappingMode = TextWrappingModes.NoWrap;
                extNote.overflowMode = TextOverflowModes.Ellipsis;
            }

            // Footer Bar: <<< MAIN MENU (left) | MOD CACHE (right)
            var backBtn = UIFactory.CreateStyledButton("<<< MAIN MENU", frame.Footer, ButtonStyle.Secondary, 46f);
            UIFactory.SetLayoutWidth(backBtn.gameObject, 230f, 250f);
            backBtn.onClick.AddListener(CloseMenu);

            UIFactory.CreateHorizontalSpacer(frame.Footer, 12f, 1f);

            bool cacheReady = ModProfileRuntime.Store != null && _connection?.HasSession != true && _cacheWork == null;
            var cacheBtn = UIFactory.CreateStyledButton("MOD CACHE", frame.Footer, ButtonStyle.Secondary, 46f,
                interactable: cacheReady);
            UIFactory.SetLayoutWidth(cacheBtn.gameObject, 190f, 210f);
            cacheBtn.onClick.AddListener(() => BeginCacheWork(false));
        }

        private void BeginCacheWork(bool clear)
        {
            if (_cacheWork != null || _connection?.HasSession == true || ModProfileRuntime.Store == null) return;
            var store = ModProfileRuntime.Store;
            var protectedProfiles = ModProfileRuntime.ProtectedProfiles();
            _cacheIsClearing = clear;
            _cacheWork = System.Threading.Tasks.Task.Run(() =>
            {
                if (clear) store.ClearUnused(protectedProfiles);
                return store.SizeBytes();
            });
        }

        // ── Screen 2: Host Game Setup ───────────────────────────────────

        private void DrawHostSetup()
        {
            bool isSteam = _transportIdx == 1;
            float height = isSteam ? 540f : (_showHostPortAdvanced ? 560f : 520f);

            var frame = UIFactory.CreateWindowFrame(
                _contentRoot.transform,
                width: 880f,
                height: height,
                title: "HOST GAME",
                includeFooter: true,
                bodyPadH: 26,
                bodyPadV: 18,
                bodySpacing: 12f);

            if (isSteam)
            {
                UIFactory.CreateBadge(frame.HeaderRight, "STEAM LOBBY",
                    new Color(0.03f, 0.16f, 0.20f, 0.95f), UIFactory.CyanColor, UIFactory.CyanColor);
            }
            else
            {
                UIFactory.CreateBadge(frame.HeaderRight, "DIRECT IP / UDP",
                    new Color(0.18f, 0.13f, 0.02f, 0.95f), UIFactory.GoldColor, UIFactory.GoldColor);
            }

            DrawStatusBanner(frame.Body, includeExternalQuietly: false);

            UIFactory.CreateSectionHeader(frame.Body, "SERVER CONFIGURATION");

            UIFactory.CreateLabelInputRow("SERVER NAME:", _hostName, frame.Body, val =>
            {
                _hostName = val;
                if (ModConfig.HostServerName != null) ModConfig.HostServerName.Value = val;
            }, labelWidth: 210f, placeholderText: "Enter server name...", onSubmit: _ => StartHost());

            UIFactory.CreateSteppedSelectorRow(
                "PLAYER LIMIT:",
                BuildPlayerLimitOptions(),
                MaxPlayersIndex(ModConfig.HostMaxPlayersTotal?.Value ?? 8),
                frame.Body,
                idx =>
                {
                    if (ModConfig.HostMaxPlayersTotal != null)
                        ModConfig.HostMaxPlayersTotal.Value = PlayerLimitFromIndex(idx);
                    ModConfig.Save();
                },
                labelWidth: 210f);

            if (isSteam)
            {
                string curLobbyType = ModConfig.HostSteamLobbyType?.Value ?? "Public";
                int lobbyTypeIdx = string.Equals(curLobbyType, "FriendsOnly", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                UIFactory.CreateSteppedSelectorRow(
                    "VISIBILITY:",
                    new List<string> { "PUBLIC", "FRIENDS ONLY" },
                    lobbyTypeIdx,
                    frame.Body,
                    idx =>
                    {
                        if (ModConfig.HostSteamLobbyType != null)
                            ModConfig.HostSteamLobbyType.Value = idx == 1 ? "FriendsOnly" : "Public";
                        ModConfig.Save();
                    },
                    labelWidth: 210f);
            }
            else
            {
                DrawDirectPortControls(frame.Body, host: true, labelWidth: 210f);
            }

            UIFactory.CreateSpacer(frame.Body, 4f, 1f);

            // Reassurance note about mod sync
            var infoCard = UIFactory.CreateCard(frame.Body, 14, 10, 4f,
                new Color(0.02f, 0.08f, 0.05f, 0.85f), 0.40f, UIFactory.RuleColor);
            UIFactory.CreateWrappedText(
                "Joining pilots automatically verify game mods against your lobby using an isolated cache — personal Mods folders and Workshop subscriptions stay untouched.",
                infoCard.transform, 14.5f, TextAlignmentOptions.MidlineLeft, UIFactory.SectionLabelColor, useBodyFont: true);

            // Footer Bar: <<< BACK (left) | START SERVER >>> (right)
            var back = UIFactory.CreateStyledButton("<<< BACK", frame.Footer, ButtonStyle.Secondary, 46f);
            UIFactory.SetLayoutWidth(back.gameObject, 190f, 210f);
            back.onClick.AddListener(() => SetScreen(Screen.MainMenu));

            UIFactory.CreateHorizontalSpacer(frame.Footer, 12f, 1f);

            var startBtn = UIFactory.CreateStyledButton("START SERVER >>>", frame.Footer, ButtonStyle.Primary, 46f);
            UIFactory.SetLayoutWidth(startBtn.gameObject, 260f, 280f);
            startBtn.onClick.AddListener(StartHost);
        }

        private void DrawDirectPortControls(Transform parent, bool host, float labelWidth)
        {
            bool advanced = host ? _showHostPortAdvanced : _showJoinPortAdvanced;
            string portText = host ? _hostPort : _connectPort;

            if (advanced)
            {
                var row = UIFactory.CreateHorizontalRow(parent, 42f, 12f);
                var lbl = UIFactory.CreateNativeText("CUSTOM PORT:", row.transform, 17f, TextAlignmentOptions.MidlineLeft);
                lbl.color = UIFactory.SectionLabelColor;
                UIFactory.SetLayoutWidth(lbl.gameObject, labelWidth, labelWidth);

                var input = UIFactory.CreateNativeInputField(portText, row.transform, val =>
                {
                    if (host)
                    {
                        _hostPort = val;
                        if (ModConfig.HostPort != null) ModConfig.HostPort.Value = val;
                    }
                    else
                    {
                        _connectPort = val;
                        if (ModConfig.LastPort != null) ModConfig.LastPort.Value = val;
                    }
                }, placeholderText: DefaultDirectPortText, onSubmit: _ =>
                {
                    if (host) StartHost(); else StartJoin();
                });
                UIFactory.SetFlexible(input.gameObject, 1f);

                var reset = UIFactory.CreateStyledButton("USE DEFAULT", row.transform, ButtonStyle.Secondary, 42f, fontSize: 15f);
                UIFactory.SetLayoutWidth(reset.gameObject, 170f, 175f);
                reset.onClick.AddListener(() =>
                {
                    if (host)
                    {
                        _hostPort = DefaultDirectPortText;
                        _showHostPortAdvanced = false;
                        if (ModConfig.HostPort != null) ModConfig.HostPort.Value = DefaultDirectPortText;
                    }
                    else
                    {
                        _connectPort = DefaultDirectPortText;
                        _showJoinPortAdvanced = false;
                        if (ModConfig.LastPort != null) ModConfig.LastPort.Value = DefaultDirectPortText;
                    }
                    ModConfig.Save();
                    RefreshUI();
                });
                return;
            }

            var defaultRow = UIFactory.CreateHorizontalRow(parent, 40f, 12f);
            var portLbl = UIFactory.CreateNativeText("NETWORK PORT:", defaultRow.transform, 17f, TextAlignmentOptions.MidlineLeft);
            portLbl.color = UIFactory.SectionLabelColor;
            UIFactory.SetLayoutWidth(portLbl.gameObject, labelWidth, labelWidth);

            var info = UIFactory.CreateNativeText(
                $"{DefaultDirectPort}  <color={UIFactory.MutedHex}>(DEFAULT)</color>",
                defaultRow.transform, 17f, TextAlignmentOptions.MidlineLeft);
            UIFactory.SetFlexible(info.gameObject, 1f);

            var custom = UIFactory.CreateStyledButton("CUSTOM PORT", defaultRow.transform, ButtonStyle.Secondary, 40f, fontSize: 15f);
            UIFactory.SetLayoutWidth(custom.gameObject, 170f, 175f);
            custom.onClick.AddListener(() =>
            {
                if (host) _showHostPortAdvanced = true;
                else _showJoinPortAdvanced = true;
                RefreshUI();
            });
        }

        // ── Screen 3: Direct Connect ────────────────────────────────────

        private void DrawDirectConnect()
        {
            var frame = UIFactory.CreateWindowFrame(
                _contentRoot.transform,
                width: 860f,
                height: 450f,
                title: "DIRECT CONNECT",
                includeFooter: true,
                bodyPadH: 26,
                bodyPadV: 18,
                bodySpacing: 12f);

            UIFactory.CreateBadge(frame.HeaderRight, "DIRECT IP / UDP",
                new Color(0.18f, 0.13f, 0.02f, 0.95f), UIFactory.GoldColor, UIFactory.GoldColor);

            DrawStatusBanner(frame.Body, includeExternalQuietly: false);

            UIFactory.CreateSectionHeader(frame.Body, "CONNECTION TARGET");

            UIFactory.CreateLabelInputRow("HOST ADDRESS:", _connectIP, frame.Body, val =>
            {
                _connectIP = val;
                if (ModConfig.LastIP != null) ModConfig.LastIP.Value = val;
            }, labelWidth: 210f, placeholderText: "IP address or host:port (e.g. 192.168.1.5)", onSubmit: _ => StartJoin());

            DrawDirectPortControls(frame.Body, host: false, labelWidth: 210f);

            UIFactory.CreateSpacer(frame.Body, 4f, 1f);

            var tipCard = UIFactory.CreateCard(frame.Body, 14, 10, 4f,
                new Color(0.02f, 0.08f, 0.05f, 0.85f), 0.40f, UIFactory.RuleColor);
            UIFactory.CreateWrappedText(
                $"Tip: Enter an IP address or paste host:port directly. Port {DefaultDirectPort} is used automatically when omitted.",
                tipCard.transform, 14.5f, TextAlignmentOptions.MidlineLeft, UIFactory.SectionLabelColor, useBodyFont: true);

            // Footer Bar: <<< BACK (left) | CONNECT >>> (right)
            var back = UIFactory.CreateStyledButton("<<< BACK", frame.Footer, ButtonStyle.Secondary, 46f);
            UIFactory.SetLayoutWidth(back.gameObject, 190f, 210f);
            back.onClick.AddListener(() => SetScreen(Screen.MainMenu));

            UIFactory.CreateHorizontalSpacer(frame.Footer, 12f, 1f);

            var connectBtn = UIFactory.CreateStyledButton("CONNECT >>>", frame.Footer, ButtonStyle.Primary, 46f);
            UIFactory.SetLayoutWidth(connectBtn.gameObject, 240f, 260f);
            connectBtn.onClick.AddListener(StartJoin);
        }

        // ── Screen 4: Steam Lobby Browser ───────────────────────────────

        private void DrawSteamLobbyBrowser()
        {
            Log.Info(Tag, "Drawing Steam lobby browser screen");

            bool steamOnline = IsSteamOnline();
            if (steamOnline && _lobbyResults == null && !_refreshingLobbies)
            {
                Log.Info(Tag, "No cached results — triggering lobby refresh");
                _ = RefreshLobbyList();
            }

            var frame = UIFactory.CreateWindowFrame(
                _contentRoot.transform,
                width: 1140f,
                height: 680f,
                title: "STEAM LOBBIES",
                includeFooter: true,
                bodyPadH: 24,
                bodyPadV: 16,
                bodySpacing: 12f);

            int count = _lobbyResults?.Length ?? 0;
            if (steamOnline)
            {
                UIFactory.CreateBadge(frame.HeaderRight, _refreshingLobbies ? "SEARCHING..." : $"{count} FOUND",
                    new Color(0.04f, 0.18f, 0.11f, 0.95f), UIFactory.NativeGreen, UIFactory.NativeGreen);
            }
            else
            {
                UIFactory.CreateBadge(frame.HeaderRight, "STEAM OFFLINE",
                    new Color(0.20f, 0.13f, 0.02f, 0.95f), UIFactory.AmberColor, UIFactory.AmberColor);
            }

            DrawStatusBanner(frame.Body, includeExternalQuietly: false);

            // Top Toolbar Row: status summary on left, REFRESH on right
            var toolbar = UIFactory.CreateHorizontalRow(frame.Body, 42f, 12f);
            string summaryText = !steamOnline
                ? "Steam matchmaking requires launching Tiny Combat Arena through Steam."
                : _refreshingLobbies
                    ? "Querying Steam matchmaking servers worldwide..."
                    : count == 0
                        ? "No active TCAMP lobbies reported right now."
                        : $"Showing {count} active TCAMP {(count == 1 ? "lobby" : "lobbies")}";
            var summaryLbl = UIFactory.CreateWrappedText(summaryText, toolbar.transform, 15.5f,
                TextAlignmentOptions.MidlineLeft, UIFactory.SectionLabelColor, useBodyFont: true);
            UIFactory.SetFlexible(summaryLbl.gameObject, 1f);

            var refreshBtn = UIFactory.CreateStyledButton(
                _refreshingLobbies ? "SEARCHING..." : "REFRESH",
                toolbar.transform,
                ButtonStyle.Standard,
                40f,
                fontSize: 16f,
                interactable: steamOnline && !_refreshingLobbies);
            UIFactory.SetLayoutWidth(refreshBtn.gameObject, 180f, 190f);
            refreshBtn.onClick.AddListener(() =>
            {
                _ = RefreshLobbyList();
                RefreshUI();
            });

            // Middle Scrollable List Container
            var listContainer = UIFactory.CreateCard(frame.Body, 8, 8, 6f,
                new Color(0.014f, 0.036f, 0.024f, 0.90f), 0.55f, UIFactory.NativeGreen);
            UIFactory.SetFlexible(listContainer, 1f, 1f);

            if (!steamOnline)
            {
                DrawBrowserEmptyState(listContainer.transform,
                    "STEAM MATCHMAKING UNAVAILABLE",
                    "Steam is currently offline or the game was launched outside Steam.\nUse Direct IP / LAN from the Multiplayer menu, or restart through Steam to browse lobbies.");
            }
            else if (_refreshingLobbies)
            {
                DrawBrowserEmptyState(listContainer.transform,
                    "SEARCHING FOR LOBBIES...",
                    "Scanning Steam matchmaking for active TCAMP sessions.");
            }
            else if (_lobbyResults == null || _lobbyResults.Length == 0)
            {
                DrawBrowserEmptyState(listContainer.transform,
                    "NO LOBBIES FOUND",
                    "No open TCAMP Steam lobbies were found right now.\nHost a new Steam lobby below or click REFRESH again in a few seconds.");
            }
            else
            {
                UIFactory.CreateScrollView(listContainer.transform, out var scrollContent, spacing: 8f, padH: 6, padV: 6, minHeight: 200f);
                foreach (var lobby in _lobbyResults)
                    DrawLobbyEntry(scrollContent, lobby);
            }

            // Footer Bar (properly anchored at the BOTTOM!)
            var back = UIFactory.CreateStyledButton("<<< BACK", frame.Footer, ButtonStyle.Secondary, 46f);
            UIFactory.SetLayoutWidth(back.gameObject, 190f, 210f);
            back.onClick.AddListener(() => SetScreen(Screen.MainMenu));

            UIFactory.CreateHorizontalSpacer(frame.Footer, 12f, 1f);

            var hostShortcut = UIFactory.CreateStyledButton("HOST STEAM LOBBY >>>", frame.Footer,
                ButtonStyle.Primary, 46f, interactable: steamOnline);
            UIFactory.SetLayoutWidth(hostShortcut.gameObject, 280f, 300f);
            hostShortcut.onClick.AddListener(() =>
            {
                _transportIdx = 1;
                SetScreen(Screen.HostSetup);
            });
        }

        private static void DrawBrowserEmptyState(Transform parent, string heading, string detail)
        {
            UIFactory.CreateSpacer(parent, 16f, 1f);
            var headTmp = UIFactory.CreateNativeText(heading, parent, 21f, TextAlignmentOptions.Center);
            headTmp.color = UIFactory.SectionLabelColor;
            var detailTmp = UIFactory.CreateWrappedText(detail, parent, 16f,
                TextAlignmentOptions.Center, UIFactory.MutedTextColor, useBodyFont: true);
            detailTmp.lineSpacing = 6f;
            UIFactory.CreateSpacer(parent, 16f, 1f);
        }

        private void DrawLobbyEntry(Transform parent, Steamworks.Data.Lobby lobby)
        {
            string name;
            try { name = lobby.GetData("name"); } catch { name = null; }
            if (string.IsNullOrEmpty(name))
            {
                try { name = lobby.Owner.Name; } catch { }
            }
            if (string.IsNullOrEmpty(name)) name = "Unnamed Lobby";

            string map;
            try { map = lobby.GetData("map"); } catch { map = null; }
            string version;
            try { version = lobby.GetData("version"); } catch { version = null; }
            if (string.IsNullOrEmpty(version)) version = "?";
            string modVersion;
            try { modVersion = lobby.GetData("mod_version"); } catch { modVersion = null; }

            string hostName;
            try { hostName = lobby.GetData("host_name"); } catch { hostName = null; }
            if (string.IsNullOrEmpty(hostName))
            {
                try { hostName = lobby.Owner.Name; } catch { }
            }

            int players = lobby.MemberCount;
            int maxPlayers = lobby.MaxMembers;

            string hostSteamId;
            try { hostSteamId = lobby.GetData("host_steamid"); } catch { hostSteamId = null; }

            bool isOwnLobby = false;
            if (!string.IsNullOrEmpty(hostSteamId) && IsSteamOnline())
            {
                try { isOwnLobby = hostSteamId == SteamClient.SteamId.Value.ToString(); }
                catch { }
            }

            bool versionOk = MatchesLobbyVersion(version);
            bool isFull = players >= maxPlayers;
            bool canJoin = !isFull && !string.IsNullOrEmpty(hostSteamId) && !isOwnLobby && versionOk;

            var card = UIFactory.CreateCard(parent, 14, 10, 4f,
                new Color(0.025f, 0.070f, 0.045f, 0.92f),
                canJoin ? 0.65f : 0.32f,
                canJoin ? UIFactory.NativeGreen : UIFactory.RuleColor);
            var cardLe = card.GetComponent<LayoutElement>();
            cardLe.minHeight = 68f;
            cardLe.preferredHeight = 68f;
            cardLe.flexibleHeight = 0f;

            var row = UIFactory.CreateHorizontalRow(card.transform, 48f, 14f);

            // Left text column
            var infoCol = new GameObject("Info", typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(LayoutElement));
            infoCol.transform.SetParent(row.transform, false);
            UIFactory.SetFlexible(infoCol, 1f, 0f);
            var infoVlg = infoCol.GetComponent<VerticalLayoutGroup>();
            infoVlg.spacing = 2f;
            infoVlg.childControlWidth = true;
            infoVlg.childControlHeight = true;
            infoVlg.childForceExpandWidth = true;
            infoVlg.childForceExpandHeight = false;

            string hostSuffix = string.IsNullOrEmpty(hostName) ? "" : $"   <color={UIFactory.SageHex}>by {hostName}</color>";
            var titleTmp = UIFactory.CreateNativeText($"{name}{hostSuffix}", infoCol.transform, 18f, TextAlignmentOptions.MidlineLeft);
            titleTmp.textWrappingMode = TextWrappingModes.NoWrap;
            titleTmp.overflowMode = TextOverflowModes.Ellipsis;

            string mapDisplay = string.IsNullOrEmpty(map) ? "Preparing map..." : MapHelper.GetMapDisplayName(map);
            var subTmp = UIFactory.CreateWrappedText(
                $"Map: {mapDisplay}", infoCol.transform, 14.5f, TextAlignmentOptions.MidlineLeft,
                UIFactory.MutedTextColor, useBodyFont: true);
            subTmp.textWrappingMode = TextWrappingModes.NoWrap;

            // Middle pills: Pilot count + Version compatibility
            UIFactory.CreateBadge(row.transform, $"{players}/{maxPlayers} PILOTS",
                new Color(0.03f, 0.11f, 0.07f, 0.92f),
                isFull ? UIFactory.AmberColor : UIFactory.LightBodyColor,
                isFull ? UIFactory.AmberColor : UIFactory.RuleColor,
                minWidth: 112f, height: 30f, fontSize: 13f);

            string versionBadge = FormatLobbyVersionDisplay(version, modVersion, versionOk);
            UIFactory.CreateBadge(row.transform, versionBadge,
                versionOk ? new Color(0.03f, 0.13f, 0.08f, 0.92f) : new Color(0.24f, 0.04f, 0.04f, 0.92f),
                versionOk ? UIFactory.NativeGreen : UIFactory.DangerColor,
                versionOk ? UIFactory.NativeGreen : UIFactory.DangerColor,
                minWidth: 108f, height: 30f, fontSize: 13f);

            // Right Join CTA (with explicit disabled reason!)
            string joinLabel = isOwnLobby ? "YOUR LOBBY"
                : !versionOk ? "VERSION MISMATCH"
                : isFull ? "FULL"
                : string.IsNullOrEmpty(hostSteamId) ? "UNAVAILABLE"
                : "JOIN >>>";
            var joinBtn = UIFactory.CreateStyledButton(joinLabel, row.transform,
                canJoin ? ButtonStyle.Primary : ButtonStyle.Secondary, 42f, fontSize: 15f, interactable: canJoin);
            UIFactory.SetLayoutWidth(joinBtn.gameObject, 165f, 175f);
            joinBtn.onClick.AddListener(() => JoinSteamLobby(hostSteamId, lobby));
        }

        internal static string FormatLobbyVersionDisplay(string rawVersion, string modVersion, bool matchesLocal)
        {
            if (!string.IsNullOrWhiteSpace(modVersion))
            {
                string trimmed = modVersion.Trim();
                return trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? trimmed : "v" + trimmed;
            }
            if (string.IsNullOrWhiteSpace(rawVersion) || rawVersion == "?")
                return "v?";
            string raw = rawVersion.Trim();
            if (raw.StartsWith("TCAMP/", StringComparison.OrdinalIgnoreCase))
            {
                if (matchesLocal)
                    return "v" + PluginMetadata.DisplayVersion;
                string[] parts = raw.Split('/');
                if (parts.Length >= 5 && !string.IsNullOrWhiteSpace(parts[1]))
                    return parts[1].StartsWith("v", StringComparison.OrdinalIgnoreCase) ? parts[1] : "v" + parts[1];
                if (parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[1]) && !string.IsNullOrWhiteSpace(parts[2]))
                    return $"p{parts[1]} ({parts[2]})";
                if (parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]))
                    return $"p{parts[1]}";
            }
            if (raw.Length > 18) raw = raw.Substring(0, 15) + "...";
            return raw.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? raw : "v" + raw;
        }

        private async Task RefreshLobbyList()
        {
            if (_refreshingLobbies)
            {
                Log.Debug(Tag, "RefreshLobbyList skipped — already refreshing");
                return;
            }

            Log.Info(Tag, "=== Steam Lobby Browser Refresh ===");

            if (!IsSteamOnline())
            {
                Log.Error(Tag, "Steam is not initialized (SteamClient.IsValid=false). Cannot browse lobbies.");
                _lobbyResults = Array.Empty<Steamworks.Data.Lobby>();
                _refreshingLobbies = false;
                RefreshUI();
                return;
            }

            _refreshingLobbies = true;
            _lobbyResults = null;

            try
            {
                var query = SteamMatchmaking.LobbyList
                    .WithKeyValue("game", "TCAMP")
                    .WithSlotsAvailable(1)
                    .FilterDistanceWorldwide()
                    .WithMaxResults(50);

                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                var lobbies = await query.RequestAsync();
                stopwatch.Stop();

                var merged = new List<Steamworks.Data.Lobby>();
                var seenIds = new HashSet<ulong>();
                if (lobbies != null)
                {
                    foreach (var lobby in lobbies)
                        if (seenIds.Add(lobby.Id.Value)) merged.Add(lobby);
                }

                // Also discover friends' FriendsOnly TCAMP lobbies (hidden from public LobbyList).
                try
                {
                    foreach (var friend in SteamFriends.GetFriends())
                    {
                        var friendLobby = friend.GameInfo?.Lobby;
                        if (!friendLobby.HasValue || friendLobby.Value.Id.Value == 0) continue;
                        if (!seenIds.Add(friendLobby.Value.Id.Value)) continue;
                        await SteamSocketsNetwork.RefreshLobbyDataAsync(friendLobby.Value, 1500);
                        if (string.Equals(friendLobby.Value.GetData("game"), "TCAMP", StringComparison.Ordinal))
                            merged.Add(friendLobby.Value);
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug(Tag, $"Steam friends lobby scan skipped: {ex.Message}");
                }

                _lobbyResults = merged.ToArray();
                Log.Info(Tag, $"Query returned in {stopwatch.ElapsedMilliseconds}ms — found {_lobbyResults.Length} lobbies");
            }
            catch (Exception ex)
            {
                Log.Error(Tag, $"Failed to list lobbies: {ex.GetType().Name}: {ex.Message}");
                _lobbyResults = Array.Empty<Steamworks.Data.Lobby>();
            }
            finally
            {
                _refreshingLobbies = false;
            }

            if (_visible && _currentScreen == Screen.SteamLobbyBrowser)
                Invoke(nameof(RefreshUI), 0f);
        }

        private void JoinSteamLobby(string hostSteamId, Steamworks.Data.Lobby lobby)
        {
            try
            {
                if (string.IsNullOrEmpty(hostSteamId) || !ulong.TryParse(hostSteamId, out ulong steamId))
                {
                    _statusMessage = "Cannot join lobby: host Steam ID is missing.";
                    RefreshUI();
                    return;
                }

                string remoteVersion = lobby.GetData("version") ?? "";
                string remoteModVersion = null;
                try { remoteModVersion = lobby.GetData("mod_version"); } catch { }
                if (!MatchesLobbyVersion(remoteVersion))
                {
                    string hostDisplay = FormatLobbyVersionDisplay(remoteVersion, remoteModVersion, false);
                    string localDisplay = FormatLobbyVersionDisplay(_connection?.Config?.ModVersion, PluginMetadata.DisplayVersion, true);
                    _statusMessage = $"Version mismatch: host is running {hostDisplay}, you have {localDisplay}.";
                    RefreshUI();
                    return;
                }

                if (lobby.MemberCount >= lobby.MaxMembers)
                {
                    _statusMessage = "That lobby is full.";
                    RefreshUI();
                    return;
                }

                if (IsSteamOnline() && steamId == SteamClient.SteamId.Value)
                    return;

                if (!(_connection.Config is null) && _transportIdx == 1)
                {
                    var steamTransport = new SteamP2PTransport(_connection.Config);
                    steamTransport.PrepareLobbyJoin(lobby);
                    _connection.SetTransport(steamTransport);
                }

                _connection.JoinSession(steamId.ToString(), 0);
                var local = _connection.Session?.GetLocalPlayer();
                if (local != null) local.PlayerName = _username;
                SetScreen(Screen.Lobby);
                Log.Info(Tag, $"Joining Steam lobby {lobby.Id} (host: {hostSteamId}, version={remoteVersion})");
            }
            catch (Exception ex)
            {
                Log.Error(Tag, $"Failed to join Steam lobby: {ex.GetType().Name}: {ex.Message}");
                _statusMessage = ex.Message;
                RefreshUI();
            }
        }

        // ── Screen 5: Multiplayer Lobby ─────────────────────────────────

        private void DrawLobby()
        {
            var session = _connection?.Session;
            bool isHost = _connection?.IsHost ?? false;
            EnsureLobbyDefaults(session);

            string serverTitle = !string.IsNullOrWhiteSpace(session?.HostName)
                ? session.HostName.ToUpperInvariant()
                : "MULTIPLAYER LOBBY";

            var frame = UIFactory.CreateWindowFrame(
                _contentRoot.transform,
                width: 1340f,
                height: 860f,
                title: serverTitle,
                includeFooter: true,
                headerHeight: 58f,
                footerHeight: 66f,
                bodyPadH: 22,
                bodyPadV: 14,
                bodySpacing: 12f);

            // Header Right Pills: Role | Mode | Pilots
            UIFactory.CreateBadge(frame.HeaderRight, isHost ? "HOST" : "CLIENT",
                isHost ? new Color(0.22f, 0.16f, 0.02f, 0.95f) : new Color(0.03f, 0.15f, 0.20f, 0.95f),
                isHost ? UIFactory.GoldColor : UIFactory.CyanColor,
                isHost ? UIFactory.GoldColor : UIFactory.CyanColor);

            if (session != null)
            {
                UIFactory.CreateBadge(frame.HeaderRight, GetShortModeLabel(session.GameMode),
                    new Color(0.04f, 0.14f, 0.09f, 0.92f), UIFactory.NativeGreen, UIFactory.NativeGreen);

                UIFactory.CreateBadge(frame.HeaderRight, $"{session.PlayerCount}/{session.MaxPlayersTotal} PILOTS",
                    new Color(0.03f, 0.09f, 0.06f, 0.92f), UIFactory.LightBodyColor, UIFactory.RuleColor);
            }

            // Client Mod Sync View (takes over body + footer cleanly!)
            if (!isHost && (_modMismatch != null || _modSyncInProgress || _modManifest?.PreparedProfile != null))
            {
                DrawModSyncPanel(frame.Body, frame.Footer);
                return;
            }

            // Optional concise connection status banner (e.g. "Hosting on port 17843" or join error)
            DrawStatusBanner(frame.Body, includeExternalQuietly: false);

            // 2-Column Main Area: Left Scrollable Roster (420px) | Right Setup + Your Loadout (flex)
            var columns = UIFactory.CreateHorizontalGroup(frame.Body, 16f);
            columns.GetComponent<HorizontalLayoutGroup>().childForceExpandHeight = true;
            UIFactory.SetFlexible(columns, 1f, 1f);

            // Left Column: Squadron Roster Card
            var rosterCard = UIFactory.CreateCard(columns.transform, 16, 14, 8f,
                new Color(0.016f, 0.045f, 0.030f, 0.92f), 0.70f, UIFactory.NativeGreen);
            rosterCard.name = "Roster";
            UIFactory.SetLayoutWidth(rosterCard, 420f, 420f);
            DrawRoster(rosterCard.transform, session);

            // Right Column: Mission Settings Card + Your Aircraft & Loadout Card
            var rightCol = new GameObject("SetupColumn", typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(LayoutElement));
            rightCol.transform.SetParent(columns.transform, false);
            UIFactory.SetFlexible(rightCol, 1f, 1f);
            var rightVlg = rightCol.GetComponent<VerticalLayoutGroup>();
            rightVlg.spacing = 12f;
            rightVlg.childControlWidth = true;
            rightVlg.childControlHeight = true;
            rightVlg.childForceExpandWidth = true;
            rightVlg.childForceExpandHeight = false;

            DrawMissionSettingsCard(rightCol.transform, session, isHost);
            DrawYourAircraftCard(rightCol.transform, session);

            // Footer Action Bar
            DrawLobbyFooter(frame.Footer, session, isHost);
        }

        private void DrawRoster(Transform parent, GameSession session)
        {
            int total = session?.Players.Count ?? 0;
            int readyCount = 0;
            if (session != null)
            {
                foreach (var p in session.Players.Values)
                    if (p.IsHost || p.IsReady) readyCount++;
            }

            string rightNote = total > 0 ? $"{readyCount}/{total} READY" : null;
            UIFactory.CreateSectionHeader(parent, "SQUADRON ROSTER", rightNote);

            if (session == null || session.Players.Count == 0)
            {
                bool connecting = session != null && _connection != null && !_connection.IsHost && !_connection.IsConnected;
                UIFactory.CreateWrappedText(
                    connecting ? "Connecting to host..." : "Waiting for pilots to join...",
                    parent, 15.5f, TextAlignmentOptions.TopLeft, UIFactory.MutedTextColor, useBodyFont: true);
                return;
            }

            UIFactory.CreateScrollView(parent, out var scrollContent, spacing: 8f, padH: 2, padV: 4, minHeight: 160f);

            bool showTeams = ShowTeamSelection(session);
            string curMap = session.MapName ?? MapHelper.GetDefaultMapName();
            ulong localPeerId = session.LocalPeerId;

            foreach (var player in session.Players.Values
                .OrderByDescending(p => p.IsHost)
                .ThenByDescending(p => p.PeerId == localPeerId)
                .ThenBy(p => p.PlayerName))
            {
                DrawPlayerEntry(scrollContent, player, showTeams, curMap, player.PeerId == localPeerId);
            }
        }

        private static void DrawPlayerEntry(Transform parent, PlayerInfo player, bool showTeam, string curMap, bool isLocal)
        {
            bool isReadyVisual = player.IsHost || player.IsReady;
            Color cardFill = isLocal
                ? new Color(0.055f, 0.165f, 0.105f, 0.94f)
                : (isReadyVisual ? new Color(0.025f, 0.095f, 0.055f, 0.90f) : new Color(0.018f, 0.042f, 0.030f, 0.88f));
            Color borderColor = isLocal ? UIFactory.NativeGreen : (isReadyVisual ? UIFactory.BodyGreen : UIFactory.RuleColor);

            var entry = UIFactory.CreateCard(parent, 12, 8, 5f, cardFill, isLocal ? 0.90f : 0.50f, borderColor);
            entry.name = "PilotEntry";

            // Row 1: Callsign + [HOST] + Status Badge
            var topRow = UIFactory.CreateHorizontalRow(entry.transform, 26f, 6f);

            string callsign = player.PlayerName ?? "Pilot";
            string nameMarkup = isLocal
                ? $"<color={UIFactory.AccentHex}><b>{callsign}</b></color>"
                : $"<color={UIFactory.LightBodyHex}>{callsign}</color>";
            if (player.IsHost)
                nameMarkup += $"  <color={UIFactory.GoldHex}>[HOST]</color>";

            var nameTmp = UIFactory.CreateNativeText(nameMarkup, topRow.transform, 16.5f, TextAlignmentOptions.MidlineLeft);
            nameTmp.textWrappingMode = TextWrappingModes.NoWrap;
            nameTmp.overflowMode = TextOverflowModes.Ellipsis;
            UIFactory.SetLayoutWidth(nameTmp.gameObject, 60f, 60f, 1f);

            string statusLabel;
            Color statusBg;
            Color statusFg;
            if (!player.IsConnected)
            {
                statusLabel = "RECONNECTING";
                statusBg = new Color(0.24f, 0.05f, 0.05f, 0.95f);
                statusFg = UIFactory.DangerColor;
            }
            else if (!player.IsHost && player.IsModSyncing)
            {
                statusLabel = "SYNCING";
                statusBg = new Color(0.03f, 0.16f, 0.22f, 0.95f);
                statusFg = UIFactory.CyanColor;
            }
            else if (!player.IsHost && !player.IsModsVerified)
            {
                statusLabel = "VERIFYING";
                statusBg = new Color(0.20f, 0.14f, 0.02f, 0.95f);
                statusFg = UIFactory.AmberColor;
            }
            else if (player.IsJoiningMission)
            {
                statusLabel = "JOINING";
                statusBg = new Color(0.03f, 0.16f, 0.22f, 0.95f);
                statusFg = UIFactory.CyanColor;
            }
            else if (player.IsHost)
            {
                statusLabel = "READY";
                statusBg = new Color(0.05f, 0.22f, 0.12f, 0.95f);
                statusFg = UIFactory.NativeGreen;
            }
            else if (player.IsReady)
            {
                statusLabel = "READY";
                statusBg = new Color(0.05f, 0.22f, 0.12f, 0.95f);
                statusFg = UIFactory.NativeGreen;
            }
            else
            {
                statusLabel = "WAITING";
                statusBg = new Color(0.18f, 0.13f, 0.02f, 0.92f);
                statusFg = UIFactory.AmberColor;
            }

            float badgeWidth = statusLabel.Length >= 10 ? 126f : 92f;
            UIFactory.CreateBadge(topRow.transform, statusLabel, statusBg, statusFg, statusFg,
                minWidth: badgeWidth, height: 24f, fontSize: 11.5f);

            // Row 2: Aircraft · Airfield + optional colored Team chip
            var bottomRow = UIFactory.CreateHorizontalRow(entry.transform, 22f, 6f);

            string detail;
            if (!player.IsHost && player.IsModSyncing)
            {
                detail = "Syncing lobby mods with host...";
            }
            else if (player.IsConnected && !player.IsHost && !player.IsModsVerified)
            {
                detail = "Verifying lobby mods...";
            }
            else
            {
                string aircraft = string.IsNullOrEmpty(player.SelectedAircraft) ? "No aircraft" : player.SelectedAircraft;
                string airfieldRaw = player.SelectedAirfield;
                string airfield = string.IsNullOrEmpty(airfieldRaw)
                    ? "No airfield"
                    : MapHelper.GetAirfieldDisplayName(curMap, airfieldRaw);
                detail = $"{aircraft}  ·  {airfield}";
            }

            var detailTmp = UIFactory.CreateWrappedText(detail, bottomRow.transform, 13.5f,
                TextAlignmentOptions.MidlineLeft, UIFactory.MutedTextColor, useBodyFont: true);
            detailTmp.textWrappingMode = TextWrappingModes.NoWrap;
            detailTmp.overflowMode = TextOverflowModes.Ellipsis;
            UIFactory.SetFlexible(detailTmp.gameObject, 1f);

            if (showTeam && player.IsModsVerified)
            {
                Color teamColor = GetTeamColor(player.Team);
                string teamText = player.Team == MultiplayerTeam.None ? "NO TEAM" : GetTeamDisplayName(player.Team).ToUpperInvariant();
                UIFactory.CreateBadge(bottomRow.transform, teamText,
                    new Color(teamColor.r * 0.20f, teamColor.g * 0.20f, teamColor.b * 0.20f, 0.92f),
                    teamColor, teamColor, minWidth: 74f, height: 20f, fontSize: 11f);
            }
        }

        private void DrawMissionSettingsCard(Transform parent, GameSession session, bool isHost)
        {
            var card = UIFactory.CreateCard(parent, 18, 14, 9f,
                new Color(0.016f, 0.045f, 0.030f, 0.92f), 0.65f, UIFactory.NativeGreen);
            card.name = "MissionSettingsCard";
            UIFactory.SetFlexible(card, 1f, 1f);

            UIFactory.CreateSectionHeader(card.transform, "MISSION SETTINGS",
                isHost ? "HOST CONTROLS" : "SET BY HOST");

            bool isCampaignPvE = session?.GameMode == MultiplayerGameMode.CampaignPvE;
            string curMap = session?.MapName ?? MapHelper.GetDefaultMapName();
            const float labelW = 225f;

            // Mode
            var modes = BuildModeOptions();
            int modeIdx = ModeIndex(session?.GameMode ?? MultiplayerGameMode.FreeForAllDogfight);
            if (isHost)
            {
                UIFactory.CreateSteppedSelectorRow("GAME MODE:", modes, modeIdx, card.transform, idx =>
                {
                    var mode = (MultiplayerGameMode)idx;
                    _lobby?.SetGameMode(mode);
                    if (ModConfig.HostGameMode != null) ModConfig.HostGameMode.Value = idx;
                    RefreshUI();
                }, labelWidth: labelW);
            }
            else
            {
                UIFactory.CreateReadOnlyRow("GAME MODE:", modes[modeIdx], card.transform, labelW, valueColor: UIFactory.NativeGreen);
            }

            if (isCampaignPvE)
            {
                DrawCampaignMissionSelector(card.transform, session, isHost, labelW);
            }
            else
            {
                // Map selector (native MapSelectorDialog for Host; crisp read-only for Client)
                string mapDisplay = MapHelper.GetMapDisplayName(curMap);
                if (isHost)
                {
                    UIFactory.CreateLabeledButton("MAP:", mapDisplay, card.transform, () =>
                    {
                        UIFactory.ShowNativeMapSelector(curMap, selectedMap =>
                        {
                            _lobby?.SetMap(selectedMap);
                            if (ModConfig.LastAirfield != null)
                                ModConfig.LastAirfield.Value = MapHelper.GetDefaultAirfieldName(selectedMap);
                            RefreshUI();
                        });
                    }, height: 40f, labelWidth: labelW);
                }
                else
                {
                    UIFactory.CreateReadOnlyRow("MAP:", mapDisplay, card.transform, labelW);
                }

                // Start Type
                var spawnTypes = new List<string> { "Air Start", "Runway", "Ramp" };
                int spawnIdx = Mathf.Clamp((int)(session?.SpawnType ?? Core.LobbySpawnType.Runway), 0, spawnTypes.Count - 1);
                if (isHost)
                {
                    UIFactory.CreateSteppedSelectorRow("START TYPE:", spawnTypes, spawnIdx, card.transform, idx =>
                    {
                        _lobby?.SetSpawnType((Core.LobbySpawnType)idx);
                        if (ModConfig.HostSpawnType != null) ModConfig.HostSpawnType.Value = idx;
                    }, labelWidth: labelW);
                }
                else
                {
                    UIFactory.CreateReadOnlyRow("START TYPE:", spawnTypes[spawnIdx], card.transform, labelW);
                }

                // Time of Day
                var times = new List<string> { "Dawn", "Morning", "Noon", "Afternoon", "Evening", "Night" };
                int timeIdx = Mathf.Clamp((int)(session?.TimeOfDay ?? TimeOfDaySetting.Morning), 0, times.Count - 1);
                if (isHost)
                {
                    UIFactory.CreateSteppedSelectorRow("TIME OF DAY:", times, timeIdx, card.transform, idx =>
                    {
                        _lobby?.SetTimeOfDay((TimeOfDaySetting)idx);
                        if (ModConfig.HostTimeOfDay != null) ModConfig.HostTimeOfDay.Value = idx;
                    }, labelWidth: labelW);
                }
                else
                {
                    UIFactory.CreateReadOnlyRow("TIME OF DAY:", times[timeIdx], card.transform, labelW);
                }
            }

            // Team count (Team Dogfight)
            if (session?.GameMode == MultiplayerGameMode.TeamDogfight)
            {
                if (ShowTeamCountSelection(session))
                {
                    var teamCounts = BuildTeamCountOptions(session.PlayerCount);
                    int teamCountIdx = TeamCountIndex(session.TeamCount, session.PlayerCount);
                    if (isHost)
                    {
                        UIFactory.CreateSteppedSelectorRow("TEAMS:", teamCounts, teamCountIdx, card.transform, idx =>
                        {
                            int teamCount = TeamCountFromIndex(idx, session.PlayerCount);
                            _lobby?.SetTeamCount(teamCount);
                            if (ModConfig.HostTeamCount != null) ModConfig.HostTeamCount.Value = teamCount;
                            RefreshUI();
                        }, labelWidth: labelW);
                    }
                    else
                    {
                        UIFactory.CreateReadOnlyRow("TEAMS:", teamCounts[teamCountIdx], card.transform, labelW);
                    }
                }
                else
                {
                    UIFactory.CreateWrappedText(
                        "Team selection unlocks automatically once 3 or more pilots join.",
                        card.transform, 14f, TextAlignmentOptions.MidlineLeft, UIFactory.MutedTextColor, useBodyFont: true);
                }
            }

            // Aircraft Collisions
            bool collisions = session?.AircraftCollisionsEnabled ?? false;
            if (isHost)
            {
                UIFactory.CreateSteppedToggleRow("COLLISIONS:", collisions, card.transform, v =>
                {
                    _lobby?.SetCollisions(v);
                    if (ModConfig.HostAircraftCollisions != null)
                        ModConfig.HostAircraftCollisions.Value = v;
                }, labelWidth: labelW);
            }
            else
            {
                UIFactory.CreateReadOnlyRow("COLLISIONS:", collisions ? "ENABLED" : "DISABLED",
                    card.transform, labelW, valueColor: collisions ? UIFactory.NativeGreen : UIFactory.MutedTextColor);
            }

            // Mid-Mission Join
            bool allowMidJoin = session?.AllowMidSessionJoin ?? false;
            if (isHost)
            {
                UIFactory.CreateSteppedToggleRow("MID-MISSION JOIN:", allowMidJoin, card.transform,
                    enabled => _lobby?.SetAllowMidSessionJoin(enabled), labelWidth: labelW);
            }
            else
            {
                UIFactory.CreateReadOnlyRow("MID-MISSION JOIN:", allowMidJoin ? "OPEN" : "LOCKED",
                    card.transform, labelW, valueColor: allowMidJoin ? UIFactory.NativeGreen : UIFactory.MutedTextColor);
            }

            // Third-party Modding API mission settings (Host interactive, Client read-only)
            var modSettings = Api.ModLobbyRegistry.GetSettingSnapshot();
            for (int i = 0; i < modSettings.Length; i++)
            {
                var setting = modSettings[i];
                if (setting == null) continue;
                bool visible = true;
                if (setting.IsVisible != null)
                {
                    try { visible = setting.IsVisible(); }
                    catch (Exception ex)
                    {
                        Log.Warning(Tag, $"Lobby setting '{setting.Id}' IsVisible failed: {ex.Message}");
                        visible = false;
                    }
                }
                if (!visible) continue;

                string valueText = "CONFIGURE";
                if (setting.GetValueText != null)
                {
                    try
                    {
                        string text = setting.GetValueText();
                        if (!string.IsNullOrWhiteSpace(text)) valueText = text;
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(Tag, $"Lobby setting '{setting.Id}' GetValueText failed: {ex.Message}");
                    }
                }

                string rowLabel = string.IsNullOrWhiteSpace(setting.Label) ? "MOD SETTING:" : setting.Label;
                if (isHost)
                {
                    var captured = setting;
                    UIFactory.CreateLabeledButton(
                        rowLabel,
                        valueText,
                        card.transform,
                        () =>
                        {
                            try
                            {
                                Transform rootTransform = _canvas != null ? _canvas.transform : card.transform;
                                captured.OnHostClick?.Invoke(rootTransform);
                            }
                            catch (Exception ex)
                            {
                                Log.Warning(Tag, $"Lobby setting '{captured.Id}' OnHostClick failed: {ex.Message}");
                            }
                            RefreshUI();
                        },
                        height: 40f,
                        labelWidth: labelW);
                }
                else
                {
                    UIFactory.CreateReadOnlyRow(rowLabel, valueText, card.transform, labelW, valueColor: UIFactory.NativeGreen);
                }
            }
        }

        private void DrawCampaignMissionSelector(Transform parent, GameSession session, bool isHost, float labelWidth)
        {
            var missions = _lobby?.GetCampaignMissions()?.ToList() ?? new List<CampaignMissionDescriptor>();
            if (missions.Count == 0)
            {
                UIFactory.CreateWrappedText("No Arena campaign missions found.", parent, 15.5f,
                    TextAlignmentOptions.MidlineLeft, UIFactory.AmberColor, useBodyFont: true);
                return;
            }

            var current = session?.CampaignMission ?? default;
            int selectedIdx = 0;
            for (int i = 0; i < missions.Count; i++)
            {
                if (missions[i].Selection.Equals(current))
                {
                    selectedIdx = i;
                    break;
                }
            }

            var labels = missions.Select(m => m.MissionDisplayName).ToList();
            if (isHost)
            {
                UIFactory.CreateLabeledSelector("MISSION:", labels, selectedIdx, parent, idx =>
                {
                    _lobby?.SetCampaignMission(missions[idx].Selection);
                    RefreshUI();
                }, height: 40f, labelWidth: labelWidth);
            }
            else
            {
                UIFactory.CreateReadOnlyRow("MISSION:", labels[selectedIdx], parent, labelWidth, valueColor: UIFactory.NativeGreen);
            }

            var selected = missions[Mathf.Clamp(selectedIdx, 0, missions.Count - 1)];
            var briefCard = UIFactory.CreateCard(parent, 14, 10, 4f,
                new Color(0.02f, 0.08f, 0.05f, 0.88f), 0.45f, UIFactory.RuleColor);
            UIFactory.CreateWrappedText(
                $"<b>{selected.CampaignDisplayName}</b>  ·  Map: {MapHelper.GetMapDisplayName(selected.MapName)}",
                briefCard.transform, 15f, TextAlignmentOptions.MidlineLeft, UIFactory.BodyGreen, useBodyFont: true);
            UIFactory.CreateWrappedText(
                $"Home Base: {selected.HomeBase}   ·   Objectives: {selected.PrimaryObjectiveCount} Primary, {selected.SecondaryObjectiveCount} Secondary",
                briefCard.transform, 14.5f, TextAlignmentOptions.MidlineLeft, UIFactory.SectionLabelColor, useBodyFont: true);
        }

        private void DrawYourAircraftCard(Transform parent, GameSession session)
        {
            var card = UIFactory.CreateCard(parent, 18, 14, 9f,
                new Color(0.024f, 0.075f, 0.047f, 0.94f), 0.85f, UIFactory.NativeGreen);
            card.name = "YourAircraftCard";

            UIFactory.CreateSectionHeader(card.transform, "YOUR AIRCRAFT & LOADOUT", "PERSONAL SELECTION");

            const float labelW = 225f;
            var local = session?.GetLocalPlayer();
            if (_lobby?.RestoringExistingAircraft == true && local != null)
            {
                UIFactory.CreateWrappedText(
                    $"Returning to your live aircraft: <b>{local.SelectedAircraft} — {local.SelectedLoadout}</b>. Your existing airframe, ammo and damage state will be restored.",
                    card.transform, 15.5f, TextAlignmentOptions.MidlineLeft, UIFactory.CyanColor, useBodyFont: true);
                return;
            }

            bool isCampaignPvE = session?.GameMode == MultiplayerGameMode.CampaignPvE;
            string curMap = session?.MapName ?? MapHelper.GetDefaultMapName();

            string curAircraft = local?.SelectedAircraft ?? ModConfig.LastAircraft?.Value ?? "AV8B";
            var aircraftNames = LoadoutHelper.GetAircraftNames();
            curAircraft = LoadoutHelper.ResolveAvailableAircraft(curAircraft);

            string curLoadout = local?.SelectedLoadout ?? ModConfig.LastLoadout?.Value ?? "Clean";
            curLoadout = LoadoutHelper.ResolveLoadoutForAircraft(curAircraft, curLoadout);

            if (aircraftNames.Count > 0)
            {
                UIFactory.CreateLabeledButton(
                    "AIRCRAFT / LOADOUT:",
                    GetLoadoutButtonText(curAircraft, curLoadout),
                    card.transform,
                    () =>
                    {
                        UIFactory.ShowNativeLoadoutSelector(curAircraft, aircraftNames, curLoadout, "", (aircraft, loadout, ammoBelt) =>
                        {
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
                            RefreshUI();
                        });
                    },
                    height: 42f,
                    labelWidth: labelW);
            }

            if (!isCampaignPvE)
            {
                string curAirfield = local?.SelectedAirfield ?? ModConfig.LastAirfield?.Value ?? "";
                var airfieldList = MapHelper.GetAirfieldNames(curMap);
                if (airfieldList.Count > 0)
                {
                    if (!MapHelper.IsAirfieldOnMap(curMap, curAirfield))
                        curAirfield = MapHelper.GetDefaultAirfieldName(curMap);
                    var airfieldDisplayNames = airfieldList.Select(a => MapHelper.GetAirfieldDisplayName(curMap, a)).ToList();
                    int selectedAirfieldIdx = IndexOfOrZero(airfieldList, curAirfield);
                    UIFactory.CreateLabeledSelector("SPAWN AIRFIELD:", airfieldDisplayNames, selectedAirfieldIdx, card.transform, idx =>
                    {
                        _lobby?.SetAirfield(airfieldList[idx]);
                        if (ModConfig.LastAirfield != null) ModConfig.LastAirfield.Value = airfieldList[idx];
                        RefreshUI();
                    }, height: 40f, labelWidth: labelW);
                }
                else
                {
                    UIFactory.CreateWrappedText("No airfields found for this map.", card.transform, 15f,
                        TextAlignmentOptions.MidlineLeft, UIFactory.AmberColor, useBodyFont: true);
                }
            }

            if (ShowTeamSelection(session) && local != null)
            {
                var teams = new List<string>();
                int teamCount = GameSession.ClampTeamCount(session.TeamCount);
                for (int i = 1; i <= teamCount; i++)
                    teams.Add(GetTeamDisplayName((MultiplayerTeam)i));

                int selectedTeamIdx = local.Team == MultiplayerTeam.None
                    ? 0
                    : Mathf.Clamp((int)local.Team - 1, 0, teams.Count - 1);

                UIFactory.CreateSteppedSelectorRow("YOUR TEAM:", teams, selectedTeamIdx, card.transform, idx =>
                {
                    _lobby?.SetLocalTeam((MultiplayerTeam)(idx + 1));
                    RefreshUI();
                }, labelWidth: labelW);
            }

            // Third-party Modding API lobby rows (fault-isolated per action).
            var modActions = Api.ModLobbyRegistry.GetSnapshot();
            for (int i = 0; i < modActions.Length; i++)
            {
                var action = modActions[i];
                if (action == null) continue;
                bool visible = true;
                if (action.IsVisible != null)
                {
                    try { visible = action.IsVisible(curAircraft); }
                    catch (Exception ex)
                    {
                        Log.Warning(Tag, $"Lobby action '{action.Id}' IsVisible failed: {ex.Message}");
                        visible = false;
                    }
                }
                if (!visible) continue;

                string btnText = "CONFIGURE";
                if (action.GetButtonText != null)
                {
                    try
                    {
                        string text = action.GetButtonText(curAircraft);
                        if (!string.IsNullOrWhiteSpace(text)) btnText = text;
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(Tag, $"Lobby action '{action.Id}' GetButtonText failed: {ex.Message}");
                    }
                }

                string rowLabel = string.IsNullOrWhiteSpace(action.Label) ? "MOD:" : action.Label;
                var capturedAction = action;
                string capturedAircraft = curAircraft;
                UIFactory.CreateLabeledButton(
                    rowLabel,
                    btnText,
                    card.transform,
                    () =>
                    {
                        try
                        {
                            Transform rootTransform = _canvas != null ? _canvas.transform : card.transform;
                            capturedAction.OnClick?.Invoke(rootTransform, capturedAircraft);
                        }
                        catch (Exception ex)
                        {
                            Log.Warning(Tag, $"Lobby action '{capturedAction.Id}' OnClick failed: {ex.Message}");
                        }
                        RefreshUI();
                    },
                    height: 40f,
                    labelWidth: labelW);
            }
        }

        private void DrawLobbyFooter(Transform footer, GameSession session, bool isHost)
        {
            // Left: Leave Lobby (Danger with confirmation when Host has peers)
            var leaveBtn = UIFactory.CreateStyledButton("<<< LEAVE LOBBY", footer, ButtonStyle.Danger, 46f, fontSize: 16f);
            UIFactory.SetLayoutWidth(leaveBtn.gameObject, 220f, 230f);
            leaveBtn.onClick.AddListener(RequestLeaveLobby);

            // Center: Clear actionable readiness guidance
            bool gameInProgress = _lobby?.HostGameInProgress ?? false;
            bool localReady = session?.GetLocalPlayer()?.IsReady ?? false;
            bool canReady = CanReady(session) && !gameInProgress;
            bool allReady = AllRequiredPlayersReady(session);

            string hint;
            Color hintColor;
            if (gameInProgress)
            {
                hint = !string.IsNullOrEmpty(session?.JoinProgress)
                    ? session.JoinProgress
                    : (_lobby?.CanJoinRunningMission == true
                        ? "Mission in progress — pick your aircraft and join when ready."
                        : "Mid-mission join is closed — waiting for next lobby.");
                hintColor = _lobby?.CanJoinRunningMission == true ? UIFactory.CyanColor : UIFactory.AmberColor;
            }
            else if (isHost)
            {
                if (allReady)
                {
                    hint = "All pilots ready — cleared to launch mission.";
                    hintColor = UIFactory.NativeGreen;
                }
                else if (HasUnverifiedPeers(session))
                {
                    hint = "Waiting for connecting pilots to finish mod verification...";
                    hintColor = UIFactory.AmberColor;
                }
                else
                {
                    var unready = session?.Players.Values
                        .Where(p => p.IsConnected && !p.IsHost && !p.IsReady)
                        .Select(p => p.PlayerName ?? "Pilot")
                        .ToList();
                    hint = unready != null && unready.Count > 0
                        ? "Waiting for ready: " + string.Join(", ", unready)
                        : "Select a valid mission before launching.";
                    hintColor = UIFactory.AmberColor;
                }
            }
            else
            {
                if (!canReady)
                {
                    hint = HasUnverifiedPeers(session)
                        ? "Waiting for lobby mod verification..."
                        : (ShowTeamSelection(session)
                            ? "Select aircraft, airfield and team before readying up."
                            : "Select aircraft and airfield before readying up.");
                    hintColor = UIFactory.AmberColor;
                }
                else if (localReady)
                {
                    hint = "You are ready — waiting for host to launch.";
                    hintColor = UIFactory.NativeGreen;
                }
                else
                {
                    hint = "Click READY UP when your aircraft and loadout are set.";
                    hintColor = UIFactory.SectionLabelColor;
                }
            }

            var hintTmp = UIFactory.CreateWrappedText(hint, footer, 15f,
                TextAlignmentOptions.Center, hintColor, useBodyFont: true);
            UIFactory.SetFlexible(hintTmp.gameObject, 1f);

            // Right: Primary Action CTA
            if (isHost)
            {
                var startBtn = UIFactory.CreateStyledButton("START MISSION >>>", footer, ButtonStyle.Primary, 46f,
                    fontSize: 18f, interactable: allReady);
                UIFactory.SetLayoutWidth(startBtn.gameObject, 270f, 290f);
                startBtn.onClick.AddListener(() => _lobby?.StartGame());
            }
            else if (gameInProgress)
            {
                bool canJoinNow = _lobby?.CanJoinRunningMission == true && CanReady(session);
                var joinBtn = UIFactory.CreateStyledButton("JOIN MISSION >>>", footer, ButtonStyle.Primary, 46f,
                    fontSize: 18f, interactable: canJoinNow);
                UIFactory.SetLayoutWidth(joinBtn.gameObject, 260f, 280f);
                joinBtn.onClick.AddListener(() => _lobby?.JoinRunningMission());
            }
            else
            {
                var readyBtn = UIFactory.CreateStyledButton(
                    localReady ? "CANCEL READY" : "READY UP >>>",
                    footer,
                    localReady ? ButtonStyle.Secondary : ButtonStyle.Primary,
                    46f,
                    fontSize: 18f,
                    interactable: canReady);
                UIFactory.SetLayoutWidth(readyBtn.gameObject, 250f, 270f);
                readyBtn.onClick.AddListener(() =>
                {
                    _lobby?.ToggleReady();
                    RefreshUI();
                });
            }
        }

        private void RequestLeaveLobby()
        {
            var session = _connection?.Session;
            bool isHostWithPeers = _connection?.IsHost == true && (session?.PlayerCount ?? 0) > 1;
            if (isHostWithPeers)
            {
                UIFactory.ShowConfirmDialog(
                    "CLOSE HOST LOBBY?",
                    $"You are hosting with {session.PlayerCount - 1} connected {(session.PlayerCount - 1 == 1 ? "pilot" : "pilots")}. Leaving will close the lobby for everyone.",
                    "CLOSE LOBBY",
                    "STAY",
                    () =>
                    {
                        _connection?.Disconnect();
                        CloseMenu();
                    },
                    () => { },
                    destructive: true);
                return;
            }

            _connection?.Disconnect();
            CloseMenu();
        }

        // ── Screen 5B: Mod Sync Panel (Clean 3-State Flow) ──────────────

        private void DrawModSyncPanel(Transform body, Transform footer)
        {
            if (ModManifestCollector.RestartRequired)
            {
                UIFactory.CreateStatusBanner(body,
                    "Lobby mods are verified and prepared in TCAMP's isolated cache. Restart to load them and automatically rejoin this lobby.",
                    StatusTone.Success, out _);

                var card = UIFactory.CreateCard(body, 22, 20, 12f,
                    new Color(0.025f, 0.085f, 0.050f, 0.92f), 0.75f, UIFactory.NativeGreen);
                UIFactory.SetFlexible(card, 1f, 1f);
                UIFactory.CreateSectionHeader(card.transform, "READY TO RESTART & REJOIN");
                UIFactory.CreateWrappedText(
                    "Your personal Mods folder, Steam Workshop subscriptions, BepInEx plugins and saves are untouched.\n\n" +
                    "When you return to the Main Menu later, you can switch back to your normal mods with one click.",
                    card.transform, 16.5f, TextAlignmentOptions.TopLeft, UIFactory.LightBodyColor, useBodyFont: true);

                var cancelBtn = UIFactory.CreateStyledButton("<<< CANCEL JOIN", footer, ButtonStyle.Secondary, 46f);
                UIFactory.SetLayoutWidth(cancelBtn.gameObject, 220f, 240f);
                cancelBtn.onClick.AddListener(CancelModSyncJoin);

                UIFactory.CreateHorizontalSpacer(footer, 12f, 1f);

                var restartBtn = UIFactory.CreateStyledButton("RESTART & REJOIN >>>", footer, ButtonStyle.Primary, 46f);
                UIFactory.SetLayoutWidth(restartBtn.gameObject, 290f, 310f);
                restartBtn.onClick.AddListener(() =>
                {
                    var intent = new ModJoinIntent
                    {
                        Address = _connection.JoinAddress,
                        Port = _connection.JoinPort,
                        Transport = _connection.Transport is SteamP2PTransport ? "SteamLobby" : "DirectIP",
                        Session = _connection.Session.SessionId,
                        SteamLobbyId = (_connection.Transport as SteamP2PTransport)?.CurrentLobbyId ?? 0,
                        Manifest = _modManifest.PreparedProfile
                    };
                    if (!ModProfileRuntime.RestartWith(_modManifest.PreparedProfile, intent, out string error))
                        OnModSyncStatus(error);
                });
                return;
            }

            if (_modSyncInProgress)
            {
                var card = UIFactory.CreateCard(body, 26, 24, 16f,
                    new Color(0.018f, 0.055f, 0.036f, 0.94f), 0.75f, UIFactory.NativeGreen);
                UIFactory.SetFlexible(card, 1f, 1f);

                UIFactory.CreateSectionHeader(card.transform, "DOWNLOADING LOBBY MODS", "ISOLATED CACHE");

                UIFactory.CreateSpacer(card.transform, 18f, 1f);

                float pct = _modSyncTotal > 0
                    ? Mathf.Clamp01((float)_modSyncReceived / Math.Max(1L, _modSyncTotal))
                    : 0f;
                int pctWhole = Mathf.RoundToInt(pct * 100f);

                string progressMain = _modSyncTotal > 0
                    ? $"{pctWhole}%   <color={UIFactory.SageHex}>({ModManifestCollector.FormatBytes(_modSyncReceived)} / {ModManifestCollector.FormatBytes(_modSyncTotal)})</color>"
                    : "PREPARING TRANSFER...";

                var statTmp = UIFactory.CreateNativeText(progressMain, card.transform, 30f, TextAlignmentOptions.Center);
                statTmp.GetComponent<LayoutElement>().preferredHeight = 44f;

                UIFactory.CreateProgressBar(card.transform, pct, height: 24f);

                var transfer = _modManifest?.Progress ?? default;
                if (transfer.SecondsRemaining is double remaining)
                {
                    var eta = TimeSpan.FromSeconds(Math.Min(Math.Ceiling(remaining), 86400 * 365));
                    string time = eta.TotalHours >= 1
                        ? $"{(int)eta.TotalHours}:{eta.Minutes:00}:{eta.Seconds:00}"
                        : $"{eta.Minutes}:{eta.Seconds:00}";
                    UIFactory.CreateWrappedText($"{ModManifestCollector.FormatBytes((long)transfer.BytesPerSecond)}/s    ·    {time} remaining",
                        card.transform, 17f, TextAlignmentOptions.Center, UIFactory.LightBodyColor, useBodyFont: true);
                }

                string detail = string.IsNullOrWhiteSpace(_statusMessage)
                    ? "Receiving verified mod files from host..."
                    : _statusMessage;
                UIFactory.CreateWrappedText(detail, card.transform, 16f,
                    TextAlignmentOptions.Center, UIFactory.LightBodyColor, useBodyFont: true);

                UIFactory.CreateSpacer(card.transform, 18f, 1f);

                // Footer: normal-height Cancel button (fixes the giant 180px cyan block!)
                var cancelSync = UIFactory.CreateStyledButton("<<< CANCEL JOIN", footer, ButtonStyle.Danger, 46f);
                UIFactory.SetLayoutWidth(cancelSync.gameObject, 220f, 240f);
                cancelSync.onClick.AddListener(CancelModSyncJoin);

                UIFactory.CreateHorizontalSpacer(footer, 12f, 1f);

                var note = UIFactory.CreateWrappedText("Personal mods and saves are not modified.",
                    footer, 14.5f, TextAlignmentOptions.MidlineRight, UIFactory.MutedTextColor, useBodyFont: true);
                UIFactory.SetFlexible(note.gameObject, 1f);
                return;
            }

            // Mismatch review state
            UIFactory.CreateStatusBanner(body,
                "This lobby uses game mods that differ from your current session. TCAMP prepares them in an isolated cache — your personal Mods, Workshop items, plugins and saves stay untouched.",
                StatusTone.Info, out _);

            var reviewCard = UIFactory.CreateCard(body, 18, 14, 10f,
                new Color(0.014f, 0.040f, 0.026f, 0.92f), 0.65f, UIFactory.NativeGreen);
            UIFactory.SetFlexible(reviewCard, 1f, 1f);

            UIFactory.CreateSectionHeader(reviewCard.transform, "REQUIRED LOBBY MODS", "CACHE & DOWNLOAD SUMMARY");

            UIFactory.CreateScrollView(reviewCard.transform, out var reviewContent, spacing: 6f, padH: 8, padV: 6, minHeight: 160f);
            var reviewText = UIFactory.CreateWrappedText(
                BuildModMismatchSummary(_modMismatch),
                reviewContent,
                fontSize: 16.5f,
                alignment: TextAlignmentOptions.TopLeft,
                color: UIFactory.LightBodyColor,
                useBodyFont: true);
            reviewText.richText = false;
            reviewText.parseCtrlCharacters = false;
            reviewText.lineSpacing = 6f;

            bool canSync = _modMismatch?.CanSync == true;

            // Footer: <<< CANCEL JOIN (left) | PREPARE LOBBY MODS >>> (Primary green, right!)
            var cancelBtn2 = UIFactory.CreateStyledButton("<<< CANCEL JOIN", footer, ButtonStyle.Secondary, 46f);
            UIFactory.SetLayoutWidth(cancelBtn2.gameObject, 220f, 240f);
            cancelBtn2.onClick.AddListener(CancelModSyncJoin);

            var hint = UIFactory.CreateWrappedText(
                canSync
                    ? "Verified downloads stay cached for zero-transfer rejoins."
                    : "Resolve the listed issue before preparing this lobby setup.",
                footer, 14.5f, TextAlignmentOptions.Center, UIFactory.SectionLabelColor, useBodyFont: true);
            UIFactory.SetFlexible(hint.gameObject, 1f);

            string syncLabel = canSync
                ? "PREPARE LOBBY MODS >>>"
                : (_modMismatch?.ReviewPending == true ? "CHECKING CACHE..." : "SYNC UNAVAILABLE");
            var syncBtn = UIFactory.CreateStyledButton(syncLabel, footer, ButtonStyle.Primary, 46f,
                fontSize: 17f, interactable: canSync);
            UIFactory.SetLayoutWidth(syncBtn.gameObject, 290f, 310f);
            syncBtn.onClick.AddListener(ShowModSyncWarning);
        }

        private void CancelModSyncJoin()
        {
            _modMismatch = null;
            ResetModSyncState();
            _connection?.Disconnect();
            SetScreen(Screen.MainMenu);
        }

        // ── Screen 6: Joining / Loading Mission ─────────────────────────

        private void DrawSessionProgress()
        {
            var frame = UIFactory.CreateWindowFrame(
                _contentRoot.transform,
                width: 780f,
                height: 360f,
                title: "JOINING MISSION",
                includeFooter: true,
                bodyPadH: 26,
                bodyPadV: 20,
                bodySpacing: 14f);

            UIFactory.CreateBadge(frame.HeaderRight, "LOADING",
                new Color(0.04f, 0.20f, 0.12f, 0.95f), UIFactory.NativeGreen, UIFactory.NativeGreen);

            string rawStatus = _lobby?.LoadingStatus();
            string status = string.IsNullOrWhiteSpace(rawStatus)
                ? "Preparing terrain and synchronizing world state..."
                : rawStatus;
            var statusCard = UIFactory.CreateCard(frame.Body, 18, 16, 8f,
                new Color(0.02f, 0.07f, 0.045f, 0.92f), 0.70f, UIFactory.NativeGreen);

            var mainTmp = UIFactory.CreateNativeText(status, statusCard.transform, 21f, TextAlignmentOptions.MidlineLeft);
            mainTmp.color = UIFactory.NativeGreen;

            string sub = _lobby?.IsMidSessionLoad == true
                ? "The squadron is already airborne — you will enter the match as soon as loading completes."
                : "Loading map geometry and receiving authoritative mission state from the host.";
            UIFactory.CreateWrappedText(sub, statusCard.transform, 15.5f,
                TextAlignmentOptions.TopLeft, UIFactory.LightBodyColor, useBodyFont: true);

            UIFactory.CreateSpacer(frame.Body, 4f, 1f);

            // Footer Bar: LEAVE SESSION (left, normal 46px height!) | CANCEL JOIN (right)
            var leaveBtn = UIFactory.CreateStyledButton("LEAVE SESSION", frame.Footer, ButtonStyle.Danger, 46f);
            UIFactory.SetLayoutWidth(leaveBtn.gameObject, 220f, 240f);
            leaveBtn.onClick.AddListener(() => _connection?.Disconnect());

            UIFactory.CreateHorizontalSpacer(frame.Footer, 12f, 1f);

            if (_connection?.IsHost == true || _lobby?.IsMidSessionLoad == true)
            {
                var cancelBtn = UIFactory.CreateStyledButton(
                    _connection?.IsHost == true ? "CANCEL LAUNCH" : "CANCEL JOIN",
                    frame.Footer, ButtonStyle.Secondary, 46f);
                UIFactory.SetLayoutWidth(cancelBtn.gameObject, 230f, 250f);
                cancelBtn.onClick.AddListener(() => _lobby?.CancelMissionJoin());
            }
        }

        // ── Status Banner Helper ────────────────────────────────────────

        private string ResolveDisplayStatusMessage(bool includeExternal = true)
        {
            if (!string.IsNullOrWhiteSpace(_statusMessage))
                return _statusMessage;
            return includeExternal ? _externalStatusProvider?.Invoke() : null;
        }

        private void DrawStatusBanner(Transform parent, bool includeExternalQuietly)
        {
            string message = ResolveDisplayStatusMessage(includeExternalQuietly);
            StatusTone tone = StatusTone.Info;
            if (!string.IsNullOrWhiteSpace(message))
            {
                string lower = message.ToLowerInvariant();
                if (lower.Contains("fail") || lower.Contains("error") || lower.Contains("mismatch")
                    || lower.Contains("invalid") || lower.Contains("cannot") || lower.Contains("could not")
                    || lower.Contains("timed out") || lower.Contains("rejected"))
                    tone = StatusTone.Error;
                else if (lower.Contains("warn") || lower.Contains("unavailable") || lower.Contains("offline") || lower.Contains("wait"))
                    tone = StatusTone.Warning;
            }

            _liveStatusText = UIFactory.CreateStatusBanner(parent, message ?? string.Empty, tone, out _liveStatusRoot);
            if (string.IsNullOrWhiteSpace(message) && _liveStatusRoot != null)
                _liveStatusRoot.SetActive(false);
        }

        // ── Actions (StartHost / StartJoin preserved for tests & probe) ─

        private void StartHost()
        {
            if (_connection == null)
            {
                Log.Error(Tag, "StartHost called but ConnectionManager is null");
                return;
            }

            int port = DefaultDirectPort;
            if (_transportIdx == 0)
            {
                if (_showHostPortAdvanced && !TryParsePort(_hostPort, out port))
                {
                    _statusMessage = $"Invalid port '{_hostPort}'. Enter a port number between 1 and 65535.";
                    RefreshUI();
                    return;
                }
                port = ParsePortOrDefault(_hostPort);
            }
            else
            {
                port = 0;
            }

            string mode = _transportIdx == 1 ? "SteamLobby" : "DirectIP";
            try
            {
                if (_transportIdx == 1)
                {
                    string lobbyType = ModConfig.HostSteamLobbyType?.Value?.Trim() ?? "Public";
                    Log.Info(Tag, $"=== Starting Steam host === serverName={_hostName}, lobbyType={lobbyType}");
                    if (_connection.Config != null)
                        _connection.SetTransport(new SteamP2PTransport(_connection.Config));
                }
                else
                {
                    Log.Info(Tag, $"=== Starting DirectIP host === serverName={_hostName}, port={port}");
                    if (_connection.Config != null)
                        _connection.SetTransport(new DirectUdpTransport(_connection.Config));
                }

                ApplyHostConfigToTransport();
                ApplyNetworkConfigToTransport();
                _connection.HostSession(_hostName, port);
                var local = _connection.Session?.GetLocalPlayer();
                if (local != null) local.PlayerName = _username;
                SetScreen(Screen.Lobby);
                Log.Info(Tag, $"Host session created: mode={mode}, name={_hostName}, port={port}");
            }
            catch (Exception ex)
            {
                Log.Error(Tag, $"Host failed: {ex.GetType().Name}: {ex.Message}");
                _statusMessage = ex.Message;
                RefreshUI();
            }
        }

        private void StartJoin()
        {
            if (_connection == null) return;

            string address = (_connectIP ?? "").Trim();
            int port = ParsePortOrDefault(_connectPort);

            if (TrySplitAddressPort(address, out string splitAddress, out int splitPort))
            {
                address = splitAddress;
                port = splitPort;
                _connectIP = address;
                _connectPort = port.ToString();
                _showJoinPortAdvanced = IsCustomPort(_connectPort);
                if (ModConfig.LastIP != null) ModConfig.LastIP.Value = _connectIP;
                if (ModConfig.LastPort != null) ModConfig.LastPort.Value = _connectPort;
            }
            else if (_showJoinPortAdvanced && !TryParsePort(_connectPort, out port))
            {
                _statusMessage = $"Invalid port '{_connectPort}'. Enter a port number between 1 and 65535.";
                RefreshUI();
                return;
            }

            if (string.IsNullOrWhiteSpace(address))
            {
                _statusMessage = $"Enter the host IP address. Port {DefaultDirectPort} is used automatically.";
                RefreshUI();
                return;
            }

            try
            {
                if (_transportIdx == 0 && _connection.Config != null)
                    _connection.SetTransport(new DirectUdpTransport(_connection.Config));
                ApplyNetworkConfigToTransport();
                _connection.JoinSession(address, port);
                var local = _connection.Session?.GetLocalPlayer();
                if (local != null) local.PlayerName = _username;
                SetScreen(Screen.Lobby);
                Log.Info(Tag, $"Joining {address}:{port}");
            }
            catch (Exception ex)
            {
                Log.Error(Tag, $"Join failed: {ex}");
                OnConnectionStatusMessage(ex.Message);
            }
        }

        private void ResetModSyncState()
        {
            _modManifest?.CancelSync();
            _modSyncInProgress = false;
            _modSyncReceived = 0;
            _modSyncTotal = 0;
            _lastModSyncUiRefreshTime = 0f;
        }

        private void ShowModSyncWarning()
        {
            if (_modSyncInProgress || _modMismatch?.CanSync != true)
                return;

            UIFactory.ShowConfirmDialog(
                "PREPARE LOBBY MODS?",
                ModSyncWarning,
                "PREPARE & SYNC >>>",
                "CANCEL",
                StartModSyncFromHost,
                destructive: false);
        }

        private void StartModSyncFromHost()
        {
            if (_modSyncInProgress || _modManifest == null)
                return;

            _modSyncReceived = 0;
            _modSyncTotal = 0;
            _statusMessage = "Requesting lobby mod transfer from host...";
            _modMismatch = null;
            _modManifest.RequestSyncFromHost();
            _modSyncInProgress = _modManifest.IsSyncInProgress;
            RefreshUI();
        }

        private static string BuildModMismatchSummary(ModManifestCollector.ModMismatchInfo info)
            => info?.Reason ?? "Checking the lobby's required game mods...";

        private static bool IsSteamOnline()
        {
            try { return SteamClient.IsValid; }
            catch { return false; }
        }

        // ── Cursor & Config Helpers ─────────────────────────────────────

        private void UnlockCursorForMenu(bool capturePrevious = true)
        {
            if (capturePrevious)
                _previousCursorLockState = Cursor.lockState;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        private void RestoreCursor()
        {
            bool inFlight = _connection?.Session?.StateMachine.CurrentState == GameState.InGame;
            Cursor.lockState = inFlight ? _previousCursorLockState : CursorLockMode.None;
            Cursor.visible = true;
        }

        private static int IndexOfOrZero(IList<string> values, string current)
        {
            if (values == null || values.Count == 0) return 0;
            int index = values.IndexOf(current);
            return index >= 0 ? index : 0;
        }

        private static bool IsCustomPort(string portText)
            => TryParsePort(portText, out int port) && port != DefaultDirectPort;

        private static int ParsePortOrDefault(string portText)
            => TryParsePort(portText, out int port) ? port : DefaultDirectPort;

        private static bool TryParsePort(string portText, out int port)
            => int.TryParse((portText ?? "").Trim(), out port) && port > 0 && port <= 65535;

        private static bool TrySplitAddressPort(string input, out string address, out int port)
        {
            address = (input ?? "").Trim();
            port = DefaultDirectPort;

            int colon = address.LastIndexOf(':');
            if (colon <= 0 || colon != address.IndexOf(':') || colon == address.Length - 1)
                return false;

            string portText = address.Substring(colon + 1).Trim();
            if (!TryParsePort(portText, out port))
                return false;

            string addressText = address.Substring(0, colon).Trim();
            if (string.IsNullOrWhiteSpace(addressText))
                return false;

            address = addressText;
            return true;
        }

        private static List<string> BuildPlayerLimitOptions()
        {
            var values = new List<string>();
            for (int i = 2; i <= 8; i++)
                values.Add($"{i} Players");
            return values;
        }

        private static int MaxPlayersIndex(int maxPlayers)
            => Mathf.Clamp(GameSession.ClampMaxPlayersTotal(maxPlayers) - 2, 0, 6);

        private static int PlayerLimitFromIndex(int index)
            => GameSession.ClampMaxPlayersTotal(Mathf.Clamp(index, 0, 6) + 2);

        private static List<string> BuildModeOptions()
            => new List<string> { "FFA Dogfight", "Team Dogfight", "Campaign PvE" };

        private static int ModeIndex(MultiplayerGameMode mode)
            => Mathf.Clamp((int)mode, 0, 2);

        private static string GetShortModeLabel(MultiplayerGameMode mode)
        {
            switch (mode)
            {
                case MultiplayerGameMode.TeamDogfight: return "TEAM DOGFIGHT";
                case MultiplayerGameMode.CampaignPvE: return "CAMPAIGN CO-OP";
                default: return "FFA DOGFIGHT";
            }
        }

        private static List<string> BuildTeamCountOptions(int playerCount)
        {
            int maxTeams = Mathf.Clamp(playerCount, 2, 4);
            var values = new List<string>();
            for (int i = maxTeams; i >= 2; i--)
                values.Add($"{i} Teams");
            return values;
        }

        private static int TeamCountIndex(int teamCount, int playerCount)
        {
            int maxTeams = Mathf.Clamp(playerCount, 2, 4);
            int clampedTeamCount = GameSession.ClampTeamCountForPlayers(teamCount, playerCount);
            return Mathf.Clamp(maxTeams - clampedTeamCount, 0, maxTeams - 2);
        }

        private static int TeamCountFromIndex(int index, int playerCount)
        {
            int maxTeams = Mathf.Clamp(playerCount, 2, 4);
            return GameSession.ClampTeamCountForPlayers(maxTeams - Mathf.Clamp(index, 0, maxTeams - 2), playerCount);
        }

        private static bool ShowTeamCountSelection(GameSession session)
            => session != null && session.GameMode == MultiplayerGameMode.TeamDogfight && session.PlayerCount >= 3;

        private static bool ShowTeamSelection(GameSession session)
            => session != null && session.GameMode == MultiplayerGameMode.TeamDogfight && session.PlayerCount >= 3;

        private void ApplyHostConfigToTransport()
        {
            if (_connection?.Config == null) return;
            int maxPlayers = GameSession.ClampMaxPlayersTotal(ModConfig.HostMaxPlayersTotal?.Value ?? 8);
            _connection.Config.MaxConnections = Math.Max(0, maxPlayers - 1);
        }

        internal bool MatchesLobbyVersion(string remoteVersion)
            => !string.IsNullOrEmpty(_connection?.Config?.ModVersion)
                && string.Equals(remoteVersion, _connection.Config.ModVersion, StringComparison.Ordinal);

        private void ApplyNetworkConfigToTransport()
        {
            if (_connection?.Config == null) return;

            _connection.Config.LocalBindAddress = ModConfig.LocalBindAddress?.Value ?? "";

            bool lowBandwidth = ModConfig.LowBandwidthMode?.Value ?? false;
            if (lowBandwidth)
            {
                _connection.Config.KeepaliveInterval = 1.0f;
                _connection.Config.TimeoutSeconds = 20.0f;
                _connection.Config.ReconnectGraceSeconds = 90.0f;
                _connection.Config.EndpointRefreshInterval = 3.0f;
                _connection.Config.RetransmitInterval = 0.35f;
                _connection.Config.MaxRetransmitAttempts = 180;
                _connection.Config.MaxReliableRetransmitsPerUpdate = 4;
            }
            else
            {
                _connection.Config.KeepaliveInterval = 2.0f;
                _connection.Config.TimeoutSeconds = 10.0f;
                _connection.Config.ReconnectGraceSeconds = 30.0f;
                _connection.Config.EndpointRefreshInterval = 5.0f;
                _connection.Config.RetransmitInterval = 0.25f;
                _connection.Config.MaxRetransmitAttempts = 120;
                _connection.Config.MaxReliableRetransmitsPerUpdate = 8;
            }

            ModConfig.Save();
        }

        private static string GetLoadoutButtonText(string aircraftName, string loadoutName)
        {
            if (string.IsNullOrEmpty(aircraftName)) aircraftName = "AV8B";
            if (string.IsNullOrEmpty(loadoutName)) loadoutName = "Clean";
            return $"{aircraftName}  —  {loadoutName}";
        }

        private void EnsureLobbyDefaults(GameSession session)
        {
            var local = session?.GetLocalPlayer();
            if (local == null) return;
            if (_lobby?.RestoringExistingAircraft == true) return;

            if (string.IsNullOrEmpty(local.SelectedAircraft) && !string.IsNullOrEmpty(ModConfig.LastAircraft?.Value))
                _lobby?.SetAircraft(ModConfig.LastAircraft.Value);
            else if (!string.IsNullOrEmpty(local.SelectedAircraft) && !LoadoutHelper.IsAircraftAvailable(local.SelectedAircraft))
                _lobby?.SetAircraft(local.SelectedAircraft);

            if (string.IsNullOrEmpty(local.SelectedLoadout) && !string.IsNullOrEmpty(ModConfig.LastLoadout?.Value))
                _lobby?.SetLoadout(ModConfig.LastLoadout.Value);
            else if (!string.IsNullOrEmpty(local.SelectedAircraft) && !string.IsNullOrEmpty(local.SelectedLoadout))
            {
                string resolvedLoadout = LoadoutHelper.ResolveLoadoutForAircraft(local.SelectedAircraft, local.SelectedLoadout);
                if (!string.Equals(local.SelectedLoadout, resolvedLoadout, StringComparison.Ordinal))
                    _lobby?.SetLoadout(resolvedLoadout);
            }

            string currentMap = session?.MapName ?? MapHelper.GetDefaultMapName();
            if (string.IsNullOrEmpty(local.SelectedAirfield)
                && !string.IsNullOrEmpty(ModConfig.LastAirfield?.Value)
                && MapHelper.IsAirfieldOnMap(currentMap, ModConfig.LastAirfield.Value))
            {
                _lobby?.SetAirfield(ModConfig.LastAirfield.Value);
            }

            if (string.IsNullOrEmpty(local.SelectedAirfield))
            {
                string defaultAirfield = MapHelper.GetDefaultAirfieldName(currentMap);
                if (!string.IsNullOrEmpty(defaultAirfield))
                    _lobby?.SetAirfield(defaultAirfield);
            }
        }

        private static bool CanReady(GameSession session)
        {
            var local = session?.GetLocalPlayer();
            return local != null
                && local.IsModsVerified
                && !string.IsNullOrEmpty(local.SelectedAircraft)
                && !string.IsNullOrEmpty(local.SelectedAirfield)
                && (!ShowTeamSelection(session) || local.Team != MultiplayerTeam.None);
        }

        private static bool HasUnverifiedPeers(GameSession session)
        {
            if (session == null) return false;
            foreach (var player in session.Players.Values)
            {
                if (player.IsConnected && !player.IsHost && !player.IsModsVerified)
                    return true;
            }
            return false;
        }

        private static bool AllRequiredPlayersReady(GameSession session)
        {
            if (session == null) return false;
            if (session.GameMode == MultiplayerGameMode.CampaignPvE && !session.CampaignMission.IsValid)
                return false;
            foreach (var player in session.Players.Values)
            {
                if (!player.IsConnected) continue;
                if (!player.IsModsVerified) return false;
                if (player.IsHost) continue;
                if (!player.IsReady) return false;
                if (ShowTeamSelection(session) && player.Team == MultiplayerTeam.None) return false;
            }
            return true;
        }

        private static string GetTeamDisplayName(MultiplayerTeam team)
        {
            switch (team)
            {
                case MultiplayerTeam.Team1: return "Team 1";
                case MultiplayerTeam.Team2: return "Team 2";
                case MultiplayerTeam.Team3: return "Team 3";
                case MultiplayerTeam.Team4: return "Team 4";
                default: return "No team";
            }
        }

        private static Color GetTeamColor(MultiplayerTeam team)
        {
            switch (team)
            {
                case MultiplayerTeam.Team1: return UIFactory.CyanColor;
                case MultiplayerTeam.Team2: return UIFactory.DangerColor;
                case MultiplayerTeam.Team3: return UIFactory.GoldColor;
                case MultiplayerTeam.Team4: return new Color(0.75f, 0.50f, 1f, 1f);
                default: return UIFactory.MutedTextColor;
            }
        }
    }
}
