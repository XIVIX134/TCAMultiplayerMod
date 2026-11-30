using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Cysharp.Threading.Tasks;
using Falcon;
using Falcon.Constants;
using Falcon.Factions;
using Falcon.Game2;
using Falcon.Game2.Arena2;
using Falcon.Game2.UI;
using Falcon.Targeting;
using Falcon.UI;
using Falcon.Utilities;
using Falcon.World;
using HarmonyLib;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace TCAMultiplayer.Game
{
    /// <summary>
    /// Owns Campaign PvE lifecycle and host-authoritative Arena runtime sync.
    /// </summary>
    public sealed partial class CampaignPvEManager : IDisposable
    {
        private const string Tag = "CAMPAIGN-PVE";
        private const float SnapshotInterval = 1.0f;
        // Dirty-gate safety net: even when the snapshot content is unchanged,
        // resend at least this often. Matches the client's TimeSyncInterval so
        // the time-of-day sync cadence (clients rate-limit applying
        // CurrentTimeSeconds to every 5s) is preserved, and bounds how long any
        // hashing mistake or missed mutation could leave clients stale.
        private const float ForcedSnapshotInterval = 5.0f;
        private const float MenuUpdateInterval = 0.25f; // arena menu text refresh rate (was every frame)
        private const float TimeSyncInterval = 5.0f; // only sync time every 5s to avoid jitter
        private float _lastMenuUpdateTime;
        private float _lastTimeSyncTime;

        private readonly GameSession _session;
        private readonly ConnectionManager _connection;
        private readonly PacketRouter _router;
        private readonly CampaignMissionCatalog _catalog = new CampaignMissionCatalog();

        private ArenaMissionParams _missionParams;
        private ArenaMissionRuntime _runtime;
        private bool _disposed;
        private bool _arenaSceneLoaded;
        private float _lastSnapshotTime;
        private uint _snapshotSequence;
        // Host-side dirty gate (perf plan 3.6): hash of the last snapshot's
        // content (Sequence and CurrentTimeSeconds excluded) so unchanged 1 Hz
        // snapshots skip the reliable broadcast entirely.
        private int _lastSentSnapshotHash;
        private bool _hasSentSnapshotHash;
        private float _lastSnapshotSentTime;
        // Client-side: last applied snapshot sequence. The reliable channel is
        // NOT ordered (dedup only), so a retransmit-delayed older snapshot can
        // arrive after a newer one and must not regress state.
        private uint _lastAppliedSnapshotSequence;
        private bool _hasAppliedSnapshot;
        private bool _missionCompleteBroadcasted;
        private bool _awaitingSortie;
        private Action _onStartSortie;
        private bool _loggedMissingObjectives;
        private bool _loggedMissingStrategicTargets;
        private CampaignEntityStateManager _entityStateManager;

        public ArenaMissionRuntime Runtime => _runtime;
        public bool IsActive => _runtime != null;

        // The selected mission's designed start time-of-day (e.g. 6.0 = dawn,
        // 18.0 = dusk) and whether the sun advances during flight. Native arena
        // uses these per-mission; the lobby time picker stays for dogfight modes.
        // NOTE: read from the mission DESCRIPTOR, not _missionParams.Arena — the
        // latter is a freshly-constructed ArenaMission whose StartTimeHours is the
        // default 9.0, never the real mission's time. The descriptor copies the
        // real values from GameData.Core.ArenaMissions.
        private float _missionStartTimeHours = 9f;
        private bool _missionTimePasses;
        private float _hostCurrentTimeSeconds;  // Host's actual time when mission starts
        public float MissionStartTimeHours => _missionStartTimeHours;
        public bool MissionTimePasses => _missionTimePasses;
        public int RejectedRuntimePacketCount { get; private set; }
        internal Action<CampaignRuntimeSnapshotPacket> PublishWorldSnapshot;

        /// <summary>Shared mission pilot pool (host-authoritative, synced via snapshots).</summary>
        public int PilotsAvailable => _runtime?.PilotsAvailable ?? 0;

        /// <summary>True when a dead player may still re-sortie (respawn enabled and pilots remain).</summary>
        public bool CanRespawn =>
            (_session.IsHost
                ? (ModConfig.HostCampaignRespawn?.Value ?? true)
                : _session.CampaignRespawnEnabled)
            && _runtime != null
            && _runtime.PilotsAvailable > 0;

        /// <summary>
        /// Host-only: consume one pilot from the shared pool for a confirmed player
        /// death (any player). Native pilot accounting is suppressed in MP, so this
        /// is the single source of truth. Forces a snapshot so clients see the new
        /// count promptly.
        /// </summary>
        public void NotifyAuthoritativePlayerDeath()
        {
            if (_disposed || !_session.IsHost || _runtime == null)
                return;

            if (_runtime.PilotsAvailable > 0)
            {
                _runtime.PilotsAvailable--;
                Log.Info(Tag, $"Campaign pilot lost; {_runtime.PilotsAvailable} remaining");
            }

            BroadcastSnapshot(force: true);
        }
        public event Action<bool> OnMissionCompleted;
        public event Action OnMissionStarted;
        /// <summary>Host-only: raised once per objective when it flips to completed (name, isPrimary, displayName).</summary>
        public event Action<string, bool, string> OnObjectiveCompleted;
        private readonly HashSet<string> _awardedCompletedObjectives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _objectiveBaselineCaptured;
        public CampaignEntityStateManager EntityStateManager
        {
            get => _entityStateManager;
            set => _entityStateManager = value;
        }

        public CampaignPvEManager(GameSession session, ConnectionManager connection, PacketRouter router)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _router = router ?? throw new ArgumentNullException(nameof(router));

            _router.Register(PacketType.CampaignMissionStart, HandleMissionStartRaw);
            _router.Register(PacketType.CampaignObjectiveEvent, HandleObjectiveEventRaw);
            _router.Register(PacketType.CampaignAttritionEvent, HandleAttritionEventRaw);
            _router.Register(PacketType.CampaignStrategicTargetEvent, HandleStrategicTargetEventRaw);
            _router.Register(PacketType.CampaignMissionComplete, HandleMissionCompleteRaw);
        }

        public async UniTask<bool> LoadArenaSceneAndInitialize(LoadingScreen loadingScreen, Func<bool> isCurrent)
        {
            if (_disposed || !isCurrent() || _session.GameMode != TCAMultiplayer.Core.MultiplayerGameMode.CampaignPvE)
                return false;

            var descriptor = _catalog.Resolve(_session.CampaignMission);
            if (descriptor == null)
            {
                Log.Error(Tag, "Cannot initialize Campaign PvE: selected mission is invalid");
                return false;
            }

            // Capture the mission's real designed time-of-day (the descriptor read
            // it from GameData.Core.ArenaMissions; the ArenaMissionParams below does not).
            _missionStartTimeHours = descriptor.StartTimeHours;
            _missionTimePasses = descriptor.TimePasses;

            _missionParams = _catalog.CreateMissionParams(descriptor.Selection);
            if (_missionParams?.Arena == null)
            {
                Log.Error(Tag, $"Cannot initialize Campaign PvE: Arena mission '{descriptor.ArenaMissionName}' failed to load");
                return false;
            }

            loadingScreen?.SetProgress(0.98f, "ARENA");
            if (!SceneManager.GetSceneByName(GameScenes.G2Arena).isLoaded)
            {
                await SceneManager.LoadSceneAsync(GameScenes.G2Arena, LoadSceneMode.Additive).ToUniTask();
                _arenaSceneLoaded = true;
            }
            else
            {
                _arenaSceneLoaded = true;
            }

            if (_disposed || !isCurrent()) return false;

            float timeout = Time.realtimeSinceStartup + 10f;
            while (ArenaGame.Instance == null && Time.realtimeSinceStartup < timeout && !_disposed && isCurrent())
                await UniTask.Yield();

            if (_disposed || !isCurrent()) return false;

            if (ArenaGame.Instance == null)
            {
                Log.Error(Tag, "ArenaGame.Instance timed out");
                return false;
            }

            // Apply the best-known campaign clock BEFORE any broadcast or spawn
            // can sample it. The host must do this ahead of BroadcastMissionStart
            // and the initial forced snapshot: at this point the environment still
            // holds the lobby-preset time from ApplySessionEnvironment (the real
            // mission clock is only applied by Plugin.ApplyCampaignTimeOfDay AFTER
            // this method returns), so without this the host stamps the wrong
            // CurrentTimeSeconds into both packets — clients spawn at that wrong
            // time and visibly jump when the next forced snapshot (up to
            // ForcedSnapshotInterval later) carries the corrected clock. Clients
            // get their local campaign fallback (or the host's authoritative time,
            // if CampaignMissionStart already arrived) immediately as well.
            ApplyBestKnownMissionTime();

            InitializeArenaRuntime(_missionParams);
            BroadcastMissionStart(descriptor);
            BroadcastSnapshot(force: true);
            Log.Info(Tag, $"Campaign PvE initialized: {descriptor.CampaignDisplayName} / {descriptor.MissionDisplayName}");
            return true;
        }

        public bool AwaitingSortie => _awaitingSortie;

        /// <summary>
        /// Show the native Arena briefing menu (map camera, objectives, mission
        /// summary, START SORTIE) and defer the local player's spawn until the
        /// player presses START SORTIE — mirroring native single-player. This is
        /// the campaign pre-flight screen and also the re-sortie screen between
        /// lives. <paramref name="onStartSortie"/> runs the actual spawn.
        /// </summary>
        public void ShowBriefingMenu(Action onStartSortie, Action onChangeLoadout = null, Action onExitToMenu = null)
        {
            _onStartSortie = onStartSortie;
            _awaitingSortie = true;

            try
            {
                TCAMultiplayer.UI.MapMenuUI.SwitchToMapCamera();
                // The sortie hides the in-world strategic labels to keep the
                // cockpit clean; re-show them here so the briefing map (and the
                // re-sortie map after a death) shows the full base overview.
                TCAMultiplayer.UI.MapMenuUI.ShowArenaIcons(true);

                var menu = ArenaGame.Instance?.MenuUI;
                // Seed the menu's loadout/aircraft from the player's current
                // selection so the native LOADOUT button shows what they picked.
                SeedBriefingSelectionFromPlayer();

                if (menu != null)
                {
                    menu.OnTakeOffPressed = HandleTakeOffPressed;
                    // The native "MAIN MENU" button leaves the match (host -> lobby
                    // for everyone, client -> disconnect). Relabel it and gate it
                    // behind the same Yes/No confirmation as the in-game pause menu.
                    TCAMultiplayer.UI.MapMenuUI.WireExitWithConfirm(menu,
                        _session.IsHost ? "Return to Lobby" : "Leave Session",
                        onExitToMenu);
                    menu.Show(true);
                    // With custom loadouts on, replace the native rearm dialog
                    // (loadout/ammo only) with the mod's full aircraft+loadout
                    // selector so players can also change aircraft. Wired AFTER
                    // Show(true): the native menu's OnEnable re-adds its own LOADOUT
                    // listener, so wiring earlier would leave both attached (native
                    // rearm dialog opening on top of the mod selector).
                    TCAMultiplayer.UI.MapMenuUI.WireLoadoutButton(menu, onChangeLoadout);
                    menu.ShowMissionCompleteText(false);
                    menu.ShowMissionFailedText(false);
                    // The dogfight map-respawn menu hides the objectives panel;
                    // campaign has real objectives, so make sure it's visible.
                    TCAMultiplayer.UI.MapMenuUI.SetObjectivesVisible(menu, true);
                    menu.UpdateObjectivesText();
                    menu.UpdateSummaryText();
                    menu.EnableSorties(CanSortieNow());
                }

                UnityEngine.Cursor.lockState = CursorLockMode.None;
                UnityEngine.Cursor.visible = true;
                Log.Info(Tag, "Campaign briefing menu shown; awaiting START SORTIE");
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to show campaign briefing menu: {ex.Message}; sortieing immediately");
                HandleTakeOffPressed();
            }
        }

        private bool CanSortieNow()
        {
            return _runtime != null && _runtime.PilotsAvailable > 0 && !_runtime.IsMissionComplete;
        }

        /// <summary>
        /// Present the briefing map as the mission-failed screen: MISSION FAILED
        /// banner, the host's TAKE OFF button repurposed as RETRY MISSION
        /// (returns the group to the same mission lobby for ready checks), and Return to Lobby for all.
        /// Returns false when the native menu isn't available so the caller can
        /// fall back to the legacy overlay.
        /// </summary>
        public bool ShowMissionFailedBriefing(Action onRetry, Action onChangeLoadout, Action onExitToMenu)
        {
            var menu = ArenaGame.Instance?.MenuUI;
            if (menu == null)
                return false;

            ShowBriefingMenu(onRetry, onChangeLoadout, onExitToMenu);
            try
            {
                menu.ShowMissionFailedText(true);
                if (_session.IsHost && onRetry != null)
                    TCAMultiplayer.UI.MapMenuUI.SetTakeOffState(menu, true, "Prepare Replay >>>");
                else
                    TCAMultiplayer.UI.MapMenuUI.SetTakeOffState(menu, false, "Waiting for Host");
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to style mission-failed briefing: {ex.Message}");
            }
            return true;
        }

        private void HandleTakeOffPressed()
        {
            if (!_awaitingSortie)
                return;
            _awaitingSortie = false;

            // Carry the briefing-menu loadout choice into the spawn selection.
            ApplyBriefingSelectionToPlayer();

            var callback = _onStartSortie;
            _onStartSortie = null;
            TCAMultiplayer.UI.MapMenuUI.CloseConfirmDialog();
            try
            {
                ArenaGame.Instance?.MenuUI?.Show(false);
            }
            catch { }

            Log.Info(Tag, "START SORTIE pressed; launching local player");
            callback?.Invoke();
        }

        /// <summary>
        /// Tear down the arena when the session returns to the lobby: hide the
        /// briefing menu, stop the runtime, and unload the arena scene — while
        /// keeping the manager alive for the next mission. Without this the
        /// briefing menu/map is left stacked under the lobby UI.
        /// </summary>
        public void ResetForLobby()
        {
            _awaitingSortie = false;
            _onStartSortie = null;
            TCAMultiplayer.UI.MapMenuUI.CloseConfirmDialog();
            try
            {
                ArenaGame.Instance?.MenuUI?.Show(false);
            }
            catch { }

            if (_arenaSceneLoaded)
                DisposeNativeArena();
            _arenaSceneLoaded = false;
        }

        // Custom-loadout campaigns let players pick aircraft/loadout on the
        // briefing menu (native LOADOUT button writes ArenaGame.Selected*). Bridge
        // that to the player's session selection, which the spawner reads.
        private void SeedBriefingSelectionFromPlayer()
        {
            if (!_session.CampaignAllowCustomLoadouts)
                return;
            var arenaGame = ArenaGame.Instance;
            var player = _session.GetLocalPlayer();
            if (arenaGame == null || player == null)
                return;
            if (!string.IsNullOrWhiteSpace(player.SelectedAircraft))
                arenaGame.SelectedAircraft = player.SelectedAircraft;
            if (!string.IsNullOrWhiteSpace(player.SelectedLoadout))
                arenaGame.SelectedLoadout = player.SelectedLoadout;
        }

        private void ApplyBriefingSelectionToPlayer()
        {
            if (!_session.CampaignAllowCustomLoadouts)
                return;
            var arenaGame = ArenaGame.Instance;
            var player = _session.GetLocalPlayer();
            if (arenaGame == null || player == null)
                return;
            if (!string.IsNullOrWhiteSpace(arenaGame.SelectedAircraft))
                player.SelectedAircraft = arenaGame.SelectedAircraft;
            if (!string.IsNullOrWhiteSpace(arenaGame.SelectedLoadout))
                player.SelectedLoadout = arenaGame.SelectedLoadout;
        }

        /// <summary>
        /// Re-sync the briefing display after the player changes aircraft/loadout
        /// in the mod's selector (called by the session-provided loadout callback).
        /// </summary>
        public void RefreshBriefingSelection()
        {
            SeedBriefingSelectionFromPlayer();
            try
            {
                ArenaGame.Instance?.MenuUI?.UpdateSummaryText();
            }
            catch { }
        }

        /// <summary>Switch to the strategic map camera (e.g. when a sortie ends,
        /// before showing results and the briefing menu).</summary>
        public void SwitchToMapView() => TCAMultiplayer.UI.MapMenuUI.SwitchToMapCamera();

        public void Update(float deltaTime)
        {
            if (_disposed || _runtime == null)
                return;

            _entityStateManager?.Update();

            if (_session.IsHost)
            {
                try
                {
                    _runtime.Tick();
                    CheckNewlyCompletedObjectives();
                    ThrottledUpdateArenaMenu();
                    if (_runtime.IsMissionComplete && !_missionCompleteBroadcasted)
                    {
                        _missionCompleteBroadcasted = true;
                        BroadcastMissionComplete();
                    }

                    float now = Time.time;
                    if (now - _lastSnapshotTime >= SnapshotInterval)
                        BroadcastSnapshot();
                }
                catch (Exception ex)
                {
                    Log.Warning(Tag, $"Campaign PvE update failed: {ex.Message}");
                }
            }
            else
            {
                ThrottledUpdateArenaMenu();
            }
        }

        private void CheckNewlyCompletedObjectives()
        {
            if (_runtime == null || _missionParams?.Arena?.Objectives == null) return;
            var completed = Traverse.Create(_runtime).Field("CompletedObjectives").GetValue<HashSet<string>>();
            if (!_objectiveBaselineCaptured)
            {
                // Defend / no-loss objectives (e.g. ProtectStaging, NoBlueLosses) start already
                // marked completed at t=0 and stay completed unless failed. Snapshot them on the
                // first tick so pilots only receive immediate objective points when a task
                // genuinely flips from incomplete -> completed during the mission.
                _objectiveBaselineCaptured = true;
                if (completed != null)
                {
                    foreach (var initialName in completed)
                    {
                        if (!string.IsNullOrEmpty(initialName))
                            _awardedCompletedObjectives.Add(initialName);
                    }
                }
                return;
            }
            if (OnObjectiveCompleted == null || completed == null || completed.Count == 0) return;

            var objectives = _missionParams.Arena.Objectives;
            for (int i = 0; i < objectives.Count; i++)
            {
                var obj = objectives[i];
                if (obj == null || string.IsNullOrEmpty(obj.Name)) continue;
                if (!completed.Contains(obj.Name)) continue;
                if (!_awardedCompletedObjectives.Add(obj.Name)) continue;
                OnObjectiveCompleted?.Invoke(obj.Name, obj.IsPrimary, obj.Name);
            }
        }

        private void ThrottledUpdateArenaMenu()
        {
            float now = Time.time;
            if (now - _lastMenuUpdateTime < MenuUpdateInterval)
                return;
            _lastMenuUpdateTime = now;
            UpdateArenaMenu();
        }

        public string GetHomeBase()
        {
            return _missionParams?.Arena?.HomeBase ?? "";
        }

        public object GetHomeBaseAirfieldObject()
        {
            try
            {
                return ArenaGame.Instance?.HomeBase?.Airfield;
            }
            catch
            {
                return null;
            }
        }

        public string GetPlayerFaction()
        {
            return _missionParams?.Arena?.PlayerFaction ?? "";
        }

        public string GetRecommendedAircraft(string current)
        {
            var arena = _missionParams?.Arena;
            if (arena == null)
                return current;

            if (!string.IsNullOrWhiteSpace(current) && arena.PlayableAircraft != null)
            {
                foreach (var allowed in arena.PlayableAircraft)
                    if (string.Equals(allowed, current, StringComparison.OrdinalIgnoreCase))
                        return allowed;
            }

            if (!string.IsNullOrWhiteSpace(arena.SelectedAircraft))
                return arena.SelectedAircraft;

            return arena.PlayableAircraft != null && arena.PlayableAircraft.Count > 0
                ? arena.PlayableAircraft[0]
                : current;
        }

        public string GetRecommendedLoadout()
        {
            return _missionParams?.Arena?.PlayerLoadout ?? "";
        }

        public string GetFallbackLoadout(string aircraftName, string current)
        {
            string recommended = LoadoutHelper.ResolveLoadoutForAircraft(aircraftName, GetRecommendedLoadout());
            if (!string.IsNullOrWhiteSpace(recommended))
                return recommended;

            string resolvedCurrent = LoadoutHelper.ResolveLoadoutForAircraft(aircraftName, current);
            if (!string.IsNullOrWhiteSpace(resolvedCurrent))
                return resolvedCurrent;

            return LoadoutHelper.GetDefaultLoadoutForAircraft(aircraftName ?? "");
        }

        public string GetRecommendedAmmoBelt(string aircraftName)
        {
            return AmmoBeltState.ResolveBeltNameForAircraft(aircraftName ?? "", _missionParams?.Arena?.PlayerAmmoBelt);
        }

        public void FailMissionFromAllPlayersDead()
        {
            if (_disposed || !_session.IsHost || _runtime == null || _missionCompleteBroadcasted)
                return;

            _missionCompleteBroadcasted = true;
            var failReason = ResolveMissionFailedReason();
            try
            {
                _runtime.CompletedReason = failReason;
                HarmonyLib.Traverse.Create(_runtime).Property("IsMissionComplete").SetValue(true);
                SetArenaGameProperty("IsArenaMissionComplete", true);
                StrategicTarget2.StopArenaLogic();
                ArenaGame.Instance?.MenuUI?.ShowMissionFailedText(true);
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to mark Campaign PvE mission failed after player deaths: {ex.Message}");
            }

            // BroadcastMissionComplete raises OnMissionCompleted(false) internally —
            // do NOT invoke it again here or subscribers (results screen / lobby
            // return) fire twice.
            BroadcastMissionComplete(successOverride: false, reasonOverride: failReason);
            BroadcastSnapshot(force: true);
            Log.Info(Tag, "Campaign PvE mission failed: all friendly players are dead");
        }

        private static ArenaMissionCompleteReason ResolveMissionFailedReason()
        {
            // Native uses AllPilotsLost when the squadron's pilot pool is exhausted
            // (ArenaMissionRuntime). The old string-search list misspelled every
            // candidate, so it silently fell through to PrimaryObjectivesFailed.
            return ArenaMissionCompleteReason.AllPilotsLost;
        }

        private void InitializeArenaRuntime(ArenaMissionParams missionParams)
        {
            TeardownRuntimeOnly();
            _missionParams = missionParams;

            var arenaGame = ArenaGame.Instance;
            var arena = missionParams.Arena;
            arenaGame.ArenaParams = missionParams;
            arenaGame.SelectedLoadout = arena.PlayerLoadout ?? "";
            arenaGame.SelectedAircraft = string.IsNullOrWhiteSpace(arena.SelectedAircraft)
                ? GetRecommendedAircraft("")
                : arena.SelectedAircraft;
            arenaGame.SelectedAmmoBelt = AmmoBeltState.ResolveBeltNameForAircraft(
                arenaGame.SelectedAircraft, arena.PlayerAmmoBelt);

            SetArenaGameProperty("IsArenaRunning", true);
            SetArenaGameProperty("IsArenaClosing", false);
            SetArenaGameProperty("IsArenaSortieRunning", true);
            SetArenaGameProperty("IsArenaMissionComplete", false);

            if (_session.IsHost)
                StrategicTarget2.StartArenaLogic();
            _runtime = new ArenaMissionRuntime(missionParams);
            if (_session.IsHost)
                ScalePilotPoolForPlayerCount(_runtime);
            SetArenaGameProperty("Runtime", _runtime);

            // Instantiate the mission's custom (world-positioned) strategic targets
            // before the per-target init below looks them up — on host and client
            // alike — mirroring native ArenaGame.StartArena.
            CreateCustomStrategicTargets(arena);

            InitializeArenaUi(arenaGame, _runtime);
            if (_session.IsHost)
                InitializeStrategicTargetsHost(arenaGame, missionParams);
            else
                InitializeStrategicTargetsClient(arenaGame, missionParams);

            MissionEvents.OnArenaObjectiveComplete = (Action<ArenaObjective>)Delegate.Combine(
                MissionEvents.OnArenaObjectiveComplete,
                new Action<ArenaObjective>(HandleObjectiveComplete));
            MissionEvents.OnArenaObjectiveFailed = (Action<ArenaObjective>)Delegate.Combine(
                MissionEvents.OnArenaObjectiveFailed,
                new Action<ArenaObjective>(HandleObjectiveFailed));
            MissionEvents.OnArenaAttrition = (Action<ArenaAttritionEvent>)Delegate.Combine(
                MissionEvents.OnArenaAttrition,
                new Action<ArenaAttritionEvent>(HandleArenaAttrition));
            MissionEvents.OnStrategicTargetBeingCaptured = (Action<StrategicTargetCapturingEvent>)Delegate.Combine(
                MissionEvents.OnStrategicTargetBeingCaptured,
                new Action<StrategicTargetCapturingEvent>(HandleStrategicTargetCapturing));
            MissionEvents.OnStrategicTargetCaptured = (Action<StrategicTargetCapturedEvent>)Delegate.Combine(
                MissionEvents.OnStrategicTargetCaptured,
                new Action<StrategicTargetCapturedEvent>(HandleStrategicTargetCaptured));
            MissionEvents.OnStrategicTargetDisabled = (Action<StrategicTargetDisabledEvent>)Delegate.Combine(
                MissionEvents.OnStrategicTargetDisabled,
                new Action<StrategicTargetDisabledEvent>(HandleStrategicTargetDisabled));
            MissionEvents.OnArenaSuccess = (Action<ArenaCompleteEvent>)Delegate.Combine(
                MissionEvents.OnArenaSuccess,
                new Action<ArenaCompleteEvent>(HandleArenaComplete));
            MissionEvents.OnArenaFail = (Action<ArenaCompleteEvent>)Delegate.Combine(
                MissionEvents.OnArenaFail,
                new Action<ArenaCompleteEvent>(HandleArenaComplete));

            OnMissionStarted?.Invoke();
        }

        /// <summary>
        /// Host-side co-op pilot scaling: a single player gets the mission's own
        /// pilot budget; every ADDITIONAL player adds 1.5 pilots to the shared
        /// pool (rounded up): pool = ceil(missionPilots + 1.5 × (players − 1)).
        /// E.g. 3 mission pilots -> 1 player: 3, 2 players: 5, 3 players: 6.
        /// Clients receive the scaled value through the runtime snapshots (the
        /// host is authoritative for the pool).
        /// </summary>
        private void ScalePilotPoolForPlayerCount(ArenaMissionRuntime runtime)
        {
            try
            {
                int basePilots = runtime.PilotsAvailable;
                int players = Math.Max(1, _session.PlayerCount);
                int scaled = Math.Max(basePilots,
                    (int)Math.Ceiling(basePilots + 1.5 * (players - 1)));
                if (scaled == runtime.PilotsAvailable)
                    return;
                runtime.PilotsAvailable = scaled;
                Log.Info(Tag, $"Campaign pilot pool scaled for co-op: {basePilots} base + 1.5 x {players - 1} extra player(s) = {scaled}");
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Pilot pool scaling failed: {ex.Message}");
            }
        }

        private void InitializeArenaUi(ArenaGame arenaGame, ArenaMissionRuntime runtime)
        {
            try
            {
                arenaGame.MenuUI?.ShowMissionCompleteText(false);
                arenaGame.MenuUI?.ShowMissionFailedText(false);
                arenaGame.AttritionDisplay?.Initialize(runtime);
                // Don't call Shutdown() — clients need the Runtime reference for
                // SyncWithCurrentState() to work. The native event handler is fine;
                // it updates the UI when host-authoritative attrition packets arrive.
                arenaGame.MenuUI?.Show(false);
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Arena UI initialization failed: {ex.Message}");
            }
        }

        // Custom strategic targets are positioned by world coordinate rather than
        // pre-placed on the map, so the native arena instantiates them at runtime
        // (ArenaGame.StartArena). Without this, targets like Seiryu / Gohei / the
        // Landing and Checkpoint points are "not found on loaded map" and their
        // capture/disable objectives and links never work. We instantiate the same
        // StrategicTargetPrefab the native game uses, on host and client alike.
        private void CreateCustomStrategicTargets(ArenaMission arena)
        {
            var customTargets = arena?.CustomStrategicTargets;
            if (customTargets == null || customTargets.Count == 0)
                return;

            var arenaGame = ArenaGame.Instance;
            if (arenaGame == null)
                return;

            var prefabField = typeof(ArenaGame).GetField("StrategicTargetPrefab",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (!(prefabField?.GetValue(arenaGame) is StrategicTarget2 prefab) || prefab == null)
            {
                Log.Warning(Tag, "StrategicTargetPrefab unavailable; cannot create custom strategic targets");
                return;
            }

            int created = 0;
            foreach (var custom in customTargets)
            {
                if (custom == null || string.IsNullOrWhiteSpace(custom.MapName))
                    continue;
                // Already present (pre-placed on the map, or created on a prior init).
                if (StrategicTarget2.AllLoadedTargetsByMapName.ContainsKey(custom.MapName))
                    continue;

                try
                {
                    Vector3 position = custom.WorldPosition.ToVector3();
                    Quaternion rotation = Quaternion.Euler(0f, custom.Heading, 0f);
                    var target = UnityEngine.Object.Instantiate(prefab, position, rotation);
                    target.name = custom.MapName;
                    target.Radius = custom.Radius;
                    if (custom.Spawns != null)
                    {
                        foreach (var spawn in custom.Spawns)
                            target.Spawns.Add(new SpawnPoint
                            {
                                Heading = spawn.Heading,
                                Position = spawn.Position.ToVector3()
                            });
                    }
                    target.RunLateOnEnable(); // registers it in AllLoadedTargetsByMapName
                    created++;
                }
                catch (Exception ex)
                {
                    Log.Warning(Tag, $"Failed to create custom strategic target '{custom.MapName}': {ex.Message}");
                }
            }
            Log.Info(Tag, $"Created {created}/{customTargets.Count} custom strategic targets");
        }

        private void InitializeStrategicTargetsHost(ArenaGame arenaGame, ArenaMissionParams missionParams)
        {
            var arena = missionParams.Arena;
            StrategicTarget2.DisableAllTargets();

            if (arena.StrategicTargets == null && !_loggedMissingStrategicTargets)
            {
                _loggedMissingStrategicTargets = true;
                Log.Warning(Tag, $"Arena mission '{arena.Name}' has no strategic target list");
            }
            foreach (var strategicTarget in arena.StrategicTargets ?? new List<ArenaStrategicTarget>())
            {
                if (strategicTarget == null)
                    continue;
                if (!StrategicTarget2.AllLoadedTargetsByMapName.TryGetValue(strategicTarget.MapName, out var target))
                {
                    Log.Warning(Tag, $"Arena strategic target '{strategicTarget.MapName}' not found on loaded map");
                    continue;
                }

                target.InitializeForArena(strategicTarget);
                target.IsTargetArenaActive = true;
                target.SetCriticalBuildingsTargetable(true);
                if ((strategicTarget.Links != null && strategicTarget.Links.Count > 0)
                    || strategicTarget.ClearDefaultLinks)
                {
                    target.Links.Clear();
                    foreach (string link in strategicTarget.Links ?? new List<string>())
                    {
                        if (StrategicTarget2.AllLoadedTargetsByMapName.TryGetValue(link, out var linked))
                            target.Links.Add(linked);
                        else
                            Log.Warning(Tag, $"Could not find target link '{link}' for '{strategicTarget.MapName}'");
                    }
                }
            }

            if (StrategicTarget2.AllLoadedTargetsByMapName.TryGetValue(arena.HomeBase, out var homeBase))
                SetArenaGameProperty("HomeBase", homeBase);
            else
                Log.Warning(Tag, $"Home base '{arena.HomeBase}' was not found on the loaded map");

            SetArenaGameProperty("PlayerCoalition", GameDataFactions.GetCoalitionByName(arena.PlayerFaction));

            try
            {
                var flightGame = FlightGame.Instance;
                Vector3 mapCameraPosition = arena.InitialCamPosition.ToVector3();
                flightGame?.Cameras?.SetMapCameraPosition(mapCameraPosition);
                flightGame?.Cameras?.SetMapCameraHeight(arena.InitialCamHeight);
                SingletonMonobehaviour<Falcon.World.Environment>.Instance.ShowClouds(true);
                SingletonMonobehaviour<Falcon.World.Environment>.Instance.IsFogEnabled = true;
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Arena camera/environment setup failed: {ex.Message}");
            }
        }

        private void InitializeStrategicTargetsClient(ArenaGame arenaGame, ArenaMissionParams missionParams)
        {
            var arena = missionParams.Arena;
            StrategicTarget2.StopArenaLogic();
            StrategicTarget2.DisableAllTargets();

            if (arena.StrategicTargets == null && !_loggedMissingStrategicTargets)
            {
                _loggedMissingStrategicTargets = true;
                Log.Warning(Tag, $"Arena mission '{arena.Name}' has no strategic target list");
            }
            foreach (var strategicTarget in arena.StrategicTargets ?? new List<ArenaStrategicTarget>())
            {
                if (strategicTarget == null)
                    continue;
                if (!StrategicTarget2.AllLoadedTargetsByMapName.TryGetValue(strategicTarget.MapName, out var target))
                    continue;

                target.DisplayName = string.IsNullOrWhiteSpace(strategicTarget.DisplayName)
                    ? target.name
                    : strategicTarget.DisplayName;
                target.HudName = string.IsNullOrWhiteSpace(strategicTarget.HudName)
                    ? target.name
                    : strategicTarget.HudName;
                target.Strength = strategicTarget.Strength;
                target.StrengthMax = strategicTarget.MaxStrength;
                target.Supply = strategicTarget.Supply;
                target.SupplyMax = strategicTarget.MaxSupply;
                target.SetFaction(strategicTarget.Faction);
                target.IsTargetArenaActive = true;
                target.SetCriticalBuildingsTargetable(false);

                // Replicate the host's link wiring so the strategic-map front-line
                // connection arrows (StrategicTarget2Visual.DrawShapes iterates
                // Target.Links) render identically on clients. Without this the
                // client keeps the scene-default links, so the base-to-base arrows
                // are wrong whenever a mission overrides or clears them.
                if ((strategicTarget.Links != null && strategicTarget.Links.Count > 0)
                    || strategicTarget.ClearDefaultLinks)
                {
                    target.Links.Clear();
                    foreach (string link in strategicTarget.Links ?? new List<string>())
                    {
                        if (StrategicTarget2.AllLoadedTargetsByMapName.TryGetValue(link, out var linked))
                            target.Links.Add(linked);
                    }
                }
            }

            if (StrategicTarget2.AllLoadedTargetsByMapName.TryGetValue(arena.HomeBase, out var homeBase))
                SetArenaGameProperty("HomeBase", homeBase);
            SetArenaGameProperty("PlayerCoalition", GameDataFactions.GetCoalitionByName(arena.PlayerFaction));

            // Center the strategic-map camera on the mission area, exactly like the
            // host does. Without this the client's map camera stays at world origin,
            // so the base markers (the ally/enemy discs) are off-screen and the
            // map-cursor arrows all point the same wrong way toward the distant
            // cluster of bases.
            try
            {
                var flightGame = FlightGame.Instance;
                Vector3 mapCameraPosition = arena.InitialCamPosition.ToVector3();
                flightGame?.Cameras?.SetMapCameraPosition(mapCameraPosition);
                flightGame?.Cameras?.SetMapCameraHeight(arena.InitialCamHeight);
                Log.Info(Tag, $"Client strategic map centered at {mapCameraPosition} (h={arena.InitialCamHeight}); "
                    + $"{StrategicTarget2.AllLoadedTarget.FindAll(t => t != null && t.IsTargetArenaActive).Count} active targets");
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Client arena map camera setup failed: {ex.Message}");
            }
        }

        private void SetArenaGameProperty(string name, object value)
        {
            try
            {
                HarmonyLib.Traverse.Create(ArenaGame.Instance).Property(name).SetValue(value);
            }
            catch
            {
                try
                {
                    HarmonyLib.Traverse.Create(ArenaGame.Instance).Field($"<{name}>k__BackingField").SetValue(value);
                }
                catch (Exception ex)
                {
                    Log.Warning(Tag, $"Failed to set ArenaGame.{name}: {ex.Message}");
                }
            }
        }

        private void UpdateArenaMenu()
        {
            try
            {
                var menu = ArenaGame.Instance?.MenuUI;
                if (menu != null && menu.gameObject.activeInHierarchy)
                {
                    menu.UpdateObjectivesText();
                    menu.UpdateSummaryText();
                    // Single owner of the sortie button: enabled only while the
                    // player is on the briefing menu with pilots remaining. (Two
                    // writers per frame was causing the button to flicker.)
                    menu.EnableSorties(_awaitingSortie && CanSortieNow());
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Arena menu update failed: {ex.Message}");
            }
        }

        private void BroadcastMissionStart(CampaignMissionDescriptor descriptor)
        {
            if (!_session.IsHost || descriptor == null)
                return;

            BroadcastReliable(PacketType.CampaignMissionStart, PacketSerializer.SerializeCampaignMissionStart(
                new CampaignMissionStartPacket
                {
                    CampaignName = descriptor.CampaignName,
                    CampaignMissionName = descriptor.CampaignMissionName,
                    ArenaMissionName = descriptor.ArenaMissionName,
                    MapName = descriptor.MapName,
                    PlayerFaction = descriptor.PlayerFaction,
                    HomeBase = descriptor.HomeBase,
                    RecommendedAircraft = descriptor.RecommendedAircraft,
                    RecommendedLoadout = descriptor.RecommendedLoadout,
                    RecommendedAmmoBelt = descriptor.RecommendedAmmoBelt,
                    StartTimeHours = descriptor.StartTimeHours,
                    TimePasses = descriptor.TimePasses,
                    CurrentTimeSeconds = GetCurrentTimeSeconds()
                }));
        }

        private void BroadcastSnapshot(bool force = false)
        {
            if (!_session.IsHost || _runtime == null)
                return;

            _lastSnapshotTime = Time.time;
            var snapshot = BuildSnapshot();

            // Dirty gate: skip the reliable broadcast when nothing the clients
            // consume has changed. CurrentTimeSeconds is deliberately excluded
            // from the hash (it advances continuously when TimePasses); the
            // ForcedSnapshotInterval resend below matches the client's
            // TimeSyncInterval, so time-of-day sync cadence is unchanged. A
            // hash collision or missed mutation can therefore never leave
            // clients stale for more than ForcedSnapshotInterval.
            int contentHash = ComputeSnapshotContentHash(snapshot);
            if (!force
                && _hasSentSnapshotHash
                && contentHash == _lastSentSnapshotHash
                && Time.time - _lastSnapshotSentTime < ForcedSnapshotInterval)
                return;

            _lastSentSnapshotHash = contentHash;
            _hasSentSnapshotHash = true;
            _lastSnapshotSentTime = Time.time;

            // Sequence is assigned only when a snapshot is actually sent, so the
            // wire content of sent packets is byte-identical to the pre-gate
            // behavior (still monotonically increasing, no gaps).
            snapshot.Sequence = ++_snapshotSequence;
            // The world publishes the runtime snapshot as a canonical record.
            PublishWorldSnapshot?.Invoke(snapshot);
        }

        /// <summary>
        /// FNV-1a style hash over the snapshot fields the clients consume.
        /// Sequence and CurrentTimeSeconds are excluded on purpose: the former
        /// only exists for ordering, the latter changes every tick when the
        /// mission clock runs (see the dirty-gate comment in BroadcastSnapshot).
        /// </summary>
        private static int ComputeSnapshotContentHash(in CampaignRuntimeSnapshotPacket snapshot)
        {
            unchecked
            {
                int h = (int)2166136261;
                h = HashValue(h, snapshot.TicketsBlue);
                h = HashValue(h, snapshot.TicketsRed);
                h = HashValue(h, snapshot.PilotsAvailable);
                h = HashValue(h, snapshot.IsMissionComplete ? 1 : 0);
                h = HashValue(h, snapshot.CompletionReason);

                var objectives = snapshot.Objectives;
                h = HashValue(h, objectives?.Length ?? -1);
                if (objectives != null)
                {
                    foreach (var objective in objectives)
                    {
                        h = HashString(h, objective.ObjectiveName);
                        h = HashValue(h, (objective.Completed ? 2 : 0) | (objective.Failed ? 1 : 0));
                    }
                }

                var targets = snapshot.StrategicTargets;
                h = HashValue(h, targets?.Length ?? -1);
                if (targets != null)
                {
                    foreach (var target in targets)
                    {
                        h = HashString(h, target.TargetName);
                        h = HashString(h, target.FactionName);
                        h = HashValue(h, target.Coalition);
                        h = HashValue(h, target.Strength.GetHashCode());
                        h = HashValue(h, target.StrengthMax.GetHashCode());
                        h = HashValue(h, target.Supply);
                        h = HashValue(h, (target.IsDisabled ? 2 : 0) | (target.IsBeingCaptured ? 1 : 0));
                    }
                }

                return h;
            }
        }

        private static int HashValue(int hash, int value)
        {
            unchecked
            {
                return (hash ^ value) * 16777619;
            }
        }

        private static int HashString(int hash, string value)
        {
            if (value == null)
                return HashValue(hash, -1);
            hash = HashValue(hash, value.Length);
            for (int i = 0; i < value.Length; i++)
                hash = HashValue(hash, value[i]);
            return hash;
        }

        private CampaignRuntimeSnapshotPacket BuildSnapshot()
        {
            var objectives = new List<CampaignObjectiveState>();
            var arena = _missionParams?.Arena;
            if (arena?.Objectives == null && !_loggedMissingObjectives)
            {
                _loggedMissingObjectives = true;
                Log.Info(Tag, "Campaign runtime snapshot: mission has no objective list");
            }
            foreach (var objective in arena?.Objectives ?? new List<ArenaObjective>())
            {
                if (objective == null)
                    continue;
                objectives.Add(new CampaignObjectiveState
                {
                    ObjectiveName = objective.Name ?? "",
                    Completed = _runtime.WasObjectiveAlreadyCompleted(objective),
                    Failed = _runtime.WasObjectiveAlreadyFailed(objective)
                });
            }

            var targets = new List<CampaignStrategicTargetState>();
            foreach (var target in StrategicTarget2.AllLoadedTarget ?? new List<StrategicTarget2>())
            {
                if (target == null || !target.IsTargetArenaActive)
                    continue;

                targets.Add(new CampaignStrategicTargetState
                {
                    TargetName = target.name ?? "",
                    FactionName = target.Faction?.Name ?? "",
                    // target.Coalition dereferences Faction — guard it, some targets
                    // can be active before SetFaction has run.
                    Coalition = (byte)(target.Faction != null ? target.Coalition : Coalition.Neutral),
                    Strength = target.Strength,
                    StrengthMax = target.StrengthMax,
                    Supply = target.Supply,
                    IsDisabled = target.IsTargetDestroyed,
                    IsBeingCaptured = target.IsBeingCaptured
                });
            }

            return new CampaignRuntimeSnapshotPacket
            {
                // Sequence is assigned in BroadcastSnapshot only when the
                // snapshot actually goes out (dirty gate may skip this build).
                TicketsBlue = _runtime.TicketsBlue,
                TicketsRed = _runtime.TicketsRed,
                PilotsAvailable = _runtime.PilotsAvailable,
                IsMissionComplete = _runtime.IsMissionComplete,
                CompletionReason = (byte)_runtime.CompletedReason,
                CurrentTimeSeconds = GetCurrentTimeSeconds(),
                Objectives = objectives.ToArray(),
                StrategicTargets = targets.ToArray()
            };
        }

        private void HandleObjectiveComplete(ArenaObjective objective)
        {
            if (!_session.IsHost || objective == null)
                return;
            Log.Info(Tag, $"Objective complete '{objective.Name}'; broadcasting to clients");
            BroadcastReliable(PacketType.CampaignObjectiveEvent, PacketSerializer.SerializeCampaignObjectiveEvent(
                new CampaignObjectiveEventPacket
                {
                    ObjectiveName = objective.Name,
                    DisplayName = objective.GetObjectiveName(),
                    Completed = true,
                    Failed = false,
                    IsPrimary = objective.IsPrimary
                }));
        }

        private void HandleObjectiveFailed(ArenaObjective objective)
        {
            if (!_session.IsHost || objective == null)
                return;
            BroadcastReliable(PacketType.CampaignObjectiveEvent, PacketSerializer.SerializeCampaignObjectiveEvent(
                new CampaignObjectiveEventPacket
                {
                    ObjectiveName = objective.Name,
                    DisplayName = objective.GetObjectiveName(),
                    Completed = false,
                    Failed = true,
                    IsPrimary = objective.IsPrimary
                }));
        }

        private void HandleArenaAttrition(ArenaAttritionEvent attrition)
        {
            if (!_session.IsHost)
                return;
            BroadcastReliable(PacketType.CampaignAttritionEvent, PacketSerializer.SerializeCampaignAttritionEvent(
                new CampaignAttritionEventPacket
                {
                    Coalition = (byte)attrition.Coalition,
                    Damage = attrition.Damage,
                    CurrentTickets = attrition.CurrentTickets,
                    MaxTickets = attrition.MaxTickets
                }));

            // The native display's own event handler skips the update while its
            // gameObject is inactive (map screens toggle it), leaving the host's
            // bars stale; pull the runtime values in unconditionally like the
            // client packet path does.
            try
            {
                ArenaGame.Instance?.AttritionDisplay?.SyncWithCurrentState();
            }
            catch { }
        }

        private void HandleStrategicTargetCapturing(StrategicTargetCapturingEvent evt)
        {
            if (!_session.IsHost || evt.Target == null)
                return;
            Log.Info(Tag, $"Strategic target '{evt.Target.name}' being captured by {evt.BeingCaptureByFaction?.Name}; broadcasting");
            BroadcastStrategicTargetEvent(evt.Target, eventType: 1, evt.BeingCaptureByFaction?.Name, evt.BeingCapturedBy);
        }

        private void HandleStrategicTargetCaptured(StrategicTargetCapturedEvent evt)
        {
            if (!_session.IsHost || evt.Target == null)
                return;
            BroadcastStrategicTargetEvent(evt.Target, eventType: 2, evt.CapturedByFaction?.Name, evt.CapturedByCoalition);
        }

        private void HandleStrategicTargetDisabled(StrategicTargetDisabledEvent evt)
        {
            if (!_session.IsHost || evt.Target == null)
                return;
            BroadcastStrategicTargetEvent(evt.Target, eventType: 3, evt.Target.Faction?.Name, evt.Target.Coalition);
        }

        private void BroadcastStrategicTargetEvent(StrategicTarget2 target, byte eventType, string factionName, Coalition coalition)
        {
            BroadcastReliable(PacketType.CampaignStrategicTargetEvent, PacketSerializer.SerializeCampaignStrategicTargetEvent(
                new CampaignStrategicTargetEventPacket
                {
                    TargetName = target.name ?? "",
                    DisplayName = target.DisplayName ?? "",
                    FactionName = factionName ?? "",
                    Coalition = (byte)coalition,
                    EventType = eventType,
                    Strength = target.Strength,
                    StrengthMax = target.StrengthMax,
                    Supply = target.Supply,
                    IsDisabled = target.IsTargetDestroyed,
                    IsBeingCaptured = target.IsBeingCaptured
                }));
        }

        private void HandleArenaComplete(ArenaCompleteEvent complete)
        {
            if (!_session.IsHost || _missionCompleteBroadcasted)
                return;
            _missionCompleteBroadcasted = true;
            BroadcastMissionComplete();
        }

        private void BroadcastMissionComplete()
        {
            BroadcastMissionComplete(null, null);
        }

        private void BroadcastMissionComplete(bool? successOverride, ArenaMissionCompleteReason? reasonOverride)
        {
            var reason = reasonOverride ?? _runtime?.CompletedReason ?? ArenaMissionCompleteReason.InProgress;
            bool success = successOverride ?? IsSuccessReason(reason);
            BroadcastReliable(PacketType.CampaignMissionComplete, PacketSerializer.SerializeCampaignMissionComplete(
                new CampaignMissionCompletePacket
                {
                    Success = success,
                    Reason = (byte)reason,
                    TicketsBlue = _runtime?.TicketsBlue ?? 0,
                    TicketsRed = _runtime?.TicketsRed ?? 0,
                    PilotsAvailable = _runtime?.PilotsAvailable ?? 0
                }));
            OnMissionCompleted?.Invoke(success);
        }

        private static bool IsNewerSequence(uint incoming, uint last)
        {
            uint delta = unchecked(incoming - last);
            return delta != 0u && delta < 0x80000000u;
        }

        private static bool IsSuccessReason(ArenaMissionCompleteReason reason)
        {
            return reason == ArenaMissionCompleteReason.PrimaryObjectivesComplete
                || reason == ArenaMissionCompleteReason.AttritionSuccess;
        }

        private void BroadcastReliable(PacketType type, byte[] payload)
        {
            var writer = PacketWriter.Acquire();
            writer.Write(_session.SessionId); writer.Write(_session.MatchId); writer.Write(payload);
            _connection.BroadcastReliable(PacketSerializer.Serialize(type, writer.ToArray()));
        }

        private byte[] ReadScopedPayload(byte[] data)
        {
            var (_, payload) = PacketSerializer.Deserialize(data);
            var reader = PacketReader.Acquire(payload);
            try
            {
                var phase = _session.StateMachine.CurrentState;
                ulong session = reader.ReadUInt64(); uint match = reader.ReadUInt32();
                if (session == 0 || session != _session.SessionId || match == 0 || match != _session.MatchId
                    || (phase != Core.GameState.Loading && phase != Core.GameState.CatchingUp && phase != Core.GameState.Spawning && phase != Core.GameState.InGame && phase != Core.GameState.Respawning))
                { RejectedRuntimePacketCount++; return null; }
                return reader.ReadBytes(reader.Length - reader.Position);
            }
            catch (System.IO.IOException) { RejectedRuntimePacketCount++; return null; }
            finally { reader.Release(); }
        }

        private void HandleMissionStartRaw(ulong from, byte[] data)
        {
            if (_session.IsHost && from != _session.LocalPeerId)
            {
                RejectedRuntimePacketCount++;
                Log.Warning(Tag, $"Rejected CampaignMissionStart from peer {from}; host controls campaign runtime");
                return;
            }
            if (_session.IsHost) return;
            if (!IsFromHost(from, "CampaignMissionStart")) return;

            var payload = ReadScopedPayload(data);
            if (payload == null) return;
            ValidateMissionAgainstSelection(PacketSerializer.DeserializeCampaignMissionStart(payload));
        }

        // Cross-check the host's authoritative mission start against this client's
        // own lobby selection and local catalog resolution. Warn-only: the client
        // already drives its arena from the synced selection, so a mismatch is a
        // diagnostic for divergent campaign data rather than a hard failure.
        private void ValidateMissionAgainstSelection(CampaignMissionStartPacket packet)
        {
            // Store host's current time for initial time-of-day sync, and apply
            // it right away when the environment is already up: waiting for the
            // next snapshot can leave the client on the wrong clock for several
            // seconds (the dirty gate holds unchanged snapshots for up to
            // ForcedSnapshotInterval).
            _hostCurrentTimeSeconds = packet.CurrentTimeSeconds;
            TryApplyAuthoritativeTime(packet.CurrentTimeSeconds, "mission start");

            var selection = _session.CampaignMission;
            if (!string.Equals(selection.CampaignName, packet.CampaignName, StringComparison.Ordinal)
                || !string.Equals(selection.CampaignMissionName, packet.CampaignMissionName, StringComparison.Ordinal)
                || !string.Equals(selection.ArenaMissionName, packet.ArenaMissionName, StringComparison.Ordinal))
            {
                Log.Warning(Tag, $"Campaign mission mismatch: host started '{packet.CampaignName}/{packet.CampaignMissionName}->{packet.ArenaMissionName}' "
                    + $"but local lobby selection is '{selection.CampaignName}/{selection.CampaignMissionName}->{selection.ArenaMissionName}'");
                return;
            }

            var descriptor = _catalog.Resolve(selection);
            if (descriptor == null)
            {
                Log.Warning(Tag, $"Campaign mission '{packet.ArenaMissionName}' could not be resolved from local game data; this client may not load the same mission as the host");
                return;
            }

            if (!string.IsNullOrEmpty(packet.MapName)
                && !string.Equals(descriptor.MapName, packet.MapName, StringComparison.Ordinal))
            {
                Log.Warning(Tag, $"Campaign map mismatch for '{packet.ArenaMissionName}': host map '{packet.MapName}' vs local '{descriptor.MapName}'");
                return;
            }

            Log.Info(Tag, $"Campaign mission start validated: {packet.CampaignName}/{packet.CampaignMissionName} -> {packet.ArenaMissionName} ({descriptor.MapName})");
        }

        private void HandleObjectiveEventRaw(ulong from, byte[] data)
        {
            if (!CanAcceptHostRuntimePacket(from, "CampaignObjectiveEvent"))
                return;

            var payload = ReadScopedPayload(data);
            if (payload == null) return;
            var packet = PacketSerializer.DeserializeCampaignObjectiveEvent(payload);
            // Apply the objective change immediately (low-latency) so the briefing
            // objectives panel updates without waiting for the 1 Hz snapshot.
            ApplyObjectiveStates(new[]
            {
                new CampaignObjectiveState
                {
                    ObjectiveName = packet.ObjectiveName,
                    Completed = packet.Completed,
                    Failed = packet.Failed
                }
            });

            // Show the same on-screen banner the host's native runtime shows.
            // (Host already showed it locally when its runtime fired the event.)
            if (!_session.IsHost)
            {
                string name = string.IsNullOrWhiteSpace(packet.DisplayName) ? packet.ObjectiveName : packet.DisplayName;
                if (packet.Completed)
                    ShowFlightMessage("Objective Completed: " + name, objectiveSound: true);
                else if (packet.Failed)
                    ShowFlightMessage("Objective Failed: " + name, objectiveSound: false);
            }
        }

        private static void ShowFlightMessage(string text, bool objectiveSound)
        {
            try
            {
                FlightMessages2.AddMessage(
                    text,
                    FlightMessageType.Mission,
                    objectiveSound ? FlightMessageSound.ObjectiveComplete : FlightMessageSound.None,
                    20f);
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to show flight message: {ex.Message}");
            }
        }

        private void HandleAttritionEventRaw(ulong from, byte[] data)
        {
            if (!CanAcceptHostRuntimePacket(from, "CampaignAttritionEvent"))
                return;

            var payload = ReadScopedPayload(data);
            if (payload == null) return;
            var packet = PacketSerializer.DeserializeCampaignAttritionEvent(payload);
            ApplyAttrition(packet);
        }

        private void HandleStrategicTargetEventRaw(ulong from, byte[] data)
        {
            if (!CanAcceptHostRuntimePacket(from, "CampaignStrategicTargetEvent"))
                return;

            var payload = ReadScopedPayload(data);
            if (payload == null) return;
            var packet = PacketSerializer.DeserializeCampaignStrategicTargetEvent(payload);
            ApplyStrategicTarget(packet);

            // EventType 1 = being captured: show the native banner on clients.
            // (Captured/disabled drive objective-complete events, which show their
            // own banner via HandleObjectiveEventRaw.)
            if (!_session.IsHost && packet.EventType == 1)
            {
                string displayName = string.IsNullOrWhiteSpace(packet.DisplayName) ? packet.TargetName : packet.DisplayName;
                bool friendly = ArenaGame.Instance != null
                    && (Coalition)packet.Coalition == ArenaGame.Instance.PlayerCoalition;
                string text = friendly
                    ? $"{displayName} is being captured by our forces!"
                    : $"{displayName} is being captured by {ResolveFactionDisplayName(packet.FactionName)}!";
                ShowFlightMessage(text, objectiveSound: true);
            }
        }

        private static string ResolveFactionDisplayName(string factionName)
        {
            if (string.IsNullOrWhiteSpace(factionName))
                return "enemy forces";
            try
            {
                var faction = GameDataFactions.GetByName(factionName);
                if (faction != null && !string.IsNullOrWhiteSpace(faction.DisplayName))
                    return faction.DisplayName;
            }
            catch { }
            return factionName;
        }

        private void HandleMissionCompleteRaw(ulong from, byte[] data)
        {
            if (!CanAcceptHostRuntimePacket(from, "CampaignMissionComplete"))
                return;

            var payload = ReadScopedPayload(data);
            if (payload == null) return;
            var packet = PacketSerializer.DeserializeCampaignMissionComplete(payload);
            ApplyMissionComplete(packet);
        }

        private bool CanAcceptHostRuntimePacket(ulong from, string packetName)
        {
            if (_session.IsHost)
            {
                if (from == _session.LocalPeerId)
                    return true;
                RejectedRuntimePacketCount++;
                Log.Warning(Tag, $"Rejected {packetName} from peer {from}; host controls campaign runtime");
                return false;
            }

            if (IsFromHost(from, packetName))
                return true;

            RejectedRuntimePacketCount++;
            return false;
        }

        private static bool IsFromHost(ulong from, string packetName)
        {
            if (from == 1)
                return true;
            Log.Warning(Tag, $"Rejected {packetName} from non-host peer {from}");
            return false;
        }


        private void ApplySnapshotClock(CampaignRuntimeSnapshotPacket packet)
        {
            // Track the freshest authoritative clock so any later fallback apply
            // (ApplyBestKnownMissionTime / Plugin.ApplyCampaignTimeOfDay) uses it
            // instead of the mission's designed start hour.
            if (packet.CurrentTimeSeconds > 0f)
                _hostCurrentTimeSeconds = packet.CurrentTimeSeconds;

            // Sync time-of-day when TimePasses is enabled to prevent drift from
            // staggered mission loads. Rate-limited to avoid jitter from packet timing.
            // On first sync, enable timescale so time advances from the synced value.
            if (_missionTimePasses)
            {
                bool shouldSync = UnityEngine.Time.time - _lastTimeSyncTime >= TimeSyncInterval;
                bool isFirstSync = _lastTimeSyncTime == 0f;

                if (shouldSync || isFirstSync)
                {
                    _lastTimeSyncTime = UnityEngine.Time.time;
                    try
                    {
                        var env = Falcon.World.Environment.Instance;
                        if (env != null && packet.CurrentTimeSeconds > 0f)
                        {
                            env.SetTimeOfDaySeconds(packet.CurrentTimeSeconds);
                            // Enable timescale after first sync so time advances from
                            // the correct value (avoids jarring jump at mission start).
                            if (env.Timescale == 0f)
                                env.Timescale = 48f;
                            Log.Debug(Tag, $"Time synced to {packet.CurrentTimeSeconds:F1}s (first={isFirstSync})");
                        }
                    }
                    catch { }
                }
            }

            try
            {
                ArenaGame.Instance?.AttritionDisplay?.SyncWithCurrentState();
            }
            catch { }
        }

        private void ApplyAttrition(CampaignAttritionEventPacket packet)
        {
            if (_runtime == null)
                return;

            if ((Coalition)packet.Coalition == Coalition.Blue)
                _runtime.TicketsBlue = packet.CurrentTickets;
            else if ((Coalition)packet.Coalition == Coalition.Red)
                _runtime.TicketsRed = packet.CurrentTickets;

            // The native ticket bars only repaint from OnArenaAttrition, which
            // never fires on clients (attrition is host-authoritative) — pull
            // the new values into the UI now instead of waiting for the next
            // 5s snapshot's SyncWithCurrentState().
            try
            {
                ArenaGame.Instance?.AttritionDisplay?.SyncWithCurrentState();
            }
            catch { }
        }

        private void ApplyStrategicTarget(CampaignStrategicTargetEventPacket packet)
        {
            ApplyStrategicTargetState(new CampaignStrategicTargetState
            {
                TargetName = packet.TargetName,
                FactionName = packet.FactionName,
                Coalition = packet.Coalition,
                Strength = packet.Strength,
                StrengthMax = packet.StrengthMax,
                Supply = packet.Supply,
                IsDisabled = packet.IsDisabled,
                IsBeingCaptured = packet.IsBeingCaptured
            });
        }

        private void ApplyStrategicTargetState(CampaignStrategicTargetState state)
        {
            if (string.IsNullOrWhiteSpace(state.TargetName))
                return;
            if (!StrategicTarget2.AllLoadedTargetsByMapName.TryGetValue(state.TargetName, out var target))
                return;
            if (target == null || !string.Equals(target.name, state.TargetName, StringComparison.Ordinal)) return;

            // Skip the native faction re-apply when unchanged (perf plan 3.6):
            // SetFaction does a faction lookup and visual refresh per call, and
            // snapshots re-send every target's state.
            if (!string.IsNullOrWhiteSpace(state.FactionName)
                && !string.Equals(target.Faction?.Name, state.FactionName, StringComparison.Ordinal))
                target.SetFaction(state.FactionName);
            target.Strength = state.Strength;
            target.StrengthMax = state.StrengthMax;
            target.Supply = state.Supply;
            target.IsBeingCaptured = state.IsBeingCaptured;
            target.IsTargetArenaActive = true;

            // IsTargetDestroyed has a private setter natively; clients never run the
            // critical-building destruction that flips it, so mirror it from the host.
            // Skip the Traverse reflection write when the value already matches
            // (perf plan 3.6) — it allocates a Traverse chain per target per snapshot.
            if (target.IsTargetDestroyed != state.IsDisabled)
            {
                try
                {
                    HarmonyLib.Traverse.Create(target).Property("IsTargetDestroyed").SetValue(state.IsDisabled);
                }
                catch { }
            }
        }

        // Mirror host objective completion/failure into the client runtime's
        // private CompletedObjectives/FailedObjectives sets so the briefing
        // objectives panel (WasObjectiveAlreadyCompleted/Failed) reflects reality.
        private void ApplyObjectiveStates(CampaignObjectiveState[] objectives)
        {
            if (_runtime == null || objectives == null || objectives.Length == 0)
                return;

            try
            {
                var completed = HarmonyLib.Traverse.Create(_runtime).Field("CompletedObjectives").GetValue() as HashSet<string>;
                var failed = HarmonyLib.Traverse.Create(_runtime).Field("FailedObjectives").GetValue() as HashSet<string>;
                if (completed == null || failed == null)
                    return;

                foreach (var obj in objectives)
                {
                    if (string.IsNullOrEmpty(obj.ObjectiveName))
                        continue;
                    if (obj.Completed)
                    {
                        completed.Add(obj.ObjectiveName);
                        failed.Remove(obj.ObjectiveName);
                    }
                    else if (obj.Failed)
                    {
                        failed.Add(obj.ObjectiveName);
                        completed.Remove(obj.ObjectiveName);
                    }
                    else
                    {
                        completed.Remove(obj.ObjectiveName);
                        failed.Remove(obj.ObjectiveName);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to apply campaign objective states: {ex.Message}");
            }
        }

        private void ApplyMissionComplete(CampaignMissionCompletePacket packet)
        {
            if (_runtime == null)
                return;
            _runtime.TicketsBlue = packet.TicketsBlue;
            _runtime.TicketsRed = packet.TicketsRed;
            _runtime.PilotsAvailable = packet.PilotsAvailable;
            SetRuntimeMissionComplete(packet.Reason);

            try
            {
                if (packet.Success)
                    ArenaGame.Instance?.MenuUI?.ShowMissionCompleteText(true);
                else
                    ArenaGame.Instance?.MenuUI?.ShowMissionFailedText(true);
            }
            catch { }

            OnMissionCompleted?.Invoke(packet.Success);
        }

        private void SetRuntimeMissionComplete(byte reason)
        {
            try
            {
                _runtime.CompletedReason = (ArenaMissionCompleteReason)reason;
                HarmonyLib.Traverse.Create(_runtime).Property("IsMissionComplete").SetValue(true);
                SetArenaGameProperty("IsArenaMissionComplete", true);
                if (StrategicTarget2.IsArenaRunning) StrategicTarget2.StopArenaLogic();
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to apply mission completion: {ex.Message}");
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TeardownRuntimeOnly()
        {
            try
            {
                MissionEvents.OnArenaObjectiveComplete = (Action<ArenaObjective>)Delegate.Remove(
                    MissionEvents.OnArenaObjectiveComplete,
                    new Action<ArenaObjective>(HandleObjectiveComplete));
                MissionEvents.OnArenaObjectiveFailed = (Action<ArenaObjective>)Delegate.Remove(
                    MissionEvents.OnArenaObjectiveFailed,
                    new Action<ArenaObjective>(HandleObjectiveFailed));
                MissionEvents.OnArenaAttrition = (Action<ArenaAttritionEvent>)Delegate.Remove(
                    MissionEvents.OnArenaAttrition,
                    new Action<ArenaAttritionEvent>(HandleArenaAttrition));
                MissionEvents.OnStrategicTargetBeingCaptured = (Action<StrategicTargetCapturingEvent>)Delegate.Remove(
                    MissionEvents.OnStrategicTargetBeingCaptured,
                    new Action<StrategicTargetCapturingEvent>(HandleStrategicTargetCapturing));
                MissionEvents.OnStrategicTargetCaptured = (Action<StrategicTargetCapturedEvent>)Delegate.Remove(
                    MissionEvents.OnStrategicTargetCaptured,
                    new Action<StrategicTargetCapturedEvent>(HandleStrategicTargetCaptured));
                MissionEvents.OnStrategicTargetDisabled = (Action<StrategicTargetDisabledEvent>)Delegate.Remove(
                    MissionEvents.OnStrategicTargetDisabled,
                    new Action<StrategicTargetDisabledEvent>(HandleStrategicTargetDisabled));
                MissionEvents.OnArenaSuccess = (Action<ArenaCompleteEvent>)Delegate.Remove(
                    MissionEvents.OnArenaSuccess,
                    new Action<ArenaCompleteEvent>(HandleArenaComplete));
                MissionEvents.OnArenaFail = (Action<ArenaCompleteEvent>)Delegate.Remove(
                    MissionEvents.OnArenaFail,
                    new Action<ArenaCompleteEvent>(HandleArenaComplete));
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Campaign event teardown skipped: {ex}");
            }

            // Each teardown step below is guarded independently so a single
            // failing native/UI object (e.g. a destroyed Unity component)
            // cannot skip the remaining cleanup. Unity objects are checked with
            // explicit `!= null` (Unity's overloaded operator treats destroyed
            // objects as null, which `?.` does not).
            try
            {
                var arenaGame = ArenaGame.Instance;
                if (arenaGame != null && arenaGame.AttritionDisplay != null)
                    arenaGame.AttritionDisplay.Shutdown();
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Campaign attrition display shutdown failed: {ex}");
            }

            // Native components (e.g. ArenaAttritionDisplay) subscribe instance
            // handlers to the static MissionEvents delegates and can be destroyed
            // between mission restarts while still subscribed — the destroyed-object
            // `!= null` guard above intentionally skips their Shutdown(), leaving
            // the stale subscription behind. When the restarted mission's
            // ArenaMissionRuntime.ApplyTicketDamageFromDestruction later invokes
            // OnArenaAttrition, the stale handler throws MissingReferenceException
            // (surfaced as "native ticket damage failed: Exception has been thrown
            // by the target of an invocation.") and can block ticket-based mission
            // completion. Scrub destroyed subscribers here: TeardownRuntimeOnly
            // also runs at the top of InitializeArenaRuntime, i.e. right before
            // the next mission's first attrition event.
            try
            {
                int removed = MissionEventCleanup.RemoveDestroyedSubscribers(
                    typeof(MissionEvents),
                    (field, error) => Log.Warning(Tag, $"MissionEvents cleanup skipped {field}: {error}"));
                if (removed > 0)
                    Log.Info(Tag, $"Removed {removed} destroyed MissionEvents subscriber(s) before mission (re)start");
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"MissionEvents stale-subscriber cleanup failed: {ex.Message}");
            }

            try
            {
                _runtime?.FinishRunning();
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Campaign runtime finish failed: {ex}");
            }

            try
            {
                StrategicTarget2.StopArenaLogic();
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Campaign strategic target stop failed: {ex}");
            }

            try
            {
                StrategicTarget2.DisableAllTargets();
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Campaign strategic target disable failed: {ex}");
            }

            try
            {
                var arenaGame = ArenaGame.Instance;
                if (arenaGame != null)
                {
                    SetArenaGameProperty("Runtime", null);
                    SetArenaGameProperty("IsArenaRunning", false);
                    SetArenaGameProperty("IsArenaSortieRunning", false);
                    TCAMultiplayer.UI.MapMenuUI.HideForTeardown(arenaGame.MenuUI);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Campaign arena state reset failed: {ex}");
            }

            _runtime = null;
            _missionParams = null;
            _missionCompleteBroadcasted = false;
            _awardedCompletedObjectives.Clear();
            _objectiveBaselineCaptured = false;
            _lastAppliedSnapshotSequence = 0;
            _hasAppliedSnapshot = false;
            _lastSentSnapshotHash = 0;
            _hasSentSnapshotHash = false;
            _lastSnapshotSentTime = 0f;
            // Re-arm the client's immediate first time sync for the next mission
            // (retry/new mission re-runs InitializeArenaRuntime through here).
            // _hostCurrentTimeSeconds is intentionally NOT cleared: the next
            // mission's CampaignMissionStart may already have arrived while this
            // client was still loading, and a stale value is still a closer
            // fallback than the designed start hour until fresh packets land.
            _lastTimeSyncTime = 0f;
            _entityStateManager?.Reset();
        }

        /// <summary>
        /// Apply the best-known campaign clock to the environment immediately:
        /// the host's authoritative time when we already have it (client received
        /// CampaignMissionStart before the arena finished initializing), otherwise
        /// the mission's designed StartTimeHours as a local fallback. Timescale is
        /// deliberately left alone — Plugin.ApplyCampaignTimeOfDay owns it.
        /// </summary>
        private void ApplyBestKnownMissionTime()
        {
            try
            {
                var env = Falcon.World.Environment.Instance;
                if (env == null)
                    return;

                bool useHostTime = !_session.IsHost && _hostCurrentTimeSeconds > 0f;
                float seconds = useHostTime
                    ? _hostCurrentTimeSeconds
                    : _missionStartTimeHours * 3600f;
                env.SetTimeOfDaySeconds(seconds);
                Log.Info(Tag, $"Applied best-known campaign time {seconds:F0}s "
                    + (useHostTime ? "(host authoritative)" : $"(mission start {_missionStartTimeHours:0.0}h fallback)"));
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to apply campaign mission time: {ex.Message}");
            }
        }

        /// <summary>
        /// Client-side immediate authoritative time apply. Used when the host's
        /// clock arrives out-of-band (CampaignMissionStart) so clients don't wait
        /// for the next runtime snapshot — the dirty gate can legitimately hold an
        /// unchanged snapshot for up to ForcedSnapshotInterval. No-op while the
        /// arena/flight environment isn't up yet; in that case the value is kept
        /// in _hostCurrentTimeSeconds and applied by ApplyBestKnownMissionTime.
        /// </summary>
        private void TryApplyAuthoritativeTime(float currentTimeSeconds, string source)
        {
            if (_session.IsHost || currentTimeSeconds <= 0f)
                return;

            try
            {
                var env = Falcon.World.Environment.Instance;
                if (env == null)
                    return;
                env.SetTimeOfDaySeconds(currentTimeSeconds);
                // Count as a completed sync so the snapshot path's rate limiter
                // doesn't immediately re-apply and cause a double jump.
                _lastTimeSyncTime = UnityEngine.Time.time;
                Log.Debug(Tag, $"Applied authoritative campaign time {currentTimeSeconds:F1}s from {source}");
            }
            catch { }
        }

        private static float GetCurrentTimeSeconds()
        {
            try
            {
                var env = Falcon.World.Environment.Instance;
                if (env == null) return 0f;
                var field = typeof(Falcon.World.Environment).GetField("TimeOfDaySeconds",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                return field != null ? (float)field.GetValue(env) : 0f;
            }
            catch
            {
                return 0f;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _router.Unregister(PacketType.CampaignMissionStart, HandleMissionStartRaw);
            _router.Unregister(PacketType.CampaignObjectiveEvent, HandleObjectiveEventRaw);
            _router.Unregister(PacketType.CampaignAttritionEvent, HandleAttritionEventRaw);
            _router.Unregister(PacketType.CampaignStrategicTargetEvent, HandleStrategicTargetEventRaw);
            _router.Unregister(PacketType.CampaignMissionComplete, HandleMissionCompleteRaw);
            OnMissionStarted = null;
            OnMissionCompleted = null;

            if (_arenaSceneLoaded)
                DisposeNativeArena();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void DisposeNativeArena()
        {
            TeardownRuntimeOnly();
            // PluginRunner owns and awaits the Arena/FlightGame scene teardown.
            _arenaSceneLoaded = false;
        }
    }

    /// <summary>
    /// Removes stale subscribers from native static mission-event delegate fields
    /// (Falcon.Game2.MissionEvents). Native MonoBehaviours such as
    /// ArenaAttritionDisplay subscribe instance handlers to those static delegates
    /// and can be destroyed between Campaign PvE mission restarts while still
    /// subscribed; invoking them later throws MissingReferenceException (surfaced
    /// as TargetInvocationException from reflection callers like
    /// ArenaMissionRuntimePatch). The delegate-filtering core is pure so it can be
    /// unit tested without a Unity runtime.
    /// </summary>
    public static class MissionEventCleanup
    {
        /// <summary>
        /// Pure core: returns <paramref name="source"/> without the invocations
        /// whose Target matches <paramref name="isStale"/>. Static-method
        /// subscribers (Target == null) are always kept. Returns the original
        /// delegate instance when nothing was removed, and null when every
        /// invocation was stale.
        /// </summary>
        public static Delegate RemoveStaleInvocations(Delegate source, Func<object, bool> isStale)
        {
            if (source == null || isStale == null)
                return source;

            Delegate result = source;
            foreach (var invocation in source.GetInvocationList())
            {
                object target = invocation.Target;
                if (target != null && isStale(target))
                    result = Delegate.Remove(result, invocation);
            }
            return result;
        }

        /// <summary>
        /// True when the delegate target is a UnityEngine.Object whose native half
        /// has been destroyed (Unity's overloaded == reports destroyed objects as
        /// null while the managed wrapper is still reachable from the delegate).
        /// </summary>
        public static bool IsDestroyedUnityObject(object target)
            => target is UnityEngine.Object unityObject && unityObject == null;

        /// <summary>
        /// Scrubs every static delegate field of <paramref name="eventsType"/>
        /// (covers OnArenaAttrition plus all other mission-event delegates without
        /// hard-coding field names). Reflection-only and defensive: no-ops when
        /// the type is null or has no delegate fields, and a failure on one field
        /// never stops the rest. Returns the number of invocations removed.
        /// </summary>
        public static int RemoveStaleSubscribers(Type eventsType, Func<object, bool> isStale,
            Action<string, string> onFieldError = null)
        {
            if (eventsType == null || isStale == null)
                return 0;

            FieldInfo[] fields;
            try
            {
                fields = eventsType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            }
            catch (Exception ex)
            {
                onFieldError?.Invoke(eventsType.Name, ex.Message);
                return 0;
            }

            int removed = 0;
            foreach (var field in fields)
            {
                if (!typeof(Delegate).IsAssignableFrom(field.FieldType))
                    continue;
                try
                {
                    var current = (Delegate)field.GetValue(null);
                    if (current == null)
                        continue;
                    var cleaned = RemoveStaleInvocations(current, isStale);
                    if (ReferenceEquals(cleaned, current))
                        continue;
                    removed += current.GetInvocationList().Length
                        - (cleaned?.GetInvocationList().Length ?? 0);
                    // Reflection write to a static delegate field is fine on
                    // Mono (BepInEx/Falcon today) but would silently no-op or
                    // throw under IL2CPP — revisit if the game ever switches
                    // scripting backends.
                    field.SetValue(null, cleaned);
                }
                catch (Exception ex)
                {
                    onFieldError?.Invoke(field.Name, ex.Message);
                }
            }
            return removed;
        }

        /// <summary>
        /// Convenience wrapper: removes subscribers whose target is a destroyed
        /// UnityEngine.Object from every static delegate field of the given type.
        /// </summary>
        public static int RemoveDestroyedSubscribers(Type eventsType, Action<string, string> onFieldError = null)
            => RemoveStaleSubscribers(eventsType, IsDestroyedUnityObject, onFieldError);
    }
}
