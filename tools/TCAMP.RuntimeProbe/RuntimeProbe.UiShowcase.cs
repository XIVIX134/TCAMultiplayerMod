using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Falcon.Game2;
using Falcon.Game2.UI;
using Falcon.UI;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using TCAMultiplayer.Compatibility;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.UI;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace TCAMP.RuntimeProbe
{
    public sealed partial class RuntimeProbe
    {
        private bool _shotPending;
        private int _shotWaitFrames;
        private string _shotOutPath;
        private int _shotW = 1280;
        private int _shotH = 720;
        private string _shotLastError;
        private int _shotLastCanvasCount;
        private int _shotLastUiPixels;
        private GameObject _shotUiCamGo;
        private Camera _shotUiCam;
        private readonly List<ShotCanvasSaved> _shotSavedCanvases = new List<ShotCanvasSaved>();
        private readonly Dictionary<int, (GameObject go, int layer)> _shotSavedLayers = new Dictionary<int, (GameObject, int)>();
        private bool _showcaseMockActive;
        private object _showcaseSavedSession;
        private object _showcaseSavedTransport;
        private LobbyManager _showcaseSavedLobby;

        private sealed class ShotCanvasSaved
        {
            public Canvas Canvas;
            public RenderMode PrevMode;
            public Camera PrevCam;
            public float PrevPlaneDist;
            public bool PrevEnabled;
            public int SortOrder;
        }

        private object ExecuteUiShowcase(GameSession session, LobbyManager lobby, ConnectionManager connection, JObject command)
        {
            string op = (string)command["op"] ?? "status";
            switch (op)
            {
                case "status":
                    return new
                    {
                        pending = _shotPending,
                        waitFrames = _shotWaitFrames,
                        outPath = _shotOutPath,
                        lastError = _shotLastError,
                        canvasCount = _shotLastCanvasCount,
                        uiPixels = _shotLastUiPixels
                    };

                case "capture":
                {
                    if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                        throw new InvalidOperationException("Screenshot capture requires GPU rendering (-CaptureVideo)");
                    if (_shotPending)
                        throw new InvalidOperationException("A UI screenshot capture is already pending");

                    _shotOutPath = (string)command["path"] ?? Path.Combine(_directory, "ui-shot.png");
                    _shotW = Math.Max(320, Math.Min(1920, (int?)command["width"] ?? 1280));
                    _shotH = Math.Max(180, Math.Min(1080, (int?)command["height"] ?? 720));
                    _shotLastError = null;
                    _shotLastCanvasCount = 0;
                    _shotLastUiPixels = 0;
                    BeginUiShowcaseCapture();
                    return new { started = true, path = _shotOutPath, width = _shotW, height = _shotH, canvases = _shotSavedCanvases.Count };
                }

                case "audit_native":
                    return AuditActiveUi();

                case "open_native":
                    return OpenNativeScreen((string)command["screen"] ?? "main");

                case "open_mod":
                    return OpenModUiScreen(session, lobby, connection, command);

                default:
                    throw new ArgumentException("Unknown ui_showcase op: " + op);
            }
        }

        private void EnsureShotUiCam()
        {
            if (_shotUiCam != null) return;
            _shotUiCamGo = new GameObject("TCAMP_ShotUiCam") { hideFlags = HideFlags.HideAndDontSave };
            Object.DontDestroyOnLoad(_shotUiCamGo);
            _shotUiCam = _shotUiCamGo.AddComponent<Camera>();
            _shotUiCam.clearFlags = CameraClearFlags.SolidColor;
            _shotUiCam.backgroundColor = new Color(0f, 0f, 0f, 0f);
            _shotUiCam.orthographic = true;
            _shotUiCam.orthographicSize = 5f;
            _shotUiCam.nearClipPlane = 0.1f;
            _shotUiCam.farClipPlane = 10f;
            _shotUiCam.cullingMask = 1 << VideoUiLayer;
            _shotUiCam.depth = -101f;
            _shotUiCam.allowHDR = false;
            _shotUiCam.allowMSAA = false;
            _shotUiCam.enabled = false;
            ConfigureUrpUiBaseCamera(_shotUiCamGo);
        }

        private void BeginUiShowcaseCapture()
        {
            RestoreShotCanvases();
            EnsureShotUiCam();
            _shotUiCam.aspect = _shotW / (float)_shotH;

            var allCanvases = Resources.FindObjectsOfTypeAll<Canvas>()
                .Where(c => c != null && c.isRootCanvas && c.enabled && c.gameObject.activeInHierarchy
                    && c.renderMode == RenderMode.ScreenSpaceOverlay
                    && c.name != "SplashScreen"
                    && c.gameObject.scene.IsValid())
                .OrderBy(c => c.sortingOrder)
                .ToList();

            foreach (var c in allCanvases)
            {
                _shotSavedCanvases.Add(new ShotCanvasSaved
                {
                    Canvas = c,
                    PrevMode = c.renderMode,
                    PrevCam = c.worldCamera,
                    PrevPlaneDist = c.planeDistance,
                    PrevEnabled = c.enabled,
                    SortOrder = c.sortingOrder
                });
                c.renderMode = RenderMode.ScreenSpaceCamera;
                c.worldCamera = _shotUiCam;
                c.planeDistance = 1f;
                c.enabled = false;
                c.enabled = true;
                StampShotLayerRecursive(c.gameObject, VideoUiLayer);
            }

            Canvas.ForceUpdateCanvases();
            _shotWaitFrames = 3;
            _shotPending = true;
        }

        private void StampShotLayerRecursive(GameObject root, int layer)
        {
            if (root == null) return;
            if (root.layer != layer)
            {
                int id = root.GetInstanceID();
                if (!_shotSavedLayers.ContainsKey(id))
                    _shotSavedLayers[id] = (root, root.layer);
                root.layer = layer;
            }
            var t = root.transform;
            for (int i = 0; i < t.childCount; i++)
                StampShotLayerRecursive(t.GetChild(i).gameObject, layer);
        }

        private void RestoreShotCanvases()
        {
            for (int i = 0; i < _shotSavedCanvases.Count; i++)
            {
                var s = _shotSavedCanvases[i];
                if (s.Canvas == null) continue;
                try
                {
                    s.Canvas.enabled = s.PrevEnabled;
                    s.Canvas.renderMode = s.PrevMode;
                    s.Canvas.worldCamera = s.PrevCam;
                    s.Canvas.planeDistance = s.PrevPlaneDist;
                }
                catch { }
            }
            _shotSavedCanvases.Clear();

            foreach (var kvp in _shotSavedLayers)
            {
                if (kvp.Value.go != null)
                    kvp.Value.go.layer = kvp.Value.layer;
            }
            _shotSavedLayers.Clear();
        }

        private void TickUiShowcaseCapture()
        {
            if (!_shotPending) return;
            if (_shotWaitFrames > 0)
            {
                // Keep newly spawned child objects on UI layer while layout settles
                for (int i = 0; i < _shotSavedCanvases.Count; i++)
                    if (_shotSavedCanvases[i].Canvas != null)
                        StampShotLayerRecursive(_shotSavedCanvases[i].Canvas.gameObject, VideoUiLayer);
                Canvas.ForceUpdateCanvases();
                _shotWaitFrames--;
                return;
            }

            RenderTexture rt3d = null;
            RenderTexture rtUi = null;
            Texture2D tex3d = null;
            Texture2D texUi = null;
            Texture2D texOut = null;

            try
            {
                rt3d = new RenderTexture(_shotW, _shotH, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB) { antiAliasing = 1 };
                rt3d.Create();
                rtUi = new RenderTexture(_shotW, _shotH, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB) { antiAliasing = 1 };
                rtUi.Create();
                tex3d = new Texture2D(_shotW, _shotH, TextureFormat.RGB24, false);
                texUi = new Texture2D(_shotW, _shotH, TextureFormat.RGBA32, false);
                texOut = new Texture2D(_shotW, _shotH, TextureFormat.RGB24, false);

                // Render active 3D scene camera(s) first (including MainMenu hangar Exterior/Interior cams!)
                var cams = Camera.allCameras
                    .Where(c => c != null && c != _shotUiCam && c != _videoUiCam && c.enabled
                        && c.gameObject.activeInHierarchy && c.targetTexture == null && c.cameraType == CameraType.Game)
                    .OrderBy(c => c.depth)
                    .ToArray();

                for (int i = 0; i < cams.Length; i++)
                {
                    var cam = cams[i];
                    var prevT = cam.targetTexture;
                    int prevMask = cam.cullingMask;
                    try
                    {
                        cam.cullingMask = prevMask & ~(1 << VideoUiLayer);
                        cam.targetTexture = rt3d;
                        cam.Render();
                    }
                    finally
                    {
                        cam.cullingMask = prevMask;
                        cam.targetTexture = prevT;
                    }
                }

                var prevActive = RenderTexture.active;
                try
                {
                    RenderTexture.active = rt3d;
                    tex3d.ReadPixels(new Rect(0, 0, _shotW, _shotH), 0, 0, false);
                }
                finally
                {
                    RenderTexture.active = prevActive;
                }

                byte[] rgb = tex3d.GetRawTextureData();
                int pixels = _shotW * _shotH;
                int totalUiPixels = 0;

                // Render each overlay canvas individually in ascending sortingOrder for exact z-stacking
                for (int i = 0; i < _shotSavedCanvases.Count; i++)
                    if (_shotSavedCanvases[i].Canvas != null)
                        _shotSavedCanvases[i].Canvas.enabled = false;

                _shotUiCam.targetTexture = rtUi;
                _shotUiCam.aspect = _shotW / (float)_shotH;

                for (int i = 0; i < _shotSavedCanvases.Count; i++)
                {
                    var c = _shotSavedCanvases[i].Canvas;
                    if (c == null || !c.gameObject.activeInHierarchy) continue;
                    c.enabled = true;
                    StampShotLayerRecursive(c.gameObject, VideoUiLayer);
                    Canvas.ForceUpdateCanvases();
                    _shotUiCam.Render();
                    c.enabled = false;

                    prevActive = RenderTexture.active;
                    try
                    {
                        RenderTexture.active = rtUi;
                        texUi.ReadPixels(new Rect(0, 0, _shotW, _shotH), 0, 0, false);
                    }
                    finally
                    {
                        RenderTexture.active = prevActive;
                    }

                    byte[] uiRgba = texUi.GetRawTextureData();
                    if (uiRgba.Length < pixels * 4) continue;
                    // _shotUiCam clears to transparent (0,0,0,0) with allowHDR=false,
                    // so every pixel's alpha channel is always authoritative — including
                    // full-screen dark modal backdrops where corner pixel (0,0) has alpha > 0.
                    for (int p = 0, s = 0, d = 0; p < pixels; p++, s += 4, d += 3)
                    {
                        byte a = uiRgba[s + 3];
                        if (a == 0) continue;
                        totalUiPixels++;
                        int inv = VideoUiInvAlphaLut[a];
                        int r = uiRgba[s] + ((rgb[d] * inv) >> 8);
                        int g = uiRgba[s + 1] + ((rgb[d + 1] * inv) >> 8);
                        int b = uiRgba[s + 2] + ((rgb[d + 2] * inv) >> 8);
                        rgb[d] = (byte)(r > 255 ? 255 : r);
                        rgb[d + 1] = (byte)(g > 255 ? 255 : g);
                        rgb[d + 2] = (byte)(b > 255 ? 255 : b);
                    }
                }

                _shotUiCam.targetTexture = null;
                texOut.LoadRawTextureData(rgb);
                texOut.Apply(false, false);

                string dir = Path.GetDirectoryName(_shotOutPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var imgConv = AccessTools.TypeByName("UnityEngine.ImageConversion");
                var encodePng = imgConv?.GetMethod("EncodeToPNG", new[] { typeof(Texture2D) });
                if (encodePng == null) throw new InvalidOperationException("UnityEngine.ImageConversion.EncodeToPNG unavailable");
                byte[] png = (byte[])encodePng.Invoke(null, new object[] { texOut });
                File.WriteAllBytes(_shotOutPath, png);
                _shotLastCanvasCount = _shotSavedCanvases.Count;
                _shotLastUiPixels = totalUiPixels;
            }
            catch (Exception ex)
            {
                _shotLastError = ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                RestoreShotCanvases();
                if (rt3d != null) { try { rt3d.Release(); Object.Destroy(rt3d); } catch { } }
                if (rtUi != null) { try { rtUi.Release(); Object.Destroy(rtUi); } catch { } }
                if (tex3d != null) try { Object.Destroy(tex3d); } catch { }
                if (texUi != null) try { Object.Destroy(texUi); } catch { }
                if (texOut != null) try { Object.Destroy(texOut); } catch { }
                _shotPending = false;
            }
        }

        private static string HexRgba(Color c) => "#" + ColorUtility.ToHtmlStringRGBA(c);

        private object AuditActiveUi()
        {
            var canvases = Object.FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                .Where(c => c != null && c.isRootCanvas && c.gameObject.activeInHierarchy)
                .OrderBy(c => c.sortingOrder)
                .Select(c =>
                {
                    var scaler = c.GetComponent<CanvasScaler>();
                    var texts = c.GetComponentsInChildren<TextMeshProUGUI>(false).Take(16).Select(t => new
                    {
                        name = t.name,
                        text = (t.text ?? "").Replace("\n", " ").Substring(0, Math.Min((t.text ?? "").Length, 40)),
                        font = t.font != null ? t.font.name : null,
                        size = t.fontSize,
                        color = HexRgba(t.color),
                        align = t.alignment.ToString(),
                        style = t.fontStyle.ToString()
                    }).ToArray();
                    var buttons = c.GetComponentsInChildren<Button>(false).Take(16).Select(b =>
                    {
                        var img = b.GetComponent<Image>();
                        var tmp = b.GetComponentInChildren<TextMeshProUGUI>(true);
                        var rt = b.GetComponent<RectTransform>();
                        return new
                        {
                            name = b.name,
                            text = tmp != null ? (tmp.text ?? "").Replace("\n", " ") : null,
                            size = rt != null ? new[] { Math.Round(rt.rect.width, 1), Math.Round(rt.rect.height, 1) } : null,
                            sprite = img?.sprite != null ? img.sprite.name : null,
                            imgType = img != null ? img.type.ToString() : null,
                            imgColor = img != null ? HexRgba(img.color) : null,
                            normal = HexRgba(b.colors.normalColor),
                            highlighted = HexRgba(b.colors.highlightedColor),
                            pressed = HexRgba(b.colors.pressedColor),
                            disabled = HexRgba(b.colors.disabledColor),
                            textColor = tmp != null ? HexRgba(tmp.color) : null,
                            fontSize = tmp != null ? (float?)tmp.fontSize : null,
                            font = tmp?.font != null ? tmp.font.name : null
                        };
                    }).ToArray();
                    var images = c.GetComponentsInChildren<Image>(false)
                        .Where(im => im.GetComponent<Button>() == null)
                        .Take(16)
                        .Select(im => new
                        {
                            name = im.name,
                            sprite = im.sprite != null ? im.sprite.name : null,
                            type = im.type.ToString(),
                            color = HexRgba(im.color),
                            size = new[] { Math.Round(im.rectTransform.rect.width, 1), Math.Round(im.rectTransform.rect.height, 1) }
                        }).ToArray();
                    var shapes = c.GetComponentsInChildren<ShapesUIBorder>(false).Take(8).Select(sb => new
                    {
                        name = sb.name,
                        padding = sb.Padding
                    }).ToArray();
                    return new
                    {
                        name = c.name,
                        mode = c.renderMode.ToString(),
                        order = c.sortingOrder,
                        layer = c.gameObject.layer,
                        refRes = scaler != null ? new[] { scaler.referenceResolution.x, scaler.referenceResolution.y } : null,
                        buttons,
                        texts,
                        images,
                        shapes
                    };
                }).ToArray();

            var cams = Camera.allCameras.Where(c => c != null && c.enabled).Select(c => new
            {
                name = c.name, depth = c.depth, mask = "0x" + c.cullingMask.ToString("X"),
                clear = c.clearFlags.ToString(), bg = HexRgba(c.backgroundColor)
            }).ToArray();

            return new { cameras = cams, canvases };
        }

        private object OpenNativeScreen(string screen)
        {
            var menu = Object.FindAnyObjectByType<MainMenu>(FindObjectsInactive.Include);
            var mpMenu = _runner != null ? Read(_runner, "_menu") as MultiplayerMenu : null;
            if (mpMenu != null && mpMenu.IsVisible) mpMenu.CloseMenu();

            // Close any open native submenus first
            var qmb = Object.FindAnyObjectByType<QuickMissionBuilder>(FindObjectsInactive.Include);
            if (qmb != null && qmb.UIRoot != null && qmb.UIRoot.activeInHierarchy)
            {
                var back = Read(qmb, "BackButton") as Button;
                if (back != null && back.interactable) back.onClick.Invoke();
            }
            var arenaSel = Object.FindAnyObjectByType<ArenaMissionSelector>(FindObjectsInactive.Include);
            if (arenaSel != null && arenaSel.gameObject.activeInHierarchy)
            {
                var back = Read(arenaSel, "MainMenuButton") as Button;
                if (back != null && back.interactable) back.onClick.Invoke();
            }
            var settings = Object.FindAnyObjectByType<SettingsMenu>(FindObjectsInactive.Include);
            if (settings != null && settings.gameObject.activeInHierarchy)
            {
                var close = Read(settings, "closeButton") as Button;
                if (close != null && close.interactable) close.onClick.Invoke();
            }
            var mods = Object.FindAnyObjectByType<ModsMenu>(FindObjectsInactive.Include);
            if (mods != null && mods.gameObject.activeInHierarchy)
            {
                var close = Read(mods, "closeButton") as Button;
                if (close != null && close.interactable) close.onClick.Invoke();
            }

            if (menu == null) return new { screen, ok = false, reason = "MainMenu missing" };
            string fieldName = screen switch
            {
                "qmb" => "QuickBattleButton",
                "arena" => "ArenaButton",
                "settings" => "SettingsButton",
                "mods" => "ModsButton",
                _ => null
            };
            if (fieldName != null)
            {
                var btn = Read(menu, fieldName) as Button;
                if (btn != null && btn.interactable) btn.onClick.Invoke();
                else return new { screen, ok = false, reason = fieldName + " unavailable" };
            }
            return new { screen, ok = true };
        }

        private void RestoreShowcaseMock(ConnectionManager connection, MultiplayerMenu mpMenu)
        {
            if (!_showcaseMockActive) return;
            _showcaseMockActive = false;
            if (connection != null)
            {
                AccessTools.Field(typeof(ConnectionManager), "_transport")?.SetValue(connection, _showcaseSavedTransport);
                AccessTools.Field(typeof(ConnectionManager), "_session")?.SetValue(connection, _showcaseSavedSession);
            }
            if (mpMenu != null && _showcaseSavedLobby != null)
                mpMenu.SetLobby(_showcaseSavedLobby);
            _showcaseSavedSession = null;
            _showcaseSavedTransport = null;
            _showcaseSavedLobby = null;
        }

        private object OpenModUiScreen(GameSession session, LobbyManager lobby, ConnectionManager connection, JObject command)
        {
            string screen = (string)command["screen"] ?? "mp_hub";
            var mpMenu = _runner != null ? Read(_runner, "_menu") as MultiplayerMenu : null;
            RestoreShowcaseMock(connection, mpMenu);

            // Dismiss any leftover confirm dialog or showcase respawn screen
            var oldConfirm = GameObject.Find("TCAMP_ConfirmDialog");
            if (oldConfirm != null) Object.Destroy(oldConfirm);
            foreach (var c in Resources.FindObjectsOfTypeAll<Canvas>())
                if (c != null && c.gameObject.scene.IsValid() && c.name == "RespawnScreen_Canvas")
                    Object.Destroy(c.gameObject);
            var oldShowcaseRespawn = GameObject.Find("TCAMP_ShowcaseRespawn");
            if (oldShowcaseRespawn != null) Object.Destroy(oldShowcaseRespawn);

            // Hide native MainMenu canvas cleanly (matching real MainMenuPatch.OnMultiplayerClicked behavior!)
            var mainMenuCanvas = Resources.FindObjectsOfTypeAll<Canvas>()
                .FirstOrDefault(c => c != null && c.gameObject.scene.IsValid() && c.name == "MainMenuCanvas")?.gameObject;

            if (screen == "close")
            {
                if (mpMenu != null && mpMenu.IsVisible) mpMenu.CloseMenu();
                if (mainMenuCanvas != null) mainMenuCanvas.SetActive(true);
                return new { screen, ok = true };
            }

            if (screen == "respawn_overlay")
            {
                if (mpMenu != null && mpMenu.IsVisible) mpMenu.CloseMenu();
                if (mainMenuCanvas != null) mainMenuCanvas.SetActive(false);
                var go = new GameObject("TCAMP_ShowcaseRespawn");
                var respawnScreen = go.AddComponent<RespawnScreen>();
                var demoSession = CreateShowcaseSession(MultiplayerGameMode.TeamDogfight);
                respawnScreen.Init(null, null, demoSession, lobby);
                bool failed = (bool?)command["failed"] ?? false;
                if (failed) respawnScreen.ShowCampaignMissionFailed();
                else { respawnScreen.Show(); respawnScreen.EnableRespawnButton(); }
                // Disable RespawnScreen.Update auto-dismiss while in showcase mode
                respawnScreen.enabled = false;
                return new { screen, failed, ok = true };
            }

            if (mpMenu == null) throw new InvalidOperationException("MultiplayerMenu missing");
            if (mainMenuCanvas != null) mainMenuCanvas.SetActive(false);

            var trav = Traverse.Create(mpMenu);
            var screenEnumType = typeof(MultiplayerMenu).GetNestedType("Screen", System.Reflection.BindingFlags.NonPublic);
            Action<string> setScreen = name =>
            {
                if (!mpMenu.IsVisible) mpMenu.ToggleMenu();
                trav.Field("_modMismatch").SetValue(null);
                trav.Field("_modSyncInProgress").SetValue(false);
                trav.Field("_currentScreen").SetValue(Enum.Parse(screenEnumType, name));
                trav.Method("RefreshUI").GetValue();
            };

            switch (screen)
            {
                case "mp_hub":
                    if (!mpMenu.IsVisible) mpMenu.ToggleMenu();
                    trav.Field("_username").SetValue("Maverick");
                    trav.Field("_statusMessage").SetValue("");
                    setScreen("MainMenu");
                    break;
                case "host_setup":
                    if (!mpMenu.IsVisible) mpMenu.ToggleMenu();
                    trav.Field("_hostName").SetValue("Ace Squadron Server");
                    trav.Field("_hostPort").SetValue("7777");
                    trav.Field("_transportIdx").SetValue((bool?)command["steam"] == true ? 1 : 0);
                    trav.Field("_showHostPortAdvanced").SetValue((bool?)command["advancedPort"] ?? true);
                    trav.Field("_statusMessage").SetValue("");
                    setScreen("HostSetup");
                    break;
                case "direct_connect":
                    if (!mpMenu.IsVisible) mpMenu.ToggleMenu();
                    trav.Field("_connectIP").SetValue("192.168.1.42");
                    trav.Field("_connectPort").SetValue("7777");
                    trav.Field("_showJoinPortAdvanced").SetValue((bool?)command["advancedPort"] ?? false);
                    trav.Field("_statusMessage").SetValue("");
                    setScreen("DirectConnect");
                    break;
                case "steam_browser":
                    trav.Field("_refreshingLobbies").SetValue(false);
                    trav.Field("_lobbyResults").SetValue(Array.Empty<Steamworks.Data.Lobby>());
                    setScreen("SteamLobbyBrowser");
                    break;
                case "lobby_dogfight":
                case "lobby_campaign":
                {
                    if (connection != null && !connection.HasSession)
                    {
                        connection.Config.MaxConnections = 7;
                        connection.SetTransport(new TCAMultiplayer.Transport.DirectUdpTransport(connection.Config));
                        connection.HostSession("Ace Squadron Server", 17843);
                    }
                    var activeSess = connection?.Session ?? session;
                    var activeLobby = Read(_runner, "_lobby") as LobbyManager ?? lobby;
                    if (activeSess != null)
                    {
                        activeSess.MaxPlayersTotal = 8;
                        activeSess.GameMode = screen == "lobby_campaign" ? MultiplayerGameMode.CampaignPvE : MultiplayerGameMode.TeamDogfight;
                        activeSess.TeamCount = 2;
                        activeSess.AircraftCollisionsEnabled = true;
                        activeSess.AllowMidSessionJoin = true;
                        var hostP = activeSess.GetLocalPlayer();
                        if (hostP != null) { hostP.PlayerName = "Maverick"; hostP.SelectedAircraft = "F-16C 50"; hostP.SelectedLoadout = "Air Superiority"; hostP.Team = MultiplayerTeam.Team1; hostP.IsModsVerified = true; hostP.IsReady = true; }
                        var p2 = activeSess.GetPlayer(2) ?? activeSess.AddPlayer(2, "Viper");
                        p2.SelectedAircraft = "F-15C MSIP II"; p2.SelectedLoadout = "CAP"; p2.SelectedAirfield = "NazrinAirfield"; p2.Team = MultiplayerTeam.Team1; p2.IsModsVerified = true; p2.IsReady = true;
                        var p3 = activeSess.GetPlayer(3) ?? activeSess.AddPlayer(3, "Bandit");
                        p3.SelectedAircraft = "Su-27S"; p3.SelectedLoadout = "Interceptor"; p3.SelectedAirfield = "Airbase"; p3.Team = MultiplayerTeam.Team2; p3.IsModsVerified = true; p3.IsReady = false;
                    }
                    if (activeLobby != null) mpMenu.SetLobby(activeLobby);
                    mpMenu.ShowLobby();
                    break;
                }
                case "mod_sync":
                case "mod_sync_progress":
                {
                    // Preview Client mod-sync view safely: detach _lobby during RefreshUI
                    // so EnsureLobbyDefaults never recurses via OnLobbyStateChanged!
                    var mockSess = new GameSession(isHost: false) { LocalPeerId = 2, HostName = "Ace Squadron Server", MaxPlayersTotal = 8 };
                    mockSess.AddPlayer(1, "Maverick").IsHost = true;
                    var lp = mockSess.AddPlayer(2, "Viper");
                    lp.SelectedAircraft = "F-16C 50";
                    lp.SelectedLoadout = "Clean";
                    lp.SelectedAirfield = MapHelper.GetDefaultAirfieldName(mockSess.MapName ?? MapHelper.GetDefaultMapName());
                    var sessionField = connection != null ? AccessTools.Field(typeof(ConnectionManager), "_session") : null;
                    var transportField = connection != null ? AccessTools.Field(typeof(ConnectionManager), "_transport") : null;
                    _showcaseSavedSession = sessionField?.GetValue(connection);
                    _showcaseSavedTransport = transportField?.GetValue(connection);
                    _showcaseSavedLobby = trav.Field("_lobby").GetValue() as LobbyManager;
                    _showcaseMockActive = true;
                    if (!mpMenu.IsVisible) mpMenu.ToggleMenu();
                    mpMenu.SetLobby(null);
                    sessionField?.SetValue(connection, mockSess);
                    transportField?.SetValue(connection, null);
                    trav.Field("_currentScreen").SetValue(Enum.Parse(screenEnumType, "Lobby"));
                    if (screen == "mod_sync")
                    {
                        var mismatch = new ModManifestCollector.ModMismatchInfo
                        {
                            CanSync = true,
                            Reason = "Host requires 2 community mods not yet active in your session:\n\n" +
                                     "+ Global Skies Community Pack (v2.4) — 42.8 MB (cached: 18.2 MB, download: 24.6 MB)\n" +
                                     "+ F-15C MSIP II Expansion (v1.3) — 11.4 MB (already in cache: 0 B download)\n\n" +
                                     "Your personal Mods folder, Workshop items, BepInEx plugins and saves will NOT be modified."
                        };
                        trav.Field("_modMismatch").SetValue(mismatch);
                        trav.Field("_modSyncInProgress").SetValue(false);
                        trav.Field("_statusMessage").SetValue("");
                    }
                    else
                    {
                        trav.Field("_modMismatch").SetValue(null);
                        trav.Field("_modSyncInProgress").SetValue(true);
                        trav.Field("_modSyncReceived").SetValue(16_400_000L);
                        trav.Field("_modSyncTotal").SetValue(24_600_000L);
                        trav.Field("_statusMessage").SetValue("Downloading Global Skies Community Pack (2 / 4 files)...");
                    }
                    trav.Method("RefreshUI").GetValue();
                    break;
                }
                case "confirm_dialog":
                    if (!mpMenu.IsVisible) mpMenu.ToggleMenu();
                    UIFactory.ShowConfirmDialog(
                        "PREPARE LOBBY MODS?",
                        "TCAMP will download only missing files into its own isolated cache and prepare a separate lobby setup.\n\nYour normal mods, Workshop files, plugins, settings and saves remain untouched.",
                        "PREPARE & RESTART",
                        "CANCEL",
                        () => { },
                        () => { },
                        destructive: (bool?)command["destructive"] ?? false);
                    break;
                case "session_progress":
                    mpMenu.ShowSessionProgress();
                    break;
                default:
                    throw new ArgumentException("Unknown mod UI screen: " + screen);
            }

            return new { screen, ok = true };
        }

        private static GameSession CreateShowcaseSession(MultiplayerGameMode mode)
        {
            var s = new GameSession(true) { LocalPeerId = 1, GameMode = mode };
            var p = s.AddPlayer(1, "Maverick");
            p.SelectedAircraft = "F-16C 50";
            p.SelectedLoadout = "Air Superiority";
            p.Kills = 4; p.Assists = 2; p.Deaths = 1; p.Points = 415;
            return s;
        }
    }
}
