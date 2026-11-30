using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using TCAMultiplayer.Core;
using UnityEngine;

namespace TCAMultiplayer.Updating
{
    // Lives before gameplay initialization and uses only Unity/BepInEx/runtime types.
    public sealed class UpdateHost : MonoBehaviour
    {
        public static UpdateHost Instance { get; private set; }
        public string Status { get; private set; } = "";
        public UpdateDecision Available { get; private set; }
        public StagedUpdate Staged { get; private set; }
        public bool GameplayReady { get; private set; }
        public Func<bool> CanPrompt;
        private ModUpdater _updater;
        private Task<UpdateDecision> _check;
        private Task<StagedUpdate> _download;
        private IDisposable _gameplay;
        private GameIdentity _game;
        private string _pluginPath;
        private float _checkAt;
        private bool _initialCheck;
        private bool _starting;
        private bool _failed;
        private bool _hidden;
        private bool _stopped;
        public bool Busy => _check != null || _download != null;

        public void Initialize()
        {
            Instance = this;
            _pluginPath = typeof(UpdateHost).Assembly.Location;
            _game = Capture();
            _updater = new ModUpdater(new UpdateSettings { CurrentVersion = PluginMetadata.Version,
                CurrentPluginPath = _pluginPath, CatalogUrl = ModConfig.UpdateCatalogUrl.Value,
                AllowExperimental = ModConfig.AllowExperimentalUpdates.Value });
            _checkAt = Time.realtimeSinceStartup + 5;
            try
            {
                if (UpdateInstaller.BeginStartup(_pluginPath) != null)
                {
                    _failed = true;
                    Staged = UpdateInstaller.Recover(_pluginPath, _game);
                    SetStatus(Staged != null ? "The previous update did not start successfully. Restart to restore the compatible backup."
                        : "The previous update did not start successfully. Check for a compatible replacement.");
                }
                else
                {
                    Staged = UpdateInstaller.Resume(_pluginPath, _game);
                    if (_game.BuiltInCompatible) StartGameplay();
                    else SetStatus("This TCAMP build does not support the detected game. Multiplayer is disabled; updates remain available.");
                }
            }
            catch (Exception ex) { GameplayFailed(ex); }
        }

        private GameIdentity Capture() => GameIdentity.Capture(Application.version, Application.dataPath);

        private void StartGameplay()
        {
            if (_starting || _failed || GameplayReady) return;
            _starting = true;
            try
            {
                // Reflection keeps unsupported native game types out of the bootstrap's JIT path.
                var type = typeof(UpdateHost).Assembly.GetType("TCAMultiplayer.GameplayBootstrap", true);
                _gameplay = (IDisposable)type.GetMethod("Begin", BindingFlags.Public | BindingFlags.Static).Invoke(null, null);
            }
            catch (Exception ex) { GameplayFailed(ex.InnerException ?? ex); }
        }

        public void MarkGameplayReady()
        {
            GameplayReady = true;
            UpdateInstaller.MarkHealthy(_pluginPath);
            if (Staged == null) SetStatus("TCAMP " + PluginMetadata.Version + " · game build verified");
        }

        public void GameplayFailed(Exception error)
        {
            _failed = true;
            GameplayReady = false;
            _gameplay?.Dispose();
            _gameplay = null;
            try { Staged = UpdateInstaller.Recover(_pluginPath, Capture()); }
            catch (Exception recovery) { Log.Warning("UPDATER", "Recovery: " + recovery.Message); }
            SetStatus("Multiplayer could not start: " + error.Message
                + (Staged != null ? " A compatible backup is ready to restore." : " Check for a compatible update."));
            Log.Error("PLUGIN", error.ToString());
        }

        public void Check()
        {
            if (Busy || _stopped) return;
            _game = Capture();
            Available = null;
            SetStatus("Checking compatible TCAMP releases...");
            _check = _updater.CheckAsync(_game);
        }

        public void Download(UpdateDecision decision)
        {
            if (Busy || _stopped || CanPrompt?.Invoke() == false) return;
            _download = _updater.StageAsync(decision, Capture());
            Available = null;
            SetStatus("Downloading and verifying TCAMP " + decision.Package.Version + "...");
        }

        public void Restart()
        {
            if (Busy || _stopped || CanPrompt?.Invoke() == false) return;
            if (UpdateInstaller.StartApply(Staged, Capture(), out var error)) Application.Quit();
            else SetStatus(error);
        }

        public void DismissAvailable() { Available = null; SetStatus("Update skipped. Your installed files are unchanged."); }
        public void SetStatus(string message) { Status = message; Log.Info("UPDATER", message); }

        private void Update()
        {
            if (_stopped) return;
            if (!_initialCheck && Time.realtimeSinceStartup >= _checkAt)
            {
                _initialCheck = true;
                if (ModConfig.CheckForUpdatesOnLaunch.Value && Staged == null) Check();
            }
            if (_check?.IsCompleted == true)
            {
                var task = _check; _check = null;
                try
                {
                    var decision = task.GetAwaiter().GetResult();
                    if (!decision.Game.SameInstallation(Capture())) { SetStatus("Game identity changed. Check for updates again."); return; }
                    Available = decision.Package != null ? decision : null;
                    SetStatus(decision.Message);
                    if (decision.InstalledCompatible && !_failed) StartGameplay();
                }
                catch (Exception ex) { SetStatus("Update check unavailable: " + ex.Message); }
            }
            if (_download?.IsCompleted == true)
            {
                var task = _download; _download = null;
                try
                {
                    var stage = task.GetAwaiter().GetResult();
                    if (!stage.Game.SameInstallation(Capture())) { SetStatus("Game identity changed. Staged update will not be applied."); return; }
                    Staged = stage;
                    SetStatus("TCAMP " + Staged.Version + " verified. Restart to install, or leave it staged for later.");
                }
                catch (Exception ex) { SetStatus("Update failed: " + ex.Message); }
            }
        }

        private void OnGUI()
        {
            if (GameplayReady || _hidden || _stopped || Application.isBatchMode) return;
            float width = Math.Min(540, Screen.width - 24);
            GUILayout.BeginArea(new Rect((Screen.width - width) / 2, 40, width, 320), GUI.skin.box);
            GUILayout.Label("TCAMP " + PluginMetadata.Version);
            GUILayout.Label(Status, new GUIStyle(GUI.skin.label) { wordWrap = true });
            if (!Busy)
            {
                if (Available != null && GUILayout.Button(Available.Action == UpdateAction.CompatibilitySwitch
                    ? "Switch to " + Available.Package.Version : "Install " + Available.Package.Version)) Download(Available);
                if (Staged != null && GUILayout.Button("Restart and apply " + Staged.Version)) Restart();
                if (GUILayout.Button("Check for compatible updates")) Check();
                if (GUILayout.Button("Close")) _hidden = true;
            }
            GUILayout.EndArea();
        }

        public void Stop()
        {
            if (_stopped) return;
            _stopped = true;
            _updater?.Dispose();
            _gameplay?.Dispose();
            _gameplay = null;
            if (Instance == this) Instance = null;
        }
        private void OnDestroy() => Stop();
    }
}
