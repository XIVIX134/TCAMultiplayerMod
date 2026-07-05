using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using Falcon.Game2.UI.HUD;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;

namespace TCAMultiplayer.UI
{
    /// <summary>
    /// In-game HUD overlay: compact K/D counter, kill feed with fade, full TAB scoreboard.
    /// Uses UIFactory native panels/text colors so it sits beside the game's HUD
    /// instead of looking like a separate debug overlay.
    /// </summary>
    public class ScoreboardHUD : MonoBehaviour
    {
        private const string Tag = "SCOREBOARD";
        // VISIBLE feed slots on the HUD; ScoreTracker.KillFeedHistorySize
        // stores more history than is displayed.
        private const int KillFeedVisibleSlots = 6;
        private const float KillFeedFadeDuration = 8f;
        private const string Green = "#00FF40";

        private GameSession _session;
        private ScoreTracker _scoreTracker;
        private GameObject _canvasGo;
        private GameObject _compactPanel;
        private TextMeshProUGUI _killsText;
        private TextMeshProUGUI _deathsText;
        private Transform _compactHudParent;
        private GameHUD _compactHud;
        // Reflected once: GameHUD.Canvas lookup runs every frame via
        // EnsureCompactNativeHud, so cache the FieldInfo and the resolved
        // canvas root per GameHUD instance.
        private static readonly FieldInfo NativeHudCanvasField =
            typeof(GameHUD).GetField("Canvas", BindingFlags.NonPublic | BindingFlags.Instance);
        private GameHUD _canvasRootHud;
        private RectTransform _canvasRootCache;
        private GameObject _killFeedPanel;
        private readonly List<KillFeedUIEntry> _killFeedEntries = new List<KillFeedUIEntry>();
        private GameObject _scoreboardPanel;
        private GameObject _scoreboardPlayerContainer;
        private TextMeshProUGUI _scoreboardSubtitle;
        private GameObject _teamSummaryGo;
        private TextMeshProUGUI _teamSummaryText;
        private readonly List<ScoreboardRowUI> _scoreboardRows = new List<ScoreboardRowUI>();
        private bool _showFullScoreboard;
        private bool _uiBuilt;
        // Event/dirty-driven rebuild state (perf plan 0.6): kill-feed text is
        // baked at entry creation and only changes when ScoreTracker fires
        // OnKillFeedUpdated; scoreboard rows rebuild on OnScoresChanged plus a
        // low-rate refresh to catch name updates / joins that fire no event.
        private const float ScoreboardRefreshInterval = 0.5f;
        private bool _killFeedDirty = true;
        private bool _scoresDirty = true;
        private float _nextScoreboardRefresh;

        /// <summary>Set by the plugin: hide the whole HUD (K/D chips, kill feed,
        /// scoreboard) while another screen owns the view — e.g. the map respawn
        /// menu, which replaces the old respawn overlay.</summary>
        public static System.Func<bool> SuppressHud;

        public void Init(GameSession session, ScoreTracker scoreTracker)
        {
            UnsubscribeTracker();
            _session = session;
            _scoreTracker = scoreTracker;
            if (_scoreTracker != null)
            {
                _scoreTracker.OnKillFeedUpdated += HandleKillFeedUpdated;
                _scoreTracker.OnScoresChanged += HandleScoresChanged;
            }
            _killFeedDirty = true;
            _scoresDirty = true;
        }

        private void HandleKillFeedUpdated(KillFeedEntry entry)
        {
            _killFeedDirty = true;
            ShowNativeKillMessage(entry);
        }

        // Mirror kill lines into the game's own flight-message stack so kills
        // read like native events while flying. The custom top-right feed stays
        // as the persistent history / fallback when no native HUD is active.
        private void ShowNativeKillMessage(KillFeedEntry entry)
        {
            if (entry.IsSystemMessage) return;
            if (_session == null
                || _session.StateMachine.CurrentState != GameState.InGame
                || SuppressHud?.Invoke() == true)
                return;

            try
            {
                Falcon.Game2.UI.FlightMessages2.AddMessage(
                    FormatKillFeedLine(entry, richText: false),
                    Falcon.Game2.UI.FlightMessageType.Flight,
                    Falcon.Game2.UI.FlightMessageSound.None,
                    6f);
            }
            catch
            {
                // Native HUD not present (menus, tests); custom feed still renders.
            }
        }

        private void HandleScoresChanged() => _scoresDirty = true;

        private void UnsubscribeTracker()
        {
            if (_scoreTracker == null) return;
            _scoreTracker.OnKillFeedUpdated -= HandleKillFeedUpdated;
            _scoreTracker.OnScoresChanged -= HandleScoresChanged;
        }

        private void Update()
        {
            _showFullScoreboard = Input.GetKey(KeyCode.Tab);
            if (_session == null || _scoreTracker == null) return;
            var state = _session.StateMachine.CurrentState;
            if (!ShouldShowHud(state) || SuppressHud?.Invoke() == true)
            {
                if (_uiBuilt) HideAll();
                return;
            }

            if (!HasCompleteUI())
                ResetBuiltUI();
            if (!_uiBuilt) BuildUI();
            SetOverlaySorting(state == GameState.Respawning);
            ShowAll();
            if (state == GameState.Respawning)
                AttachCompactToOverlayCanvas();
            else
                EnsureCompactNativeHud();
            UpdateCompactScore();
            UpdateKillFeed();
            UpdateFullScoreboard();
        }

        private static bool ShouldShowHud(GameState state)
        {
            return state == GameState.InGame || state == GameState.Respawning;
        }

        private bool HasCompleteUI()
        {
            return _uiBuilt
                && _canvasGo != null
                && _compactPanel != null
                && _killFeedPanel != null
                && _scoreboardPanel != null
                && _scoreboardPlayerContainer != null
                && _killsText != null
                && _deathsText != null;
        }

        private void ResetBuiltUI()
        {
            if (!_uiBuilt) return;

            if (_compactPanel != null)
                Object.Destroy(_compactPanel);
            if (_canvasGo != null)
                Object.Destroy(_canvasGo);

            _canvasGo = null;
            _compactPanel = null;
            _killsText = null;
            _deathsText = null;
            _compactHudParent = null;
            _compactHud = null;
            _killFeedPanel = null;
            _scoreboardPanel = null;
            _scoreboardPlayerContainer = null;
            _scoreboardSubtitle = null;
            _teamSummaryGo = null;
            _teamSummaryText = null;
            _killFeedEntries.Clear();
            _scoreboardRows.Clear();
            _lastCompactKills = -1;
            _lastCompactDeaths = -1;
            _killFeedDirty = true;
            _scoresDirty = true;
            _uiBuilt = false;
        }

        // ── UI Construction ─────────────────────────────────────────

        private void BuildUI()
        {
            if (_uiBuilt) return;
            _canvasGo = new GameObject("ScoreboardHUD_Canvas");
            Object.DontDestroyOnLoad(_canvasGo);
            _canvasGo.hideFlags = HideFlags.HideAndDontSave;
            var canvas = _canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 100;
            var scaler = _canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;
            // No GraphicRaycaster — HUD is display-only
            BuildCompactPanel();
            BuildKillFeedPanel();
            BuildScoreboardPanel();
            _uiBuilt = true;
        }

        private void BuildCompactPanel()
        {
            _compactPanel = new GameObject("TCAMP_HUDScore", typeof(RectTransform));
            _compactPanel.SetActive(false);
            var rect = _compactPanel.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(0.5f, 1f);
            rect.anchorMax = new Vector2(0.5f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.anchoredPosition = new Vector2(0f, -18f);
            rect.sizeDelta = new Vector2(420f, 34f);

            var layout = _compactPanel.AddComponent<HorizontalLayoutGroup>();
            layout.spacing = 8f;
            layout.childAlignment = TextAnchor.MiddleCenter;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = false;
            layout.childForceExpandHeight = true;

            _killsText = CreateHudScoreChip(_compactPanel.transform, new Color(0f, 0.22f, 0.08f, 0.68f));
            _deathsText = CreateHudScoreChip(_compactPanel.transform, new Color(0.22f, 0.03f, 0.03f, 0.68f));

            ConfigureCompactText(_killsText, GetKillTextColor());
            ConfigureCompactText(_deathsText, GetDeathTextColor());
            SetCompactScoreText(0, 0);
            AttachCompactToNativeHud();
        }

        private void BuildKillFeedPanel()
        {
            _killFeedPanel = new GameObject("KillFeed", typeof(RectTransform));
            _killFeedPanel.transform.SetParent(_canvasGo.transform, false);
            var rect = _killFeedPanel.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(1f, 1f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(1f, 1f);
            rect.anchoredPosition = new Vector2(-10f, -55f);
            rect.sizeDelta = new Vector2(380f, KillFeedVisibleSlots * 26f);
            var layout = _killFeedPanel.AddComponent<VerticalLayoutGroup>();
            layout.spacing = 3f;
            layout.childControlHeight = false;
            layout.childControlWidth = true;
            layout.childForceExpandHeight = false;
            layout.childForceExpandWidth = true;
            layout.childAlignment = TextAnchor.UpperRight;
            for (int i = 0; i < KillFeedVisibleSlots; i++)
            {
                var entry = CreateKillFeedEntry(_killFeedPanel.transform);
                entry.Root.SetActive(false);
                _killFeedEntries.Add(entry);
            }
        }

        private KillFeedUIEntry CreateKillFeedEntry(Transform parent)
        {
            var root = new GameObject("KillFeedEntry", typeof(RectTransform));
            root.transform.SetParent(parent, false);
            root.GetComponent<RectTransform>().sizeDelta = new Vector2(0f, 24f);
            var bg = root.AddComponent<Image>();
            bg.color = new Color(0f, 0f, 0f, 0.52f);
            var cg = root.AddComponent<CanvasGroup>();
            var textGo = new GameObject("Text", typeof(RectTransform));
            textGo.transform.SetParent(root.transform, false);
            var textRect = textGo.GetComponent<RectTransform>();
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.offsetMin = new Vector2(5f, 0f);
            textRect.offsetMax = new Vector2(-5f, 0f);
            var le = root.AddComponent<LayoutElement>();
            le.minHeight = 24f;
            le.preferredHeight = 24f;
            var tmp = textGo.AddComponent<TextMeshProUGUI>();
            tmp.richText = true;
            tmp.fontSize = 14f;
            tmp.alignment = TextAlignmentOptions.MidlineRight;
            tmp.textWrappingMode = TextWrappingModes.NoWrap;
            tmp.overflowMode = TextOverflowModes.Truncate;
            return new KillFeedUIEntry { Root = root, Text = tmp, CanvasGroup = cg, Background = bg };
        }

        private void BuildScoreboardPanel()
        {
            _scoreboardPanel = new GameObject("Scoreboard", typeof(RectTransform));
            _scoreboardPanel.transform.SetParent(_canvasGo.transform, false);
            var rect = _scoreboardPanel.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.anchoredPosition = Vector2.zero;
            rect.sizeDelta = new Vector2(400f, 300f);
            _scoreboardPanel.AddComponent<Image>().color = UIFactory.GetPanelFillColor();
            UIFactory.AddNativeBorder(_scoreboardPanel);
            var layout = _scoreboardPanel.AddComponent<VerticalLayoutGroup>();
            layout.spacing = 2f;
            layout.childControlHeight = false;
            layout.childControlWidth = true;
            layout.childForceExpandHeight = false;
            layout.childForceExpandWidth = true;
            layout.padding = new RectOffset(10, 10, 10, 10);
            var fitter = _scoreboardPanel.AddComponent<ContentSizeFitter>();
            fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;

            // Title
            var titleGo = new GameObject("Title", typeof(RectTransform));
            titleGo.transform.SetParent(_scoreboardPanel.transform, false);
            var titleLe = titleGo.AddComponent<LayoutElement>();
            titleLe.minHeight = 32f;
            titleLe.preferredHeight = 32f;
            var titleTmp = titleGo.AddComponent<TextMeshProUGUI>();
            titleTmp.richText = true;
            titleTmp.text = "SCOREBOARD";
            titleTmp.fontSize = 20f;
            titleTmp.fontStyle = FontStyles.Bold;
            titleTmp.alignment = TextAlignmentOptions.Center;
            titleTmp.color = UIFactory.AccentColor;

            // Subtitle: game-mode label in the native muted style.
            var subtitleGo = new GameObject("Subtitle", typeof(RectTransform));
            subtitleGo.transform.SetParent(_scoreboardPanel.transform, false);
            var subtitleLe = subtitleGo.AddComponent<LayoutElement>();
            subtitleLe.minHeight = 18f;
            subtitleLe.preferredHeight = 18f;
            _scoreboardSubtitle = subtitleGo.AddComponent<TextMeshProUGUI>();
            _scoreboardSubtitle.richText = true;
            _scoreboardSubtitle.fontSize = 13f;
            _scoreboardSubtitle.alignment = TextAlignmentOptions.Center;
            _scoreboardSubtitle.color = UIFactory.MutedTextColor;

            // Combined team-kills line (TeamDogfight / CampaignPvE only).
            _teamSummaryGo = new GameObject("TeamSummary", typeof(RectTransform));
            _teamSummaryGo.transform.SetParent(_scoreboardPanel.transform, false);
            var summaryLe = _teamSummaryGo.AddComponent<LayoutElement>();
            summaryLe.minHeight = 26f;
            summaryLe.preferredHeight = 26f;
            _teamSummaryText = _teamSummaryGo.AddComponent<TextMeshProUGUI>();
            _teamSummaryText.richText = true;
            _teamSummaryText.fontSize = 16f;
            _teamSummaryText.alignment = TextAlignmentOptions.Center;
            _teamSummaryText.color = UIFactory.AccentColor;
            _teamSummaryGo.SetActive(false);

            // Header row
            CreateScoreboardRow(_scoreboardPanel.transform, "PILOT", "KILLS", "DEATHS", isHeader: true);

            // Player container
            _scoreboardPlayerContainer = new GameObject("Players", typeof(RectTransform));
            _scoreboardPlayerContainer.transform.SetParent(_scoreboardPanel.transform, false);
            var cl = _scoreboardPlayerContainer.AddComponent<VerticalLayoutGroup>();
            cl.spacing = 1f;
            cl.childControlHeight = false;
            cl.childControlWidth = true;
            cl.childForceExpandHeight = false;
            cl.childForceExpandWidth = true;
            _scoreboardPlayerContainer.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            _scoreboardPlayerContainer.AddComponent<LayoutElement>().flexibleHeight = 1f;
            _scoreboardPanel.SetActive(false);
        }

        private GameObject CreateScoreboardRow(Transform parent, string nameText,
            string killsText, string deathsText, bool isHeader = false, bool isLocal = false)
        {
            var row = new GameObject("Row", typeof(RectTransform));
            row.transform.SetParent(parent, false);
            var rowLe = row.AddComponent<LayoutElement>();
            rowLe.minHeight = 28f;
            rowLe.preferredHeight = 28f;
            if (isLocal)
                row.AddComponent<Image>().color = new Color(0f, 0.15f, 0.06f, 0.5f);
            var hlg = row.AddComponent<HorizontalLayoutGroup>();
            hlg.spacing = 5f;
            hlg.childControlHeight = true;
            hlg.childControlWidth = true;
            hlg.childForceExpandHeight = true;
            hlg.childForceExpandWidth = false;
            hlg.padding = new RectOffset(5, 5, 0, 0);
            float fontSize = isHeader ? 14f : 15f;
            Color textColor = isHeader ? UIFactory.MutedTextColor : UIFactory.AccentColor;

            // Name column (flexible)
            var nameGo = new GameObject("Name", typeof(RectTransform));
            nameGo.transform.SetParent(row.transform, false);
            var nameTmp = nameGo.AddComponent<TextMeshProUGUI>();
            nameTmp.richText = true;
            nameTmp.text = nameText;
            nameTmp.fontSize = fontSize;
            nameTmp.alignment = TextAlignmentOptions.MidlineLeft;
            nameTmp.color = textColor;
            nameTmp.textWrappingMode = TextWrappingModes.NoWrap;
            nameTmp.overflowMode = TextOverflowModes.Ellipsis;
            var nameLe = nameGo.AddComponent<LayoutElement>();
            nameLe.flexibleWidth = 1f;
            nameLe.minWidth = 100f;

            // Kills column
            var killsGo = new GameObject("Kills", typeof(RectTransform));
            killsGo.transform.SetParent(row.transform, false);
            var killsTmp = killsGo.AddComponent<TextMeshProUGUI>();
            killsTmp.richText = true;
            killsTmp.text = killsText;
            killsTmp.fontSize = fontSize;
            killsTmp.fontStyle = isHeader ? FontStyles.Normal : FontStyles.Bold;
            killsTmp.alignment = TextAlignmentOptions.Center;
            killsTmp.color = isHeader ? textColor : UIFactory.AccentColor;
            killsTmp.textWrappingMode = TextWrappingModes.NoWrap;
            var killsLe = killsGo.AddComponent<LayoutElement>();
            killsLe.preferredWidth = 65f;
            killsLe.minWidth = 65f;

            // Deaths column
            var deathsGo = new GameObject("Deaths", typeof(RectTransform));
            deathsGo.transform.SetParent(row.transform, false);
            var deathsTmp = deathsGo.AddComponent<TextMeshProUGUI>();
            deathsTmp.richText = true;
            deathsTmp.text = deathsText;
            deathsTmp.fontSize = fontSize;
            deathsTmp.fontStyle = isHeader ? FontStyles.Normal : FontStyles.Bold;
            deathsTmp.alignment = TextAlignmentOptions.Center;
            deathsTmp.color = isHeader ? textColor : UIFactory.AccentColor;
            deathsTmp.textWrappingMode = TextWrappingModes.NoWrap;
            var deathsLe = deathsGo.AddComponent<LayoutElement>();
            deathsLe.preferredWidth = 65f;
            deathsLe.minWidth = 65f;
            return row;
        }

        // ── UI Update ────────────────────────────────────────────────

        private int _lastCompactKills = -1;
        private int _lastCompactDeaths = -1;

        private void UpdateCompactScore()
        {
            if (_killsText == null || _deathsText == null) return;

            var local = _session.GetLocalPlayer();
            int kills = local?.Kills ?? 0;
            int deaths = local?.Deaths ?? 0;
            // Rebuilding the strings every frame was pure GC churn; the values
            // change a few times per match. (Colors refresh on HUD re-attach.)
            if (kills == _lastCompactKills && deaths == _lastCompactDeaths)
                return;
            _lastCompactKills = kills;
            _lastCompactDeaths = deaths;
            ConfigureCompactText(_killsText, GetKillTextColor());
            ConfigureCompactText(_deathsText, GetDeathTextColor());
            SetCompactScoreText(kills, deaths);
        }

        private void EnsureCompactNativeHud()
        {
            if (_compactPanel == null) return;
            if (AttachCompactToNativeHud()) return;

            if (_compactPanel.transform.parent != _canvasGo.transform)
                _compactPanel.transform.SetParent(_canvasGo.transform, false);
            _compactPanel.SetActive(false);
        }

        private void AttachCompactToOverlayCanvas()
        {
            if (_compactPanel == null || _canvasGo == null) return;

            if (_compactPanel.transform.parent != _canvasGo.transform)
                _compactPanel.transform.SetParent(_canvasGo.transform, false);

            ConfigureCompactRect();
            _compactPanel.transform.SetAsLastSibling();
            _compactPanel.SetActive(true);
        }

        private bool AttachCompactToNativeHud()
        {
            var hud = GameHUD.Instance;
            if (hud == null) return false;

            var parent = GetNativeHudCanvasRoot(hud);
            if (parent == null) return false;

            if (_compactHud == hud && _compactHudParent == parent && _compactPanel.transform.parent == parent)
            {
                // HideAll (menu suppression / respawn overlay) deactivates the
                // panel without reparenting it, so this early-return path must
                // reactivate the chips or the K/D counter stays hidden after
                // the HUD comes back.
                if (!_compactPanel.activeSelf)
                    _compactPanel.SetActive(true);
                return true;
            }

            _compactHud = hud;
            _compactHudParent = parent;
            _compactPanel.transform.SetParent(parent, false);
            _compactPanel.transform.SetAsLastSibling();

            ConfigureCompactRect();

            _compactPanel.SetActive(true);
            ConfigureCompactText(_killsText, GetKillTextColor());
            ConfigureCompactText(_deathsText, GetDeathTextColor());

            return true;
        }

        private void ConfigureCompactRect()
        {
            var rect = _compactPanel.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(0.5f, 1f);
            rect.anchorMax = new Vector2(0.5f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.anchoredPosition = new Vector2(0f, -18f);
            rect.sizeDelta = new Vector2(420f, 34f);
        }

        private void SetOverlaySorting(bool aboveRespawnScreen)
        {
            var canvas = _canvasGo != null ? _canvasGo.GetComponent<Canvas>() : null;
            if (canvas != null)
                canvas.sortingOrder = aboveRespawnScreen ? 1100 : 100;
        }

        private RectTransform GetNativeHudCanvasRoot(GameHUD hud)
        {
            if (hud == _canvasRootHud && _canvasRootCache != null)
                return _canvasRootCache;

            var canvas = NativeHudCanvasField?.GetValue(hud) as Canvas;
            var root = canvas != null ? canvas.transform as RectTransform : null;
            _canvasRootHud = root != null ? hud : null;
            _canvasRootCache = root;
            return root;
        }

        private static TextMeshProUGUI CreateNativeHudText(Transform parent)
        {
            var prefab = GetNativeHudTextPrefab();
            TextMeshProUGUI tmp;
            if (prefab != null)
            {
                tmp = Object.Instantiate(prefab, parent, false);
                tmp.gameObject.name = "MPScoreText";
            }
            else
            {
                var go = new GameObject("MPScoreText", typeof(RectTransform), typeof(TextMeshProUGUI));
                go.transform.SetParent(parent, false);
                tmp = go.GetComponent<TextMeshProUGUI>();
            }

            var rect = tmp.rectTransform;
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
            return tmp;
        }

        private static TextMeshProUGUI GetNativeHudTextPrefab()
        {
            var hud = GameHUD.Instance;
            if (hud == null) return null;

            foreach (var fieldName in new[] { "AirspeedMode", "SelectedWeaponText", "GunStaticText", "GunAmmoText" })
            {
                var field = typeof(GameHUD).GetField(fieldName,
                    BindingFlags.NonPublic | BindingFlags.Instance);
                var tmp = field?.GetValue(hud) as TextMeshProUGUI;
                if (tmp != null) return tmp;
            }

            return null;
        }

        private TextMeshProUGUI CreateHudScoreChip(Transform parent, Color backgroundColor)
        {
            var chip = new GameObject("ScoreChip", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            chip.transform.SetParent(parent, false);

            var image = chip.GetComponent<Image>();
            image.color = backgroundColor;
            image.raycastTarget = false;

            var le = chip.GetComponent<LayoutElement>();
            le.minWidth = 190f;
            le.preferredWidth = 190f;
            le.minHeight = 34f;
            le.preferredHeight = 34f;

            return CreateNativeHudText(chip.transform);
        }

        private void ConfigureCompactText(TextMeshProUGUI text, Color color)
        {
            if (text == null) return;

            text.richText = true;
            text.fontSize = 21f;
            text.fontStyle = FontStyles.Normal;
            text.alignment = TextAlignmentOptions.Center;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.overflowMode = TextOverflowModes.Overflow;
            text.raycastTarget = false;
            text.color = color;
        }

        private void SetCompactScoreText(int kills, int deaths)
        {
            if (_killsText != null)
                _killsText.text = $"Kills  {kills:00}";
            if (_deathsText != null)
                _deathsText.text = $"Deaths  {deaths:00}";
        }

        private static Color GetKillTextColor()
        {
            try
            {
                var color = GameHUD.HudColorSet.BaseColor;
                if (color.maxColorComponent > 0.05f)
                {
                    color.a = 1f;
                    return color;
                }
            }
            catch
            {
                // HUD may not be initialized during menu/test transitions.
            }

            var fallback = UIFactory.AccentColor;
            fallback.a = 1f;
            return fallback;
        }

        private static Color GetDeathTextColor()
        {
            try
            {
                var color = GameHUD.InstrumentColorSet.LockedColor;
                if (color.maxColorComponent > 0.05f)
                {
                    color.a = 1f;
                    return color;
                }
            }
            catch
            {
                // HUD may not be initialized during menu/test transitions.
            }

            return new Color(1f, 0.25f, 0.2f, 1f);
        }

        private void UpdateKillFeed()
        {
            var feed = _scoreTracker.KillFeed;
            // The tracker stores oldest→newest and keeps more history than we
            // display; render the newest window, not feed[0..N-1] (which showed
            // stale entries once the feed exceeded the visible slot count).
            int start = ScoreTracker.GetKillFeedWindowStart(feed.Count, _killFeedEntries.Count);
            for (int i = 0; i < _killFeedEntries.Count; i++)
            {
                var uiEntry = _killFeedEntries[i];
                int feedIndex = start + i;
                if (feedIndex < feed.Count)
                {
                    var data = feed[feedIndex];
                    float age = Time.time - data.Timestamp;
                    float alpha = Mathf.Clamp01(1f - (age / KillFeedFadeDuration));
                    uiEntry.Root.SetActive(alpha > 0.01f);
                    uiEntry.CanvasGroup.alpha = alpha;
                    uiEntry.Background.color = new Color(0f, 0f, 0f, 0.52f * alpha);
                    // Entry text is immutable once added to the feed; rebuild the
                    // strings (and TMP meshes) only when the feed itself changed.
                    if (_killFeedDirty)
                        uiEntry.Text.text = FormatKillFeedLine(data, richText: true);
                }
                else
                {
                    uiEntry.Root.SetActive(false);
                }
            }
            _killFeedDirty = false;
        }

        private static string FormatKillFeedLine(KillFeedEntry data, bool richText)
        {
            if (data.IsSystemMessage)
                return richText ? $"<color={Green}>{data.Message}</color>" : data.Message;
            return richText
                ? $"<color={Green}>{data.KillerName}</color> [{data.WeaponName}] <color={Green}>{data.VictimName}</color>"
                : $"{data.KillerName} [{data.WeaponName}] {data.VictimName}";
        }

        private void UpdateFullScoreboard()
        {
            if (!_showFullScoreboard)
            {
                if (_scoreboardPanel.activeSelf) _scoreboardPanel.SetActive(false);
                return;
            }
            bool justShown = !_scoreboardPanel.activeSelf;
            if (justShown) _scoreboardPanel.SetActive(true);
            // Rebuilding rows every frame while Tab is held was the hot path.
            // Rebuild on score events, when first shown, and on a slow timer
            // (names and player joins can change without OnScoresChanged).
            if (!justShown && !_scoresDirty && Time.unscaledTime < _nextScoreboardRefresh)
                return;
            _scoresDirty = false;
            _nextScoreboardRefresh = Time.unscaledTime + ScoreboardRefreshInterval;
            UpdateScoreboardHeader();
            var scores = _scoreTracker.GetSortedScoreboard();
            ulong localId = _session.LocalPeerId;

            if (_scoreboardRows.Count != scores.Count)
            {
                foreach (var row in _scoreboardRows) Object.Destroy(row.Root);
                _scoreboardRows.Clear();
                for (int i = 0; i < scores.Count; i++)
                {
                    var s = scores[i];
                    bool isLocal = s.PeerId == localId;
                    var rowGo = CreateScoreboardRow(
                        _scoreboardPlayerContainer.transform,
                        FormatPlayerName(s, isLocal),
                        s.Kills.ToString(), s.Deaths.ToString(),
                        isHeader: false, isLocal: isLocal);
                    _scoreboardRows.Add(new ScoreboardRowUI
                    {
                        Root = rowGo,
                        NameText = rowGo.transform.Find("Name")?.GetComponent<TextMeshProUGUI>(),
                        KillsText = rowGo.transform.Find("Kills")?.GetComponent<TextMeshProUGUI>(),
                        DeathsText = rowGo.transform.Find("Deaths")?.GetComponent<TextMeshProUGUI>(),
                        PeerId = s.PeerId
                    });
                }
            }
            else
            {
                for (int i = 0; i < scores.Count && i < _scoreboardRows.Count; i++)
                {
                    var s = scores[i];
                    var row = _scoreboardRows[i];
                    bool isLocal = s.PeerId == localId;
                    if (row.NameText != null)
                        row.NameText.text = FormatPlayerName(s, isLocal);
                    if (row.KillsText != null) row.KillsText.text = s.Kills.ToString();
                    if (row.DeathsText != null) row.DeathsText.text = s.Deaths.ToString();
                }
            }
        }

        private void UpdateScoreboardHeader()
        {
            if (_scoreboardSubtitle != null)
                _scoreboardSubtitle.text = GetModeLabel();

            bool showTeams = _session.IsTeamMode || _session.IsCampaignPvE;
            if (_teamSummaryGo != null && _teamSummaryGo.activeSelf != showTeams)
                _teamSummaryGo.SetActive(showTeams);
            if (!showTeams || _teamSummaryText == null) return;

            if (_session.IsCampaignPvE)
            {
                // Co-op: one combined tally reads better than per-team columns.
                int total = 0;
                for (int t = 1; t <= 4; t++)
                    total += _scoreTracker.GetTeamKills((MultiplayerTeam)t);
                _teamSummaryText.text = $"TEAM KILLS  <b>{total}</b>";
                return;
            }

            var sb = new System.Text.StringBuilder();
            for (int t = 1; t <= 4; t++)
            {
                var team = (MultiplayerTeam)t;
                int kills = _scoreTracker.GetTeamKills(team);
                if (kills == 0 && !TeamHasPlayers(team)) continue;
                if (sb.Length > 0) sb.Append("      ");
                sb.Append($"<color={GetTeamColorHex(team)}>TEAM {t}</color>  <b>{kills}</b>");
            }
            if (sb.Length == 0)
                sb.Append("TEAM KILLS  <b>0</b>");
            _teamSummaryText.text = sb.ToString();
        }

        private bool TeamHasPlayers(MultiplayerTeam team)
        {
            foreach (var kvp in _session.Players)
            {
                if (kvp.Value.Team == team) return true;
            }
            return false;
        }

        private string GetModeLabel()
        {
            switch (_session.GameMode)
            {
                case MultiplayerGameMode.TeamDogfight: return "TEAM DOGFIGHT";
                case MultiplayerGameMode.CampaignPvE: return "CAMPAIGN CO-OP";
                default: return "FREE FOR ALL";
            }
        }

        private string FormatPlayerName(PlayerInfo s, bool isLocal)
        {
            string name = s.PlayerName ?? $"Player_{s.PeerId}";
            if (isLocal)
                return $"<color={Green}>{name}</color>";
            if ((_session.IsTeamMode || _session.IsCampaignPvE) && s.Team != MultiplayerTeam.None)
                return $"<color={GetTeamColorHex(s.Team)}>{name}</color>";
            return name;
        }

        // Team1/Team2 mirror the native Blue/Red coalition reading; Team3/Team4
        // are mod-only and get distinct-but-muted hues.
        private static string GetTeamColorHex(MultiplayerTeam team)
        {
            switch (team)
            {
                case MultiplayerTeam.Team1: return "#40A0FF";
                case MultiplayerTeam.Team2: return "#FF5045";
                case MultiplayerTeam.Team3: return "#FFC840";
                case MultiplayerTeam.Team4: return "#C080FF";
                default: return "#FFFFFF";
            }
        }

        private void ShowAll()
        {
            if (_canvasGo != null && !_canvasGo.activeSelf) _canvasGo.SetActive(true);
        }

        private void HideAll()
        {
            if (_canvasGo != null && _canvasGo.activeSelf) _canvasGo.SetActive(false);
            if (_compactPanel != null && _compactPanel.activeSelf) _compactPanel.SetActive(false);
        }

        private void OnDestroy()
        {
            UnsubscribeTracker();
            if (_compactPanel != null) { Object.Destroy(_compactPanel); _compactPanel = null; }
            if (_canvasGo != null) { Object.Destroy(_canvasGo); _canvasGo = null; }
            _uiBuilt = false;
            _killFeedEntries.Clear();
            _scoreboardRows.Clear();
        }

        private class KillFeedUIEntry
        {
            public GameObject Root;
            public TextMeshProUGUI Text;
            public CanvasGroup CanvasGroup;
            public Image Background;
        }

        private class ScoreboardRowUI
        {
            public GameObject Root;
            public TextMeshProUGUI NameText, KillsText, DeathsText;
            public ulong PeerId;
        }
    }
}
