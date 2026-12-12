using BepInEx;
using Cysharp.Threading.Tasks;
using Falcon.Constants;
using Falcon.UI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Core;
using TCAMultiplayer.Transport;
using TCAMultiplayer.Game;
using TCAMultiplayer.Combat;
using TCAMultiplayer.Patches;
using TCAMultiplayer.Sync;
using System.Reflection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.UI;
using TCAMultiplayer.Compatibility;
using TCAMultiplayer.Updating;

namespace TCAMultiplayer
{
    /// <summary>
    /// BepInEx plugin entry point. ONLY bootstraps and wires components.
    /// No business logic — just creation and disposal.
    /// </summary>
    [BepInPlugin(PluginMetadata.Guid, PluginMetadata.Name, PluginMetadata.LoaderVersion)]
    public class Plugin : BaseUnityPlugin
    {
        private UpdateHost _updates;

        private void Awake()
        {
            Log.Init(Logger);
            ModConfig.Bind(Config);
            Log.DebugEnabled = ModConfig.VerboseAll?.Value ?? true;
            _updates = gameObject.AddComponent<UpdateHost>();
            _updates.Initialize();
        }

        private void OnDestroy() => _updates?.Stop();
    }

    // Loaded only after the independent updater verifies this game's compatibility.
    internal sealed class GameplayBootstrap : IDisposable
    {
        private Harmony _harmony;
        private PluginRunner _runner;
        private GameObject _runnerGo;
        public static IDisposable Begin()
        {
            var bootstrap = new GameplayBootstrap();
            try { bootstrap.Initialize(); return bootstrap; }
            catch { bootstrap.Dispose(); throw; }
        }

        private void Initialize()
        {
            ModProfileRuntime.Initialize();
            NativeMapCameraCleanupPatch.Install();
            _harmony = new Harmony("com.tcamp.mod");
            _harmony.PatchAll(typeof(GameplayBootstrap).Assembly);
            Log.Info("PLUGIN", "Harmony patches applied");
            ModProfileRuntime.AdoptCompletedNativeLoad();

            _runnerGo = new GameObject("TCAMP_Runner");
            UnityEngine.Object.DontDestroyOnLoad(_runnerGo);
            _runner = _runnerGo.AddComponent<PluginRunner>();
            MainMenuPatch.AdoptExisting();
            VersionNumberDisplayPatch.AdoptExisting();

            // Deep profiler: safe to arm only in-game (instrumented code also
            // runs under headless tests, where Time.* would throw).
            PerfProbe.Enabled = ModConfig.DeepProfiler?.Value ?? true;
            if (PerfProbe.Enabled)
                _runnerGo.AddComponent<PerfProbeBehaviour>();

            Log.Info("PLUGIN", "TCAMP initialized");
        }

        public void Dispose()
        {
            ModProfileRuntime.Shutdown();
            _runner?.Shutdown();
            _runner = null;
            if (_runnerGo != null) UnityEngine.Object.Destroy(_runnerGo);
            _runnerGo = null;
            _harmony?.UnpatchSelf();
            _harmony = null;
            Log.Info("PLUGIN", "TCAMP shutdown");
        }
    }

    /// <summary>
    /// Persistent MonoBehaviour that drives the entire multiplayer Update loop.
    /// Created by Plugin, survives scene loads via DontDestroyOnLoad.
    /// </summary>
    public partial class PluginRunner : MonoBehaviour
    {
        private const string Tag = "RUNNER";

        // ── Always-alive infrastructure ──────────────────────────────────
        private ITransport _transport;
        private ConnectionManager _connection;
        private FloatingOriginService _originService;
        private AircraftSpawner _aircraftSpawner;
        private GameEventBridge _eventBridge;

        // ── Session-scoped (created in OnSessionCreated, disposed in TeardownSession) ──
        private GameSession _activeSession;
        private LobbyManager _lobby;
        private SpawnManager _spawnManager;
        private RespawnManager _respawnManager;
        private ScoreTracker _scoreTracker;
        private DeathEventCoordinator _deathCoordinator;
        private CampaignKillTracker _campaignKillTracker;
        // Local player's credited campaign kills this sortie — feeds the native
        // per-sortie kill log on the results screen (cleared on each spawn).
        private readonly List<CampaignKillEvent> _sortieCampaignKills = new List<CampaignKillEvent>();
        private RemoteAircraftManager _remoteManager;
        private CampaignPvEManager _campaignPvE;
        private CampaignEntityStateManager _campaignEntities;
        private NativeWorldReplication _world;
        private LocalAircraftStateReader _stateReader;
        private ModManifestCollector _modManifest;
        private MultiplayerRichPresence _presence;
        private bool _pendingManifestSend;
        private LoadingScreen _loadingScreen;
        private readonly SceneLoadSequence _sceneLoads = new SceneLoadSequence();
        private bool _flightUnloading;
        private float _lastDiagnosticsLogTime;

        // Combat sync
        private RadarSyncSystem _radarSync;
        private ExplosionSyncSystem _explosionSync;
        private CollisionSyncManager _collisionSync;

        // UI
        private MultiplayerMenu _menu;
        private ScoreboardHUD _scoreboard;
        private RespawnScreen _respawnScreen;
        private UI.MapRespawnMenu _mapRespawnMenu; // native map menu death screen (dogfight modes)
        private Falcon.RewiredInputActionList _pauseMenuInput;
        private bool _mpPauseMenuOpen;
        private float _sortieStartTime;   // Time.time when the local sortie began (for End Sortie flight-time stat)
        private bool _endingSortie;       // guards against re-entrant End Sortie

        private Falcon.Game2.MainMenu _nativeMainMenu;
        private bool _suppressNativeMainMenuRestore;
        private bool _tearingDown;
        private string _updaterStatusMessage = "";
        private UpdateDecision _shownUpdate;
        private StagedUpdate _shownStage;
        private LiveTestOptions _liveTest;
        private bool _liveSessionStarted;
        private bool _liveDefaultsApplied;
        private bool _liveReadySet;
        private bool _liveStartRequested;
        private float _liveNextActionTime;
        private float _liveNextGearToggleTime;
        private float _liveNextLockToggleTime;
        private bool _liveLockEngaged;
        private bool _modRejoinAttempted;
        private ulong _modRejoinSession;

        // ── Startup ─────────────────────────────────────────────────────

        private void Start()
        {
            try { Initialize(); UpdateHost.Instance?.MarkGameplayReady(); }
            catch (Exception ex) { enabled = false; UpdateHost.Instance?.GameplayFailed(ex); }
        }

        private void Initialize()
        {
            _liveTest = LiveTestOptions.FromCommandLine();

            var config = new TransportConfig
            {
                MaxConnections = GameSession.ClampMaxPlayersTotal(ModConfig.HostMaxPlayersTotal?.Value ?? 8) - 1,
                LocalBindAddress = ModConfig.LocalBindAddress?.Value ?? "",
                ModVersion = PluginMetadata.NetworkVersionFor(Application.version, typeof(UniAircraft).Assembly.ManifestModule.ModuleVersionId)
            };
            ApplyBandwidthPreset(config);
            _transport = CreateTransport(config);

            _connection = new ConnectionManager(_transport, config);
            _connection.ConfigureRecoveryStore(System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "cache", "TCAMP", "SessionRecovery"));
            _connection.OnSessionCreated += OnSessionCreated;
            _connection.OnSessionEnded += OnSessionEnded;
            _connection.OnConnectionFailed += OnConnectionFailed;
            Api.ModHandshakeRegistry.Changed += RefreshModVersionConfig;
            RefreshModVersionConfig();
            _presence = new MultiplayerRichPresence();

            if (ModConfig.GetTransportType() == Core.TransportType.SteamLobby && Steamworks.SteamClient.IsValid)
            {
                string steamName = Steamworks.SteamClient.Name;
                if (!string.IsNullOrWhiteSpace(steamName))
                {
                    ModConfig.Username.Value = steamName;
                    Log.Info("STEAM", $"Using Steam username: {steamName}");
                }
            }
            _originService = new FloatingOriginService();
            _aircraftSpawner = new AircraftSpawner(_originService);
            _eventBridge = new GameEventBridge();

            // UI (always available — independent of session)
            _menu = gameObject.AddComponent<MultiplayerMenu>();
            _menu.Init(_connection);
            _menu.SetExternalStatusProvider(() => ModProfileRuntime.ActivationNotice ?? _updaterStatusMessage);
            _menu.OnMenuClosed = () =>
            {
                if (_suppressNativeMainMenuRestore)
                    return;

                // Restore native main menu buttons (reverse of ShowMainMenuUI(false))
                SetNativeMainMenuUIVisible(true);
            };
            _scoreboard = gameObject.AddComponent<ScoreboardHUD>();
            _respawnScreen = gameObject.AddComponent<RespawnScreen>();
            if (UpdateHost.Instance != null) UpdateHost.Instance.CanPrompt = () => _activeSession == null && !ModProfileRuntime.IsProfileActive;

            // Wire main menu button → multiplayer menu + hide native main menu UI
            MainMenuPatch.OnMultiplayerClicked = mainMenu =>
            {
                _nativeMainMenu = mainMenu;
                // Use the game's own method to hide buttons while keeping 3D background cameras
                // This matches how GameLogic hides MainMenu for QMB/Settings/Mods
                SetNativeMainMenuUIVisible(false);
                _menu.ToggleMenu();
            };

            Log.Info(Tag, "PluginRunner started — press F8 for multiplayer menu");
            if (_liveTest.Enabled)
            {
                _liveNextActionTime = Time.time + _liveTest.StartDelaySeconds;
                Log.Info("LIVE-TEST",
                    $"Enabled: role={_liveTest.Role}, autostart={_liveTest.AutoStart}, ready={_liveTest.Ready}, " +
                    $"startGame={_liveTest.StartGame}, address={_liveTest.Address}, port={_liveTest.Port}");
            }
        }

        // ── Transport factory ────────────────────────────────────────────

        /// <summary>
        /// Create the appropriate transport based on the current config.
        /// Called once at startup and can be called again to recreate
        /// the transport when the user switches transport types.
        /// </summary>
        private ITransport CreateTransport(TransportConfig config)
        {
            if (_liveTest.ResolveTransport(ModConfig.GetTransportType(), ModProfileRuntime.Rejoin?.Transport) == TransportType.SteamLobby)
                return new SteamP2PTransport(config);
            return new DirectUdpTransport(config);
        }

        /// <summary>
        /// Called when a client-side connection attempt fails (timeout, etc.).
        /// Logs the failure and shows it in the menu if visible.
        /// </summary>
        private void OnConnectionFailed(string reason)
        {
            _modRejoinSession = 0;
            Log.Warning(Tag, $"Connection failed: {reason}");
        }

        // ── Update (called every frame) ─────────────────────────────────

        private float _lastStateSendTime;
        private float _stateSendAccumulator;
        private float _adaptiveStateSendRateHz = DefaultStateSendRateHz;
        private int _adaptiveRecoveryStreak;
        private float _nextNetworkQualityUpdateTime;
        private long _lastReliableRetransmits;
        private long _lastReliableDrops;
        private const float DefaultStateSendRateHz = 60f;
        private const float MinStateSendRateHz = 10f;
        private const float MaxStateSendRateHz = 120f;
        private const float LowBandwidthStateSendRateHz = 20f;
        private const float PoorQualityStateSendRateHz = 30f;
        private const float BadQualityStateSendRateHz = 20f;

        // ── [PERF] profiler: per-subsystem timing, FPS, object counts, GC ──
        private readonly Dictionary<string, double> _perfMs = new Dictionary<string, double>();
        private int _perfFrames;
        private float _perfMaxFrameMs;
        private float _perfAccumFrameMs;
        private float _perfLastReport;
        private const float PerfReportInterval = 2f;
        private int _prevGc0, _prevGc1, _prevGc2;
        private long _prevHeapBytes;

        private long Accum(string name, long since)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            _perfMs.TryGetValue(name, out double cur);
            _perfMs[name] = cur + (now - since) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return now;
        }

        private void Update()
        {
            // Frame-time accounting (unscaled so a paused sim doesn't skew it).
            float frameMs = Time.unscaledDeltaTime * 1000f;
            _perfAccumFrameMs += frameMs;
            if (frameMs > _perfMaxFrameMs) _perfMaxFrameMs = frameMs;
            _perfFrames++;

            // The frame that just finished blew the budget — attribute it.
            if (frameMs >= 150f)
                PerfProbe.LogHitch(frameMs);

            float dt = Time.deltaTime;

            ProcessUpdaterUi();
            long ts = System.Diagnostics.Stopwatch.GetTimestamp();
            _connection?.Update(Time.unscaledDeltaTime); ts = Accum("connection", ts);
            DriveModRejoin();
            DriveLiveTest();
            DriveLiveGearCycle();
            DriveLiveLockCycle();

            if (_activeSession == null) { ReportPerfIfDue(); return; }

            if (_pendingManifestSend && !_activeSession.IsHost && _connection.IsConnected && _activeSession.LocalPeerId != 0)
            {
                _pendingManifestSend = false;
                _modManifest?.SendManifest();
            }

            ts = System.Diagnostics.Stopwatch.GetTimestamp();
            _modManifest?.Update(Time.unscaledDeltaTime); ts = Accum("modManifest", ts);
            _lobby?.Update();
            if (_activeSession?.StateMachine.CurrentState == GameState.CatchingUp || _activeSession?.StateMachine.CurrentState == GameState.Loading)
            {
                string progress = _lobby?.LoadingStatus();
                _connection?.SetStatusMessage(progress);
                _loadingScreen?.SetProgress(1f, progress);
            }
            ts = Accum("lobby", ts);
            SafeSubsystemTick("campaignPvE", () => _campaignPvE?.Update(dt)); ts = Accum("campaignPvE", ts);
            SafeSubsystemTick("localRepair", TickLocalAircraftRepair);
            SafeSubsystemTick("worldSync", () => _world?.Update(dt));        ts = Accum("worldSync", ts);
            SafeSubsystemTick("modApi", Api.TcampApi.Tick);
            SafeSubsystemTick("respawn", () => _respawnManager?.Update());   ts = Accum("respawn", ts);

            var localAircraft = _spawnManager?.LocalAircraft;

            ts = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!LocalAircraftRepairPending && (_world?.CanObserveLocalNativeRadar() ?? true))
                SafeSubsystemTick("radarSync", () => _radarSync?.Update());
            ts = Accum("radarSync", ts);
            LogSessionDiagnostics(localAircraft);
            UpdateAdaptiveNetworkQuality();

            ts = System.Diagnostics.Stopwatch.GetTimestamp();
            SafeSubsystemTick("collisionSync", () => _collisionSync?.Update(localAircraft)); ts = Accum("collisionSync", ts);

            ReportPerfIfDue();
        }

        private readonly Dictionary<string, float> _subsystemErrorLastLog = new Dictionary<string, float>();

        private void SafeSubsystemTick(string name, Action tick)
        {
            try { tick(); }
            catch (Exception ex)
            {
                float now = Time.unscaledTime;
                if (!_subsystemErrorLastLog.TryGetValue(name, out float last) || now - last >= 5f)
                {
                    _subsystemErrorLastLog[name] = now;
                    Log.Error(Tag, $"Subsystem '{name}' update failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        private void ReportPerfIfDue()
        {
            if (Time.unscaledTime - _perfLastReport < PerfReportInterval)
                return;
            float interval = Mathf.Max(Time.unscaledTime - _perfLastReport, 0.001f);
            _perfLastReport = Time.unscaledTime;
            try { ReportPerf(interval); }
            catch (Exception ex) { Log.Warning("PERF", $"report failed: {ex.Message}"); }
            _perfMs.Clear();
            _perfFrames = 0;
            _perfMaxFrameMs = 0f;
            _perfAccumFrameMs = 0f;
        }

        private void ReportPerf(float interval)
        {
            int frames = Math.Max(_perfFrames, 1);
            float avgFrameMs = _perfAccumFrameMs / frames;
            float avgFps = avgFrameMs > 0f ? 1000f / avgFrameMs : 0f;
            float minFps = _perfMaxFrameMs > 0f ? 1000f / _perfMaxFrameMs : 0f;

            double totalMod = 0;
            foreach (var kv in _perfMs) totalMod += kv.Value;
            double modPerFrame = totalMod / frames;

            var sb = new StringBuilder();
            sb.Append($"FPS avg={avgFps:0} min={minFps:0} (worstFrame={_perfMaxFrameMs:0.0}ms, frames={frames}) | ");
            sb.Append($"mod={modPerFrame:0.00}ms/frame ({(avgFrameMs > 0f ? modPerFrame / avgFrameMs * 100.0 : 0):0}% of frame) |");
            foreach (var kv in _perfMs.OrderByDescending(k => k.Value))
                sb.Append($" {kv.Key}={kv.Value / frames:0.00}");
            Log.Info("PERF", sb.ToString());

            // Object counts (expensive FindObjectsByType — only when the deep
            // profiler is armed; DeepProfiler defaults ON, so default-visible
            // diagnostics are unchanged).
            string counts;
            string scanText;
            if (PerfProbe.Enabled)
            {
                long c0 = System.Diagnostics.Stopwatch.GetTimestamp();
                counts = _campaignEntities?.GetDebugObjectCounts() ?? "(no campaign entity mgr)";
                double findMs = (System.Diagnostics.Stopwatch.GetTimestamp() - c0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                scanText = $"{findMs:0.0}ms";
            }
            else
            {
                counts = "(census off: DeepProfiler disabled)";
                scanText = "skipped";
            }
            int remotePeers = _remoteManager?.PeerCount ?? -1;
            long heapBytes = GC.GetTotalMemory(false);
            int gc0 = GC.CollectionCount(0);
            int gc1 = GC.CollectionCount(1);
            int gc2 = GC.CollectionCount(2);
            // Deltas per window are what matter: dGC2 > 0 every window means
            // full collections are stalling frames; heap delta approximates
            // the allocation rate between collections.
            Log.Info("PERF", $"objects: {counts} remotePeers={remotePeers} | scan={scanText} | "
                + $"GC0={gc0}(+{gc0 - _prevGc0}) GC1={gc1}(+{gc1 - _prevGc1}) GC2={gc2}(+{gc2 - _prevGc2}) "
                + $"heap={heapBytes / (1024 * 1024)}MB ({(heapBytes - _prevHeapBytes) / (1024 * 1024):+0;-0;0}MB)");
            _prevGc0 = gc0; _prevGc1 = gc1; _prevGc2 = gc2;
            _prevHeapBytes = heapBytes;

            if (PerfProbe.Enabled)
            {
                Log.Info("PERF", PerfProbe.FormatWindowReport(frames, interval)
                    + " | " + Patches.BulletPerfPatch.CountActiveBullets());
                PerfProbe.ResetWindow();
            }

            // Clients report their own perf to the host so the host log shows every
            // peer's FPS in one place — lets you diagnose a friend's stutter from
            // your own log without collecting theirs.
            if (_activeSession != null && !_activeSession.IsHost && _connection != null)
                SendPerfReport(avgFps, minFps, _perfMaxFrameMs, (float)modPerFrame, (int)(heapBytes / (1024 * 1024)));
        }

        private void SendPerfReport(float avgFps, float minFps, float worstFrameMs, float modMs, int heapMb)
        {
            try
            {
                var buf = new byte[28];
                int o = 0;
                BitConverter.GetBytes(_activeSession.LocalPeerId).CopyTo(buf, o); o += 8;
                BitConverter.GetBytes(avgFps).CopyTo(buf, o); o += 4;
                BitConverter.GetBytes(minFps).CopyTo(buf, o); o += 4;
                BitConverter.GetBytes(worstFrameMs).CopyTo(buf, o); o += 4;
                BitConverter.GetBytes(modMs).CopyTo(buf, o); o += 4;
                BitConverter.GetBytes(heapMb).CopyTo(buf, o);
                var frame = PacketSerializer.Serialize(PacketType.PerfReport, buf);
                _connection.BroadcastUnreliable(frame); // best-effort; a dropped report is harmless
            }
            catch (Exception ex)
            {
                Log.Warning("PERF", $"perf report send failed: {ex.Message}");
            }
        }

        // Host-side: log a client's perf report so all peers' FPS appear in one log.
        private void HandlePerfReportRaw(ulong fromPeerId, byte[] data)
        {
            if (_activeSession == null || !_activeSession.IsHost) return;
            var (_, payload) = PacketSerializer.Deserialize(data);
            if (payload == null || payload.Length < 28) return;

            int o = 0;
            ulong peerId = BitConverter.ToUInt64(payload, o); o += 8;
            float avgFps = BitConverter.ToSingle(payload, o); o += 4;
            float minFps = BitConverter.ToSingle(payload, o); o += 4;
            float worstMs = BitConverter.ToSingle(payload, o); o += 4;
            float modMs = BitConverter.ToSingle(payload, o); o += 4;
            int heapMb = BitConverter.ToInt32(payload, o);

            string name = _activeSession.GetPlayer(peerId)?.PlayerName ?? $"peer {peerId}";
            Log.Info("PERF-PEER", $"{name}: FPS avg={avgFps:0} min={minFps:0} "
                + $"worstFrame={worstMs:0.0}ms mod={modMs:0.00}ms/frame heap={heapMb}MB");
        }

        private bool ShouldSendAircraftState(float deltaTime)
        {
            bool lowBandwidth = ModConfig.LowBandwidthMode?.Value ?? false;
            float configuredRate = ModConfig.StateSendRateHz?.Value ?? DefaultStateSendRateHz;
            float rateHz = Mathf.Min(configuredRate, _adaptiveStateSendRateHz);
            if (lowBandwidth)
                rateHz = Mathf.Min(rateHz, LowBandwidthStateSendRateHz);
            rateHz = Mathf.Clamp(rateHz, MinStateSendRateHz, MaxStateSendRateHz);
            float interval = 1f / rateHz;

            if (_lastStateSendTime <= 0f)
            {
                _stateSendAccumulator = 0f;
                return true;
            }

            _stateSendAccumulator += Mathf.Min(deltaTime, 0.25f);
            if (_stateSendAccumulator < interval)
                return false;

            _stateSendAccumulator %= interval;
            return true;
        }

        private void ProcessUpdaterUi()
        {
            var updates = UpdateHost.Instance;
            if (updates == null || ModProfileRuntime.IsProfileActive) return;
            if (_updaterStatusMessage != updates.Status)
            {
                _updaterStatusMessage = updates.Status;
                _menu?.RefreshIfVisible();
            }
            if (!UIFactory.HasPrefabs || _activeSession != null) return;
            var available = updates.Available;
            if (available != null && _shownUpdate != available)
            {
                _shownUpdate = available;
                string title = available.Action == UpdateAction.CompatibilitySwitch ? "TCAMP COMPATIBILITY SWITCH"
                    : available.Action == UpdateAction.Repair ? "TCAMP REPAIR" : "TCAMP UPDATE AVAILABLE";
                UIFactory.ShowConfirmDialog(title,
                    available.Message + "\n\nInstalled: " + PluginMetadata.Version + "\nSelected: " + available.Package.Version,
                    "DOWNLOAD", "NOT NOW", () => updates.Download(available), updates.DismissAvailable);
                return;
            }
            var stage = updates.Staged;
            if (stage != null && _shownStage != stage)
            {
                _shownStage = stage;
                UIFactory.ShowConfirmDialog("TCAMP UPDATE READY",
                    "TCAMP " + stage.Version + " is verified. Restart to apply it after the game closes. A backup will be kept.",
                    "RESTART NOW", "LATER", updates.Restart,
                    () => updates.SetStatus("Update staged. It will be offered again on your next launch."), destructive: false);
            }
        }

        private void DriveModRejoin()
        {
            if (_modRejoinSession != 0 && _activeSession?.SessionId > 0)
            {
                if (_activeSession.SessionId != _modRejoinSession)
                {
                    _modRejoinSession = 0;
                    _connection.Disconnect();
                    _connection.SetStatusMessage("The original lobby ended. Choose a lobby again; your mod downloads are cached.");
                    return;
                }
                _modRejoinSession = 0;
            }
            if (_modRejoinAttempted || ModProfileRuntime.Rejoin == null || !ModProfileRuntime.LoadComplete || !UIFactory.HasPrefabs) return;
            if (_connection.HasSession) { _modRejoinAttempted = true; return; }
            var intent = ModProfileRuntime.Rejoin;
            if (intent.Transport == "SteamLobby" && !Steamworks.SteamClient.IsValid)
            {
                if (Time.realtimeSinceStartup < 30) return;
                _modRejoinAttempted = true; _connection.SetStatusMessage("Steam is unavailable. Your lobby mods are cached; reconnect when Steam is ready."); return;
            }
            _modRejoinAttempted = true;
            try
            {
                if (string.IsNullOrWhiteSpace(intent.Address) || intent.Session == 0 || intent.Manifest != ModProfileRuntime.Active?.Hash)
                    throw new InvalidOperationException("Saved lobby information is no longer valid.");
                SetNativeMainMenuUIVisible(false);
                if (intent.Transport == "SteamLobby" && intent.SteamLobbyId != 0)
                {
                    if (!(_connection.Transport is SteamP2PTransport steamTransport))
                    {
                        steamTransport = new SteamP2PTransport(_connection.Config);
                        _connection.SetTransport(steamTransport);
                    }
                    steamTransport.PrepareLobbyIdJoin(intent.SteamLobbyId);
                }
                _connection.JoinSession(intent.Address, intent.Port);
                _menu?.ShowLobby();
                _modRejoinSession = intent.Session;
                if (_liveTest?.Enabled == true) _liveSessionStarted = true;
            }
            catch (Exception ex) { _modRejoinSession = 0; _connection.SetStatusMessage("Could not rejoin: " + ex.Message + " Your downloaded mods are cached."); }
        }

        private void DriveLiveTest()
        {
            if (_liveTest == null || !_liveTest.Enabled || Time.time < _liveNextActionTime) return;

            if (_liveTest.AutoStart && !_liveSessionStarted)
            {
                StartLiveSession();
                return;
            }

            if (_activeSession == null || _lobby == null) return;

            var liveLocal = _activeSession.GetLocalPlayer();
            if (liveLocal == null) return;
            if (!_activeSession.IsHost && !liveLocal.IsModsVerified) return;

            if (!_liveDefaultsApplied)
            {
                _liveDefaultsApplied = ApplyLiveTestDefaults();
                if (_liveDefaultsApplied)
                    _liveNextActionTime = Time.time + 0.5f;
                return;
            }

            if (_liveTest.Ready && !_liveReadySet)
            {
                var local = _activeSession.GetLocalPlayer();
                if (local == null) return;

                if (!local.IsReady)
                    _lobby.ToggleReady();

                _liveReadySet = true;
                _liveNextActionTime = Time.time + 0.5f;
                Log.Info("LIVE-TEST", "Local player marked ready");
                return;
            }

            if (_liveTest.StartGame && _activeSession.IsHost && !_liveStartRequested)
            {
                if (_activeSession.StateMachine.CurrentState != GameState.HostingLobby) return;
                if (!RemotePlayersReady()) return;

                _lobby.StartGame();
                _liveStartRequested = true;
                Log.Info("LIVE-TEST", "Requested game start");
            }
        }

        /// <summary>
        /// Live-test helper: periodically toggles the local plane's landing gear so a
        /// 2-instance auto-flight test exercises the gear sync chain end-to-end.
        /// Enabled with --tca-live-gear-cycle=&lt;seconds&gt;.
        /// </summary>
        private void DriveLiveGearCycle()
        {
            if (_liveTest == null || !_liveTest.Enabled || _liveTest.GearCycleSeconds <= 0f)
                return;
            if (_activeSession == null)
                return;

            var player = UniAircraft.Player;
            if (player == null || player.LandingGear == null)
                return;

            if (_liveNextGearToggleTime <= 0f)
            {
                // First toggle one full cycle after entering flight.
                _liveNextGearToggleTime = Time.time + _liveTest.GearCycleSeconds;
                return;
            }

            if (Time.time < _liveNextGearToggleTime)
                return;

            _liveNextGearToggleTime = Time.time + _liveTest.GearCycleSeconds;
            try
            {
                player.LandingGear.ToggleGear();
                Log.Info("LIVE-TEST", $"Toggled local gear -> lowered={player.LandingGear.IsGearLowered}");
            }
            catch (Exception ex)
            {
                Log.Warning("LIVE-TEST", $"Gear toggle failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Live-test helper: alternately locks/unlocks the local radar onto the first
        /// remote clone, so a 2-instance test exercises radar lock + RWR warning sync.
        /// Enabled with --tca-live-lock-cycle=&lt;seconds&gt;.
        /// </summary>
        private void DriveLiveLockCycle()
        {
            if (_liveTest == null || !_liveTest.Enabled || _liveTest.LockCycleSeconds <= 0f)
                return;
            if (_activeSession == null || _remoteManager == null)
                return;

            var player = UniAircraft.Player;
            if (player == null || player.Radar == null)
                return;

            if (_liveNextLockToggleTime <= 0f)
            {
                // First action one full cycle after entering flight.
                _liveNextLockToggleTime = Time.time + _liveTest.LockCycleSeconds;
                return;
            }

            try
            {
                // While engaged, re-assert the lock if the native radar dropped it
                // (target died/respawned). Keeps the victim's RWR warning observable.
                if (_liveLockEngaged && player.Radar.LockedTarget == null)
                    TryLiveLockFirstRemote(player, "re-assert");

                if (Time.time < _liveNextLockToggleTime)
                    return;

                _liveNextLockToggleTime = Time.time + _liveTest.LockCycleSeconds;
                if (_liveLockEngaged)
                {
                    player.Radar.UnlockTarget();
                    _liveLockEngaged = false;
                    Log.Info("LIVE-TEST", "Radar unlocked");
                }
                else
                {
                    TryLiveLockFirstRemote(player, "cycle");
                }
            }
            catch (Exception ex)
            {
                Log.Warning("LIVE-TEST", $"Lock cycle failed: {ex.Message}");
            }
        }

        private void TryLiveLockFirstRemote(UniAircraft player, string reason)
        {
            foreach (var peerId in _remoteManager.GetAllPeerIds())
            {
                var aircraft = _remoteManager.GetAircraft(peerId);
                if (aircraft == null) continue;
                var target = aircraft.GetComponentInChildren<Falcon.Targeting.Target>();
                if (target == null || !target.IsTargetable) continue;

                if (!player.Radar.IsActive)
                    player.Radar.SetActive(true);
                bool locked = player.Radar.LockTarget(target, false);
                _liveLockEngaged = locked;
                Log.Info("LIVE-TEST", $"Radar lock ({reason}) onto peer {peerId} clone: success={locked}");
                break;
            }
        }

        private void StartLiveSession()
        {
            try
            {
                SetNativeMainMenuUIVisible(false);
                ApplyBandwidthPreset(_connection?.Config);

                if (_liveTest.Role == LiveTestRole.Host)
                {
                    string hostName = ModConfig.HostServerName?.Value ?? "TCA Server";
                    _connection.HostSession(hostName, _liveTest.Port);
                    _menu?.ShowLobby();
                    _liveSessionStarted = true;
                    _liveNextActionTime = Time.time + 1f;
                    Log.Info("LIVE-TEST", $"Started host session on port {_liveTest.Port}");
                }
                else if (_liveTest.Role == LiveTestRole.Client)
                {
                    _connection.JoinSession(_liveTest.Address, _liveTest.Port);
                    _menu?.ShowLobby();
                    _liveSessionStarted = true;
                    _liveNextActionTime = Time.time + 1f;
                    Log.Info("LIVE-TEST", $"Started client session to {_liveTest.Address}:{_liveTest.Port}");
                }
                else
                {
                    Log.Warning("LIVE-TEST", "Autostart requested without a host/client role");
                    _liveSessionStarted = true;
                }
            }
            catch (System.Exception ex)
            {
                _liveSessionStarted = true;
                // Autostart hid these buttons before attempting the connection.
                // A failed attempt must leave the player with a usable menu.
                SetNativeMainMenuUIVisible(true);
                Log.Error("LIVE-TEST", $"Autostart failed: {ex}");
            }
        }

        private bool ApplyLiveTestDefaults()
        {
            var local = _activeSession.GetLocalPlayer();
            if (local == null) return false;

            string username = ModConfig.Username?.Value;
            if (!string.IsNullOrWhiteSpace(username))
                local.PlayerName = username;

            if (_activeSession.IsHost && string.IsNullOrWhiteSpace(_activeSession.MapName))
                _lobby.SetMap(MapHelper.GetDefaultMapName());

            if (_activeSession.IsHost && _liveTest.CampaignPvE)
            {
                _lobby.SetGameMode(Core.MultiplayerGameMode.CampaignPvE);
                if (!string.IsNullOrWhiteSpace(_liveTest.CampaignMission))
                {
                    bool matched = false;
                    foreach (var mission in _lobby.GetCampaignMissions())
                    {
                        if (string.Equals(mission.ArenaMissionName, _liveTest.CampaignMission, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(mission.MissionDisplayName, _liveTest.CampaignMission, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(mission.CampaignMissionName, _liveTest.CampaignMission, StringComparison.OrdinalIgnoreCase))
                        {
                            _lobby.SetCampaignMission(mission.Selection);
                            matched = true;
                            break;
                        }
                    }
                    if (matched)
                        Log.Info(Tag, $"[LIVE-TEST] Campaign mission selected: {_liveTest.CampaignMission}");
                    else
                        Log.Warning(Tag, $"[LIVE-TEST] Campaign mission '{_liveTest.CampaignMission}' not found in catalog; using default");
                }
            }

            bool campaignPvE = _activeSession.GameMode == Core.MultiplayerGameMode.CampaignPvE;

            string mapName = _activeSession.MapName ?? MapHelper.GetDefaultMapName();

            if (!campaignPvE && string.IsNullOrWhiteSpace(local.SelectedAircraft))
            {
                string aircraft = ModConfig.LastAircraft?.Value;
                if (string.IsNullOrWhiteSpace(aircraft))
                    aircraft = "AV8B";
                _lobby.SetAircraft(LoadoutHelper.ResolveAvailableAircraft(aircraft));
            }
            else if (!campaignPvE && !LoadoutHelper.IsAircraftAvailable(local.SelectedAircraft))
            {
                _lobby.SetAircraft(local.SelectedAircraft);
            }

            if (!campaignPvE && string.IsNullOrWhiteSpace(local.SelectedLoadout))
            {
                string loadout = ModConfig.LastLoadout?.Value;
                if (string.IsNullOrWhiteSpace(loadout))
                {
                    string aircraft = local.SelectedAircraft ?? ModConfig.LastAircraft?.Value ?? "AV8B";
                    loadout = LoadoutHelper.GetDefaultLoadoutForAircraft(aircraft);
                }
                _lobby.SetLoadout(string.IsNullOrWhiteSpace(loadout) ? "Clean" : loadout);
            }
            else if (!campaignPvE)
            {
                string resolvedLoadout = LoadoutHelper.ResolveLoadoutForAircraft(local.SelectedAircraft, local.SelectedLoadout);
                if (!string.Equals(local.SelectedLoadout, resolvedLoadout, StringComparison.Ordinal))
                    _lobby.SetLoadout(resolvedLoadout);
            }

            if (!campaignPvE
                && (string.IsNullOrWhiteSpace(local.SelectedAirfield)
                || !MapHelper.IsAirfieldOnMap(mapName, local.SelectedAirfield))
            )
            {
                string airfield = ModConfig.LastAirfield?.Value;
                if (string.IsNullOrWhiteSpace(airfield) || !MapHelper.IsAirfieldOnMap(mapName, airfield))
                    airfield = MapHelper.GetDefaultAirfieldName(mapName);
                if (!string.IsNullOrWhiteSpace(airfield))
                    _lobby.SetAirfield(airfield);
            }

            Log.Info("LIVE-TEST",
                $"Defaults applied: player={local.PlayerName}, aircraft={local.SelectedAircraft}, " +
                $"loadout={local.SelectedLoadout}, airfield={local.SelectedAirfield}");
            return true;
        }

        private static void ApplyBandwidthPreset(TransportConfig config)
        {
            if (config == null) return;

            config.LocalBindAddress = ModConfig.LocalBindAddress?.Value ?? "";
            config.ModVersion = PluginMetadata.NetworkVersionFor(Application.version, typeof(UniAircraft).Assembly.ManifestModule.ModuleVersionId);
            bool lowBandwidth = ModConfig.LowBandwidthMode?.Value ?? false;
            if (lowBandwidth)
            {
                config.KeepaliveInterval = 1.0f;
                config.TimeoutSeconds = 20.0f;
                config.ReconnectGraceSeconds = 90.0f;
                config.EndpointRefreshInterval = 3.0f;
                config.RetransmitInterval = 0.35f;
                config.MaxRetransmitAttempts = 180;
                config.MaxReliableRetransmitsPerUpdate = 4;
            }
            else
            {
                config.KeepaliveInterval = 2.0f;
                config.TimeoutSeconds = 10.0f;
                config.ReconnectGraceSeconds = 30.0f;
                config.EndpointRefreshInterval = 5.0f;
                config.RetransmitInterval = 0.25f;
                config.MaxRetransmitAttempts = 120;
                config.MaxReliableRetransmitsPerUpdate = 8;
            }
        }

        private void UpdateAdaptiveNetworkQuality()
        {
            if (_connection == null || _activeSession == null)
                return;
            if (Time.time < _nextNetworkQualityUpdateTime)
                return;

            _nextNetworkQualityUpdateTime = Time.time + 2f;

            var quality = _connection.GetNetworkQuality();
            var reliability = _connection.GetReliabilityStats();
            long retransmitDelta = Math.Max(0L, reliability.ReliableRetransmitted - _lastReliableRetransmits);
            long dropDelta = Math.Max(0L, reliability.ReliableDropped - _lastReliableDrops);
            _lastReliableRetransmits = reliability.ReliableRetransmitted;
            _lastReliableDrops = reliability.ReliableDropped;

            float configuredRate = ModConfig.StateSendRateHz?.Value ?? DefaultStateSendRateHz;
            float baseRate = Mathf.Clamp(configuredRate, MinStateSendRateHz, MaxStateSendRateHz);
            bool lowBandwidth = ModConfig.LowBandwidthMode?.Value ?? false;
            if (lowBandwidth)
                baseRate = Mathf.Min(baseRate, LowBandwidthStateSendRateHz);

            var currentState = _activeSession.StateMachine.CurrentState;
            bool inGameplay = currentState == GameState.InGame
                || currentState == GameState.Spawning
                || currentState == GameState.Respawning;
            if (!inGameplay || _connection.ConnectedPeers.Count == 0)
            {
                // Outside active gameplay (lobby, loading, solo), only 2s keepalives
                // flow. Do not misclassify idle keepalive gaps or scene-load pauses as
                // link degradation — keep the clean base rate ready for match start.
                _adaptiveStateSendRateHz = baseRate;
                _adaptiveRecoveryStreak = 0;
                return;
            }

            float targetRate = baseRate;
            if (!lowBandwidth)
            {
                bool multiPeerHost = _activeSession.IsHost && _connection.ConnectedPeers.Count > 1;
                if (multiPeerHost)
                {
                    // In multi-client lobbies, one laggy Wi-Fi peer must NEVER throttle Host's
                    // pose broadcast rate for healthy peers. Only step down Host's global send
                    // rate when Host's own uplink appears congested across ALL connected peers.
                    bool anyHealthyPeer = false;
                    bool allBadPeers = true;
                    foreach (ulong peerId in _connection.ConnectedPeers)
                    {
                        int peerPending = _connection.GetReliablePendingCount(peerId);
                        float peerRttMs = _connection.GetPeerSmoothedRttMs(peerId);
                        if (peerPending < 5 && (peerRttMs < 0f || peerRttMs < 220f))
                            anyHealthyPeer = true;
                        if (peerPending < 12 && (peerRttMs < 0f || peerRttMs < 450f))
                            allBadPeers = false;
                    }
                    if (!anyHealthyPeer)
                    {
                        if (dropDelta > 0 || allBadPeers)
                            targetRate = Mathf.Min(targetRate, BadQualityStateSendRateHz);
                        else
                            targetRate = Mathf.Min(targetRate, PoorQualityStateSendRateHz);
                    }
                }
                else
                {
                    if (dropDelta > 0 || reliability.PendingCount >= 12 || retransmitDelta >= 16
                        || quality.SmoothedRttMs >= 450f || quality.SecondsSinceLastReceive >= 5.0f)
                    {
                        targetRate = Mathf.Min(targetRate, BadQualityStateSendRateHz);
                    }
                    else if (reliability.PendingCount >= 5 || retransmitDelta >= 6
                        || quality.SmoothedRttMs >= 220f || quality.SecondsSinceLastReceive >= 3.0f)
                    {
                        targetRate = Mathf.Min(targetRate, PoorQualityStateSendRateHz);
                    }
                }
            }

            targetRate = Mathf.Clamp(targetRate, MinStateSendRateHz, MaxStateSendRateHz);
            if (Mathf.Abs(targetRate - _adaptiveStateSendRateHz) < 0.5f)
            {
                _adaptiveRecoveryStreak = 0;
                return;
            }

            if (targetRate > _adaptiveStateSendRateHz)
            {
                // Hysteresis: step down immediately on congestion, but require 2 consecutive
                // clean 2-second windows before stepping back up so WAN send rates stay steady.
                if (++_adaptiveRecoveryStreak < 2)
                    return;
            }
            _adaptiveRecoveryStreak = 0;

            _adaptiveStateSendRateHz = targetRate;
            Log.Info(Tag,
                $"Adaptive send rate -> {_adaptiveStateSendRateHz:0} Hz " +
                $"(rtt={quality.SmoothedRttMs:0}ms, pending={reliability.PendingCount}, " +
                $"retries+{retransmitDelta}, drops+{dropDelta}, route={quality.RouteDescription})");
        }

        private bool RemotePlayersReady()
        {
            bool hasRemote = false;
            foreach (var player in _activeSession.Players.Values)
            {
                if (player.PeerId == _activeSession.LocalPeerId) continue;
                hasRemote = true;
                if (!player.IsReady) return false;
            }
            return hasRemote;
        }

        private void LogSessionDiagnostics(UniAircraft localAircraft)
        {
            if (Time.time - _lastDiagnosticsLogTime < 5f) return;
            _lastDiagnosticsLogTime = Time.time;

            try
            {
                int peerCount = _connection?.ConnectedPeers?.Count ?? 0;
                int pendingReliable = 0;
                if (_connection?.ConnectedPeers != null)
                {
                    foreach (var peerId in _connection.ConnectedPeers)
                        pendingReliable += _connection.GetReliablePendingCount(peerId);
                }

                var state = _activeSession.StateMachine.CurrentState;
                string mapName = Falcon.Game2.GameLogic.Instance?.LoadedMap?.MapName ?? "<none>";
                string flight = Falcon.Game2.FlightGame.Instance != null ? "yes" : "no";
                int remoteCount = _remoteManager?.PeerCount ?? 0;
                Log.Info(Tag,
                    $"MP status: state={state}, peers={peerCount}, reliablePending={pendingReliable}, " +
                    $"map={mapName}, flightGame={flight}, localAircraft={(localAircraft != null ? localAircraft.name : "<none>")}, remotes={remoteCount}");
            }
            catch (System.Exception ex)
            {
                Log.Warning(Tag, $"Diagnostics failed: {ex.Message}");
            }
        }

        private void OnSessionEnded()
        {
            _modRejoinSession = 0;
            TeardownSession();
        }

        private void FixedUpdate()
        {
            SendLocalAircraftState(Time.fixedDeltaTime);
            _world?.FixedUpdate();
        }

        private void SendLocalAircraftState(float deltaTime)
        {
            if (LocalAircraftRepairPending) return;
            if (_activeSession == null || _stateReader == null)
                return;

            var localAircraft = _spawnManager?.LocalAircraft;
            if (localAircraft == null)
                return;

            // Sample and send from the physics tick so packet positions match the
            // cadence at which the native aircraft simulation actually moves.
            if (!ShouldSendAircraftState(deltaTime))
                return;

            var statePacket = _stateReader.ReadState(localAircraft, _activeSession.LocalPeerId, Time.fixedTime);

            // Stationary parked-on-ramp throttle: when completely motionless on wheels
            // with unchanged controls/flags for >= 0.5 s, send at 10 Hz instead of 60 Hz.
            // Any flight, rolling, rotation, control input, or flag edge wakes to full 60 Hz immediately.
            if (ShouldThrottleParkedAircraftSend(localAircraft, in statePacket, Time.fixedTime))
                return;

            _lastStateSendTime = Time.time;
            _lastSentPose = statePacket;
            _lastSentPoseAircraft = localAircraft;
            _hasLastSentPose = true;

            // Gear flag edges are rare and important — log them so sender-side flag
            // corruption (the cause of remote gear cycling on its own) is visible.
            if (statePacket.GearDown != _lastSentGearDown)
            {
                _lastSentGearDown = statePacket.GearDown;
                Log.Info(Tag, $"[STATE-SEND] GearDown flag -> {statePacket.GearDown} " +
                              $"(native={localAircraft.LandingGear?.IsGearLowered.ToString() ?? "<null>"})");
            }

            _world?.SubmitAircraft(statePacket);
        }

        private bool ShouldThrottleParkedAircraftSend(UniAircraft aircraft, in AircraftStatePacket next, float nowFixed)
        {
            if (!_hasLastSentPose || !ReferenceEquals(aircraft, _lastSentPoseAircraft)
                || !next.IsWeightOnWheels || !_lastSentPose.IsWeightOnWheels)
            {
                _parkedIdleSince = -1f;
                return false;
            }
            float speedSq = next.VelX * next.VelX + next.VelY * next.VelY + next.VelZ * next.VelZ;
            float angSq = next.AngVelX * next.AngVelX + next.AngVelY * next.AngVelY + next.AngVelZ * next.AngVelZ;
            double dx = next.PosX - _lastSentPose.PosX;
            double dy = next.PosY - _lastSentPose.PosY;
            double dz = next.PosZ - _lastSentPose.PosZ;
            float rotDot = Math.Abs(next.RotX * _lastSentPose.RotX + next.RotY * _lastSentPose.RotY
                + next.RotZ * _lastSentPose.RotZ + next.RotW * _lastSentPose.RotW);
            bool unchanged = speedSq < 0.0025f && angSq < 0.0001f
                && (dx * dx + dy * dy + dz * dz) < 0.0001
                && rotDot > 0.999999f
                && next.Flags == _lastSentPose.Flags
                && Math.Abs(next.Throttle - _lastSentPose.Throttle) < 0.004f
                && Math.Abs(next.Pitch - _lastSentPose.Pitch) < 0.01f
                && Math.Abs(next.Roll - _lastSentPose.Roll) < 0.01f
                && Math.Abs(next.Yaw - _lastSentPose.Yaw) < 0.01f
                && Math.Abs(next.BrakeState - _lastSentPose.BrakeState) < 0.004f
                && Math.Abs(next.NozzleAngle - _lastSentPose.NozzleAngle) < 0.5f
                && string.Equals(next.AircraftType, _lastSentPose.AircraftType, StringComparison.Ordinal);
            if (!unchanged)
            {
                _parkedIdleSince = -1f;
                return false;
            }
            if (_parkedIdleSince < 0f)
            {
                _parkedIdleSince = nowFixed;
                return false;
            }
            if (nowFixed - _parkedIdleSince < 0.5f)
                return false;
            return (nowFixed - _lastSentPose.Timestamp) < 0.095f;
        }

        private bool _lastSentGearDown = true;
        private bool _hasLastSentPose;
        private UniAircraft _lastSentPoseAircraft;
        private AircraftStatePacket _lastSentPose;
        private float _parkedIdleSince = -1f;

        // ── Session lifecycle ───────────────────────────────────────────

        /// <summary>
        /// Called by ConnectionManager when HostSession() or JoinSession() creates a session.
        /// Wires up ALL game systems. Previous session is torn down first.
        /// </summary>
        public void OnSessionCreated(GameSession session)
        {
            // Tear down previous session if any (host→disconnect→host scenario)
            if (_activeSession != null)
            {
                Log.Warning(Tag, "Tearing down previous session before creating new one");
                TeardownSession();
            }

            _activeSession = session;
            _lastDiagnosticsLogTime = 0f;
            var router = _connection.Router;
            _connection.OnPeerLeft += HandlePeerLeft;
            session.OnStateChanged += HandleSessionStateChanged;

            // Restore host settings from ModConfig
            if (session.IsHost)
            {
                session.SpawnType = (Core.LobbySpawnType)(ModConfig.HostSpawnType?.Value ?? 1);
                session.TimeOfDay = (Core.TimeOfDaySetting)(ModConfig.HostTimeOfDay?.Value ?? 1);
                session.AircraftCollisionsEnabled = ModConfig.HostAircraftCollisions?.Value ?? true;
                session.AllowMidSessionJoin = ModConfig.HostAllowMidSessionJoin?.Value ?? true;
                session.CampaignAllowCustomLoadouts = ModConfig.HostCampaignCustomLoadouts?.Value ?? false;
                session.MaxPlayersTotal = GameSession.ClampMaxPlayersTotal(ModConfig.HostMaxPlayersTotal?.Value ?? 8);
                session.TeamCount = GameSession.ClampTeamCount(ModConfig.HostTeamCount?.Value ?? 2);
                session.GameMode = (Core.MultiplayerGameMode)Mathf.Clamp(
                    ModConfig.HostGameMode?.Value ?? 0,
                    0,
                    2);
                if (session.GameMode == Core.MultiplayerGameMode.CampaignPvE)
                    session.AircraftCollisionsEnabled = true;
                _connection.Config.MaxConnections = Math.Max(0, session.MaxPlayersTotal - 1);
            }
            _presence?.ShowForSession(session);
            _campaignPvE = new CampaignPvEManager(session, _connection, router);
            _campaignEntities = new CampaignEntityStateManager(session, _aircraftSpawner, _originService);
            _campaignPvE.EntityStateManager = _campaignEntities;
            _campaignPvE.OnMissionStarted += HandleCampaignMissionStarted;
            _campaignPvE.OnMissionCompleted += HandleCampaignMissionCompleted;
            _campaignPvE.OnObjectiveCompleted += (objName, isPrimary, display) =>
                _scoreTracker?.RecordObjectiveCompleted(objName, isPrimary, display);
            // Game flow managers
            _lobby = new LobbyManager(session, _connection, router);
            _lobby.OnAllPlayersLoaded += OnAllPlayersLoaded;
            _lobby.OnGameStarting += OnGameStarting;
            _lobby.OnLobbyStateChanged += OnLobbyStateChanged;
            // A host lobby restored into Campaign PvE from config needs a real
            // mission selection to match what the mission dropdown displays.
            if (session.IsHost)
                _lobby.EnsureCampaignDefaultsForRestoredLobby();

            _eventBridge.Subscribe();
            _aircraftSpawner.IsFriendlyPeer = peerId => session.ArePlayersOnSameTeam(session.LocalPeerId, peerId);
            _aircraftSpawner.GetPeerLifeId = peerId => session.GetPlayer(peerId)?.LifeId ?? 0;
            _remoteManager = new RemoteAircraftManager(session, _aircraftSpawner, _originService);
            _stateReader = new LocalAircraftStateReader(_originService);
            _modManifest = new ModManifestCollector(session, _connection, router);
            _modManifest.OnCompatibilityAccepted += HandleModCompatibilityAccepted;
            _modManifest.OnCompatibilityMismatch += HandleModCompatibilityMismatch;
            _modManifest.OnSyncStatus += HandleModSyncStatus;
            _modManifest.OnCompatibilityStateChanged += HandleModCompatibilityStateChanged;

            // Clients' perf reports — host logs them as [PERF-PEER].
            router.Register(PacketType.PerfReport, HandlePerfReportRaw);
            _spawnManager = new SpawnManager(session, _aircraftSpawner, _originService, _eventBridge, _campaignPvE);
            _respawnManager = new RespawnManager(session, _connection, router, _remoteManager);

            // Wire death detection: SpawnManager detects destruction → RespawnManager starts cooldown → UI shows
            _spawnManager.OnPlayerDied += () => _respawnManager?.HandleLocalDeath(null);

            // Wire respawn completion: when respawn is approved, spawn a new aircraft
            _respawnManager.OnPeerRespawned += HandlePeerRespawned;
            _respawnManager.OnCampaignReSortie += HandleCampaignReSortie;
            _scoreTracker = new ScoreTracker(session, router, connection: _connection);
            _scoreTracker.OnKillConfirmed += HandleKillConfirmed;
            _scoreTracker.OnDeathConfirmed += HandleDeathConfirmed;
            _scoreTracker.OnScoresChanged += HandleScoresChanged;

            // Combat sync systems
            _radarSync = new RadarSyncSystem(session, _connection, router, _remoteManager,
                () => _spawnManager?.LocalAircraft, _campaignEntities);
            SamTargetLossPatch.IsHostCampaign = () => session.IsHost && session.IsCampaignPvE;
            _explosionSync = new ExplosionSyncSystem(session, _connection, router, _originService, _remoteManager);
            _collisionSync = new CollisionSyncManager(session, _remoteManager, _originService,
                () => _spawnManager?.LocalAircraft);
            _deathCoordinator = new DeathEventCoordinator(
                session,
                _remoteManager,
                _eventBridge,
                () => _spawnManager?.LocalAircraft,
                GetCurrentLocalLifeId,
                report =>
                {
                    if (session.IsHost && _world?.Active == true) _world.HandleRemoteDeathReport(report);
                    else _scoreTracker.HandleLocalDeathReport(report);
                });
            // Host-authoritative campaign AI/entity kill credit (Campaign PvE).
            _campaignKillTracker = new CampaignKillTracker(
                session,
                _campaignEntities,
                _remoteManager,
                () => _spawnManager?.LocalAircraft,
                _scoreTracker,
                target => _world?.ResolveCampaignAttackerPeer(target) ?? 0,
                (entityId, killerId) => _world?.ResolveCampaignAssists(entityId, killerId));
            _scoreTracker.OnCampaignKillRecorded += HandleCampaignKillRecorded;

            // Wire UI to session-scoped systems
            _menu.SetLobby(_lobby);
            _menu.SetModManifest(_modManifest);
            _scoreboard.Init(session, _scoreTracker);
            _respawnScreen.Init(_respawnManager, _spawnManager, session, _lobby);

            // Death/respawn UI routing: the native map menu (same briefing map as
            // campaign) is the primary death screen in every mode; the legacy
            // RespawnScreen overlay is the fallback when it isn't available.
            _mapRespawnMenu = new UI.MapRespawnMenu(session, _respawnManager, _lobby, HandleMapMenuExit);
            _respawnManager.OnDeathDetected += HandleLocalDeathScreen;
            _respawnManager.OnSpectateOnlyDeath += HandleSpectateScreen;
            _respawnManager.OnRespawnReady += HandleRespawnReadyScreen;
            _respawnManager.OnRespawnDenied += HandleRespawnDenied;
            // Hide the K/D chips + kill feed while a map screen owns the view
            // (dogfight map respawn menu or the campaign briefing map).
            UI.ScoreboardHUD.SuppressHud = () =>
                (_mapRespawnMenu?.IsShowing == true)
                || (_campaignPvE?.AwaitingSortie == true);

            _pendingManifestSend = !session.IsHost;

            // Wire Harmony patch delegates
            // Client-side simulated AI rounds vanish quietly at end of life
            // instead of self-destructing in synchronized max-range airbursts.
            BulletTimeoutPatch.IsClientSimulatedAiSource = t =>
                !session.IsHost && (_campaignEntities?.IsCampaignEntityTarget(t) ?? false);
            SortieEndPatch.IsMultiplayerSession = () => session.StateMachine.CurrentState != GameState.Disconnected;
            SortieEndPatch.IsHost = () => session.IsHost;
            SortieEndPatch.OnRequestReturnToLobby = _ => _lobby?.ReturnToLobby();
            SortieEndPatch.OnRequestLeaveSession = _ => _connection?.Disconnect();
            SortieEndPatch.CanEndSortie = CanEndLocalSortie;
            SortieEndPatch.OnEndSortie = RequestEndLocalSortie;
            SortieEndPatch.OnLoadoutRearmed = HandleLocalLoadoutRearmed;
            SortieEndPatch.CaptureRearmContinuation = CaptureNativeRearmContinuation;
            GamePausePatch.IsMultiplayerSession = () => session.StateMachine.CurrentState != GameState.Disconnected;
            CameraLifecyclePatch.IsMultiplayerSession = () => session.StateMachine.CurrentState != GameState.Disconnected;
            CameraLifecyclePatch.BlockCameraSwitchHotkeys = () =>
                (_mapRespawnMenu?.IsShowing == true)
                || (_campaignPvE?.AwaitingSortie == true)
                || _mpPauseMenuOpen;
            EnvironmentPatch.IsMultiplayerSession = () => session.StateMachine.CurrentState != GameState.Disconnected;
            EnvironmentPatch.GetDeterministicSeed = () => 42;
            // Perf (Phase 2.4): the native FireControl polls this delegate every
            // Update tick per gun-equipped aircraft. The component-tree walks
            // (UniAircraft parent, Target child, RemoteAircraftController) are
            // cached per FireControl instance ID; the remote decision
            // (IsRemoteTarget) stays per-call.
            _fireControlCache.Clear();
            FireControlPatch.IsRemote = fc =>
            {
                if (fc == null) return false;
                var entry = GetFireControlCacheEntry(fc);
                if (_remoteManager != null && entry.Target != null && _remoteManager.IsRemoteTarget(entry.Target))
                    return true;
                // Campaign AI aircraft are host-driven puppets on clients; they carry
                // a RemoteAircraftController, which the host's native AI brain does not.
                return !session.IsHost
                    && entry.Aircraft != null
                    && entry.Controller != null;
            };

            // In co-op the mod owns the shared campaign pilot pool. Suppress the
            // native runtime's per-death pilot decrement + premature mission-fail
            // on EVERY peer (both host and client run a native ArenaMissionRuntime):
            //  - Host: the mod's per-death accounting (HandleCampaignPlayerDeath) is
            //    the single source of truth.
            //  - Client: pilot count comes from host snapshots (ApplySnapshot); the
            //    client's local native runtime must not decrement or raise its own
            //    OnArenaFail between snapshots.
            ArenaMissionRuntimePatch.SuppressNativePilotLoss = () =>
                session.GameMode == Core.MultiplayerGameMode.CampaignPvE
                && (_campaignPvE?.IsActive ?? false);
            ArenaMissionRuntimePatch.IsAttritionAuthority = () => session.IsHost;
            ArenaMissionRuntimePatch.IsRemotePlayerTarget = target => _remoteManager?.IsRemoteTarget(target) == true;

            // Campaign re-sortie gate: respawn allowed while the shared pilot pool lasts.
            _respawnManager.CampaignRespawnAllowed = () => _campaignPvE?.CanRespawn ?? false;

            _world = new NativeWorldReplication(session, _connection, _remoteManager, _campaignEntities,
                _originService, () => _spawnManager?.LocalAircraft, _campaignPvE,
                life => _spawnManager?.GetLocalAircraftForLife(life));
            _spawnManager.ReturningAircraftRecord = () => _world?.GetLocalAircraftRecord();
            _spawnManager.UseCanonicalLossConfirmation = () => _world?.Active == true;
            _world.RebuildLivingLocalAircraft = RequestLocalAircraftRepair;
            _world.LocalRepairPending = () => LocalAircraftRepairPending;
            _world.LocalLoadoutEditing = () => SortieEndPatch.IsRearmOpenFor(_spawnManager?.LocalAircraft);
            WorldCombatPatch.RadarHudReady = CanDrawNativeRadarHud;
            _world.LocalRadarRestore = _radarSync.RestoreLocalWorldRadar;
            _world.Fault += reason => _connection?.FailSession(reason);
            _world.SetScoreTracker(_scoreTracker);
            _lobby.CaptureJoinBaseline = _world.CaptureJoinBaseline;
            _lobby.AcceptJoinBaseline = _world.AcceptJoinBaseline;
            _lobby.JoinBaselineApplied = _world.JoinBaselineApplied;
            _lobby.ValidateMissionEntry = _world.ValidateMissionEntry;
            _lobby.ResetReturningInput = _world.ResetReturningInput;
            _lobby.OnRejoinedDead += () =>
            {
                CloseMultiplayerMenuForGameplay();
                _loadingScreen?.Close(true).Forget(); _loadingScreen = null;
                _respawnManager?.ResumeAfterReconnect();
            };
            _respawnManager.IsLossConfirmed = (peer, life) => !_world.Active || _world.IsLossConfirmed(peer, life);
            _world.RadarState += _radarSync.ApplyWorldRadar;
            _radarSync.UseWorldAuthority(_world.GetAircraftInputStream);
            _world.LocalDamageConfirmed += _deathCoordinator.RememberRemoteDamage;
            _world.LocalAircraftLossConfirmed += life => HandleCanonicalLocalAircraftLoss(session, life);
            _world.AuthoritativeDeath += _scoreTracker.HandleLocalDeathReport;
            _scoreTracker.RemoteDeathReported = _world.HandleRemoteDeathReport;
            _campaignEntities.TargetIdResolver = _world.ResolveTargetId;
            _campaignEntities.TargetResolver = _world.ResolveTarget;
            Api.TcampApi.BindSession(session, _connection, _spawnManager, _remoteManager, _world,
                _scoreTracker, _campaignEntities, _originService, _modManifest);
            Log.Info(Tag, "Session systems wired up");
        }

        // ── FireControl remote-status cache (perf, Phase 2.4) ────────────
        // Caches the GetComponentInParent/GetComponentInChildren walks done by
        // the FireControlPatch delegates, keyed by FireControl instance ID.
        // Self-heals when a cached component is destroyed (Unity fake-null),
        // when a different live FireControl appears behind the same ID, or —
        // on a 1 s retry timer — when a slot that resolved to null earlier
        // (e.g. a RemoteAircraftController attached to a campaign clone after
        // its first FireControl tick) may have appeared since.
        // Cleared on session wiring and teardown alongside the patch delegates.

        private sealed class FireControlCacheEntry
        {
            public Falcon.Vehicles.FireControl FireControl;
            public Falcon.UniversalAircraft.UniAircraft Aircraft;
            public Falcon.Targeting.Target Target;
            public TCAMultiplayer.Sync.RemoteAircraftController Controller;
            public float NextNullSlotRetryTime;
        }

        private const float FireControlNullSlotRetrySeconds = 1f;
        private const int FireControlCacheMaxEntries = 512;
        private readonly Dictionary<int, FireControlCacheEntry> _fireControlCache
            = new Dictionary<int, FireControlCacheEntry>();

        private FireControlCacheEntry GetFireControlCacheEntry(Falcon.Vehicles.FireControl fc)
        {
            int id = fc.GetInstanceID();
            if (_fireControlCache.TryGetValue(id, out var entry))
            {
                if (IsFireControlEntryStale(entry, fc))
                    RefreshFireControlEntry(entry, fc);
                return entry;
            }

            // Safety valve against unbounded growth across long sessions with
            // many spawn/despawn cycles; entries self-rebuild on next tick.
            if (_fireControlCache.Count >= FireControlCacheMaxEntries)
                _fireControlCache.Clear();

            entry = new FireControlCacheEntry();
            RefreshFireControlEntry(entry, fc);
            _fireControlCache[id] = entry;
            return entry;
        }

        private static bool IsFireControlEntryStale(FireControlCacheEntry entry, Falcon.Vehicles.FireControl fc)
        {
            // Different live instance behind the same ID (paranoia vs. ID reuse).
            if (!ReferenceEquals(entry.FireControl, fc))
                return true;
            // A cached component was destroyed (despawn/respawn) — Unity fake-null.
            if (IsDestroyedUnityObject(entry.Aircraft)
                || IsDestroyedUnityObject(entry.Target)
                || IsDestroyedUnityObject(entry.Controller))
                return true;
            // A slot never resolved; retry on a slow timer so late-attached
            // components are still picked up like the old per-call walk did.
            if ((entry.Aircraft is null || entry.Target is null || entry.Controller is null)
                && Time.unscaledTime >= entry.NextNullSlotRetryTime)
                return true;
            return false;
        }

        /// <summary>True only for a Unity object that was destroyed after caching
        /// (managed reference alive, native object gone — the fake-null case).</summary>
        private static bool IsDestroyedUnityObject(UnityEngine.Object obj)
            => !ReferenceEquals(obj, null) && obj == null;

        private static void RefreshFireControlEntry(FireControlCacheEntry entry, Falcon.Vehicles.FireControl fc)
        {
            // Mirrors the original FireControlPatch delegate lookups exactly.
            entry.FireControl = fc;
            entry.Aircraft = fc.GetComponentInParent<Falcon.UniversalAircraft.UniAircraft>();
            entry.Target = entry.Aircraft != null
                ? entry.Aircraft.GetComponentInChildren<Falcon.Targeting.Target>()
                : fc.GetComponentInParent<Falcon.Targeting.Target>();
            entry.Controller = entry.Aircraft != null
                ? entry.Aircraft.GetComponent<TCAMultiplayer.Sync.RemoteAircraftController>()
                : null;
            entry.NextNullSlotRetryTime = Time.unscaledTime + FireControlNullSlotRetrySeconds;
        }

        private void CloseMultiplayerMenuForGameplay()
        {
            _suppressNativeMainMenuRestore = true;
            try
            {
                _menu?.CloseMenu();
            }
            finally
            {
                _suppressNativeMainMenuRestore = false;
            }
        }

        private Falcon.Game2.MainMenu ResolveNativeMainMenu()
        {
            if (_nativeMainMenu != null)
                return _nativeMainMenu;

            _nativeMainMenu = UnityEngine.Object.FindFirstObjectByType<Falcon.Game2.MainMenu>(
                UnityEngine.FindObjectsInactive.Include);
            if (_nativeMainMenu != null)
                Log.Info(Tag, "Captured native MainMenu instance");

            return _nativeMainMenu;
        }

        private void SetNativeMainMenuUIVisible(bool visible)
        {
            var mainMenu = ResolveNativeMainMenu();
            if (mainMenu == null) return;

            mainMenu.ShowMainMenuUI(visible);
        }

        private void SetNativeMainMenuVisible(bool visible)
        {
            var mainMenu = ResolveNativeMainMenu();
            if (mainMenu == null) return;

            mainMenu.ShowMainMenu(visible);
        }

        /// <summary>
        /// When the lobby state changes, update the Steam lobby's map metadata
        /// so the lobby browser always shows the current map.
        /// </summary>
        private void OnLobbyStateChanged()
        {
            if (_activeSession == null || _connection?.Transport == null) return;
            _presence?.ShowForSession(_activeSession);
            if (!_activeSession.IsHost) return;

            // Only the SteamP2PTransport has UpdateLobbyMap; check via type
            if (_connection.Transport is SteamP2PTransport steamTransport)
            {
                steamTransport.UpdateLobbyMap(_activeSession.MapName);
            }
        }

        private async void OnGameStarting(string mapName)
        {
            var ticket = _sceneLoads.Begin();
            var loadingSession = _activeSession;
            var loadingLobby = _lobby;
            var campaign = _campaignPvE;
            var respawnMenu = _mapRespawnMenu;
            uint match = loadingLobby?.MatchId ?? 0;
            LoadingScreen screen = null;
            bool ownsLoad = false, completed = false, publishedScreen = false;
            Func<bool> current = () => ticket.IsCurrent && ReferenceEquals(_activeSession, loadingSession)
                && ReferenceEquals(_lobby, loadingLobby) && loadingLobby?.MatchId == match
                && loadingSession?.StateMachine.CurrentState == GameState.Loading;
            try
            {
                await ticket.Previous;
                if (!current()) return;
                ownsLoad = true;
                await WaitForFlightGameTeardown("before new game start");
                if (!current()) return;
                if (_flightUnloading || IsFlightGameSceneLoaded() || IsFlightGameInstanceAlive() || IsArenaSceneLoaded())
                    throw new InvalidOperationException("The previous flight has not finished unloading");

                Log.Info(Tag, $"Game starting on map: {mapName} (match={match})");
                _presence?.ShowForSession(loadingSession);
                CloseMultiplayerMenuForGameplay();
                SetNativeMainMenuVisible(false);
                _menu?.ShowSessionProgress();
                string resolvedMapName = string.IsNullOrWhiteSpace(mapName) ? MapHelper.GetDefaultMapName() : mapName;
                screen = await LoadMapViaGameLogic(resolvedMapName, current);
                if (!current()) return;
                if (screen == null) throw new InvalidOperationException($"Failed to load multiplayer map '{resolvedMapName}'");
                _loadingScreen = screen;
                publishedScreen = true;

                var loadOp = UnityEngine.SceneManagement.SceneManager.LoadSceneAsync(GameScenes.G2FlightGame,
                    UnityEngine.SceneManagement.LoadSceneMode.Additive);
                while (!loadOp.isDone)
                {
                    if (current() && screen != null) screen.SetProgress(loadOp.progress, "FLIGHT");
                    await UniTask.Yield(); // Always finish the native operation before releasing scene ownership.
                }
                if (!current()) return;
                screen.SetProgress(1f, "FLIGHT");
                var flightScene = UnityEngine.SceneManagement.SceneManager.GetSceneByName(GameScenes.G2FlightGame);
                if (flightScene.IsValid()) UnityEngine.SceneManagement.SceneManager.SetActiveScene(flightScene);
                float deadline = Time.realtimeSinceStartup + 10f;
                while (!IsFlightGameInstanceInScene(flightScene) && Time.realtimeSinceStartup < deadline && current())
                    await UniTask.Yield();
                if (!current()) return;
                if (!IsFlightGameInstanceInScene(flightScene)) throw new InvalidOperationException("FlightGame initialization timed out");
                ApplySessionEnvironment();
                if (loadingSession.IsCampaignPvE)
                {
                    bool arenaReady = await campaign.LoadArenaSceneAndInitialize(screen, current);
                    if (!current()) return;
                    if (!arenaReady) throw new InvalidOperationException("Campaign arena initialization failed");
                    ApplyCampaignTimeOfDay();
                }
                else
                {
                    await respawnMenu.PreloadArenaScene(current);
                    if (!current()) return;
                }
                completed = true;
                loadingLobby.SendLoadingComplete(match);
                Log.Info(Tag, $"FlightGame initialized for match {match}");
            }
            catch (Exception ex)
            {
                Log.Error(Tag, $"Scene loading failed (match={match}, current={current()}): {ex}");
                if (current()) _connection?.FailSession(ex.Message);
            }
            finally
            {
                try
                {
                    if (ownsLoad && !completed)
                    {
                        if (screen != null && (!publishedScreen || ReferenceEquals(_loadingScreen, screen)))
                            screen.Close(true).Forget();
                        if (ReferenceEquals(_loadingScreen, screen)) _loadingScreen = null;
                        campaign?.ResetForLobby();
                        await UnloadFlightGameScene("abandoned match load");
                    }
                }
                catch (Exception ex) { Log.Warning(Tag, $"Abandoned load cleanup failed: {ex.Message}"); }
                finally { ticket.Complete(); }
            }
        }

        private async UniTask<LoadingScreen> LoadMapViaGameLogic(string mapName, Func<bool> isCurrent)
        {
            var gameLogic = Falcon.Game2.GameLogic.Instance;
            if (gameLogic == null)
            {
                Log.Error(Tag, "GameLogic.Instance is null — cannot load multiplayer map");
                return null;
            }

            var mapData = Falcon.GameDataMaps.GetByName(mapName);
            if (mapData == null)
            {
                Log.Error(Tag, $"Unknown map data '{mapName}'");
                return null;
            }

            Log.Info(Tag, $"Loading map data '{mapName}' via GameLogic.LoadMap -> scene '{mapData.SceneName}'");
            var loadMapMethod = typeof(Falcon.Game2.GameLogic).GetMethod("LoadMap", BindingFlags.NonPublic | BindingFlags.Instance);
            if (loadMapMethod == null)
            {
                Log.Error(Tag, "GameLogic.LoadMap method not found");
                return null;
            }

            var taskObj = loadMapMethod.Invoke(gameLogic, new object[] { mapName });
            var loadingScreen = await (UniTask<LoadingScreen>)taskObj;
            if (!isCurrent()) return loadingScreen;

            var loadedMap = gameLogic.LoadedMap;
            if (loadedMap == null || loadedMap.MapName != mapName)
            {
                Log.Error(Tag, $"Map load verification failed: expected '{mapName}', got '{loadedMap?.MapName ?? "<null>"}'");
                loadingScreen?.Close(true).Forget();
                return null;
            }

            Log.Info(Tag, $"Map initialized: {loadedMap.MapName} ({loadedMap.DisplayName}), airfields={loadedMap.Airfields?.Count ?? 0}");
            _world?.CaptureMapIdentityAnchors(mapData.SceneName);
            return loadingScreen;
        }

        private void ApplySessionEnvironment()
        {
            try
            {
                if (_activeSession == null) return;
                var env = Falcon.World.Environment.Instance;
                if (env == null) return;

                env.SetTimeOfDayPreset((Falcon.World.TimeOfDay)(int)_activeSession.TimeOfDay);
                env.Timescale = 0f;
                Log.Info(Tag, $"Environment applied: {_activeSession.TimeOfDay}, timescale=0");
            }
            catch (System.Exception ex)
            {
                Log.Warning(Tag, $"Failed to apply session environment: {ex.Message}");
            }
        }

        // Campaign missions carry their own designed start time (e.g. a dawn raid
        // at 6:00, a dusk strike at 18:30). Native arena uses that precise hour;
        // the mod previously applied only the coarse lobby preset, so every
        // campaign looked like "Morning". Apply the mission's StartTimeHours here,
        // after the arena has loaded. Runs identically on host and client (both
        // load the same mission data), so lighting matches across the session.
        private void ApplyCampaignTimeOfDay()
        {
            try
            {
                var env = Falcon.World.Environment.Instance;
                if (env == null || _campaignPvE == null) return;

                float hours = _campaignPvE.MissionStartTimeHours;
                bool timePasses = _campaignPvE.MissionTimePasses;

                // Clients: use the host's current time from CampaignMissionStartPacket
                // if available, so the briefing screen shows the same time as the host
                // instead of the mission's designed start time (which the host has already
                // advanced from). Prevents a jarring jump when the first snapshot arrives.
                if (!_activeSession.IsHost && timePasses)
                {
                    float hostCurrentTime = _campaignPvE.GetType()
                        .GetField("_hostCurrentTimeSeconds", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                        ?.GetValue(_campaignPvE) as float? ?? 0f;

                    if (hostCurrentTime > 0f)
                    {
                        env.SetTimeOfDaySeconds(hostCurrentTime);
                        env.Timescale = 0f;  // Don't advance until briefing closes
                        Log.Info(Tag, $"Campaign time-of-day applied from host: {hostCurrentTime:F1}s (timePasses={timePasses}, timescale=0)");
                        return;
                    }
                }

                // Host or client without host time: use mission start time
                env.SetTimeOfDayHours(hours);
                env.Timescale = (_activeSession?.IsHost == true && timePasses) ? 48f : 0f;
                Log.Info(Tag, $"Campaign time-of-day applied: {hours:0.0}h (timePasses={timePasses}, timescale={env.Timescale})");
            }
            catch (System.Exception ex)
            {
                Log.Warning(Tag, $"Failed to apply campaign time-of-day: {ex.Message}");
            }
        }

        private void OnAllPlayersLoaded()
        {
            CloseMultiplayerMenuForGameplay();
            if (_activeSession?.RestoreAircraftOnJoin == true)
            { SpawnLocalPlayerIntoFlight(); return; }
            // Campaign PvE shows the native Arena briefing menu (map, objectives,
            // loadout, START SORTIE) and defers the spawn until the player presses
            // START SORTIE — matching native single-player. Other modes spawn now.
            if (_activeSession?.GameMode == Core.MultiplayerGameMode.CampaignPvE && _campaignPvE != null)
            {
                Log.Info(Tag, "All players loaded — showing campaign briefing menu (sortie deferred)");
                _loadingScreen?.Close(true).Forget();
                _loadingScreen = null;
                _campaignPvE.ShowBriefingMenu(SpawnLocalPlayerIntoFlight, CampaignLoadoutCallback(), HandleCampaignExitToMenu);
                _presence?.ShowCampaignBriefing(_activeSession);
                return;
            }

            SpawnLocalPlayerIntoFlight();
        }

        private void HandleCanonicalLocalAircraftLoss(GameSession session, uint life)
        {
            CompleteCanonicalLocalAircraftLoss(_activeSession, session, life, endedLife =>
            {
                _loadingScreen?.Close(true).Forget();
                _loadingScreen = null;
                _spawnManager?.ConfirmLocalAircraftLoss(endedLife);
            }, () => _respawnManager?.HandleLocalDeath(null));
        }

        internal static void CompleteCanonicalLocalAircraftLoss(GameSession activeSession, GameSession session,
            uint life, Action<uint> cleanup, Action resumeDeath)
        {
            var local = session?.GetLocalPlayer();
            if (session == null || life == 0 || !ReferenceEquals(session, activeSession) || session.StateMachine.CurrentState != GameState.InGame
                || local == null || local.LifeId != life || local.IsAlive || !local.IsAwaitingRespawn) return;
            cleanup?.Invoke(life);
            // Native destruction may already have notified SpawnManager while
            // Spawning, when RespawnManager could not transition. A repeated
            // cleanup is accepted but emits no event; finish that deferred flow.
            if (session.StateMachine.CurrentState == GameState.InGame && local.LifeId == life
                && !local.IsAlive && local.IsAwaitingRespawn) resumeDeath?.Invoke();
        }

        // Used before and after every restore yield, before attaching controls and
        // before entering flight. A terminal actor may already be marked applied:
        // restoration must recheck the life rather than wait for another adapter call.
        internal static bool ContinueLocalAircraftSpawn(GameSession activeSession, GameSession spawningSession,
            WorldScope spawningScope, uint spawningLife, Action<uint> localLoss)
        {
            if (spawningSession == null || !ReferenceEquals(activeSession, spawningSession)
                || !spawningScope.IsValid || !spawningScope.Equals(new WorldScope(spawningSession.SessionId, spawningSession.MatchId))
                || spawningLife == 0 || spawningSession.GetLocalPlayer()?.LifeId != spawningLife
                || spawningSession.StateMachine.CurrentState != GameState.Spawning) return false;
            if (spawningSession.IsCurrentLiveLife(spawningSession.LocalPeerId, spawningLife)) return true;
            var local = spawningSession.GetLocalPlayer();
            if (!local.IsAlive && local.IsAwaitingRespawn)
            {
                spawningSession.RestoreAircraftOnJoin = false;
                // The existing cleanup/respawn route starts in InGame. Enter that
                // phase only to finish the ended life, without attaching controls,
                // unblocking input, reporting a death or granting another life.
                if (spawningSession.StateMachine.TryTransition(GameState.InGame)) localLoss?.Invoke(spawningLife);
            }
            return false;
        }

        private async void SpawnLocalPlayerIntoFlight()
        {
            var spawningSession = _activeSession;
            var spawningWorld = _world;
            var spawningScope = new WorldScope(spawningSession?.SessionId ?? 0, spawningSession?.MatchId ?? 0);
            uint spawningLife = spawningSession?.GetLocalPlayer()?.LifeId ?? 0;
            Action<uint> localLoss = life => HandleCanonicalLocalAircraftLoss(spawningSession, life);
            if (!ContinueLocalAircraftSpawn(_activeSession, spawningSession, spawningScope, spawningLife, localLoss)) return;
            Log.Info(Tag, "Spawning local aircraft");
            var aircraft = _spawnManager?.SpawnLocalPlayer();
            if (aircraft == null)
            {
                if (!ContinueLocalAircraftSpawn(_activeSession, spawningSession, spawningScope, spawningLife, localLoss)) return;
                HandleLocalSpawnFailure("Failed to spawn local aircraft");
                return;
            }
            if (spawningSession?.RestoreAircraftOnJoin == true)
            {
                bool posed = spawningWorld?.RestoreLocalAircraftPose() == true;
                float restoreDeadline = Time.realtimeSinceStartup + 15;
                while (posed && ContinueLocalAircraftSpawn(_activeSession, spawningSession, spawningScope, spawningLife, localLoss)
                    && !spawningWorld.EnsureLocalAircraftRestored() && Time.realtimeSinceStartup < restoreDeadline)
                    await UniTask.Yield();
                if (!ContinueLocalAircraftSpawn(_activeSession, spawningSession, spawningScope, spawningLife, localLoss)) return;
                if (!posed || !spawningWorld.EnsureLocalAircraftRestored())
                { HandleLocalSpawnFailure("Could not restore your aircraft. Reconnect to try again."); return; }
                spawningSession.RestoreAircraftOnJoin = false;
            }
            if (!ContinueLocalAircraftSpawn(_activeSession, spawningSession, spawningScope, spawningLife, localLoss)) return;
            _sortieStartTime = Time.time;
            _sortieCampaignKills.Clear();

            // CRITICAL: Tell FlightGame this is the player's aircraft.
            // Without this, the game stays in spectator/free camera mode.
            var flightGame = Falcon.Game2.FlightGame.Instance;
            if (flightGame == null)
            {
                HandleLocalSpawnFailure("FlightGame.Instance is null — cannot attach player to aircraft");
                return;
            }

            // Exit Photo Mode and reset latched flight input BEFORE attaching
            // the new ownship: native SetNewOwnship -> SwitchToCockpit silently
            // no-ops while IsPhotoModeActive is true, and stale IsEjecting /
            // IsInputBlockedFromCamera flags must not carry into the new sortie.
            CameraLifecyclePatch.EnsurePhotoModeStopped();
            ResetPlayerFlightInput(flightGame);
            PlayerCameraSetup.PrepareViewable(aircraft);
            flightGame.SetNewPlayerAircraft(aircraft);
            Log.Info(Tag, "FlightGame.SetNewPlayerAircraft — camera + controls attached");

            // Initialize flight state that StartFlight() normally provides
            // We bypass StartFlight() (it's private and runs an async game loop)
            // but we need its critical side effects:
            bool isCampaignPvE = _activeSession?.GameMode == Core.MultiplayerGameMode.CampaignPvE;

            // 1. CRITICAL: Set FloatingOrigin reference so origin shifts happen
            // Without this, player at 31km from origin → float precision loss → cockpit jitter
            if (flightGame.FloatingOrigin != null)
            {
                flightGame.FloatingOrigin.ReferenceObject = aircraft.transform;
                Log.Info(Tag, "FloatingOrigin.ReferenceObject set to player aircraft");
            }

            // 2. Set native flight mode for the multiplayer scenario.
            // Mode has private setter — minimal reflection justified for critical correctness
            try
            {
                // Standard reflection fails for private setters in Unity Mono.
                // Use Harmony's Traverse which is purpose-built for this.
                var flightType = isCampaignPvE
                    ? Falcon.Game2.FlightGame.FlightType.Arena
                    : Falcon.Game2.FlightGame.FlightType.Freeflight;
                HarmonyLib.Traverse.Create(flightGame).Property("Mode").SetValue(flightType);
                Log.Info(Tag, $"FlightGame.Mode set to {flightType} (verify: {flightGame.Mode})");
            }
            catch (System.Exception ex)
            {
                Log.Warning(Tag, $"Failed to set FlightGame.Mode: {ex.Message}");
            }

            // 3. Set IsMissionInProgress so game systems function correctly
            try
            {
                var missionProp = typeof(Falcon.Game2.FlightGame).GetProperty("IsMissionInProgress",
                    BindingFlags.Public | BindingFlags.Instance);
                missionProp?.SetValue(flightGame, true);
                Log.Info(Tag, "FlightGame.IsMissionInProgress set to true");
            }
            catch (System.Exception ex)
            {
                Log.Warning(Tag, $"Failed to set IsMissionInProgress: {ex.Message}");
            }

            // 4. Ensure weapon input is not blocked
            if (!ContinueLocalAircraftSpawn(_activeSession, spawningSession, spawningScope, spawningLife, localLoss)) return;
            if (flightGame.PlayerInput != null)
            {
                flightGame.PlayerInput.IsInputBlockedFromGame = false;
                Log.Info(Tag, "PlayerInput.IsInputBlockedFromGame set to false");
            }

            // 4b. Register the pause-menu keys (native StartFlight does
            // this, but we bypass it). Esc opens the native pause menu;
            // GamePausePatch keeps the simulation running underneath.
            RegisterPauseMenuInput();

            // 5. Initialize flight state that StartFlight() normally provides
            // We bypass StartFlight() (private + runs async loop) but need its side effects
            try
            {
                // Hide the in-world strategic-target labels/icons during the
                // sortie, exactly like native StartFlight does. Leaving them on
                // (the old behavior) drew every base's name + supply + building +
                // vehicle-group text across the cockpit — an unreadable, laggy
                // mess. The clean HUD nav markers still come from
                // GameHUD.StartFlight below; the full map labels are re-shown on
                // the briefing map (CampaignPvEManager.ShowBriefingMenu).
                var setIconsMethod = typeof(Falcon.Game2.FlightGame).GetMethod("SetArenaIconsVisible",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                setIconsMethod?.Invoke(flightGame, new object[] { false, true });

                // Tell HUD whether native Arena objective/attrition panels should run.
                var gameHud = Falcon.Game2.UI.HUD.GameHUD.Instance;
                if (gameHud != null)
                {
                    gameHud.StartFlight(isCampaignPvE);
                    Log.Info(Tag, $"GameHUD.StartFlight({isCampaignPvE}) called");
                }
            }
            catch (System.Exception ex)
            {
                Log.Warning(Tag, $"Failed to init flight state: {ex.Message}");
            }

            _loadingScreen?.Close(true).Forget();
            _loadingScreen = null;

            if (!ContinueLocalAircraftSpawn(_activeSession, spawningSession, spawningScope, spawningLife, localLoss)) return;
            spawningSession.StateMachine.TryTransition(GameState.InGame);
            _presence?.ShowInGame(_activeSession, aircraft?.Data?.Name);

            // Lock the cursor for flight (native StartFlight callers do this —
            // see QuickMissionGame.RunQuickMission — but we bypass that path).
            // Locked auto-hides the pointer; visible stays true so menus that
            // only set LockState=None (the native pattern) show the cursor.
            TinyCursor.LockState = CursorLockMode.Locked;
            Cursor.visible = true;

            Log.Info(Tag, $"Local player spawned: {aircraft.name}");
        }

        private void HandleLocalSpawnFailure(string reason)
        {
            Log.Error(Tag, reason);
            _loadingScreen?.Close(true).Forget();
            _loadingScreen = null;

            if (_activeSession?.IsHost == true)
            {
                _lobby?.ReturnToLobby();
            }
            else
            {
                _connection?.Disconnect();
            }
        }

        /// <summary>
        /// Reacts to session state transitions. The lobby return path
        /// (host Esc → "Return To Lobby", or the LobbyReturnToLobby packet on
        /// clients) only flips the state machine — the flight teardown lives
        /// here so both host and clients leave the flight the same way.
        /// </summary>
        private void HandleSessionStateChanged(GameState oldState, GameState newState)
        {
            if (newState == GameState.ReturningToLobby || newState == GameState.Disconnected)
                _sceneLoads.Invalidate();
            _world?.OnStateChanged(newState);
            _presence?.ShowForSession(_activeSession);

            bool leftGameplay = oldState == GameState.CatchingUp || oldState == GameState.Loading
                || oldState == GameState.Spawning
                || oldState == GameState.InGame
                || oldState == GameState.Respawning;

            if (newState == GameState.ReturningToLobby
                || (leftGameplay && (newState == GameState.HostingLobby || newState == GameState.ClientLobby)))
            {
                CleanupFlightForLobbyReturn();
            }
        }

        /// <summary>
        /// Tear down the flight portion of the session while keeping the
        /// session itself alive: despawn aircraft, unload the FlightGame
        /// scene (map stays as lobby background, like TeardownSession), and
        /// bring the lobby UI back with an unlocked cursor.
        /// </summary>
        private void CleanupFlightForLobbyReturn()
        {
            Log.Info(Tag, "Returning to lobby — tearing down flight");

            UnregisterPauseMenuInput();
            _respawnScreen?.HideForSessionEnd();
            _mapRespawnMenu?.CleanupForLobbyReturn();

            // Hide the campaign briefing menu and unload the arena scene so it
            // isn't left stacked under the lobby UI.
            if (_activeSession?.GameMode == Core.MultiplayerGameMode.CampaignPvE)
                _campaignPvE?.ResetForLobby();

            _spawnManager?.CleanupForLobbyReturn();
            _radarSync?.ResetForLobbyReturn();
            _remoteManager?.RemoveAllPeers();
            _deathCoordinator?.MarkLocalRespawned();
            _localAircraftRepair = null;
            _adaptiveStateSendRateHz = DefaultStateSendRateHz;
            _originService?.Reset();

            // Reset the game's static FloatingOrigin.TotalOffset so the next match
            // doesn't inherit accumulated offset from the previous one
            try
            {
                HarmonyLib.Traverse.Create(typeof(Falcon.World.FloatingOrigin))
                    .Property("TotalOffset")
                    .SetValue(Vector3.zero);
            }
            catch (System.Exception ex)
            {
                Log.Warning(Tag, $"Failed to reset FloatingOrigin.TotalOffset: {ex.Message}");
            }

            try
            {
                var flightGame = Falcon.Game2.FlightGame.Instance;
                if (flightGame != null)
                {
                    // Same flight-state cleanup as TeardownSession: prevent
                    // NREs in FixedUpdate while the scene unloads underneath
                    if (flightGame.FloatingOrigin != null)
                        flightGame.FloatingOrigin.ReferenceObject = null;

                    try
                    {
                        var missionProp = typeof(Falcon.Game2.FlightGame).GetProperty("IsMissionInProgress",
                            BindingFlags.Public | BindingFlags.Instance);
                        missionProp?.SetValue(flightGame, false);
                    }
                    catch { }
                }
            }
            catch (System.Exception ex)
            {
                Log.Warning(Tag, $"Flight state cleanup error on lobby return: {ex.Message}");
            }

            try
            {
                _loadingScreen?.Close(true).Forget();
                _loadingScreen = null;

                UnloadFlightGameScene("lobby return").Forget();
            }
            catch (System.Exception ex)
            {
                Log.Warning(Tag, $"FlightGame unload error on lobby return: {ex.Message}");
            }

            // Restore the native main menu cameras (hidden by OnGameStarting)
            // so the lobby has its 3D background again, but keep the native
            // menu buttons hidden underneath the multiplayer lobby UI.
            SetNativeMainMenuVisible(true);
            SetNativeMainMenuUIVisible(false);

            // Back to the lobby UI with a usable cursor
            TinyCursor.LockState = CursorLockMode.None;
            Cursor.visible = true;
            _menu?.ShowLobby();
            _presence?.ShowForSession(_activeSession);
        }

        // Campaign death with pilots remaining: return to the native Arena
        // briefing menu (map + objectives + loadout) and re-sortie via the normal
        // respawn networking when the player presses START SORTIE.
        private void HandleCampaignReSortie()
        {
            if (_campaignPvE == null)
                return;
            _campaignPvE.ShowBriefingMenu(() => _respawnManager?.RequestRespawn(), CampaignLoadoutCallback(), HandleCampaignExitToMenu);
            _presence?.ShowCampaignBriefing(_activeSession);
        }

        // MAIN MENU button on the briefing screen: leave the match. The host
        // returns everyone to the lobby; a client disconnects to its own menu.
        private void HandleCampaignExitToMenu()
        {
            // Tear down the briefing menu + arena up front so it never lingers
            // under the lobby UI, regardless of the state-machine teardown path.
            _campaignPvE?.ResetForLobby();

            if (_activeSession?.IsHost == true)
                _lobby?.ReturnToLobby();
            else
                _connection?.Disconnect();
        }

        // ── Death / respawn screen routing ───────────────────────────
        // The native map menu is the death screen in every mode; the legacy
        // RespawnScreen overlay only appears when the arena menu is unavailable.

        private void HandleLocalDeathScreen()
        {
            CameraLifecyclePatch.EnsurePhotoModeStopped();
            if (_mapRespawnMenu != null && _mapRespawnMenu.TryShow())
                return;
            _respawnScreen?.Show();
        }

        private void HandleRespawnReadyScreen()
        {
            if (_mapRespawnMenu?.NotifyRespawnReady() == true)
                return;
            _respawnScreen?.EnableRespawnButton();
        }

        // Campaign death with no pilots left: spectate on the briefing map
        // (sorties disabled) instead of the custom spectate overlay.
        private void HandleSpectateScreen()
        {
            if (_activeSession?.GameMode == Core.MultiplayerGameMode.CampaignPvE
                && _campaignPvE != null
                && _campaignPvE.IsActive)
            {
                _campaignPvE.ShowBriefingMenu(
                    () => _respawnManager?.RequestRespawn(),
                    CampaignLoadoutCallback(),
                    HandleCampaignExitToMenu);
                return;
            }
            _respawnScreen?.ShowSpectateOnly();
        }

        // Host rejected our respawn request (pilot pool raced to zero, stale
        // request, etc.). Surface the reason and put a usable screen back up —
        // the requester had already dismissed its death screen.
        private void HandleRespawnDenied(string reason)
        {
            // A denial for a stale/duplicate request can trail an approved
            // respawn; if we're already flying (or back in the lobby), drop it.
            if (_activeSession?.StateMachine.CurrentState != GameState.Respawning)
                return;

            Log.Warning(Tag, $"Respawn denied by host: {reason}");
            try
            {
                Falcon.Game2.UI.FlightMessages2.AddMessage(
                    "Respawn denied: " + reason,
                    Falcon.Game2.UI.FlightMessageType.Mission,
                    Falcon.Game2.UI.FlightMessageSound.None,
                    10f);
            }
            catch { }

            if (_activeSession?.GameMode == Core.MultiplayerGameMode.CampaignPvE
                && _campaignPvE != null
                && _campaignPvE.IsActive)
            {
                // Back to the briefing map; the sortie button reflects the
                // (synced) pilot pool and respawn policy.
                HandleCampaignReSortie();
                return;
            }

            HandleLocalDeathScreen();
            HandleRespawnReadyScreen();
        }

        // Exit confirmed from the dogfight map menu — same action as the pause
        // menu's finish button: host returns everyone to the lobby, a client
        // disconnects only themselves.
        private void HandleMapMenuExit()
        {
            _mapRespawnMenu?.Hide();
            if (_activeSession?.IsHost == true)
                _lobby?.ReturnToLobby();
            else
                _connection?.Disconnect();
        }

        // ── End Sortie (voluntary) ───────────────────────────────────
        // Native: from flight you can end the current sortie -> see results ->
        // return to the arena map to re-arm and re-launch (the pilot is NOT
        // lost). In MP this is per-player: only the local sortie ends; the match
        // keeps running for everyone else. Triggered by the "End Sortie" button
        // injected into the pause menu (SortieEndPatch).

        private bool CanEndLocalSortie()
        {
            return _activeSession != null
                && _activeSession.IsCampaignPvE
                && _activeSession.StateMachine.CurrentState == GameState.InGame
                && _spawnManager?.LocalAircraft != null;
        }

        private void RequestEndLocalSortie()
        {
            if (_endingSortie || !CanEndLocalSortie()) return;
            EndLocalSortie().Forget();
        }

        private async UniTaskVoid EndLocalSortie()
        {
            if (_endingSortie) return;
            _endingSortie = true;
            try
            {
                if (!CanEndLocalSortie()) return;

                ulong localPeer = _activeSession.LocalPeerId;
                Log.Info(Tag, "End Sortie — ending local sortie, returning to briefing map");

                // 1. Tell every other peer to remove our clone from the sky (a
                //    clean despawn has no explosion to drive removal automatically).
                BroadcastEndSortie(localPeer);

                // 2. Build results from the live aircraft BEFORE despawning.
                var results = BuildSortieResults();

                // 3. Clean despawn: no death event, no pilot cost, no score.
                _spawnManager?.DespawnLocalPlayer();

                // 4. Look at the map instead of an empty cockpit; free the cursor.
                _campaignPvE?.SwitchToMapView();
                TinyCursor.LockState = CursorLockMode.None;

                // 5. End this life (awaiting respawn) so the briefing's START
                //    SORTIE re-sortie is accepted by the host.
                _activeSession.StateMachine.TryTransition(GameState.Respawning);
                _activeSession.EndPlayerLife(localPeer);
                _deathCoordinator?.MarkLocalRespawned();

                // 6. Native results screen, then the briefing map (re-arm/re-fly).
                //    The results screen is user-dismissed, so the session may have
                //    been torn down while we awaited — re-check before continuing.
                await ShowSortieResults(results);
                if (_activeSession == null || _campaignPvE == null)
                {
                    Log.Info(Tag, "Session ended while sortie results were open; skipping re-sortie");
                    return;
                }
                HandleCampaignReSortie();
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"End Sortie failed: {ex.Message}; falling back to briefing menu");
                try { HandleCampaignReSortie(); } catch { }
            }
            finally
            {
                _endingSortie = false;
            }
        }

        private async UniTask ShowSortieResults(Falcon.Game2.Arena2.ArenaFlightResults results)
        {
            try
            {
                var resultsScreen = Falcon.Game2.Arena2.ArenaGame.Instance?.ResultsScreen;
                if (resultsScreen == null || results == null) return;
                await resultsScreen.ShowArenaFlightResults(results);
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to show sortie results: {ex.Message}");
            }
        }

        // Build a native ArenaFlightResults from what the mod reliably knows:
        // sortie time, local aircraft status, the campaign pilot/ticket pool,
        // and the local player's credited campaign kills this sortie (fed into
        // the native per-sortie kill log). FlightResults seeds its own kill-log
        // keys, so the native results screen never NREs.
        private Falcon.Game2.Arena2.ArenaFlightResults BuildSortieResults()
        {
            try
            {
                var runtime = _campaignPvE?.Runtime;
                int ticketsBlue = runtime?.TicketsBlue ?? 0;
                int ticketsRed = runtime?.TicketsRed ?? 0;
                int pilots = _campaignPvE?.PilotsAvailable ?? 0;

                var flight = new Falcon.Game2.FlightResults
                {
                    SecondsElapsed = Mathf.Max(0f, Time.time - _sortieStartTime),
                    IsPlayerKilled = false,
                    IsAircraftLost = false
                };
                var local = _spawnManager?.LocalAircraft;
                if (local != null && local.Damage != null)
                    flight.IsAircraftDamaged = local.Damage.HitPointsNormalized < 0.95f;

                // Local player's credited campaign kills → native kill log.
                // TargetTypeCode round-trips the native TargetType (kept as a
                // byte in CampaignKillEvent so ScoreTracker stays engine-free).
                foreach (var kill in _sortieCampaignKills)
                {
                    flight.AddDestroyedTarget(
                        string.IsNullOrEmpty(kill.VictimName) ? "Ground target" : kill.VictimName,
                        (Falcon.Targeting.TargetType)kill.TargetTypeCode,
                        Falcon.Game2.FlightResults.KillLogOwner.Player);
                }

                var results = new Falcon.Game2.Arena2.ArenaFlightResults(ticketsBlue, ticketsRed)
                {
                    Flight = flight
                };
                results.EndMission(pilots, ticketsBlue, ticketsRed,
                    new System.Collections.Generic.List<string>(),
                    new System.Collections.Generic.List<string>());
                return results;
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to build sortie results: {ex.Message}");
                return null;
            }
        }

        private void BroadcastEndSortie(ulong peerId)
        {
            // The host's world ends the life and retires the aircraft for every peer.
            if (_world?.Active == true) _world.SubmitEndSortie();
        }

        // Loadout callback for the briefing LOADOUT button — only when custom
        // loadouts are enabled (otherwise the native rearm dialog stays).
        private Action CampaignLoadoutCallback()
        {
            return (_activeSession?.CampaignAllowCustomLoadouts ?? false)
                ? OpenCampaignBriefingLoadout
                : (Action)null;
        }

        // Opens the mod's full aircraft+loadout selector from the briefing menu and
        // applies the choice to the local player's selection (used on next sortie).
        private void OpenCampaignBriefingLoadout()
        {
            var local = _activeSession?.GetLocalPlayer();
            string curAircraft = local?.SelectedAircraft ?? ModConfig.LastAircraft?.Value ?? "AV8B";
            string curLoadout = local?.SelectedLoadout ?? ModConfig.LastLoadout?.Value ?? "Clean";

            var names = LoadoutHelper.GetAircraftNames();
            if (names == null || names.Count == 0)
            {
                Log.Warning(Tag, "No aircraft available for campaign briefing loadout selector");
                return;
            }

            curAircraft = LoadoutHelper.ResolveAvailableAircraft(curAircraft, "AV8B");
            curLoadout = LoadoutHelper.ResolveLoadoutForAircraft(curAircraft, curLoadout);

            UIFactory.ShowNativeLoadoutSelector(curAircraft, names, curLoadout, "",
                (aircraft, loadout, ammoBelt) =>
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
                    _campaignPvE?.RefreshBriefingSelection();
                });
        }

        private void HandlePeerRespawned(ulong peerId, string aircraftType)
        {
            _scoreTracker?.MarkPlayerRespawned(peerId);

            // A respawn replaces the peer's clone: purge radar/lock state tied to
            // the previous life so stale pending locks can't reapply to the new one.
            if (_activeSession != null && peerId != _activeSession.LocalPeerId)
                _radarSync?.HandlePeerDeath(peerId);

            // Only handle local player respawns here; remote respawns handled by RespawnManager
            if (_activeSession == null || peerId != _activeSession.LocalPeerId) return;

            _deathCoordinator?.MarkLocalRespawned();

            Log.Info(Tag, $"Local respawn triggered — spawning new aircraft");

            var aircraft = _spawnManager?.SpawnLocalPlayer();
            if (aircraft == null)
            {
                HandleLocalSpawnFailure("Failed to respawn local aircraft!");
                return;
            }
            _sortieStartTime = Time.time;
            _sortieCampaignKills.Clear();

            var flightGame = Falcon.Game2.FlightGame.Instance;
            if (flightGame != null)
            {
                // Exit Photo Mode and clear latched eject/camera input BEFORE
                // SetNewPlayerAircraft so native SetNewOwnship -> SwitchToCockpit
                // always succeeds and the respawned aircraft never immediately
                // re-ejects or stays stuck with blocked controls.
                CameraLifecyclePatch.EnsurePhotoModeStopped();
                ResetPlayerFlightInput(flightGame);
                PlayerCameraSetup.PrepareViewable(aircraft);
                flightGame.SetNewPlayerAircraft(aircraft);
                Log.Info(Tag, "Re-attached camera and controls after respawn");

                // Re-set floating origin reference for the new aircraft
                if (flightGame.FloatingOrigin != null)
                {
                    flightGame.FloatingOrigin.ReferenceObject = aircraft.transform;
                }

                // Ensure input is not blocked
                if (flightGame.PlayerInput != null)
                {
                    flightGame.PlayerInput.IsInputBlockedFromGame = false;
                }

                bool isCampaignPvE = _activeSession?.GameMode == Core.MultiplayerGameMode.CampaignPvE;
                try
                {
                    var flightType = isCampaignPvE
                        ? Falcon.Game2.FlightGame.FlightType.Arena
                        : Falcon.Game2.FlightGame.FlightType.Freeflight;
                    HarmonyLib.Traverse.Create(flightGame).Property("Mode").SetValue(flightType);
                    // Death cleared IsMissionInProgress; restore it (the initial
                    // spawn does this too) so HUD panels and game systems run for
                    // the respawned aircraft — otherwise the HUD is bugged after a
                    // respawn.
                    typeof(Falcon.Game2.FlightGame)
                        .GetProperty("IsMissionInProgress", BindingFlags.Public | BindingFlags.Instance)
                        ?.SetValue(flightGame, true);
                    var setIconsMethod = typeof(Falcon.Game2.FlightGame).GetMethod("SetArenaIconsVisible",
                        BindingFlags.NonPublic | BindingFlags.Instance);
                    // Hide the in-world strategic map overlay in the cockpit (false),
                    // matching the initial spawn. Passing isCampaignPvE here showed
                    // the map HUD over the flight HUD after every respawn. The full
                    // map labels are re-shown on the briefing screen, not in flight.
                    setIconsMethod?.Invoke(flightGame, new object[] { false, true });
                    Falcon.Game2.UI.HUD.GameHUD.Instance?.StartFlight(isCampaignPvE);
                    Log.Info(Tag, $"GameHUD.StartFlight({isCampaignPvE}) called (respawn)");
                }
                catch (System.Exception ex)
                {
                    Log.Warning(Tag, $"Failed to reapply respawn flight mode: {ex.Message}");
                }
            }

            // Back in flight — re-lock both TinyCursor (game wrapper) and Cursor (Unity hardware)
            TinyCursor.LockState = CursorLockMode.Locked;
            Cursor.visible = true;
            Cursor.lockState = CursorLockMode.Locked;
            _presence?.ShowInGame(_activeSession, aircraft?.Data?.Name ?? aircraftType);
        }

        /// <summary>
        /// Reset the persistent PlayerInput state to fresh-spawn defaults, the
        /// same way native StartFlight()/SpawnPlayerAtAirfield() do. Clears the
        /// latched FlightInput.IsEjecting flag plus stale throttle/flaps/brakes
        /// from the previous life.
        /// </summary>
        private void ResetPlayerFlightInput(Falcon.Game2.FlightGame flightGame)
        {
            var playerInput = flightGame?.PlayerInput;
            if (playerInput == null) return;

            bool isAirStart = _activeSession?.EffectiveSpawnType == Core.LobbySpawnType.InAir;

            // Clears eject press/hold latches and resets FlightInput/WeaponInput
            playerInput.Reset();
            playerInput.IsInputBlockedFromCamera = false;

            var freshInput = new Falcon.Controls.FlightInput(isEngineOn: true);
            freshInput.Throttle = isAirStart ? 0.8f : 0f;
            freshInput.AreFlapsRequested = !isAirStart;
            playerInput.FlightInput = freshInput;

            Log.Info(Tag, $"PlayerInput reset (airStart={isAirStart}) — eject latch cleared");
        }

        // ── Multiplayer pause menu (Esc) ────────────────────────────────────

        /// <summary>
        /// Register Esc/menu keys to open the native pause menu during a
        /// multiplayer flight. Mirrors the registration that the bypassed
        /// native StartFlight() would normally perform (actions 57 OpenMenu
        /// and 126 EscapeMenu).
        /// </summary>
        private void RegisterPauseMenuInput()
        {
            UnregisterPauseMenuInput();
            _pauseMenuInput = new Falcon.RewiredInputActionList();
            _pauseMenuInput.RegisterButtonJustPressed(_ => TryOpenPauseMenu(), 57);
            _pauseMenuInput.RegisterButtonJustPressed(_ => TryOpenPauseMenu(), 126);
            Log.Info(Tag, "Pause menu input registered (Esc)");
        }

        private void UnregisterPauseMenuInput()
        {
            _pauseMenuInput?.UnregisterAllActions();
            _pauseMenuInput = null;
            _mpPauseMenuOpen = false;
        }

        private static bool IsFlightGameSceneLoaded()
        {
            var flightScene = UnityEngine.SceneManagement.SceneManager.GetSceneByName(GameScenes.G2FlightGame);
            return flightScene.IsValid() && flightScene.isLoaded;
        }

        private static bool IsFlightGameInstanceAlive()
        {
            return Falcon.Game2.FlightGame.Instance != null;
        }

        private static bool IsArenaSceneLoaded()
        {
            var scene = UnityEngine.SceneManagement.SceneManager.GetSceneByName(GameScenes.G2Arena);
            return scene.IsValid() && scene.isLoaded;
        }

        private static bool IsFlightGameInstanceInScene(UnityEngine.SceneManagement.Scene scene)
        {
            var flightGame = Falcon.Game2.FlightGame.Instance;
            return flightGame != null
                && scene.IsValid()
                && flightGame.gameObject.scene == scene;
        }

        private async UniTask WaitForFlightGameTeardown(string reason, float timeoutSeconds = 10f)
        {
            float deadline = Time.realtimeSinceStartup + timeoutSeconds;

            while ((_flightUnloading || IsFlightGameSceneLoaded() || IsFlightGameInstanceAlive() || IsArenaSceneLoaded())
                && Time.realtimeSinceStartup < deadline)
            {
                await UniTask.Yield();
            }

            if (_flightUnloading || IsFlightGameSceneLoaded() || IsFlightGameInstanceAlive() || IsArenaSceneLoaded())
            {
                Log.Warning(Tag,
                    $"Timed out waiting for FlightGame teardown ({reason}); " +
                    $"sceneLoaded={IsFlightGameSceneLoaded()}, instanceAlive={IsFlightGameInstanceAlive()}");
            }
        }

        private async UniTask UnloadFlightGameScene(string reason)
        {
            if (_flightUnloading)
            {
                await WaitForFlightGameTeardown(reason);
                return;
            }
            _flightUnloading = true;
            try
            {
                foreach (string sceneName in new[] { GameScenes.G2Arena, GameScenes.G2FlightGame })
                {
                    var scene = UnityEngine.SceneManagement.SceneManager.GetSceneByName(sceneName);
                    if (!scene.IsValid() || !scene.isLoaded) continue;
                    Log.Info(Tag, $"Unloading {sceneName} scene ({reason})");
                    var unloadOp = UnityEngine.SceneManagement.SceneManager.UnloadSceneAsync(scene);
                    while (unloadOp != null && !unloadOp.isDone) await UniTask.Yield();
                }
            }
            catch (Exception ex) { Log.Warning(Tag, $"FlightGame unload error ({reason}): {ex.Message}"); }
            finally { _flightUnloading = false; }
            await WaitForFlightGameTeardown(reason);
        }

        private void TryOpenPauseMenu()
        {
            if (_mpPauseMenuOpen) return;

            // Do not open the flight pause menu (or Photo Mode) on top of the
            // Map Respawn / Campaign Briefing menu, which already owns Esc and
            // its own exit confirmation button.
            if (_mapRespawnMenu?.IsShowing == true || _campaignPvE?.AwaitingSortie == true) return;

            var state = _activeSession?.StateMachine.CurrentState;
            if (state != GameState.InGame && state != GameState.Respawning) return;

            var flightGame = Falcon.Game2.FlightGame.Instance;
            if (flightGame == null || flightGame.PauseMenu == null) return;

            ShowMultiplayerPauseMenu(flightGame).Forget();
        }

        /// <summary>
        /// Open the native pause menu without pausing the simulation
        /// (GamePausePatch suppresses the time freeze). SortieEndPatch routes
        /// the finish button: host → return-to-lobby broadcast for everyone,
        /// client → disconnect self.
        /// </summary>
        private async UniTaskVoid ShowMultiplayerPauseMenu(Falcon.Game2.FlightGame flightGame)
        {
            _mpPauseMenuOpen = true;
            try
            {
                if (flightGame.PlayerInput != null)
                    flightGame.PlayerInput.IsInputBlockedFromGame = true;
                TinyCursor.LockState = CursorLockMode.None;

                string exitText = _activeSession?.IsHost == true ? "Return To Lobby" : "Leave Session";
                var result = await flightGame.PauseMenu.ShowPauseMenu(exitText, true);

                if (result == Falcon.Game2.UI.PauseMenu.Result.PhotoMode)
                    flightGame.Cameras?.StartPhotoMode();

                if (flightGame.PlayerInput != null)
                    flightGame.PlayerInput.IsInputBlockedFromGame = false;

                // Only re-lock the cursor in normal flight; the respawn screen
                // and lobby UI manage the cursor themselves.
                if (_activeSession?.StateMachine.CurrentState == GameState.InGame)
                    TinyCursor.LockState = CursorLockMode.Locked;
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Pause menu failed: {ex.Message}");
                var fg = Falcon.Game2.FlightGame.Instance;
                if (fg != null && fg.PlayerInput != null)
                    fg.PlayerInput.IsInputBlockedFromGame = false;
            }
            finally
            {
                _mpPauseMenuOpen = false;
            }
        }

        private void HandleKillConfirmed(KillConfirmPacket packet)
        {
            if (_activeSession == null) return;
            // The validated current-life host score can be the only terminal
            // signal when retirement overtakes every local actor/damage record.
            if (!_activeSession.IsHost && packet.VictimId == _activeSession.LocalPeerId)
                HandleCanonicalLocalAircraftLoss(_activeSession, packet.DeathSequence);
            // Dead peer: drop their remote radar, stale pending locks, and
            // warn-throttle state until their next respawn.
            if (packet.VictimId != _activeSession.LocalPeerId)
                _radarSync?.HandlePeerDeath(packet.VictimId);

            HandleCampaignPlayerDeath(packet.VictimId, packet.DeathSequence);
        }

        private void HandleDeathConfirmed(AircraftDestroyedPacket packet)
        {
            if (_activeSession == null) return;
            if (!_activeSession.IsHost && packet.VictimId == _activeSession.LocalPeerId)
                HandleCanonicalLocalAircraftLoss(_activeSession, packet.DeathSequence);
            if (packet.VictimId != _activeSession.LocalPeerId)
                _radarSync?.HandlePeerDeath(packet.VictimId);

            // Native ejection: the aircraft is lost but the pilot survives —
            // the shared campaign pilot pool is NOT consumed (kills never carry
            // the ejected reason, so only this uncredited-death path checks it).
            // The last flyer ejecting with an empty pool still ends the mission.
            if (DeathReportPacket.IsEjectionReason(packet.Reason))
            {
                CheckCampaignMissionFailure();
                return;
            }

            HandleCampaignPlayerDeath(packet.VictimId, packet.DeathSequence);
        }

        // A campaign AI/entity kill was credited (host: native destruction;
        // client: host's ScoreEvent broadcast). Collect only the LOCAL player's
        // kills — they feed the native per-sortie kill log on the results
        // screen (see BuildSortieResults). Cleared on each local spawn.
        private void HandleCampaignKillRecorded(CampaignKillEvent kill)
        {
            if (_activeSession == null || kill.KillerId != _activeSession.LocalPeerId)
                return;
            _sortieCampaignKills.Add(kill);
        }

        private void HandleCampaignMissionStarted()
        {
            if (_activeSession?.GameMode != Core.MultiplayerGameMode.CampaignPvE)
                return;

            _campaignKillTracker?.Reset();
            _scoreTracker?.ResetCampaignKillDedupe();
            _consumedCampaignDeaths.Clear();
        }

        // One (victim, life) pair per death already consumed from the campaign
        // pilot pool. A single death surfaces first as an uncredited death and
        // then, if a kill credit arrives late, as a credited kill — both raise
        // events, so we must consume the pilot only once. Cleared on teardown.
        private readonly System.Collections.Generic.HashSet<(ulong, uint)> _consumedCampaignDeaths
            = new System.Collections.Generic.HashSet<(ulong, uint)>();

        /// <summary>
        /// Host-side, one call per confirmed player death (credited or not):
        /// consume a pilot from the shared campaign pool, then fail the mission
        /// only once the pool is exhausted and no player is still alive. While
        /// pilots remain, dead players re-sortie instead of ending the mission.
        /// Deduped per (victim, life) so a death that is later credited as a kill
        /// doesn't drain the shared pool twice.
        /// </summary>
        private void HandleCampaignPlayerDeath(ulong victimId, uint deathSequence)
        {
            if (_activeSession == null
                || !_activeSession.IsHost
                || _activeSession.GameMode != Core.MultiplayerGameMode.CampaignPvE
                || _campaignPvE == null)
            {
                return;
            }

            // Consume the pilot only once per death identity (see _consumedCampaignDeaths).
            if (victimId != 0 && !_consumedCampaignDeaths.Add((victimId, deathSequence)))
            {
                Log.Debug(Tag, $"Skipping duplicate campaign death for victim {victimId} life={deathSequence}");
                return;
            }

            _campaignPvE.NotifyAuthoritativePlayerDeath();
            CheckCampaignMissionFailure();
        }

        private void CheckCampaignMissionFailure()
        {
            if (_activeSession == null || !_activeSession.IsHost
                || _activeSession.GameMode != Core.MultiplayerGameMode.CampaignPvE || _campaignPvE == null) return;
            if (_campaignPvE.PilotsAvailable <= 0 && AreAllCampaignPlayersDead())
                _campaignPvE.FailMissionFromAllPlayersDead();
        }

        private void HandleCampaignMissionCompleted(bool success)
        {
            if (_activeSession?.GameMode != Core.MultiplayerGameMode.CampaignPvE)
                return;

            if (success && _activeSession.IsHost)
                _scoreTracker?.RecordMissionVictory();

            if (!success)
            {
                // Mission-failed on the briefing map: failed banner + host RETRY;
                // legacy overlay only if the native menu is unavailable.
                bool shown = _campaignPvE?.ShowMissionFailedBriefing(
                    _activeSession?.IsHost == true ? () => _lobby?.RetryCampaignMission() : (Action)null,
                    CampaignLoadoutCallback(),
                    HandleCampaignExitToMenu) ?? false;
                if (!shown)
                    _respawnScreen?.ShowCampaignMissionFailed();
            }
        }

        private bool AreAllCampaignPlayersDead()
        {
            if (_activeSession == null || _activeSession.PlayerCount == 0)
                return false;

            foreach (var player in _activeSession.Players.Values)
            {
                if (player.IsAlive && !player.IsAwaitingRespawn)
                    return false;
            }

            return true;
        }

        private uint GetCurrentLocalLifeId()
        {
            var session = _activeSession;
            var player = session?.GetLocalPlayer();
            if (session == null || player == null)
                return 0;

            return player.LifeId;
        }

        private Func<bool> CaptureNativeRearmContinuation(UniAircraft aircraft)
        {
            var session = _activeSession;
            var world = _world;
            var spawner = _spawnManager;
            ulong sessionId = session?.SessionId ?? 0;
            uint match = session?.MatchId ?? 0, life = session?.GetLocalPlayer()?.LifeId ?? 0;
            return () => session != null && world != null && life != 0
                && ReferenceEquals(_activeSession, session) && session.SessionId == sessionId && session.MatchId == match
                && ReferenceEquals(_world, world) && world.Active && ReferenceEquals(_spawnManager, spawner)
                && session.StateMachine.CurrentState == GameState.InGame
                && session.IsCurrentLiveLife(session.LocalPeerId, life) && !LocalAircraftRepairPending
                && !ReferenceEquals(aircraft, null) && aircraft != null && ReferenceEquals(spawner?.LocalAircraft, aircraft);
        }

        private bool CanDrawNativeRadarHud()
        {
            if (_world?.Active != true) return true;
            if (LocalAircraftRepairPending) return false;
            var aircraft = UniAircraft.Player;
            // Preserve the native empty-player clearing path. A present player
            // needs its own live sensor and fire control before these reads.
            return aircraft == null || (aircraft.Radar != null && aircraft.Target != null
                && ReferenceEquals(aircraft.Radar.OwnTarget, aircraft.Target) && aircraft.FireControl != null);
        }

        // Local player completed a runway rearm (SortieEndPatch.OnLoadoutRearmed;
        // only fired for real rearms). The host's world validates the loadout and
        // publishes the new epoch to every peer.
        private void HandleLocalLoadoutRearmed(string loadoutName)
        {
            if (_world?.Active == true) _world.SubmitRearm(loadoutName);
        }

        private void HandlePeerLeft(ulong peerId)
        {
            _modManifest?.CleanupPeer(peerId);
            _radarSync?.CleanupPeerRadar(peerId);
            // Reserved pilots keep their authoritative aircraft (and its vulnerability)
            // until they reconnect or their reservation expires.
            if (_activeSession?.IsHost != true || _activeSession.GetPlayer(peerId) == null)
                _remoteManager?.RemovePeer(peerId);
            Log.Info(Tag, $"Cleaned up disconnected peer {peerId}");
            _presence?.ShowForSession(_activeSession);
        }

        private void HandleScoresChanged()
        {
            _presence?.ShowForSession(_activeSession);
        }

        private void HandleModCompatibilityAccepted()
        {
            if (_activeSession?.IsHost == true)
                return;

            var local = _activeSession?.GetLocalPlayer();
            if (local != null)
                local.IsModsVerified = true;

            Log.Info(Tag, "Mod compatibility accepted by host");
            _connection?.SetStatusMessage("Mods verified");
            _lobby?.AnnounceLocalPlayer();
        }

        private void HandleModCompatibilityMismatch(ModManifestCollector.ModMismatchInfo info)
        {
            string reason = info?.Reason ?? "Mod files mismatch";
            Log.Warning(Tag, $"Mod compatibility rejected by host: {reason}");
            _connection?.SetStatusMessage("Mod mismatch - sync or cancel");
        }

        private void HandleModSyncStatus(string message)
        {
            if (!string.IsNullOrWhiteSpace(message))
            {
                Log.Info(Tag, message);
                _connection?.SetStatusMessage(message);
            }
        }

        private void HandleModCompatibilityStateChanged()
        {
            _lobby?.PublishLobbyState();
            _menu?.RefreshIfVisible();
        }

        /// <summary>
        /// Tear down all session-scoped systems. Called on disconnect or before creating a new session.
        /// </summary>
        private void TeardownSession()
        {
            if (_tearingDown) return;  // Prevent re-entrant teardown
            _sceneLoads.Invalidate();
            _tearingDown = true;
            try
            {
            if (_connection != null)
            {
                _connection.OnPeerLeft -= HandlePeerLeft;
                _connection.Router.Unregister(PacketType.PerfReport, HandlePerfReportRaw);
            }

            if (_activeSession != null)
                _activeSession.OnStateChanged -= HandleSessionStateChanged;

            // Clean up flight state to prevent freeze when returning to menu
            try
            {
                var flightGame = Falcon.Game2.FlightGame.Instance;
                if (flightGame != null)
                {
                    // Null out FloatingOrigin.ReferenceObject to prevent NRE in FixedUpdate
                    if (flightGame.FloatingOrigin != null)
                        flightGame.FloatingOrigin.ReferenceObject = null;

                    // Reset IsMissionInProgress
                    try
                    {
                        var missionProp = typeof(Falcon.Game2.FlightGame).GetProperty("IsMissionInProgress",
                            BindingFlags.Public | BindingFlags.Instance);
                        missionProp?.SetValue(flightGame, false);
                    }
                    catch { }
                }
            }
            catch (System.Exception ex)
            {
                Log.Warning(Tag, $"Flight state cleanup error: {ex.Message}");
            }

            // Combat sync
            if (_campaignPvE != null)
            {
                _campaignPvE.OnMissionStarted -= HandleCampaignMissionStarted;
                _campaignPvE.OnMissionCompleted -= HandleCampaignMissionCompleted;
            }
            _localAircraftRepair = null;
            _adaptiveStateSendRateHz = DefaultStateSendRateHz;
            _world?.Dispose(); _world = null;
            _campaignPvE?.Dispose(); _campaignPvE = null;
            _campaignEntities?.Dispose(); _campaignEntities = null;
            _collisionSync?.Dispose(); _collisionSync = null;
            _explosionSync?.Dispose(); _explosionSync = null;
            _campaignKillTracker?.Dispose(); _campaignKillTracker = null;
            _deathCoordinator?.Dispose(); _deathCoordinator = null;
            _radarSync?.Dispose(); _radarSync = null;

            // Game flow
            if (_modManifest != null)
            {
                _modManifest.OnCompatibilityAccepted -= HandleModCompatibilityAccepted;
                _modManifest.OnCompatibilityMismatch -= HandleModCompatibilityMismatch;
                _modManifest.OnSyncStatus -= HandleModSyncStatus;
                _modManifest.OnCompatibilityStateChanged -= HandleModCompatibilityStateChanged;
                _modManifest.Dispose();
                _modManifest = null;
            }
            _pendingManifestSend = false;
            if (_aircraftSpawner != null)
                _aircraftSpawner.IsFriendlyPeer = null;
            if (_scoreTracker != null)
            {
                _scoreTracker.OnKillConfirmed -= HandleKillConfirmed;
                _scoreTracker.OnDeathConfirmed -= HandleDeathConfirmed;
                _scoreTracker.OnScoresChanged -= HandleScoresChanged;
                _scoreTracker.OnCampaignKillRecorded -= HandleCampaignKillRecorded;
            }
            _scoreboard?.Init(null, null);
            _scoreTracker?.Dispose(); _scoreTracker = null;
            _consumedCampaignDeaths.Clear();
            _sortieCampaignKills.Clear();
            // Unsubscribe respawn handler before disposing managers
            if (_respawnManager != null)
            {
                _respawnManager.OnPeerRespawned -= HandlePeerRespawned;
                _respawnManager.OnCampaignReSortie -= HandleCampaignReSortie;
                _respawnManager.OnDeathDetected -= HandleLocalDeathScreen;
                _respawnManager.OnSpectateOnlyDeath -= HandleSpectateScreen;
                _respawnManager.OnRespawnReady -= HandleRespawnReadyScreen;
                _respawnManager.OnRespawnDenied -= HandleRespawnDenied;
            }

            UI.ScoreboardHUD.SuppressHud = null;
            _mapRespawnMenu?.Dispose(); _mapRespawnMenu = null;
            _respawnManager?.Dispose(); _respawnManager = null;
            _spawnManager?.Dispose(); _spawnManager = null;
            if (_lobby != null)
            {
                _lobby.OnAllPlayersLoaded -= OnAllPlayersLoaded;
                _lobby.OnGameStarting -= OnGameStarting;
                _lobby.OnLobbyStateChanged -= OnLobbyStateChanged;
                _lobby.Dispose();
                _lobby = null;
            }
            _remoteManager?.Dispose(); _remoteManager = null;
            _stateReader = null;
            _originService?.Reset();

            try
            {
                HarmonyLib.Traverse.Create(typeof(Falcon.World.FloatingOrigin))
                    .Property("TotalOffset")
                    .SetValue(Vector3.zero);
            }
            catch (System.Exception ex)
            {
                Log.Warning(Tag, $"Failed to reset FloatingOrigin.TotalOffset: {ex.Message}");
            }

            // Clear UI references to disposed systems and prevent stale lobby UI after host loss.
            Api.TcampApi.UnbindSession();
            if (_aircraftSpawner != null) _aircraftSpawner.GetPeerLifeId = null;
            _menu?.HandleSessionEnded();
            _respawnScreen?.HideForSessionEnd();

            // Clear Harmony delegates
            SamTargetLossPatch.IsHostCampaign = null;
            BulletTimeoutPatch.IsClientSimulatedAiSource = null;
            DamagePatch.NetworkDamageDepth = 0;
            SortieEndPatch.IsMultiplayerSession = null;
            SortieEndPatch.IsHost = null;
            SortieEndPatch.OnRequestReturnToLobby = null;
            SortieEndPatch.OnRequestLeaveSession = null;
            SortieEndPatch.CanEndSortie = null;
            SortieEndPatch.OnEndSortie = null;
            SortieEndPatch.OnLoadoutRearmed = null;
            SortieEndPatch.CaptureRearmContinuation = null;
            WorldCombatPatch.RadarHudReady = null;
            ArenaMissionRuntimePatch.SuppressNativePilotLoss = null;
            ArenaMissionRuntimePatch.IsAttritionAuthority = null;
            ArenaMissionRuntimePatch.IsRemotePlayerTarget = null;
            GamePausePatch.IsMultiplayerSession = null;
            CameraLifecyclePatch.IsMultiplayerSession = null;
            CameraLifecyclePatch.BlockCameraSwitchHotkeys = null;
            UnregisterPauseMenuInput();
            EnvironmentPatch.IsMultiplayerSession = null;
            EnvironmentPatch.GetDeterministicSeed = null;
            FireControlPatch.IsRemote = null;
            _fireControlCache.Clear();
            ArenaMissionRuntimePatch.SuppressNativePilotLoss = null;

            _activeSession = null;
            _presence?.RestoreMainMenu();
            Log.Info(Tag, "Session torn down");

            // Restore native main menu when returning from game
            SetNativeMainMenuVisible(true);
            if (_menu?.IsVisible == true)
                SetNativeMainMenuUIVisible(false);

            // Back in menus — unlock the cursor and clear any stale hidden state
            // (a death/respawn cycle may have left it locked or invisible)
            TinyCursor.LockState = CursorLockMode.None;
            Cursor.visible = true;

            // Unload FlightGame and map scenes that were loaded additively
            try
            {
                _loadingScreen?.Close(true).Forget();
                _loadingScreen = null;

                if (IsFlightGameSceneLoaded() || IsArenaSceneLoaded())
                {
                    UnloadFlightGameScene("session teardown").Forget();
                }

                var gameLogic = Falcon.Game2.GameLogic.Instance;
                if (gameLogic != null && gameLogic.LoadedMap != null)
                {
                    // Leave the active map scene loaded for the native main-menu cameras. The next
                    // multiplayer start calls GameLogic.LoadMap, which unloads/replaces it correctly.
                    Log.Info(Tag, $"Keeping map scene loaded for menu background: {gameLogic.LoadedMap.MapName}");
                }
            }
            catch (System.Exception ex)
            {
                Log.Warning(Tag, $"Scene unload error: {ex.Message}");
            }
            }
            finally
            {
                _tearingDown = false;
            }
        }

        // ── Shutdown ────────────────────────────────────────────────────

        private void RefreshModVersionConfig()
        {
            if (_connection?.Config == null) return;
            _connection.Config.ModVersion = PluginMetadata.NetworkVersionFor(
                Application.version,
                typeof(UniAircraft).Assembly.ManifestModule.ModuleVersionId);
        }

        public void Shutdown()
        {
            TeardownSession();

            _eventBridge?.Dispose();
            _aircraftSpawner?.Dispose();
            _originService?.Dispose();
            MainMenuPatch.OnMultiplayerClicked = null;
            if (UpdateHost.Instance != null) UpdateHost.Instance.CanPrompt = null;
            if (_connection != null)
            {
                _connection.OnSessionCreated -= OnSessionCreated;
                _connection.OnSessionEnded -= OnSessionEnded;
                _connection.OnConnectionFailed -= OnConnectionFailed;
            }
            Api.ModHandshakeRegistry.Changed -= RefreshModVersionConfig;
            // Dispose the active transport (may differ from the original if SetTransport was called)
            var activeTransport = _connection?.Transport;
            _connection?.Dispose();
            if (activeTransport != null && activeTransport != _transport)
                activeTransport.Dispose();
            _transport?.Dispose();

            Log.Info(Tag, "All systems shut down");
        }

        private void OnDestroy()
        {
            Shutdown();
        }

        internal enum LiveTestRole { None, Host, Client }

        internal sealed class LiveTestOptions
        {
            public bool Enabled;
            public bool AutoStart;
            public bool Ready;
            public bool StartGame;
            public bool CampaignPvE;
            public string CampaignMission = "";
            public LiveTestRole Role = LiveTestRole.None;
            public TransportType? TransportOverride;
            public string Address = "127.0.0.1";
            public int Port = 7777;
            public float StartDelaySeconds = 2f;
            // When > 0, toggles the local plane's landing gear every N seconds in
            // flight, so a 2-instance test exercises the gear sync chain end-to-end.
            public float GearCycleSeconds;
            // When > 0, alternately locks/unlocks the local radar onto the first remote
            // clone every N seconds, so a 2-instance test exercises the radar lock /
            // RWR threat warning sync chain end-to-end.
            public float LockCycleSeconds;

            internal TransportType ResolveTransport(TransportType configured, string rejoinTransport = null)
            {
                // A managed Mod Sync restart must retain its approved session's
                // transport. Otherwise an explicit launcher choice wins without
                // rewriting the player's saved preference.
                if (rejoinTransport != null)
                    return rejoinTransport == "SteamLobby" ? TransportType.SteamLobby : TransportType.DirectIP;
                return TransportOverride ?? configured;
            }

            public static LiveTestOptions FromCommandLine(string[] arguments = null)
            {
                var options = new LiveTestOptions();
                foreach (var arg in arguments ?? System.Environment.GetCommandLineArgs())
                {
                    if (!arg.StartsWith("--tca-live", System.StringComparison.OrdinalIgnoreCase))
                        continue;

                    options.Enabled = true;
                    if (EqualsArg(arg, "--tca-live-autostart"))
                        options.AutoStart = true;
                    else if (EqualsArg(arg, "--tca-live-ready"))
                        options.Ready = true;
                    else if (EqualsArg(arg, "--tca-live-start-game"))
                        options.StartGame = true;
                    else if (EqualsArg(arg, "--tca-live-campaign-pve"))
                        options.CampaignPvE = true;
                    else if (TryGetValue(arg, "--tca-live-transport", out var transport))
                    {
                        if (transport.Equals("DirectIP", StringComparison.OrdinalIgnoreCase)) options.TransportOverride = TransportType.DirectIP;
                        else if (transport.Equals("SteamLobby", StringComparison.OrdinalIgnoreCase)) options.TransportOverride = TransportType.SteamLobby;
                        else throw new ArgumentException("Live-test transport must be DirectIP or SteamLobby.");
                    }
                    else if (TryGetValue(arg, "--tca-live-campaign-mission", out var campaignMission))
                    {
                        options.CampaignPvE = true;
                        options.CampaignMission = campaignMission ?? "";
                    }
                    else if (TryGetValue(arg, "--tca-live-role", out var role))
                    {
                        if (role.Equals("host", System.StringComparison.OrdinalIgnoreCase))
                            options.Role = LiveTestRole.Host;
                        else if (role.Equals("client", System.StringComparison.OrdinalIgnoreCase))
                            options.Role = LiveTestRole.Client;
                    }
                    else if (TryGetValue(arg, "--tca-live-address", out var address))
                    {
                        if (!string.IsNullOrWhiteSpace(address))
                            options.Address = address;
                    }
                    else if (TryGetValue(arg, "--tca-live-port", out var portText))
                    {
                        if (int.TryParse(portText, out int port) && port > 0)
                            options.Port = port;
                    }
                    else if (TryGetValue(arg, "--tca-live-start-delay", out var delayText))
                    {
                        if (float.TryParse(delayText, out float delay) && delay >= 0f)
                            options.StartDelaySeconds = delay;
                    }
                    else if (TryGetValue(arg, "--tca-live-gear-cycle", out var gearCycleText))
                    {
                        if (float.TryParse(gearCycleText, out float gearCycle) && gearCycle > 0f)
                            options.GearCycleSeconds = gearCycle;
                    }
                    else if (TryGetValue(arg, "--tca-live-lock-cycle", out var lockCycleText))
                    {
                        if (float.TryParse(lockCycleText, out float lockCycle) && lockCycle > 0f)
                            options.LockCycleSeconds = lockCycle;
                    }
                }

                return options;
            }

            private static bool EqualsArg(string arg, string name)
            {
                return arg.Equals(name, System.StringComparison.OrdinalIgnoreCase);
            }

            private static bool TryGetValue(string arg, string name, out string value)
            {
                value = null;
                string prefix = name + "=";
                if (!arg.StartsWith(prefix, System.StringComparison.OrdinalIgnoreCase))
                    return false;
                value = arg.Substring(prefix.Length);
                return true;
            }
        }
    }
}
