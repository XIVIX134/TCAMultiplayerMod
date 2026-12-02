using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Falcon.Game2;
using Falcon.Game2.Cameras;
using Falcon.UniversalAircraft;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TCAMultiplayer.Core;
using TCAMultiplayer.Sync;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace TCAMP.RuntimeProbe
{
    public sealed partial class RuntimeProbe
    {
        private bool _videoActive;
        private int _videoW = 640;
        private int _videoH = 360;
        private float _videoIntervalSec = 0.05f;
        private float _videoNextCaptureAt;
        private float _videoStartedAt;
        private int _videoFrameCount;
        private int _videoMaxFrames = 3000;
        private float _videoSlotOffsetRight;
        private float _videoBackDist = 92f;
        private float _videoUpDist = 28f;
        private float _videoLookAhead = -12f;
        private float _videoFov = 48f;
        private ulong _videoLookAtPeer;
        private bool _videoCameraSwitched;
        private UniAircraft _videoLastAircraft;
        private string _videoRgbPath;
        private string _videoIndexPath;
        private FileStream _videoRgbStream;
        private StreamWriter _videoIndexWriter;
        private RenderTexture _videoRt;
        private RenderTexture _videoRtAfter;
        private RenderTexture _videoUiRt;
        private Texture2D _videoTex;
        private Texture2D _videoUiTex;
        private bool _videoCaptureUi;
        private bool _videoPovMode;
        private bool _videoCaptureAllUi;
        private readonly Dictionary<int, (Canvas canvas, RenderMode mode, Camera cam, float planeDist)> _videoPovBoundCanvases =
            new Dictionary<int, (Canvas, RenderMode, Camera, float)>();
        private GameObject _videoUiCamGo;
        private Camera _videoUiCam;
        private Canvas _videoUiBoundCanvas;
        private RenderMode _videoUiPrevRenderMode;
        private Camera _videoUiPrevWorldCam;
        private float _videoUiPrevPlaneDist;
        private readonly Dictionary<int, (GameObject go, int layer)> _videoUiSavedLayers = new Dictionary<int, (GameObject, int)>();
        private bool _videoUiLoggedDiag;
        private static readonly byte[] VideoUiInvAlphaLut = BuildVideoUiInvAlphaLut();
        private const int VideoUiLayer = 5; // Built-in Unity "UI" layer (always included in URP Renderer transparentLayerMask)
        private bool _videoDualBA;
        private string _videoAfterRgbPath;
        private FileStream _videoAfterRgbStream;
        private StreamWriter _videoAfterIndexWriter;
        private string _videoLastError;
        private string[] _videoLastCameras = new string[0];

        private object VideoCapture(GameSession session, JObject command)
        {
            string op = (string)command["op"] ?? "status";
            switch (op)
            {
                case "start":
                {
                    if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                        throw new InvalidOperationException("Video capture requires GPU rendering (launch with -CaptureVideo; current graphicsDeviceType=Null)");
                    ShutdownVideoCapture();
                    _videoW = Math.Max(320, Math.Min(1280, (int?)command["width"] ?? 640));
                    _videoH = Math.Max(180, Math.Min(720, (int?)command["height"] ?? 360));
                    float fps = Math.Max(5f, Math.Min(30f, (float?)command["fps"] ?? 20f));
                    _videoIntervalSec = 1f / fps;
                    _videoMaxFrames = Math.Max(60, Math.Min(6000, (int?)command["maxFrames"] ?? 3000));
                    _videoSlotOffsetRight = (float?)command["slotOffsetRight"] ?? 0f;
                    _videoBackDist = (float?)command["backDist"] ?? 92f;
                    _videoUpDist = (float?)command["upDist"] ?? 28f;
                    _videoLookAhead = (float?)command["lookAhead"] ?? -12f;
                    _videoFov = (float?)command["fov"] ?? 48f;
                    _videoLookAtPeer = (ulong?)command["lookAtPeer"] ?? 0UL;
                    _videoPovMode = (bool?)command["pov"] ?? false;
                    _videoCaptureUi = (bool?)command["captureUi"] ?? false;
                    _videoCaptureAllUi = (bool?)command["captureAllUi"] ?? _videoPovMode;
                    _videoUiLoggedDiag = false;
                    TCAMultiplayer.UI.ScoreboardHUD.ForceOverlayCompact = _videoCaptureUi ? (Func<bool>)(() => true) : null;
                    _videoFrameCount = 0;
                    _videoCameraSwitched = false;
                    _videoLastAircraft = null;
                    _videoLastError = null;
                    InitViz3DFromEnv((string)command["vizMode"]);
                    bool isBaMode = _vizMode.StartsWith("ba_", StringComparison.Ordinal);
                    bool isHostDir = (session?.IsHost ?? false)
                        || string.Equals(Path.GetFileName(_directory), "Host", StringComparison.OrdinalIgnoreCase);
                    // In Before/After (ba_*) mode, Host renders BOTH Before and After from the exact same 3D camera;
                    // Client stays idle to cut capture CPU/disk in half.
                    if (isBaMode && !isHostDir)
                    {
                        _videoActive = false;
                        return VideoCaptureStatus();
                    }
                    _videoDualBA = isBaMode && isHostDir;

                    string rgbTmp = Environment.GetEnvironmentVariable("TCAMP_VIDEO_TMPDIR");
                    if (!string.IsNullOrWhiteSpace(rgbTmp))
                    {
                        Directory.CreateDirectory(rgbTmp);
                        string runLeaf = Path.GetFileName(Path.GetDirectoryName(_directory) ?? "run");
                        string roleLeaf = Path.GetFileName(_directory) ?? "peer";
                        _videoRgbPath = Path.Combine(rgbTmp, runLeaf + "_" + roleLeaf + "_video.rgb");
                        _videoAfterRgbPath = Path.Combine(rgbTmp, runLeaf + "_" + roleLeaf + "_video_after.rgb");
                    }
                    else
                    {
                        _videoRgbPath = Path.Combine(_directory, "video.rgb");
                        _videoAfterRgbPath = Path.Combine(_directory, "video-after.rgb");
                    }
                    File.WriteAllText(Path.Combine(_directory, "video-rgb-path.txt"), _videoRgbPath);
                    _videoIndexPath = Path.Combine(_directory, "video-frames.jsonl");
                    _videoRgbStream = new FileStream(_videoRgbPath, FileMode.Create, FileAccess.Write, FileShare.Read, 1024 * 1024);
                    _videoIndexWriter = new StreamWriter(_videoIndexPath, false, System.Text.Encoding.UTF8);
                    _videoRt = new RenderTexture(_videoW, _videoH, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                    _videoRt.antiAliasing = 1;
                    _videoRt.Create();
                    if (_videoDualBA)
                    {
                        File.WriteAllText(Path.Combine(_directory, "video-after-rgb-path.txt"), _videoAfterRgbPath);
                        _videoAfterRgbStream = new FileStream(_videoAfterRgbPath, FileMode.Create, FileAccess.Write, FileShare.Read, 1024 * 1024);
                        _videoAfterIndexWriter = new StreamWriter(Path.Combine(_directory, "video-after-frames.jsonl"), false, System.Text.Encoding.UTF8);
                        _videoRtAfter = new RenderTexture(_videoW, _videoH, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                        _videoRtAfter.antiAliasing = 1;
                        _videoRtAfter.Create();
                    }
                    _videoTex = new Texture2D(_videoW, _videoH, TextureFormat.RGB24, false);
                    if (_videoCaptureUi || _videoCaptureAllUi)
                    {
                        _videoUiRt = new RenderTexture(_videoW, _videoH, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                        _videoUiRt.antiAliasing = 1;
                        _videoUiRt.Create();
                        _videoUiTex = new Texture2D(_videoW, _videoH, TextureFormat.RGBA32, false);
                    }
                    _videoStartedAt = Time.realtimeSinceStartup;
                    _videoNextCaptureAt = _videoStartedAt;
                    _videoActive = true;
                    return VideoCaptureStatus();
                }
                case "camera":
                {
                    if (command["slotOffsetRight"] != null) _videoSlotOffsetRight = (float)command["slotOffsetRight"];
                    if (command["backDist"] != null) _videoBackDist = (float)command["backDist"];
                    if (command["upDist"] != null) _videoUpDist = (float)command["upDist"];
                    if (command["lookAhead"] != null) _videoLookAhead = (float)command["lookAhead"];
                    if (command["fov"] != null) _videoFov = (float)command["fov"];
                    if (command["lookAtPeer"] != null) _videoLookAtPeer = (ulong)command["lookAtPeer"];
                    return VideoCaptureStatus();
                }
                case "stop":
                {
                    var status = VideoCaptureStatus();
                    ShutdownVideoCapture();
                    return status;
                }
                case "status":
                    return VideoCaptureStatus();
                default:
                    throw new ArgumentException("Unknown video_capture op: " + op);
            }
        }

        private object VideoCaptureStatus()
        {
            return new
            {
                active = _videoActive,
                frames = _videoFrameCount,
                width = _videoW,
                height = _videoH,
                fps = Math.Round(1f / Math.Max(0.001f, _videoIntervalSec), 2),
                graphics = SystemInfo.graphicsDeviceType.ToString(),
                cameras = _videoLastCameras,
                rgbFile = _videoRgbPath,
                indexFile = _videoIndexPath,
                lastError = _videoLastError
            };
        }

        private void TickVideoCapture()
        {
            if (!_videoActive || _videoRgbStream == null || _videoRt == null || _videoTex == null) return;
            if (_videoFrameCount >= _videoMaxFrames) return;

            var flight = FlightGame.Instance;
            var cameras = flight?.Cameras;
            var localAc = UniAircraft.Player;
            if (cameras == null || (!_videoPovMode && localAc == null))
            {
                _videoCameraSwitched = false;
                _videoLastAircraft = null;
                return;
            }

            try
            {
                if (_videoRt == null || !_videoRt.IsCreated())
                {
                    if (_videoRt == null)
                    {
                        _videoRt = new RenderTexture(_videoW, _videoH, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                        _videoRt.antiAliasing = 1;
                    }
                    _videoRt.Create();
                }

                Camera activeCam = cameras.ActiveCamera;
                if (!_videoPovMode)
                {
                    if (!_videoCameraSwitched || localAc != _videoLastAircraft)
                    {
                        cameras.SwitchToFreeCamera(default(Rewired.InputActionEventData));
                        HarmonyLib.AccessTools.Method(typeof(FalconCameraController), "HideCameraText")?.Invoke(cameras, null);
                        HarmonyLib.AccessTools.Method(typeof(FalconCameraController), "HideStatsText")?.Invoke(cameras, null);
                        _videoCameraSwitched = true;
                        _videoLastAircraft = localAc;
                    }

                    // Anchor camera on local aircraft's level flight basis shifted to formation center
                    // so Host (left) and Client (right) are framed symmetrically with zero camera shake.
                    Transform tf = localAc.transform;
                    Vector3 fwd = Vector3.ProjectOnPlane(tf.forward, Vector3.up);
                    if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
                    else fwd.Normalize();
                    Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized;

                    Vector3 center = tf.position + right * _videoSlotOffsetRight;
                    Vector3 camPos = center - fwd * _videoBackDist + Vector3.up * _videoUpDist;
                    Vector3 lookAt = center + fwd * _videoLookAhead;
                    if (_videoLookAtPeer != 0 && _runner != null)
                    {
                        var sess = Read(_runner, "_activeSession") as GameSession;
                        var peerAc = sess != null ? Aircraft(sess, _videoLookAtPeer) : null;
                        if (peerAc != null && peerAc != localAc)
                        {
                            Vector3 toPeer = peerAc.transform.position - tf.position;
                            if (toPeer.sqrMagnitude > 1f)
                            {
                                Vector3 aimDir = toPeer.normalized;
                                Vector3 side = Vector3.Cross(Vector3.up, aimDir);
                                if (side.sqrMagnitude > 1e-4f) side.Normalize();
                                camPos = tf.position - aimDir * _videoBackDist + Vector3.up * _videoUpDist + side * _videoSlotOffsetRight;
                                lookAt = peerAc.transform.position;
                            }
                        }
                    }
                    Quaternion camRot = Quaternion.LookRotation((lookAt - camPos).normalized, Vector3.up);

                    cameras.SetFreeCameraPosition(camPos, camRot);
                    var freeCam = Read(cameras, "FreeCam") as FalconFreeCamera;
                    activeCam = (freeCam != null ? Read(freeCam, "Camera") as Camera : null) ?? cameras.ActiveCamera;
                    if (activeCam != null)
                    {
                        activeCam.transform.SetPositionAndRotation(camPos, camRot);
                        activeCam.fieldOfView = _videoFov;
                    }
                }

                if (_videoCaptureAllUi)
                    EnsureAllOverlayUiBoundToOverlayCam();
                else if (_videoCaptureUi)
                    EnsureScoreboardHudBoundToOverlayCam();

                float now = Time.realtimeSinceStartup;
                if (now + 0.0005f < _videoNextCaptureAt) return;
                while (_videoNextCaptureAt <= now) _videoNextCaptureAt += _videoIntervalSec;

                // Collect enabled screen-bound Game cameras sorted by depth (preserves sky/distant/main camera stacks).
                var toRender = Camera.allCameras
                    .Where(c => c != null && c != _videoUiCam && c != _shotUiCam && c.enabled && c.gameObject.activeInHierarchy
                        && c.targetTexture == null
                        && c.cameraType == CameraType.Game
                        && (_videoPovMode || c.name == null || (!c.name.Contains("Map") && !c.name.Contains("Cockpit"))))
                    .OrderBy(c => c.depth)
                    .ToArray();
                if (toRender.Length == 0 && activeCam != null && activeCam.enabled && activeCam.gameObject.activeInHierarchy)
                    toRender = new[] { activeCam };

                _videoLastCameras = toRender.Select(c => c.name + "@d" + c.depth).ToArray();

                if (toRender.Length == 0)
                {
                    if (!_videoPovMode) return;
                    var prevClear = RenderTexture.active;
                    try
                    {
                        RenderTexture.active = _videoRt;
                        GL.Clear(true, true, Color.black);
                    }
                    finally
                    {
                        RenderTexture.active = prevClear;
                    }
                }
                else
                {
                    for (int i = 0; i < toRender.Length; i++)
                    {
                        var cam = toRender[i];
                        var prevTarget = cam.targetTexture;
                        int prevMask = cam.cullingMask;
                        try
                        {
                            if (_videoCaptureUi || _videoCaptureAllUi)
                                cam.cullingMask = prevMask & ~(1 << VideoUiLayer);
                            cam.targetTexture = _videoRt;
                            cam.Render();
                        }
                        finally
                        {
                            cam.cullingMask = prevMask;
                            cam.targetTexture = prevTarget;
                        }
                    }
                }

                // In dual Before/After mode, clone the pristine rendered 3D scene BEFORE drawing either overlay!
                if (_videoDualBA && _videoRtAfter != null)
                {
                    if (!_videoRtAfter.IsCreated()) _videoRtAfter.Create();
                    Graphics.Blit(_videoRt, _videoRtAfter);
                }

                var vizCam = activeCam ?? (toRender.Length > 0 ? toRender[toRender.Length - 1] : null);
                if (!string.IsNullOrEmpty(_vizMode) && vizCam != null && localAc != null)
                    Render3DVizOverlay(vizCam, _videoRt, localAc, baAfter: false);

                var prevActive = RenderTexture.active;
                try
                {
                    RenderTexture.active = _videoRt;
                    _videoTex.ReadPixels(new Rect(0, 0, _videoW, _videoH), 0, 0, false);
                }
                finally
                {
                    RenderTexture.active = prevActive;
                }

                byte[] raw = _videoTex.GetRawTextureData();
                if (_videoCaptureAllUi)
                    CompositeAllOverlayUiOntoRgb(raw);
                else if (_videoCaptureUi)
                    CompositeScoreboardUiOntoRgb(raw);
                _videoRgbStream.Write(raw, 0, raw.Length);

                double hostTime = 0;
                string sessionState = null;
                uint matchId = 0;
                GameSession activeSess = null;
                if (_runner != null)
                {
                    var world = Read(_runner, "_world");
                    var inputs = Read(world, "_inputs");
                    if (inputs != null) hostTime = ConsistencyHostTime(inputs);
                    activeSess = Read(_runner, "_activeSession") as GameSession;
                    if (activeSess != null)
                    {
                        sessionState = activeSess.StateMachine.CurrentState.ToString();
                        matchId = activeSess.MatchId;
                    }
                }

                long utcMsNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var meta = new
                {
                    idx = _videoFrameCount,
                    width = _videoW,
                    height = _videoH,
                    t = Math.Round(now - _videoStartedAt, 4),
                    utcMs = utcMsNow,
                    hostTime = Math.Round(hostTime, 5),
                    phase = _atPhase,
                    state = sessionState,
                    match = matchId,
                    originShifts = _atOriginShiftCount,
                    cameras = _videoLastCameras,
                    camState = _videoPovMode ? BuildCameraDemoState(activeSess) : null,
                    vizMode = string.IsNullOrEmpty(_vizMode) ? null : _vizMode,
                    vizLabels = _vizLabels.Count > 0 ? _vizLabels : null
                };
                _videoIndexWriter.WriteLine(JsonConvert.SerializeObject(meta, Formatting.None));

                if (_videoDualBA && _videoRtAfter != null && _videoAfterRgbStream != null && _videoAfterIndexWriter != null)
                {
                    if (vizCam != null) Render3DVizOverlay(vizCam, _videoRtAfter, localAc, baAfter: true);
                    var prevA2 = RenderTexture.active;
                    try
                    {
                        RenderTexture.active = _videoRtAfter;
                        _videoTex.ReadPixels(new Rect(0, 0, _videoW, _videoH), 0, 0, false);
                    }
                    finally
                    {
                        RenderTexture.active = prevA2;
                    }
                    byte[] rawAfter = _videoTex.GetRawTextureData();
                    _videoAfterRgbStream.Write(rawAfter, 0, rawAfter.Length);
                    var metaAfter = new
                    {
                        idx = _videoFrameCount,
                        t = Math.Round(now - _videoStartedAt, 4),
                        utcMs = utcMsNow,
                        hostTime = Math.Round(hostTime, 5),
                        phase = _atPhase,
                        state = sessionState,
                        match = matchId,
                        originShifts = _atOriginShiftCount,
                        cameras = _videoLastCameras,
                        vizMode = _vizMode,
                        vizLabels = _vizLabels.Count > 0 ? _vizLabels : null
                    };
                    _videoAfterIndexWriter.WriteLine(JsonConvert.SerializeObject(metaAfter, Formatting.None));
                }

                _videoFrameCount++;
            }
            catch (Exception ex)
            {
                _videoLastError = ex.GetType().Name + ": " + ex.Message;
            }
        }

        private static readonly Type UrpAdditionalCameraDataType =
            HarmonyLib.AccessTools.TypeByName("UnityEngine.Rendering.Universal.UniversalAdditionalCameraData");

        private static byte[] BuildVideoUiInvAlphaLut()
        {
            var lut = new byte[256];
            for (int a = 0; a < 256; a++)
            {
                // Standard Unity UI/Default (Blend SrcAlpha OneMinusSrcAlpha) onto transparent (0,0,0,0)
                // writes dst.rgb = src.rgb * src.a and dst.a = src.a * src.a, so src.a = sqrt(dst.a).
                double srcA = Math.Sqrt(a / 255.0);
                lut[a] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round((1.0 - srcA) * 255.0)));
            }
            return lut;
        }

        private void EnsureVideoUiCam()
        {
            if (_videoUiCam != null) return;
            _videoUiCamGo = new GameObject("TCAMP_VideoUiCam") { hideFlags = HideFlags.HideAndDontSave };
            Object.DontDestroyOnLoad(_videoUiCamGo);
            _videoUiCam = _videoUiCamGo.AddComponent<Camera>();
            _videoUiCam.clearFlags = CameraClearFlags.SolidColor;
            _videoUiCam.backgroundColor = new Color(0f, 0f, 0f, 0f);
            _videoUiCam.orthographic = true;
            _videoUiCam.orthographicSize = 5f;
            _videoUiCam.nearClipPlane = 0.1f;
            _videoUiCam.farClipPlane = 10f;
            _videoUiCam.cullingMask = 1 << VideoUiLayer;
            _videoUiCam.depth = -100f;
            _videoUiCam.allowHDR = false;
            _videoUiCam.allowMSAA = false;
            _videoUiCam.targetTexture = _videoUiRt;
            _videoUiCam.enabled = false;
            ConfigureUrpUiBaseCamera(_videoUiCamGo);
        }

        private void EnsureAllOverlayUiBoundToOverlayCam()
        {
            EnsureVideoUiCam();
            var canvases = Resources.FindObjectsOfTypeAll<Canvas>();
            for (int i = 0; i < canvases.Length; i++)
            {
                var c = canvases[i];
                if (c == null || !c.isRootCanvas || !c.enabled || !c.gameObject.activeInHierarchy) continue;
                if (c.name == "SplashScreen" || !c.gameObject.scene.IsValid()) continue;
                int id = c.GetInstanceID();
                if (c.renderMode == RenderMode.ScreenSpaceOverlay)
                {
                    if (!_videoPovBoundCanvases.ContainsKey(id))
                        _videoPovBoundCanvases[id] = (c, c.renderMode, c.worldCamera, c.planeDistance);
                    c.renderMode = RenderMode.ScreenSpaceCamera;
                    c.worldCamera = _videoUiCam;
                    c.planeDistance = 1f;
                    c.enabled = false;
                    c.enabled = true;
                    StampLayerRecursive(c.gameObject, VideoUiLayer);
                }
                else if (_videoPovBoundCanvases.ContainsKey(id) && c.worldCamera == _videoUiCam)
                {
                    StampLayerRecursive(c.gameObject, VideoUiLayer);
                }
            }
        }

        private void CompositeAllOverlayUiOntoRgb(byte[] dstRgb)
        {
            if (_videoUiCam == null || _videoUiRt == null || _videoUiTex == null || dstRgb == null) return;
            if (_videoPovBoundCanvases.Count == 0) return;

            if (!_videoUiRt.IsCreated()) _videoUiRt.Create();
            _videoUiCam.targetTexture = _videoUiRt;
            _videoUiCam.aspect = _videoW / (float)_videoH;
            Canvas.ForceUpdateCanvases();
            _videoUiCam.Render();

            var prevActive = RenderTexture.active;
            try
            {
                RenderTexture.active = _videoUiRt;
                _videoUiTex.ReadPixels(new Rect(0, 0, _videoW, _videoH), 0, 0, false);
            }
            finally
            {
                RenderTexture.active = prevActive;
            }

            byte[] uiRgba = _videoUiTex.GetRawTextureData();
            int pixels = _videoW * _videoH;
            if (uiRgba.Length < pixels * 4 || dstRgb.Length < pixels * 3) return;

            bool alphaKeyed = uiRgba[3] < 8;
            if (alphaKeyed)
            {
                for (int p = 0, s = 0, d = 0; p < pixels; p++, s += 4, d += 3)
                {
                    byte a = uiRgba[s + 3];
                    if (a == 0) continue;
                    int inv = VideoUiInvAlphaLut[a];
                    int r = uiRgba[s] + ((dstRgb[d] * inv) >> 8);
                    int g = uiRgba[s + 1] + ((dstRgb[d + 1] * inv) >> 8);
                    int b = uiRgba[s + 2] + ((dstRgb[d + 2] * inv) >> 8);
                    dstRgb[d] = (byte)(r > 255 ? 255 : r);
                    dstRgb[d + 1] = (byte)(g > 255 ? 255 : g);
                    dstRgb[d + 2] = (byte)(b > 255 ? 255 : b);
                }
            }
            else
            {
                for (int p = 0, s = 0, d = 0; p < pixels; p++, s += 4, d += 3)
                {
                    byte ur = uiRgba[s], ug = uiRgba[s + 1], ub = uiRgba[s + 2];
                    if (ur == 0 && ug == 0 && ub == 0) continue;
                    dstRgb[d] = ur;
                    dstRgb[d + 1] = ug;
                    dstRgb[d + 2] = ub;
                }
            }
        }

        private void RestoreAllBoundPovCanvases()
        {
            foreach (var kvp in _videoPovBoundCanvases)
            {
                var entry = kvp.Value;
                if (entry.canvas == null) continue;
                try
                {
                    entry.canvas.renderMode = entry.mode;
                    entry.canvas.worldCamera = entry.cam;
                    entry.canvas.planeDistance = entry.planeDist;
                }
                catch { }
            }
            _videoPovBoundCanvases.Clear();
        }

        private void EnsureScoreboardHudBoundToOverlayCam()
        {
            if (_runner == null) return;
            var hud = Read(_runner, "_scoreboard") as TCAMultiplayer.UI.ScoreboardHUD;
            if (hud == null) return;
            var canvasGo = Read(hud, "_canvasGo") as GameObject;
            var canvas = canvasGo != null ? canvasGo.GetComponent<Canvas>() : null;
            if (canvas == null) return;

            EnsureVideoUiCam();

            if (_videoUiBoundCanvas != canvas)
            {
                RestoreBoundScoreboardHud();
                _videoUiBoundCanvas = canvas;
                _videoUiPrevRenderMode = canvas.renderMode;
                _videoUiPrevWorldCam = canvas.worldCamera;
                _videoUiPrevPlaneDist = canvas.planeDistance;
            }

            if (canvas.renderMode != RenderMode.ScreenSpaceCamera || canvas.worldCamera != _videoUiCam)
            {
                canvas.renderMode = RenderMode.ScreenSpaceCamera;
                canvas.worldCamera = _videoUiCam;
                canvas.planeDistance = 1f;
                canvas.enabled = false;
                canvas.enabled = true;
                Canvas.ForceUpdateCanvases();
            }

            StampLayerRecursive(canvasGo, VideoUiLayer);
        }

        private void CompositeScoreboardUiOntoRgb(byte[] dstRgb)
        {
            if (_videoUiCam == null || _videoUiRt == null || _videoUiTex == null || dstRgb == null) return;
            if (_videoUiBoundCanvas == null || !_videoUiBoundCanvas.gameObject.activeInHierarchy) return;

            if (!_videoUiRt.IsCreated()) _videoUiRt.Create();
            _videoUiCam.targetTexture = _videoUiRt;
            _videoUiCam.aspect = _videoW / (float)_videoH;
            Canvas.ForceUpdateCanvases();
            _videoUiCam.Render();

            var prevActive = RenderTexture.active;
            try
            {
                RenderTexture.active = _videoUiRt;
                _videoUiTex.ReadPixels(new Rect(0, 0, _videoW, _videoH), 0, 0, false);
            }
            finally
            {
                RenderTexture.active = prevActive;
            }

            byte[] uiRgba = _videoUiTex.GetRawTextureData();
            int pixels = _videoW * _videoH;
            if (uiRgba.Length < pixels * 4 || dstRgb.Length < pixels * 3) return;

            bool alphaKeyed = uiRgba[3] < 8;
            int nonZeroAlpha = 0;
            int nonZeroRgb = 0;
            if (alphaKeyed)
            {
                for (int p = 0, s = 0, d = 0; p < pixels; p++, s += 4, d += 3)
                {
                    byte a = uiRgba[s + 3];
                    if (a == 0) continue;
                    nonZeroAlpha++;
                    if (uiRgba[s] != 0 || uiRgba[s + 1] != 0 || uiRgba[s + 2] != 0) nonZeroRgb++;
                    int inv = VideoUiInvAlphaLut[a];
                    int r = uiRgba[s] + ((dstRgb[d] * inv) >> 8);
                    int g = uiRgba[s + 1] + ((dstRgb[d + 1] * inv) >> 8);
                    int b = uiRgba[s + 2] + ((dstRgb[d + 2] * inv) >> 8);
                    dstRgb[d] = (byte)(r > 255 ? 255 : r);
                    dstRgb[d + 1] = (byte)(g > 255 ? 255 : g);
                    dstRgb[d + 2] = (byte)(b > 255 ? 255 : b);
                }
            }
            else
            {
                for (int p = 0, s = 0, d = 0; p < pixels; p++, s += 4, d += 3)
                {
                    byte ur = uiRgba[s], ug = uiRgba[s + 1], ub = uiRgba[s + 2];
                    if (ur == 0 && ug == 0 && ub == 0) continue;
                    nonZeroRgb++;
                    dstRgb[d] = ur;
                    dstRgb[d + 1] = ug;
                    dstRgb[d + 2] = ub;
                }
            }

            if (!_videoUiLoggedDiag || _videoFrameCount == 30)
            {
                _videoUiLoggedDiag = true;
                TCAMultiplayer.Core.Log.Info("VIDEO-UI",
                    $"frame={_videoFrameCount} alphaKeyed={alphaKeyed} cornerRgba=({uiRgba[0]},{uiRgba[1]},{uiRgba[2]},{uiRgba[3]}) " +
                    $"nonZeroAlpha={nonZeroAlpha} nonZeroRgb={nonZeroRgb} children={_videoUiBoundCanvas.transform.childCount}");
            }
        }

        private static void ConfigureUrpUiBaseCamera(GameObject camGo)
        {
            if (camGo == null || UrpAdditionalCameraDataType == null) return;
            var data = camGo.GetComponent(UrpAdditionalCameraDataType) ?? camGo.AddComponent(UrpAdditionalCameraDataType);
            if (data == null) return;
            var renderTypeProp = UrpAdditionalCameraDataType.GetProperty("renderType");
            if (renderTypeProp != null && renderTypeProp.CanWrite)
                renderTypeProp.SetValue(data, Enum.ToObject(renderTypeProp.PropertyType, 0)); // CameraRenderType.Base
            var postProp = UrpAdditionalCameraDataType.GetProperty("renderPostProcessing");
            if (postProp != null && postProp.CanWrite) postProp.SetValue(data, false);
        }

        private void StampLayerRecursive(GameObject root, int layer)
        {
            if (root == null) return;
            if (root.layer != layer)
            {
                int id = root.GetInstanceID();
                if (!_videoUiSavedLayers.ContainsKey(id))
                    _videoUiSavedLayers[id] = (root, root.layer);
                root.layer = layer;
            }
            var t = root.transform;
            for (int i = 0; i < t.childCount; i++)
                StampLayerRecursive(t.GetChild(i).gameObject, layer);
        }

        private void RestoreBoundScoreboardHud()
        {
            if (_videoUiBoundCanvas != null)
            {
                try
                {
                    _videoUiBoundCanvas.renderMode = _videoUiPrevRenderMode;
                    _videoUiBoundCanvas.worldCamera = _videoUiPrevWorldCam;
                    _videoUiBoundCanvas.planeDistance = _videoUiPrevPlaneDist;
                }
                catch { }
                _videoUiBoundCanvas = null;
            }
            foreach (var kvp in _videoUiSavedLayers)
            {
                if (kvp.Value.go != null)
                    kvp.Value.go.layer = kvp.Value.layer;
            }
            _videoUiSavedLayers.Clear();
        }

        private void ShutdownVideoCapture()
        {
            _videoActive = false;
            _videoDualBA = false;
            _videoPovMode = false;
            _videoCaptureUi = false;
            _videoCaptureAllUi = false;
            TCAMultiplayer.UI.ScoreboardHUD.ForceShowScoreboard = null;
            TCAMultiplayer.UI.ScoreboardHUD.ForceOverlayCompact = null;
            RestoreAllBoundPovCanvases();
            RestoreBoundScoreboardHud();
            ShutdownViz3D();
            if (_videoUiCamGo != null)
            {
                try { Object.Destroy(_videoUiCamGo); } catch { }
                _videoUiCamGo = null;
                _videoUiCam = null;
            }
            try { _videoIndexWriter?.Flush(); _videoIndexWriter?.Dispose(); } catch { }
            _videoIndexWriter = null;
            try { _videoRgbStream?.Flush(); _videoRgbStream?.Dispose(); } catch { }
            _videoRgbStream = null;
            try { _videoAfterIndexWriter?.Flush(); _videoAfterIndexWriter?.Dispose(); } catch { }
            _videoAfterIndexWriter = null;
            try { _videoAfterRgbStream?.Flush(); _videoAfterRgbStream?.Dispose(); } catch { }
            _videoAfterRgbStream = null;
            if (_videoRt != null)
            {
                try { _videoRt.Release(); Object.Destroy(_videoRt); } catch { }
                _videoRt = null;
            }
            if (_videoRtAfter != null)
            {
                try { _videoRtAfter.Release(); Object.Destroy(_videoRtAfter); } catch { }
                _videoRtAfter = null;
            }
            if (_videoUiRt != null)
            {
                try { _videoUiRt.Release(); Object.Destroy(_videoUiRt); } catch { }
                _videoUiRt = null;
            }
            if (_videoTex != null)
            {
                try { Object.Destroy(_videoTex); } catch { }
                _videoTex = null;
            }
            if (_videoUiTex != null)
            {
                try { Object.Destroy(_videoUiTex); } catch { }
                _videoUiTex = null;
            }
        }
    }
}
