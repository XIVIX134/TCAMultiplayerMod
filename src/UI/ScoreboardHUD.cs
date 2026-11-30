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
    /// Native Tiny Combat Arena in-game HUD overlay:
    /// avionics K/D/Points chips, floating point toasts, sleek kill/points feed,
    /// and a native bordered TAB scoreboard using TCA's actual fonts and borders.
    /// </summary>
    public class ScoreboardHUD : MonoBehaviour
    {
        private const int KillFeedVisibleSlots = 6;
        private const float KillFeedFadeDuration = 8f;
        private const int PointsToastVisibleSlots = 3;
        private const float PointsToastFadeDuration = 4.5f;

        private GameSession _session;
        private ScoreTracker _scoreTracker;
        private GameObject _canvasGo;
        private GameObject _compactPanel;
        private TextMeshProUGUI _killsText;
        private TextMeshProUGUI _deathsText;
        private TextMeshProUGUI _pointsText;
        private Image _pointsChipBg;
        private Image _pointsChipAccent;
        private Image _pointsChipOutline;
        private GameObject _pointsToastPanel;
        private readonly List<PointsToastUIEntry> _pointsToastSlots = new List<PointsToastUIEntry>();
        private readonly List<PointsFeedEvent> _recentLocalPointEvents = new List<PointsFeedEvent>();
        private Transform _compactHudParent;
        private GameHUD _compactHud;
        private static readonly FieldInfo NativeHudCanvasField =
            typeof(GameHUD).GetField("Canvas", BindingFlags.NonPublic | BindingFlags.Instance);
        private GameHUD _canvasRootHud;
        private RectTransform _canvasRootCache;
        private GameObject _killFeedPanel;
        private readonly List<KillFeedUIEntry> _killFeedEntries = new List<KillFeedUIEntry>();
        private GameObject _scoreboardPanel;
        private GameObject _scoreboardPlayerContainer;
        private TextMeshProUGUI _scoreboardModeBadge;
        private GameObject _teamSummaryGo;
        private TextMeshProUGUI _teamSummaryText;
        private readonly List<ScoreboardRowUI> _scoreboardRows = new List<ScoreboardRowUI>();
        private bool _showFullScoreboard;
        private bool _uiBuilt;
        private const float ScoreboardRefreshInterval = 0.5f;
        private bool _killFeedDirty = true;
        private bool _scoresDirty = true;
        private float _nextScoreboardRefresh;

        public static System.Func<bool> SuppressHud;
        public static System.Func<bool> ForceShowScoreboard;
        public static System.Func<bool> ForceOverlayCompact;

        public void Init(GameSession session, ScoreTracker scoreTracker)
        {
            UnsubscribeTracker();
            _session = session;
            _scoreTracker = scoreTracker;
            _recentLocalPointEvents.Clear();
            if (_scoreTracker != null)
            {
                _scoreTracker.OnKillFeedUpdated += HandleKillFeedUpdated;
                _scoreTracker.OnScoresChanged += HandleScoresChanged;
                _scoreTracker.OnPointsEvent += HandlePointsEvent;
            }
            _killFeedDirty = true;
            _scoresDirty = true;
        }

        private void HandlePointsEvent(PointsFeedEvent evt)
        {
            if (_session == null || evt.PeerId != _session.LocalPeerId || evt.PointsDelta == 0) return;
            _recentLocalPointEvents.Add(evt);
            if (_recentLocalPointEvents.Count > 8)
                _recentLocalPointEvents.RemoveAt(0);
            ShowNativePointToast(evt);
        }

        private void ShowNativePointToast(PointsFeedEvent evt)
        {
            if (_session == null
                || _session.StateMachine.CurrentState != GameState.InGame
                || SuppressHud?.Invoke() == true)
                return;
            try
            {
                string msg = $"{ScorePoints.FormatDelta(evt.PointsDelta)} PTS  {evt.Label}";
                Falcon.Game2.UI.FlightMessages2.AddMessage(
                    msg,
                    Falcon.Game2.UI.FlightMessageType.Flight,
                    Falcon.Game2.UI.FlightMessageSound.None,
                    4.5f);
            }
            catch { }
        }

        private void HandleKillFeedUpdated(KillFeedEntry entry)
        {
            _killFeedDirty = true;
            ShowNativeKillMessage(entry);
        }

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
            catch { }
        }

        private void HandleScoresChanged() => _scoresDirty = true;

        private void UnsubscribeTracker()
        {
            if (_scoreTracker == null) return;
            _scoreTracker.OnKillFeedUpdated -= HandleKillFeedUpdated;
            _scoreTracker.OnScoresChanged -= HandleScoresChanged;
            _scoreTracker.OnPointsEvent -= HandlePointsEvent;
        }

        private void Update()
        {
            _showFullScoreboard = Input.GetKey(KeyCode.Tab) || (ForceShowScoreboard?.Invoke() == true);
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
            if (state == GameState.Respawning || ForceOverlayCompact?.Invoke() == true)
                AttachCompactToOverlayCanvas();
            else
                EnsureCompactNativeHud();
            UpdateCompactScore();
            UpdatePointsToasts();
            UpdateKillFeed();
            UpdateFullScoreboard();
        }

        private static bool ShouldShowHud(GameState state)
            => state == GameState.InGame || state == GameState.Respawning;

        private bool HasCompleteUI()
        {
            return _uiBuilt
                && _canvasGo != null
                && _compactPanel != null
                && _pointsToastPanel != null
                && _killFeedPanel != null
                && _scoreboardPanel != null
                && _scoreboardPlayerContainer != null
                && _killsText != null
                && _deathsText != null
                && _pointsText != null;
        }

        private void ResetBuiltUI()
        {
            if (!_uiBuilt) return;

            if (_compactPanel != null) Object.Destroy(_compactPanel);
            if (_canvasGo != null) Object.Destroy(_canvasGo);

            _canvasGo = null;
            _compactPanel = null;
            _killsText = null;
            _deathsText = null;
            _pointsText = null;
            _pointsChipBg = null;
            _pointsChipAccent = null;
            _pointsChipOutline = null;
            _pointsToastPanel = null;
            _pointsToastSlots.Clear();
            _compactHudParent = null;
            _compactHud = null;
            _killFeedPanel = null;
            _scoreboardPanel = null;
            _scoreboardPlayerContainer = null;
            _scoreboardModeBadge = null;
            _teamSummaryGo = null;
            _teamSummaryText = null;
            _killFeedEntries.Clear();
            _scoreboardRows.Clear();
            _lastCompactKills = -1;
            _lastCompactDeaths = -1;
            _lastCompactPoints = int.MinValue;
            _killFeedDirty = true;
            _scoresDirty = true;
            _uiBuilt = false;
        }

        // ── UI Construction ─────────────────────────────────────────────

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

            BuildCompactPanel();
            BuildPointsToastPanel();
            BuildKillFeedPanel();
            BuildScoreboardPanel();
            _uiBuilt = true;
        }

        private void BuildCompactPanel()
        {
            _compactPanel = new GameObject("TCAMP_HUDScore", typeof(RectTransform));
            _compactPanel.SetActive(false);
            ConfigureCompactRect();

            var layout = _compactPanel.AddComponent<HorizontalLayoutGroup>();
            layout.spacing = 10f;
            layout.childAlignment = TextAnchor.MiddleCenter;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = false;
            layout.childForceExpandHeight = true;

            _killsText = CreateHudScoreChip(_compactPanel.transform,
                new Color(0.015f, 0.085f, 0.045f, 0.82f), UIFactory.NativeGreen, 185f, out _, out _, out _);
            _deathsText = CreateHudScoreChip(_compactPanel.transform,
                new Color(0.110f, 0.025f, 0.025f, 0.82f), UIFactory.DangerColor, 185f, out _, out _, out _);
            _pointsText = CreateHudScoreChip(_compactPanel.transform,
                new Color(0.100f, 0.075f, 0.015f, 0.86f), UIFactory.GoldColor, 235f,
                out _pointsChipBg, out _pointsChipAccent, out _pointsChipOutline);

            ConfigureCompactText(_killsText, GetKillTextColor());
            ConfigureCompactText(_deathsText, GetDeathTextColor());
            ConfigureCompactText(_pointsText, GetPointsTextColor(0));
            SetCompactScoreText(0, 0, 0);
            AttachCompactToNativeHud();
        }

        private void BuildPointsToastPanel()
        {
            _pointsToastPanel = new GameObject("PointsToasts", typeof(RectTransform));
            _pointsToastPanel.transform.SetParent(_canvasGo.transform, false);
            var rect = _pointsToastPanel.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(0.5f, 1f);
            rect.anchorMax = new Vector2(0.5f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.anchoredPosition = new Vector2(0f, -64f);
            rect.sizeDelta = new Vector2(460f, PointsToastVisibleSlots * 34f);

            var layout = _pointsToastPanel.AddComponent<VerticalLayoutGroup>();
            layout.spacing = 5f;
            layout.childAlignment = TextAnchor.UpperCenter;
            layout.childControlWidth = true;
            layout.childControlHeight = false;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = false;

            for (int i = 0; i < PointsToastVisibleSlots; i++)
            {
                var root = new GameObject("PointsToast", typeof(RectTransform));
                root.transform.SetParent(_pointsToastPanel.transform, false);
                root.GetComponent<RectTransform>().sizeDelta = new Vector2(0f, 28f);
                var bg = root.AddComponent<Image>();
                bg.color = new Color(0.016f, 0.055f, 0.036f, 0.88f);
                bg.raycastTarget = false;
                UIFactory.AddNativeBorder(root, 0.55f, UIFactory.GoldColor);
                var outlineImg = root.transform.Find("Outline")?.GetComponent<Image>();

                var accentBar = new GameObject("AccentBar", typeof(RectTransform), typeof(Image));
                accentBar.transform.SetParent(root.transform, false);
                var abImg = accentBar.GetComponent<Image>();
                abImg.color = UIFactory.GoldColor;
                abImg.raycastTarget = false;
                var abRt = accentBar.GetComponent<RectTransform>();
                abRt.anchorMin = new Vector2(0f, 0f);
                abRt.anchorMax = new Vector2(0f, 1f);
                abRt.pivot = new Vector2(0f, 0.5f);
                abRt.sizeDelta = new Vector2(4f, 0f);
                abRt.anchoredPosition = Vector2.zero;

                var cg = root.AddComponent<CanvasGroup>();
                var le = root.AddComponent<LayoutElement>();
                le.minHeight = 28f;
                le.preferredHeight = 28f;

                var textGo = new GameObject("Text", typeof(RectTransform));
                textGo.transform.SetParent(root.transform, false);
                var tr = textGo.GetComponent<RectTransform>();
                tr.anchorMin = Vector2.zero;
                tr.anchorMax = Vector2.one;
                tr.offsetMin = new Vector2(12f, 0f);
                tr.offsetMax = new Vector2(-10f, 0f);
                var tmp = textGo.AddComponent<TextMeshProUGUI>();
                UIFactory.ApplyNativeFont(tmp, bodyFont: true, bold: true);
                tmp.richText = true;
                tmp.fontSize = 15.5f;
                tmp.fontStyle = FontStyles.Bold;
                tmp.alignment = TextAlignmentOptions.Center;
                tmp.color = UIFactory.LightBodyColor;
                tmp.textWrappingMode = TextWrappingModes.NoWrap;
                tmp.overflowMode = TextOverflowModes.Truncate;
                tmp.raycastTarget = false;

                root.SetActive(false);
                _pointsToastSlots.Add(new PointsToastUIEntry
                {
                    Root = root,
                    Text = tmp,
                    CanvasGroup = cg,
                    Background = bg,
                    AccentBar = abImg,
                    Outline = outlineImg
                });
            }
        }

        private void BuildKillFeedPanel()
        {
            _killFeedPanel = new GameObject("KillFeed", typeof(RectTransform));
            _killFeedPanel.transform.SetParent(_canvasGo.transform, false);
            var rect = _killFeedPanel.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(1f, 1f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(1f, 1f);
            rect.anchoredPosition = new Vector2(-14f, -58f);
            rect.sizeDelta = new Vector2(420f, KillFeedVisibleSlots * 30f);

            var layout = _killFeedPanel.AddComponent<VerticalLayoutGroup>();
            layout.spacing = 4f;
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
            root.GetComponent<RectTransform>().sizeDelta = new Vector2(0f, 26f);

            var bg = root.AddComponent<Image>();
            bg.color = new Color(0.012f, 0.036f, 0.024f, 0.72f);
            bg.raycastTarget = false;

            var accent = new GameObject("RightAccent", typeof(RectTransform), typeof(Image));
            accent.transform.SetParent(root.transform, false);
            var accImg = accent.GetComponent<Image>();
            accImg.color = UIFactory.NativeGreen;
            accImg.raycastTarget = false;
            var accRt = accent.GetComponent<RectTransform>();
            accRt.anchorMin = new Vector2(1f, 0f);
            accRt.anchorMax = new Vector2(1f, 1f);
            accRt.pivot = new Vector2(1f, 0.5f);
            accRt.sizeDelta = new Vector2(3f, 0f);
            accRt.anchoredPosition = Vector2.zero;

            var cg = root.AddComponent<CanvasGroup>();
            var textGo = new GameObject("Text", typeof(RectTransform));
            textGo.transform.SetParent(root.transform, false);
            var textRect = textGo.GetComponent<RectTransform>();
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.offsetMin = new Vector2(8f, 0f);
            textRect.offsetMax = new Vector2(-10f, 0f);

            var le = root.AddComponent<LayoutElement>();
            le.minHeight = 26f;
            le.preferredHeight = 26f;

            var tmp = textGo.AddComponent<TextMeshProUGUI>();
            UIFactory.ApplyNativeFont(tmp, bodyFont: true, bold: false);
            tmp.richText = true;
            tmp.fontSize = 14.5f;
            tmp.alignment = TextAlignmentOptions.MidlineRight;
            tmp.color = UIFactory.LightBodyColor;
            tmp.textWrappingMode = TextWrappingModes.NoWrap;
            tmp.overflowMode = TextOverflowModes.Truncate;
            tmp.raycastTarget = false;

            return new KillFeedUIEntry
            {
                Root = root,
                Text = tmp,
                CanvasGroup = cg,
                Background = bg,
                AccentBar = accImg
            };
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
            rect.sizeDelta = new Vector2(640f, 320f);

            _scoreboardPanel.AddComponent<Image>().color = UIFactory.PanelFillColor;
            UIFactory.AddNativeBorder(_scoreboardPanel, 1f, UIFactory.NativeGreen);

            var layout = _scoreboardPanel.AddComponent<VerticalLayoutGroup>();
            layout.spacing = 0f;
            layout.childControlHeight = true;
            layout.childControlWidth = true;
            layout.childForceExpandHeight = false;
            layout.childForceExpandWidth = true;
            layout.padding = new RectOffset(0, 0, 0, 0);

            var fitter = _scoreboardPanel.AddComponent<ContentSizeFitter>();
            fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;

            // Band 1: Authentic TCA Header Bar
            var header = new GameObject("HeaderBar", typeof(RectTransform), typeof(Image), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
            header.transform.SetParent(_scoreboardPanel.transform, false);
            header.GetComponent<Image>().color = UIFactory.HeaderFillColor;
            var hLe = header.GetComponent<LayoutElement>();
            hLe.minHeight = 48f;
            hLe.preferredHeight = 48f;
            var hHlg = header.GetComponent<HorizontalLayoutGroup>();
            hHlg.padding = new RectOffset(18, 14, 6, 6);
            hHlg.spacing = 10f;
            hHlg.childAlignment = TextAnchor.MiddleLeft;
            hHlg.childControlWidth = true;
            hHlg.childControlHeight = true;
            hHlg.childForceExpandWidth = false;
            hHlg.childForceExpandHeight = true;

            var titleGo = new GameObject("Title", typeof(RectTransform), typeof(TextMeshProUGUI), typeof(LayoutElement));
            titleGo.transform.SetParent(header.transform, false);
            var titleTmp = titleGo.GetComponent<TextMeshProUGUI>();
            UIFactory.ApplyNativeFont(titleTmp, bodyFont: false, bold: true);
            titleTmp.text = "SCOREBOARD";
            titleTmp.fontSize = 22f;
            titleTmp.fontStyle = FontStyles.Bold;
            titleTmp.alignment = TextAlignmentOptions.MidlineLeft;
            titleTmp.color = UIFactory.NativeGreen;
            titleGo.GetComponent<LayoutElement>().flexibleWidth = 1f;

            var badgeGo = UIFactory.CreateBadge(header.transform, "FREE FOR ALL",
                new Color(0.04f, 0.16f, 0.10f, 0.95f), UIFactory.NativeGreen, UIFactory.NativeGreen,
                minWidth: 150f, height: 28f, fontSize: 12.5f);
            _scoreboardModeBadge = badgeGo.GetComponentInChildren<TextMeshProUGUI>(true);

            var headerRule = UIFactory.CreateDivider(_scoreboardPanel.transform, 0.85f);
            headerRule.GetComponent<LayoutElement>().minHeight = 2f;
            headerRule.GetComponent<LayoutElement>().preferredHeight = 2f;

            // Band 2: Padded Body
            var body = new GameObject("Body", typeof(RectTransform), typeof(VerticalLayoutGroup));
            body.transform.SetParent(_scoreboardPanel.transform, false);
            var bodyVlg = body.GetComponent<VerticalLayoutGroup>();
            bodyVlg.padding = new RectOffset(14, 14, 10, 12);
            bodyVlg.spacing = 5f;
            bodyVlg.childControlWidth = true;
            bodyVlg.childControlHeight = true;
            bodyVlg.childForceExpandWidth = true;
            bodyVlg.childForceExpandHeight = false;

            // Team Summary Banner (TeamDogfight / CampaignPvE only)
            _teamSummaryGo = new GameObject("TeamSummary", typeof(RectTransform), typeof(Image), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
            _teamSummaryGo.transform.SetParent(body.transform, false);
            _teamSummaryGo.GetComponent<Image>().color = UIFactory.CardFillColor;
            UIFactory.AddNativeBorder(_teamSummaryGo, 0.45f, UIFactory.RuleColor);
            var summaryLe = _teamSummaryGo.GetComponent<LayoutElement>();
            summaryLe.minHeight = 32f;
            summaryLe.preferredHeight = 32f;
            var sumHlg = _teamSummaryGo.GetComponent<HorizontalLayoutGroup>();
            sumHlg.padding = new RectOffset(12, 12, 3, 3);
            sumHlg.childAlignment = TextAnchor.MiddleCenter;
            sumHlg.childControlWidth = true;
            sumHlg.childControlHeight = true;
            sumHlg.childForceExpandWidth = true;

            var sumTextGo = new GameObject("Text", typeof(RectTransform), typeof(TextMeshProUGUI));
            sumTextGo.transform.SetParent(_teamSummaryGo.transform, false);
            _teamSummaryText = sumTextGo.GetComponent<TextMeshProUGUI>();
            UIFactory.ApplyNativeFont(_teamSummaryText, bodyFont: false, bold: false);
            _teamSummaryText.richText = true;
            _teamSummaryText.fontSize = 15.5f;
            _teamSummaryText.alignment = TextAlignmentOptions.Center;
            _teamSummaryText.color = UIFactory.NativeGreen;
            _teamSummaryGo.SetActive(false);

            // Column Header Row + Crisp Rule
            CreateScoreboardRow(body.transform, "PILOT", "POINTS", "K", "A", "D", isHeader: true);
            var colRule = UIFactory.CreateDivider(body.transform, 0.45f);
            colRule.GetComponent<Image>().color = UIFactory.RuleColor;

            // Player rows container
            _scoreboardPlayerContainer = new GameObject("Players", typeof(RectTransform));
            _scoreboardPlayerContainer.transform.SetParent(body.transform, false);
            var cl = _scoreboardPlayerContainer.AddComponent<VerticalLayoutGroup>();
            cl.spacing = 3f;
            cl.childControlHeight = true;
            cl.childControlWidth = true;
            cl.childForceExpandHeight = false;
            cl.childForceExpandWidth = true;
            _scoreboardPlayerContainer.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            _scoreboardPlayerContainer.AddComponent<LayoutElement>().flexibleHeight = 1f;

            _scoreboardPanel.SetActive(false);
        }

        private GameObject CreateScoreboardRow(Transform parent, string nameText,
            string pointsText, string killsText, string assistsText, string deathsText,
            bool isHeader = false, bool isLocal = false, int pointsValue = 0, int rowIndex = 0)
        {
            var row = new GameObject("Row", typeof(RectTransform));
            row.transform.SetParent(parent, false);
            var rowLe = row.AddComponent<LayoutElement>();
            float rowH = isHeader ? 26f : 34f;
            rowLe.minHeight = rowH;
            rowLe.preferredHeight = rowH;

            if (!isHeader)
            {
                var bg = row.AddComponent<Image>();
                bg.color = isLocal
                    ? new Color(0.086f, 0.329f, 0.227f, 0.72f) // native #16543A emerald highlight!
                    : (rowIndex % 2 == 0 ? new Color(0f, 0f, 0f, 0.36f) : new Color(0.02f, 0.06f, 0.04f, 0.32f));
                bg.raycastTarget = false;
                if (isLocal)
                    UIFactory.AddNativeBorder(row, 0.65f, UIFactory.NativeGreen);
            }

            var hlg = row.AddComponent<HorizontalLayoutGroup>();
            hlg.spacing = 6f;
            hlg.childControlHeight = true;
            hlg.childControlWidth = true;
            hlg.childForceExpandHeight = true;
            hlg.childForceExpandWidth = false;
            hlg.padding = new RectOffset(12, 10, 0, 0);

            float fontSize = isHeader ? 13.5f : 16f;
            Color baseColor = isHeader ? UIFactory.SectionLabelColor : UIFactory.LightBodyColor;

            // Name column (flexible)
            var nameGo = new GameObject("Name", typeof(RectTransform));
            nameGo.transform.SetParent(row.transform, false);
            var nameTmp = nameGo.AddComponent<TextMeshProUGUI>();
            UIFactory.ApplyNativeFont(nameTmp, bodyFont: !isHeader, bold: isHeader || isLocal);
            nameTmp.richText = true;
            nameTmp.text = nameText;
            nameTmp.fontSize = fontSize;
            nameTmp.fontStyle = (isHeader || isLocal) ? FontStyles.Bold : FontStyles.Normal;
            nameTmp.alignment = TextAlignmentOptions.MidlineLeft;
            nameTmp.color = baseColor;
            nameTmp.textWrappingMode = TextWrappingModes.NoWrap;
            nameTmp.overflowMode = TextOverflowModes.Ellipsis;
            var nameLe = nameGo.AddComponent<LayoutElement>();
            nameLe.flexibleWidth = 1f;
            nameLe.minWidth = 180f;

            // Numeric columns in crisp Hyperspace Add!
            CreateScoreboardCell(row.transform, "Points", pointsText, fontSize, isHeader,
                isHeader ? baseColor : GetPointsTextColor(pointsValue), 104f);
            CreateScoreboardCell(row.transform, "Kills", killsText, fontSize, isHeader,
                isHeader ? baseColor : UIFactory.NativeGreen, 56f);
            CreateScoreboardCell(row.transform, "Assists", assistsText, fontSize, isHeader,
                isHeader ? baseColor : UIFactory.CyanColor, 56f);
            CreateScoreboardCell(row.transform, "Deaths", deathsText, fontSize, isHeader,
                isHeader ? baseColor : UIFactory.SectionLabelColor, 56f);
            return row;
        }

        private static void CreateScoreboardCell(Transform parent, string name, string value,
            float fontSize, bool isHeader, Color color, float width)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var tmp = go.AddComponent<TextMeshProUGUI>();
            UIFactory.ApplyNativeFont(tmp, bodyFont: false, bold: !isHeader);
            tmp.richText = true;
            tmp.text = value;
            tmp.fontSize = fontSize;
            tmp.fontStyle = FontStyles.Bold;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = color;
            tmp.textWrappingMode = TextWrappingModes.NoWrap;
            var le = go.AddComponent<LayoutElement>();
            le.preferredWidth = width;
            le.minWidth = width;
        }

        // ── Live Updates ────────────────────────────────────────────────

        private int _lastCompactKills = -1;
        private int _lastCompactDeaths = -1;
        private int _lastCompactPoints = int.MinValue;

        private void UpdateCompactScore()
        {
            if (_killsText == null || _deathsText == null || _pointsText == null) return;

            var local = _session.GetLocalPlayer();
            int kills = local?.Kills ?? 0;
            int deaths = local?.Deaths ?? 0;
            int points = local?.Points ?? 0;
            if (kills == _lastCompactKills && deaths == _lastCompactDeaths && points == _lastCompactPoints)
                return;

            _lastCompactKills = kills;
            _lastCompactDeaths = deaths;
            _lastCompactPoints = points;

            ConfigureCompactText(_killsText, GetKillTextColor());
            ConfigureCompactText(_deathsText, GetDeathTextColor());
            Color ptsColor = GetPointsTextColor(points);
            ConfigureCompactText(_pointsText, ptsColor);

            if (_pointsChipBg != null)
                _pointsChipBg.color = points < 0
                    ? new Color(0.160f, 0.025f, 0.025f, 0.88f)
                    : new Color(0.100f, 0.075f, 0.015f, 0.86f);
            if (_pointsChipAccent != null)
                _pointsChipAccent.color = ptsColor;
            if (_pointsChipOutline != null)
                _pointsChipOutline.color = new Color(ptsColor.r, ptsColor.g, ptsColor.b, 0.72f);

            SetCompactScoreText(kills, deaths, points);
        }

        private void UpdatePointsToasts()
        {
            if (_pointsToastSlots.Count == 0) return;
            float now = Time.time;
            int count = _recentLocalPointEvents.Count;
            int start = ScoreTracker.GetKillFeedWindowStart(count, _pointsToastSlots.Count);
            for (int i = 0; i < _pointsToastSlots.Count; i++)
            {
                var slot = _pointsToastSlots[i];
                int idx = start + i;
                if (idx < count)
                {
                    var evt = _recentLocalPointEvents[idx];
                    float age = now - evt.Timestamp;
                    float alpha = Mathf.Clamp01(1f - Mathf.Max(0f, age - 1.5f) / (PointsToastFadeDuration - 1.5f));
                    slot.Root.SetActive(alpha > 0.01f);
                    if (alpha > 0.01f)
                    {
                        bool neg = evt.PointsDelta < 0;
                        Color accent = neg ? UIFactory.DangerColor : UIFactory.GoldColor;
                        slot.CanvasGroup.alpha = alpha;
                        slot.Background.color = neg
                            ? new Color(0.18f, 0.03f, 0.03f, 0.88f)
                            : new Color(0.02f, 0.08f, 0.05f, 0.88f);
                        if (slot.AccentBar != null) slot.AccentBar.color = accent;
                        if (slot.Outline != null) slot.Outline.color = new Color(accent.r, accent.g, accent.b, 0.60f);
                        string hex = neg ? UIFactory.DangerHex : UIFactory.GoldHex;
                        slot.Text.text = $"<color={hex}>{ScorePoints.FormatDelta(evt.PointsDelta)} PTS</color>   {evt.Label}";
                    }
                }
                else
                {
                    slot.Root.SetActive(false);
                }
            }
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
            ConfigureCompactText(_pointsText, GetPointsTextColor(_lastCompactPoints == int.MinValue ? 0 : _lastCompactPoints));
            return true;
        }

        private void ConfigureCompactRect()
        {
            var rect = _compactPanel.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(0.5f, 1f);
            rect.anchorMax = new Vector2(0.5f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.anchoredPosition = new Vector2(0f, -16f);
            rect.sizeDelta = new Vector2(635f, 38f);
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
                UIFactory.ApplyNativeFont(tmp, bodyFont: false, bold: false);
            }

            var rect = tmp.rectTransform;
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(6f, 2f);
            rect.offsetMax = new Vector2(-6f, -1f);
            return tmp;
        }

        private static TextMeshProUGUI GetNativeHudTextPrefab()
        {
            var hud = GameHUD.Instance;
            if (hud == null) return null;

            foreach (var fieldName in new[] { "AirspeedMode", "SelectedWeaponText", "GunStaticText", "GunAmmoText" })
            {
                var field = typeof(GameHUD).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance);
                var tmp = field?.GetValue(hud) as TextMeshProUGUI;
                if (tmp != null) return tmp;
            }
            return null;
        }

        private TextMeshProUGUI CreateHudScoreChip(
            Transform parent,
            Color backgroundColor,
            Color accentColor,
            float width,
            out Image bgImage,
            out Image topAccent,
            out Image outlineImg)
        {
            var chip = new GameObject("ScoreChip", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            chip.transform.SetParent(parent, false);

            var image = chip.GetComponent<Image>();
            image.color = backgroundColor;
            image.raycastTarget = false;
            bgImage = image;

            UIFactory.AddNativeBorder(chip, 0.72f, accentColor);
            outlineImg = chip.transform.Find("Outline")?.GetComponent<Image>();

            // Crisp 2px top instrument accent bar
            var bar = new GameObject("TopAccent", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            bar.transform.SetParent(chip.transform, false);
            bar.GetComponent<LayoutElement>().ignoreLayout = true;
            topAccent = bar.GetComponent<Image>();
            topAccent.color = accentColor;
            topAccent.raycastTarget = false;
            var barRt = bar.GetComponent<RectTransform>();
            barRt.anchorMin = new Vector2(0f, 1f);
            barRt.anchorMax = new Vector2(1f, 1f);
            barRt.pivot = new Vector2(0.5f, 1f);
            barRt.sizeDelta = new Vector2(0f, 2.5f);
            barRt.anchoredPosition = Vector2.zero;

            var le = chip.GetComponent<LayoutElement>();
            le.minWidth = width;
            le.preferredWidth = width;
            le.minHeight = 38f;
            le.preferredHeight = 38f;

            return CreateNativeHudText(chip.transform);
        }

        private void ConfigureCompactText(TextMeshProUGUI text, Color color)
        {
            if (text == null) return;
            text.richText = true;
            text.fontSize = 20f;
            text.fontStyle = FontStyles.Normal;
            text.alignment = TextAlignmentOptions.Center;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.overflowMode = TextOverflowModes.Overflow;
            text.raycastTarget = false;
            text.color = color;
        }

        private void SetCompactScoreText(int kills, int deaths, int points)
        {
            if (_killsText != null) _killsText.text = $"KILLS  {kills:00}";
            if (_deathsText != null) _deathsText.text = $"DEATHS  {deaths:00}";
            if (_pointsText != null) _pointsText.text = $"POINTS  {points}";
        }

        private static Color GetPointsTextColor(int points)
            => points < 0 ? UIFactory.DangerColor : UIFactory.GoldColor;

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
            catch { }

            return UIFactory.NativeGreen;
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
            catch { }

            return UIFactory.DangerColor;
        }

        private void UpdateKillFeed()
        {
            var feed = _scoreTracker.KillFeed;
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
                    if (_killFeedDirty)
                    {
                        uiEntry.Text.text = FormatKillFeedLine(data, richText: true);
                        if (uiEntry.AccentBar != null)
                        {
                            uiEntry.AccentBar.color = data.IsPointEvent
                                ? (data.PointsDelta < 0 ? UIFactory.DangerColor : UIFactory.GoldColor)
                                : UIFactory.NativeGreen;
                        }
                    }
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
            if (data.IsPointEvent)
            {
                if (!richText) return data.Message;
                string hex = data.PointsDelta < 0 ? UIFactory.DangerHex : UIFactory.GoldHex;
                return $"<color={hex}>{data.Message}</color>";
            }
            if (data.IsSystemMessage)
                return richText ? $"<color={UIFactory.AccentHex}>{data.Message}</color>" : data.Message;

            string ptsSuffix = "";
            if (data.PointsDelta != 0 && data.VictimPointsDelta != 0)
            {
                ptsSuffix = richText
                    ? $"  <color={UIFactory.GoldHex}>{ScorePoints.FormatDelta(data.PointsDelta)}</color>/<color={UIFactory.AccentHex}>{ScorePoints.FormatDelta(data.VictimPointsDelta)}</color>"
                    : $" ({ScorePoints.FormatDelta(data.PointsDelta)}/{ScorePoints.FormatDelta(data.VictimPointsDelta)})";
            }
            else if (data.PointsDelta != 0)
            {
                string hex = data.PointsDelta < 0 ? UIFactory.DangerHex : UIFactory.GoldHex;
                ptsSuffix = richText
                    ? $"  <color={hex}>{ScorePoints.FormatDelta(data.PointsDelta)}</color>"
                    : $" ({ScorePoints.FormatDelta(data.PointsDelta)})";
            }
            else if (data.VictimPointsDelta != 0)
            {
                string hex = data.VictimPointsDelta < 0 ? UIFactory.DangerHex : UIFactory.AccentHex;
                ptsSuffix = richText
                    ? $"  <color={hex}>{ScorePoints.FormatDelta(data.VictimPointsDelta)}</color>"
                    : $" ({ScorePoints.FormatDelta(data.VictimPointsDelta)})";
            }

            return richText
                ? $"<color={UIFactory.AccentHex}>{data.KillerName}</color> <color={UIFactory.SageHex}>[{data.WeaponName}]</color> <color={UIFactory.LightBodyHex}>{data.VictimName}</color>{ptsSuffix}"
                : $"{data.KillerName} [{data.WeaponName}] {data.VictimName}{ptsSuffix}";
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
                        s.Points.ToString(), s.Kills.ToString(), s.Assists.ToString(), s.Deaths.ToString(),
                        isHeader: false, isLocal: isLocal, pointsValue: s.Points, rowIndex: i);
                    _scoreboardRows.Add(new ScoreboardRowUI
                    {
                        Root = rowGo,
                        NameText = rowGo.transform.Find("Name")?.GetComponent<TextMeshProUGUI>(),
                        PointsText = rowGo.transform.Find("Points")?.GetComponent<TextMeshProUGUI>(),
                        KillsText = rowGo.transform.Find("Kills")?.GetComponent<TextMeshProUGUI>(),
                        AssistsText = rowGo.transform.Find("Assists")?.GetComponent<TextMeshProUGUI>(),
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
                    if (row.NameText != null) row.NameText.text = FormatPlayerName(s, isLocal);
                    if (row.PointsText != null)
                    {
                        row.PointsText.text = s.Points.ToString();
                        row.PointsText.color = GetPointsTextColor(s.Points);
                    }
                    if (row.KillsText != null) row.KillsText.text = s.Kills.ToString();
                    if (row.AssistsText != null) row.AssistsText.text = s.Assists.ToString();
                    if (row.DeathsText != null) row.DeathsText.text = s.Deaths.ToString();
                }
            }
        }

        private void UpdateScoreboardHeader()
        {
            if (_scoreboardModeBadge != null)
                _scoreboardModeBadge.text = GetModeLabel();

            bool showTeams = _session.IsTeamMode || _session.IsCampaignPvE;
            if (_teamSummaryGo != null && _teamSummaryGo.activeSelf != showTeams)
                _teamSummaryGo.SetActive(showTeams);
            if (!showTeams || _teamSummaryText == null) return;

            if (_session.IsCampaignPvE)
            {
                int totalKills = 0;
                int totalPoints = 0;
                for (int t = 1; t <= 4; t++)
                {
                    totalKills += _scoreTracker.GetTeamKills((MultiplayerTeam)t);
                    totalPoints += _scoreTracker.GetTeamPoints((MultiplayerTeam)t);
                }
                _teamSummaryText.text = $"<color={UIFactory.GoldHex}>TEAM POINTS  <b>{totalPoints}</b></color>     ·     <color={UIFactory.AccentHex}>TEAM KILLS  <b>{totalKills}</b></color>";
                return;
            }

            var sb = new System.Text.StringBuilder();
            for (int t = 1; t <= 4; t++)
            {
                var team = (MultiplayerTeam)t;
                int kills = _scoreTracker.GetTeamKills(team);
                int pts = _scoreTracker.GetTeamPoints(team);
                if (kills == 0 && pts == 0 && !TeamHasPlayers(team)) continue;
                if (sb.Length > 0) sb.Append("        ");
                string ptsHex = pts < 0 ? UIFactory.DangerHex : UIFactory.GoldHex;
                sb.Append($"<color={GetTeamColorHex(team)}>TEAM {t}</color>  <color={ptsHex}><b>{pts} PTS</b></color> <color={UIFactory.SageHex}>({kills}K)</color>");
            }
            if (sb.Length == 0)
                sb.Append($"<color={UIFactory.GoldHex}>TEAM POINTS  <b>0</b></color>   ·   <color={UIFactory.AccentHex}>TEAM KILLS  <b>0</b></color>");
            _teamSummaryText.text = sb.ToString();
        }

        private bool TeamHasPlayers(MultiplayerTeam team)
        {
            foreach (var kvp in _session.Players)
                if (kvp.Value.Team == team) return true;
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
                return $"<color={UIFactory.AccentHex}>{name}</color>";
            if ((_session.IsTeamMode || _session.IsCampaignPvE) && s.Team != MultiplayerTeam.None)
                return $"<color={GetTeamColorHex(s.Team)}>{name}</color>";
            return name;
        }

        private static string GetTeamColorHex(MultiplayerTeam team)
        {
            switch (team)
            {
                case MultiplayerTeam.Team1: return "#54C8FF";
                case MultiplayerTeam.Team2: return "#FF5850";
                case MultiplayerTeam.Team3: return "#FFD040";
                case MultiplayerTeam.Team4: return "#C080FF";
                default: return "#D5EBDD";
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
            public Image AccentBar;
        }

        private class PointsToastUIEntry
        {
            public GameObject Root;
            public TextMeshProUGUI Text;
            public CanvasGroup CanvasGroup;
            public Image Background;
            public Image AccentBar;
            public Image Outline;
        }

        private class ScoreboardRowUI
        {
            public GameObject Root;
            public TextMeshProUGUI NameText, PointsText, KillsText, AssistsText, DeathsText;
            public ulong PeerId;
        }
    }
}
