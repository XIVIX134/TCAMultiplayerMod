using System;
using System.Collections.Generic;
using System.Reflection;
using Cysharp.Threading.Tasks;
using Falcon.Game2;
using Falcon.Game2.UI;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;

namespace TCAMultiplayer.UI
{
    public enum ButtonStyle
    {
        Standard,
        Primary,
        Secondary,
        Danger,
        Selector,
        Tab,
        TabActive
    }

    public enum StatusTone
    {
        Info,
        Success,
        Warning,
        Error
    }

    public sealed class WindowFrame
    {
        public GameObject Root;
        public RectTransform Rect;
        public Transform HeaderRight;
        public TextMeshProUGUI TitleText;
        public Transform Body;
        public Transform Footer;
    }

    /// <summary>
    /// Native Tiny Combat Arena UI factory.
    /// Captures the game's actual fonts (Hyperspace Add, Hyperspace Bold Add,
    /// ChakraPetch-Medium SDF Add), sliced sprites (GenericSmoothBox), and native
    /// dialogs (MapSelectorDialog, MultiSelectDialog, RearmRefuelDialog) so every
    /// multiplayer screen looks and behaves like a first-party TCA menu.
    /// </summary>
    public static class UIFactory
    {
        private const string Tag = "UI-FACTORY";

        // ── Official Tiny Combat Arena Palette (audited from native UI) ──
        public static readonly Color NativeGreen = new Color(0f, 1f, 0.392f, 1f);          // #00FF64
        public static readonly Color BodyGreen = new Color(0f, 0.859f, 0.337f, 1f);        // #00DB56 (QMB Description)
        public static readonly Color SectionLabelColor = new Color(0.667f, 0.765f, 0.706f, 1f); // #AAC3B4 (Settings header)
        public static readonly Color SoftMutedColor = new Color(0.455f, 0.659f, 0.541f, 1f);    // #74A88A (legible secondary)
        public static readonly Color DisabledTextColor = new Color(0.322f, 0.459f, 0.380f, 1f); // #527561
        public static readonly Color RuleColor = new Color(0.349f, 0.435f, 0.384f, 1f);    // #596F62 (Settings line)
        public static readonly Color GoldColor = new Color(1f, 0.816f, 0.251f, 1f);        // #FFD040
        public static readonly Color CyanColor = new Color(0.329f, 0.784f, 1f, 1f);        // #54C8FF
        public static readonly Color AmberColor = new Color(1f, 0.722f, 0.251f, 1f);       // #FFB840
        public static readonly Color DangerColor = new Color(1f, 0.345f, 0.314f, 1f);      // #FF5850
        public static readonly Color LightBodyColor = new Color(0.835f, 0.922f, 0.867f, 1f); // #D5EBDD

        public static readonly Color BackdropColor = new Color(0f, 0f, 0f, 0.72f);         // #000000B8 (tower visible behind)
        public static readonly Color PanelFillColor = new Color(0.012f, 0.039f, 0.024f, 0.93f); // #030A06ED
        public static readonly Color HeaderFillColor = new Color(0.020f, 0.075f, 0.043f, 0.96f); // #05130BF5
        public static readonly Color CardFillColor = new Color(0.024f, 0.063f, 0.043f, 0.88f);  // #06100BE0
        public static readonly Color SubRowFillColor = new Color(0f, 0f, 0f, 0.42f);       // #0000006B
        public static readonly Color NativeHighlightFill = new Color(0.086f, 0.329f, 0.227f, 1f); // #16543A
        public static readonly Color NativePressedFill = new Color(0.145f, 0.584f, 0.271f, 1f);   // #259545

        public const string AccentHex = "#00FF64";
        public const string BodyGreenHex = "#00DB56";
        public const string SageHex = "#AAC3B4";
        public const string MutedHex = "#74A88A";
        public const string GoldHex = "#FFD040";
        public const string CyanHex = "#54C8FF";
        public const string AmberHex = "#FFB840";
        public const string DangerHex = "#FF5850";
        public const string LightBodyHex = "#D5EBDD";

        private static Button _buttonPrefab;
        private static TextMeshProUGUI _textPrefab;
        private static TMP_FontAsset _displayFont;      // Hyperspace Add
        private static TMP_FontAsset _boldDisplayFont;  // Hyperspace Bold Add
        private static TMP_FontAsset _bodyFont;         // ChakraPetch-Medium SDF Add
        private static Sprite _panelSprite;             // GenericSmoothBox
        private static Sprite _filledSprite;            // GenericSmoothBoxFilled
        private static Sprite _bottomLineSprite;        // GenericSmoothBoxBottom
        private static Image.Type _panelImageType = Image.Type.Sliced;
        private static bool _hasPanelStyle;
        private static MapSelectorDialog _cachedMapSelector;
        private static RearmRefuelDialog _cachedLoadoutSelector;
        private static MultiSelectDialog _cachedDialog;
        private static int _openDialogCount;

        public static bool HasPrefabs => _buttonPrefab != null || _textPrefab != null || _displayFont != null;
        public static Color AccentColor => NativeGreen;
        public static Color MutedTextColor => SoftMutedColor;
        public static TMP_FontAsset DisplayFont => _displayFont ?? _textPrefab?.font;
        public static TMP_FontAsset BoldDisplayFont => _boldDisplayFont ?? _displayFont ?? _textPrefab?.font;
        public static TMP_FontAsset BodyFont => _bodyFont ?? _displayFont ?? _textPrefab?.font;
        public static Sprite PanelSprite => _panelSprite;
        public static event Action<bool> NativeDialogActiveChanged;

        public static void Initialize(MainMenu mainMenu)
        {
            if (HasPrefabs && _hasPanelStyle && _displayFont != null && _bodyFont != null)
                return;

            CaptureQuickMissionStyle();
            CaptureMainMenuButton(mainMenu);
            CaptureNativeFontsAndSprites();

            if (_buttonPrefab == null)
                CaptureAnySceneButton();

            if (_buttonPrefab != null && _textPrefab == null)
                _textPrefab = _buttonPrefab.GetComponentInChildren<TextMeshProUGUI>(true);

            Log.Info(Tag,
                $"Native UI ready: displayFont={_displayFont?.name ?? "<none>"}, " +
                $"boldFont={_boldDisplayFont?.name ?? "<none>"}, " +
                $"bodyFont={_bodyFont?.name ?? "<none>"}, " +
                $"borderSprite={_panelSprite?.name ?? "<none>"}");
        }

        private static void CaptureNativeFontsAndSprites()
        {
            try
            {
                var fonts = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();
                foreach (var font in fonts)
                {
                    if (font == null || string.IsNullOrEmpty(font.name)) continue;
                    string n = font.name;
                    if (_displayFont == null && string.Equals(n, "Hyperspace Add", StringComparison.OrdinalIgnoreCase))
                        _displayFont = font;
                    else if (_boldDisplayFont == null && string.Equals(n, "Hyperspace Bold Add", StringComparison.OrdinalIgnoreCase))
                        _boldDisplayFont = font;
                    else if (_bodyFont == null && n.IndexOf("ChakraPetch", StringComparison.OrdinalIgnoreCase) >= 0)
                        _bodyFont = font;
                }

                if (_displayFont == null)
                {
                    foreach (var font in fonts)
                    {
                        if (font != null && font.name.IndexOf("Hyperspace", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            _displayFont = font;
                            break;
                        }
                    }
                }

                var sprites = Resources.FindObjectsOfTypeAll<Sprite>();
                foreach (var sp in sprites)
                {
                    if (sp == null || string.IsNullOrEmpty(sp.name)) continue;
                    if (string.Equals(sp.name, "GenericSmoothBox", StringComparison.OrdinalIgnoreCase))
                    {
                        _panelSprite = sp;
                        _panelImageType = Image.Type.Sliced;
                        _hasPanelStyle = true;
                    }
                    else if (_filledSprite == null && string.Equals(sp.name, "GenericSmoothBoxFilled", StringComparison.OrdinalIgnoreCase))
                    {
                        _filledSprite = sp;
                    }
                    else if (_bottomLineSprite == null && string.Equals(sp.name, "GenericSmoothBoxBottom", StringComparison.OrdinalIgnoreCase))
                    {
                        _bottomLineSprite = sp;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Native font/sprite scan failed: {ex.Message}");
            }
        }

        private static void CaptureMainMenuButton(MainMenu mainMenu)
        {
            if (mainMenu == null) return;

            try
            {
                var field = typeof(MainMenu).GetField("ArenaButton",
                    BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public);
                var btn = field?.GetValue(mainMenu) as Button;
                if (btn == null) return;
                if (_buttonPrefab == null) _buttonPrefab = btn;
                var tmp = btn.GetComponentInChildren<TextMeshProUGUI>(true);
                if (tmp != null)
                {
                    if (_textPrefab == null) _textPrefab = tmp;
                    if (_boldDisplayFont == null && tmp.font != null) _boldDisplayFont = tmp.font;
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to capture MainMenu button: {ex.Message}");
            }
        }

        private static void CaptureQuickMissionStyle()
        {
            try
            {
                var qmb = UnityEngine.Object.FindFirstObjectByType<QuickMissionBuilder>(FindObjectsInactive.Include);
                if (qmb == null) return;

                if (qmb.Description != null)
                {
                    if (_bodyFont == null && qmb.Description.font != null)
                        _bodyFont = qmb.Description.font;
                    if (_textPrefab == null)
                        _textPrefab = qmb.Description;
                }

                CaptureQuickMissionButton(qmb);
                CacheQuickMissionDialogs(qmb);

                if (qmb.UIRoot == null || _hasPanelStyle) return;

                var images = qmb.UIRoot.GetComponentsInChildren<Image>(true);
                foreach (var img in images)
                {
                    if (img == null || img.sprite == null || img.type != Image.Type.Sliced)
                        continue;

                    _panelSprite = img.sprite;
                    _panelImageType = img.type;
                    _hasPanelStyle = true;
                    break;
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to capture QuickMission UI style: {ex.Message}");
            }
        }

        private static void CaptureQuickMissionButton(QuickMissionBuilder qmb)
        {
            if (qmb == null) return;

            var fields = new[] { "MapButton", "LoadoutButton", "MissionButton", "TimeOfDayButton", "FlyButton", "BackButton" };
            foreach (var fieldName in fields)
            {
                var button = GetPrivateField<Button>(qmb, fieldName);
                var tmp = button?.GetComponentInChildren<TextMeshProUGUI>(true);
                if (button == null || tmp == null)
                    continue;

                if (_buttonPrefab == null) _buttonPrefab = button;
                _textPrefab = tmp;
                if (_displayFont == null && tmp.font != null) _displayFont = tmp.font;
                return;
            }
        }

        private static void CacheQuickMissionDialogs(QuickMissionBuilder qmb)
        {
            if (qmb == null) return;

            if (_cachedMapSelector == null)
                _cachedMapSelector = GetPrivateField<MapSelectorDialog>(qmb, "MapSelector");

            if (_cachedDialog == null)
                _cachedDialog = GetPrivateField<MultiSelectDialog>(qmb, "FlexibleSelector");

            if (_cachedLoadoutSelector == null)
                _cachedLoadoutSelector = GetPrivateField<RearmRefuelDialog>(qmb, "LoadoutSelector");
        }

        private static T GetPrivateField<T>(object instance, string fieldName) where T : class
        {
            if (instance == null || string.IsNullOrEmpty(fieldName)) return null;

            var field = instance.GetType().GetField(fieldName,
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public);
            return field?.GetValue(instance) as T;
        }

        private static void CaptureAnySceneButton()
        {
            try
            {
                var allButtons = UnityEngine.Object.FindObjectsByType<Button>(
                    FindObjectsInactive.Include, FindObjectsSortMode.None);
                foreach (var btn in allButtons)
                {
                    if (btn == null || btn.GetComponentInChildren<TextMeshProUGUI>(true) == null)
                        continue;

                    _buttonPrefab = btn;
                    _textPrefab = btn.GetComponentInChildren<TextMeshProUGUI>(true);
                    if (_displayFont == null && _textPrefab?.font != null)
                        _displayFont = _textPrefab.font;
                    return;
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Fallback button search failed: {ex.Message}");
            }
        }

        public static void ApplyNativeFont(TextMeshProUGUI tmp, bool bodyFont = false, bool bold = false)
        {
            if (tmp == null) return;
            var font = bodyFont ? BodyFont : (bold ? BoldDisplayFont : DisplayFont);
            if (font != null)
                tmp.font = font;
        }

        // ── Native Window Frame & Structure ─────────────────────────────

        /// <summary>
        /// Creates an authentic Tiny Combat Arena 3-band bordered window:
        /// flush bordered Header Bar, padded Body container, and optional flush Footer Bar.
        /// </summary>
        public static WindowFrame CreateWindowFrame(
            Transform parent,
            float width,
            float height,
            string title,
            bool includeFooter = true,
            float headerHeight = 56f,
            float footerHeight = 64f,
            int bodyPadH = 24,
            int bodyPadV = 16,
            float bodySpacing = 12f)
        {
            var root = new GameObject("TCAWindow", typeof(RectTransform), typeof(Image));
            root.transform.SetParent(parent, false);
            var rect = root.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.anchoredPosition = Vector2.zero;
            rect.sizeDelta = new Vector2(width, height);

            var bg = root.GetComponent<Image>();
            bg.color = PanelFillColor;
            bg.raycastTarget = true;

            AddNativeBorder(root, 1f, NativeGreen);

            var vlg = root.AddComponent<VerticalLayoutGroup>();
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;
            vlg.spacing = 0f;
            vlg.padding = new RectOffset(0, 0, 0, 0);

            // Band 1: Header Bar
            var header = new GameObject("HeaderBar", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            header.transform.SetParent(root.transform, false);
            header.GetComponent<Image>().color = HeaderFillColor;
            var hLe = header.GetComponent<LayoutElement>();
            hLe.minHeight = headerHeight;
            hLe.preferredHeight = headerHeight;
            hLe.flexibleHeight = 0f;

            var hlg = header.AddComponent<HorizontalLayoutGroup>();
            hlg.padding = new RectOffset(22, 18, 8, 8);
            hlg.spacing = 10f;
            hlg.childAlignment = TextAnchor.MiddleLeft;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = true;

            var titleTmp = CreateTextCore(title ?? string.Empty, header.transform, 25f,
                TextAlignmentOptions.MidlineLeft, NativeGreen, bodyFont: false, bold: true);
            titleTmp.textWrappingMode = TextWrappingModes.NoWrap;
            titleTmp.overflowMode = TextOverflowModes.Ellipsis;
            SetFlexible(titleTmp.gameObject, 1f, 0f);

            var headerRight = new GameObject("HeaderRight", typeof(RectTransform), typeof(HorizontalLayoutGroup));
            headerRight.transform.SetParent(header.transform, false);
            var hrLayout = headerRight.GetComponent<HorizontalLayoutGroup>();
            hrLayout.spacing = 8f;
            hrLayout.childAlignment = TextAnchor.MiddleRight;
            hrLayout.childControlWidth = true;
            hrLayout.childControlHeight = true;
            hrLayout.childForceExpandWidth = false;
            hrLayout.childForceExpandHeight = false;

            // Crisp header separator rule
            var headerRule = CreateDivider(root.transform, 0.85f);
            headerRule.GetComponent<LayoutElement>().minHeight = 2f;
            headerRule.GetComponent<LayoutElement>().preferredHeight = 2f;

            // Band 2: Body
            var body = new GameObject("Body", typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(LayoutElement));
            body.transform.SetParent(root.transform, false);
            var bodyLe = body.GetComponent<LayoutElement>();
            bodyLe.flexibleWidth = 1f;
            bodyLe.flexibleHeight = 1f;
            bodyLe.minHeight = 40f;

            var bodyVlg = body.GetComponent<VerticalLayoutGroup>();
            bodyVlg.padding = new RectOffset(bodyPadH, bodyPadH, bodyPadV, bodyPadV);
            bodyVlg.spacing = bodySpacing;
            bodyVlg.childAlignment = TextAnchor.UpperLeft;
            bodyVlg.childControlWidth = true;
            bodyVlg.childControlHeight = true;
            bodyVlg.childForceExpandWidth = true;
            bodyVlg.childForceExpandHeight = false;

            Transform footerTransform = null;
            if (includeFooter)
            {
                var footerRule = CreateDivider(root.transform, 0.55f);
                footerRule.GetComponent<LayoutElement>().minHeight = 1.5f;
                footerRule.GetComponent<LayoutElement>().preferredHeight = 1.5f;

                var footer = new GameObject("FooterBar", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
                footer.transform.SetParent(root.transform, false);
                footer.GetComponent<Image>().color = HeaderFillColor;
                var fLe = footer.GetComponent<LayoutElement>();
                fLe.minHeight = footerHeight;
                fLe.preferredHeight = footerHeight;
                fLe.flexibleHeight = 0f;

                var fHlg = footer.AddComponent<HorizontalLayoutGroup>();
                fHlg.padding = new RectOffset(20, 20, 9, 9);
                fHlg.spacing = 12f;
                fHlg.childAlignment = TextAnchor.MiddleCenter;
                fHlg.childControlWidth = true;
                fHlg.childControlHeight = true;
                fHlg.childForceExpandWidth = false;
                fHlg.childForceExpandHeight = true;

                footerTransform = footer.transform;
            }

            return new WindowFrame
            {
                Root = root,
                Rect = rect,
                HeaderRight = headerRight.transform,
                TitleText = titleTmp,
                Body = body.transform,
                Footer = footerTransform
            };
        }

        /// <summary>
        /// Authentic native SettingsMenu section header: uppercase pale-sage label
        /// with a crisp muted rule underneath.
        /// </summary>
        public static GameObject CreateSectionHeader(Transform parent, string title, string rightNote = null)
        {
            var container = new GameObject("SectionHeader", typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(LayoutElement));
            container.transform.SetParent(parent, false);
            var vlg = container.GetComponent<VerticalLayoutGroup>();
            vlg.spacing = 4f;
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;

            var le = container.GetComponent<LayoutElement>();
            le.minHeight = 26f;
            le.preferredHeight = 26f;
            le.flexibleHeight = 0f;

            var row = CreateHorizontalGroup(container.transform, 8f);
            var lbl = CreateTextCore(title ?? string.Empty, row.transform, 14f,
                TextAlignmentOptions.MidlineLeft, SectionLabelColor, bodyFont: false, bold: true);
            lbl.textWrappingMode = TextWrappingModes.NoWrap;
            SetFlexible(lbl.gameObject, 1f, 0f);

            if (!string.IsNullOrEmpty(rightNote))
            {
                var note = CreateTextCore(rightNote, row.transform, 13f,
                    TextAlignmentOptions.MidlineRight, SoftMutedColor, bodyFont: true, bold: false);
                note.textWrappingMode = TextWrappingModes.NoWrap;
            }

            var line = new GameObject("Rule", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            line.transform.SetParent(container.transform, false);
            var lineImg = line.GetComponent<Image>();
            lineImg.color = RuleColor;
            lineImg.raycastTarget = false;
            var lineLe = line.GetComponent<LayoutElement>();
            lineLe.minHeight = 1.5f;
            lineLe.preferredHeight = 1.5f;
            lineLe.flexibleHeight = 0f;

            return container;
        }

        /// <summary>Crisp bordered avionics badge/pill for status, roles, teams, and counts.</summary>
        public static GameObject CreateBadge(
            Transform parent,
            string text,
            Color fillColor,
            Color textColor,
            Color borderColor,
            float minWidth = 0f,
            float height = 28f,
            float fontSize = 13f)
        {
            var badge = new GameObject("Badge", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            badge.transform.SetParent(parent, false);
            var img = badge.GetComponent<Image>();
            img.color = fillColor;
            img.raycastTarget = false;

            AddNativeBorder(badge, borderColor.a, new Color(borderColor.r, borderColor.g, borderColor.b, 1f));

            var hlg = badge.AddComponent<HorizontalLayoutGroup>();
            hlg.padding = new RectOffset(10, 10, 2, 2);
            hlg.childAlignment = TextAnchor.MiddleCenter;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = true;
            hlg.childForceExpandHeight = true;

            var tmp = CreateTextCore(text ?? string.Empty, badge.transform, fontSize,
                TextAlignmentOptions.Center, textColor, bodyFont: false, bold: true);
            tmp.textWrappingMode = TextWrappingModes.NoWrap;
            tmp.overflowMode = TextOverflowModes.Overflow;
            tmp.raycastTarget = false;

            var le = badge.GetComponent<LayoutElement>();
            le.minHeight = height;
            le.preferredHeight = height;
            le.flexibleHeight = 0f;
            le.flexibleWidth = 0f;
            if (minWidth > 0f)
            {
                le.minWidth = minWidth;
                le.preferredWidth = minWidth;
            }
            badge.GetComponent<RectTransform>().sizeDelta = new Vector2(minWidth > 0f ? minWidth : 100f, height);

            return badge;
        }

        /// <summary>Clean sub-panel card with dark terminal glass and subtle native border.</summary>
        public static GameObject CreateCard(
            Transform parent,
            int padH = 16,
            int padV = 14,
            float spacing = 8f,
            Color? fill = null,
            float borderAlpha = 0.45f,
            Color? borderColor = null)
        {
            var go = new GameObject("Card", typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            var bg = go.GetComponent<Image>();
            bg.color = fill ?? CardFillColor;
            bg.raycastTarget = true;

            AddNativeBorder(go, borderAlpha, borderColor ?? NativeGreen);

            var layout = go.AddComponent<VerticalLayoutGroup>();
            layout.childControlHeight = true;
            layout.childControlWidth = true;
            layout.childForceExpandHeight = false;
            layout.childForceExpandWidth = true;
            layout.childAlignment = TextAnchor.UpperLeft;
            layout.spacing = spacing;
            layout.padding = new RectOffset(padH, padH, padV, padV);

            var le = go.AddComponent<LayoutElement>();
            le.flexibleWidth = 1f;
            return go;
        }

        /// <summary>
        /// Styled status banner using wrapped ChakraPetch body text so messages never clip.
        /// Returns the inner TextMeshProUGUI so callers can update text in place without rebuilding the tree.
        /// </summary>
        public static TextMeshProUGUI CreateStatusBanner(
            Transform parent,
            string message,
            StatusTone tone,
            out GameObject bannerRoot)
        {
            Color fill;
            Color accent;
            Color textColor;
            switch (tone)
            {
                case StatusTone.Error:
                    fill = new Color(0.24f, 0.04f, 0.04f, 0.90f);
                    accent = DangerColor;
                    textColor = new Color(1f, 0.68f, 0.65f, 1f);
                    break;
                case StatusTone.Warning:
                    fill = new Color(0.20f, 0.14f, 0.02f, 0.88f);
                    accent = AmberColor;
                    textColor = new Color(1f, 0.87f, 0.56f, 1f);
                    break;
                case StatusTone.Success:
                    fill = new Color(0.04f, 0.17f, 0.09f, 0.90f);
                    accent = NativeGreen;
                    textColor = NativeGreen;
                    break;
                default:
                    fill = new Color(0.03f, 0.10f, 0.07f, 0.88f);
                    accent = BodyGreen;
                    textColor = LightBodyColor;
                    break;
            }

            bannerRoot = new GameObject("StatusBanner", typeof(RectTransform), typeof(Image), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
            bannerRoot.transform.SetParent(parent, false);
            bannerRoot.GetComponent<Image>().color = fill;
            AddNativeBorder(bannerRoot, 0.65f, accent);

            var le = bannerRoot.GetComponent<LayoutElement>();
            le.flexibleWidth = 1f;
            le.flexibleHeight = 0f;

            var hlg = bannerRoot.GetComponent<HorizontalLayoutGroup>();
            hlg.padding = new RectOffset(14, 14, 8, 8);
            hlg.spacing = 10f;
            hlg.childAlignment = TextAnchor.MiddleLeft;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = false;

            // Left accent pip
            var pip = new GameObject("AccentPip", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            pip.transform.SetParent(bannerRoot.transform, false);
            pip.GetComponent<Image>().color = accent;
            var pipLe = pip.GetComponent<LayoutElement>();
            pipLe.minWidth = 4f;
            pipLe.preferredWidth = 4f;
            pipLe.minHeight = 18f;
            pipLe.flexibleHeight = 1f;

            var tmp = CreateWrappedText(message ?? string.Empty, bannerRoot.transform, 15.5f,
                TextAlignmentOptions.MidlineLeft, textColor, useBodyFont: true);
            SetFlexible(tmp.gameObject, 1f, 0f);
            return tmp;
        }

        // ── Core Buttons ────────────────────────────────────────────────

        public static Button CreateNativeButton(string label, Transform parent, float height = 50)
        {
            return CreateStyledButton(label, parent, ButtonStyle.Standard, height);
        }

        public static Button CreateStyledButton(
            string label,
            Transform parent,
            ButtonStyle style = ButtonStyle.Standard,
            float height = 46f,
            float fontSize = 0f,
            TextAlignmentOptions? alignment = null,
            bool interactable = true)
        {
            var go = new GameObject((label ?? "Button") + " Button",
                typeof(RectTransform), typeof(Image), typeof(Button), typeof(LayoutElement));
            go.transform.SetParent(parent, false);
            go.SetActive(true);

            var img = go.GetComponent<Image>();
            img.color = Color.white;
            img.raycastTarget = true;

            var button = go.GetComponent<Button>();
            button.targetGraphic = img;
            button.transition = Selectable.Transition.ColorTint;
            button.navigation = new Navigation { mode = Navigation.Mode.None };

            var le = go.GetComponent<LayoutElement>();
            le.minHeight = height;
            le.preferredHeight = height;
            le.flexibleHeight = 0f;

            AddNativeBorder(go, 0.90f, NativeGreen);

            float resolvedFontSize = fontSize > 0f
                ? fontSize
                : (height >= 50f ? 21f : (height >= 42f ? 18f : 16f));

            var textGo = new GameObject("Text", typeof(RectTransform), typeof(TextMeshProUGUI));
            textGo.transform.SetParent(go.transform, false);
            var textRect = textGo.GetComponent<RectTransform>();
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.offsetMin = new Vector2(14f, 2f);
            textRect.offsetMax = new Vector2(-14f, -2f);

            var tmp = textGo.GetComponent<TextMeshProUGUI>();
            ApplyNativeFont(tmp, bodyFont: false, bold: style == ButtonStyle.Primary);
            tmp.richText = true;
            tmp.parseCtrlCharacters = true;
            tmp.fontSize = resolvedFontSize;
            tmp.textWrappingMode = TextWrappingModes.NoWrap;
            tmp.overflowMode = TextOverflowModes.Ellipsis;
            tmp.raycastTarget = false;
            tmp.text = label ?? string.Empty;

            StyleButton(button, style, interactable, alignment);
            return button;
        }

        public static void StyleButton(
            Button button,
            ButtonStyle style,
            bool interactable = true,
            TextAlignmentOptions? alignment = null)
        {
            if (button == null) return;

            Color normal;
            Color hover;
            Color selected;
            Color pressed;
            Color disabled;
            Color textColor;
            Color borderColor;
            float borderAlpha;
            bool bold = false;
            TextAlignmentOptions defaultAlign = TextAlignmentOptions.Center;

            switch (style)
            {
                case ButtonStyle.Primary:
                    normal = new Color(0.055f, 0.255f, 0.155f, 0.96f);
                    hover = new Color(0.106f, 0.420f, 0.267f, 1f);
                    selected = new Color(0.086f, 0.345f, 0.220f, 1f);
                    pressed = NativePressedFill;
                    disabled = new Color(0.043f, 0.071f, 0.055f, 0.90f);
                    textColor = NativeGreen;
                    borderColor = NativeGreen;
                    borderAlpha = 1f;
                    bold = true;
                    break;

                case ButtonStyle.Secondary:
                    normal = new Color(0.016f, 0.039f, 0.027f, 0.90f);
                    hover = new Color(0.071f, 0.239f, 0.165f, 1f);
                    selected = new Color(0.051f, 0.176f, 0.118f, 1f);
                    pressed = new Color(0.114f, 0.420f, 0.243f, 1f);
                    disabled = new Color(0.035f, 0.055f, 0.043f, 0.85f);
                    textColor = SectionLabelColor;
                    borderColor = NativeGreen;
                    borderAlpha = 0.50f;
                    break;

                case ButtonStyle.Danger:
                    normal = new Color(0.155f, 0.035f, 0.035f, 0.94f);
                    hover = new Color(0.320f, 0.065f, 0.065f, 1f);
                    selected = new Color(0.240f, 0.050f, 0.050f, 1f);
                    pressed = new Color(0.450f, 0.090f, 0.090f, 1f);
                    disabled = new Color(0.090f, 0.040f, 0.040f, 0.85f);
                    textColor = DangerColor;
                    borderColor = DangerColor;
                    borderAlpha = 0.85f;
                    break;

                case ButtonStyle.Selector:
                    normal = new Color(0.012f, 0.039f, 0.027f, 0.95f);
                    hover = NativeHighlightFill;
                    selected = new Color(0.055f, 0.220f, 0.149f, 1f);
                    pressed = NativePressedFill;
                    disabled = new Color(0.024f, 0.051f, 0.039f, 0.85f);
                    textColor = NativeGreen;
                    borderColor = NativeGreen;
                    borderAlpha = 0.78f;
                    defaultAlign = TextAlignmentOptions.MidlineLeft;
                    break;

                case ButtonStyle.Tab:
                    normal = new Color(0.012f, 0.028f, 0.020f, 0.96f);
                    hover = NativeHighlightFill;
                    selected = NativeHighlightFill;
                    pressed = NativePressedFill;
                    disabled = new Color(0.040f, 0.060f, 0.050f, 0.85f);
                    textColor = SectionLabelColor;
                    borderColor = NativeGreen;
                    borderAlpha = 0.65f;
                    break;

                case ButtonStyle.TabActive:
                    normal = NativeHighlightFill;
                    hover = new Color(0.114f, 0.400f, 0.275f, 1f);
                    selected = NativeHighlightFill;
                    pressed = NativePressedFill;
                    disabled = NativeHighlightFill;
                    textColor = NativeGreen;
                    borderColor = NativeGreen;
                    borderAlpha = 1f;
                    bold = true;
                    break;

                default: // Standard
                    normal = new Color(0.016f, 0.043f, 0.027f, 0.95f);
                    hover = NativeHighlightFill;
                    selected = new Color(0.055f, 0.205f, 0.137f, 1f);
                    pressed = NativePressedFill;
                    disabled = new Color(0.043f, 0.071f, 0.055f, 0.88f);
                    textColor = NativeGreen;
                    borderColor = NativeGreen;
                    borderAlpha = 0.85f;
                    break;
            }

            var colors = new ColorBlock
            {
                normalColor = normal,
                highlightedColor = hover,
                selectedColor = selected,
                pressedColor = pressed,
                disabledColor = disabled,
                colorMultiplier = 1f,
                fadeDuration = 0.08f
            };
            button.colors = colors;
            button.interactable = interactable;

            var img = button.GetComponent<Image>();
            if (img != null) img.color = Color.white;

            foreach (var tmp in button.GetComponentsInChildren<TextMeshProUGUI>(true))
            {
                if (tmp.name == "Chevron")
                {
                    tmp.color = interactable ? SoftMutedColor : DisabledTextColor;
                    continue;
                }
                ApplyNativeFont(tmp, bodyFont: false, bold: bold);
                tmp.alignment = alignment ?? defaultAlign;
                tmp.color = interactable ? textColor : DisabledTextColor;
                tmp.fontStyle = bold ? FontStyles.Bold : FontStyles.Normal;
            }

            var outlineTf = button.transform.Find("Outline");
            if (outlineTf != null)
            {
                var outlineImg = outlineTf.GetComponent<Image>();
                if (outlineImg != null)
                {
                    float a = interactable ? borderAlpha : Mathf.Min(0.32f, borderAlpha * 0.4f);
                    outlineImg.color = new Color(borderColor.r, borderColor.g, borderColor.b, a);
                }
            }
        }

        public static void SetButtonInteractable(Button button, bool interactable, ButtonStyle style = ButtonStyle.Standard)
        {
            if (button == null) return;
            StyleButton(button, style, interactable);
        }

        public static void SetButtonText(Button button, string text)
        {
            if (button == null) return;

            TextMeshProUGUI tmp = null;
            foreach (var candidate in button.GetComponentsInChildren<TextMeshProUGUI>(true))
            {
                if (candidate.name != "Chevron")
                {
                    tmp = candidate;
                    break;
                }
            }

            if (tmp == null)
                tmp = AddButtonTextChild(button.transform);

            tmp.richText = true;
            tmp.parseCtrlCharacters = true;
            tmp.textWrappingMode = TextWrappingModes.NoWrap;
            tmp.overflowMode = TextOverflowModes.Ellipsis;
            tmp.text = text ?? string.Empty;
        }

        // ── Core Text ───────────────────────────────────────────────────

        public static TextMeshProUGUI CreateNativeText(
            string text,
            Transform parent,
            float fontSize = 24,
            TextAlignmentOptions alignment = TextAlignmentOptions.Center)
        {
            var tmp = CreateTextCore(text, parent, fontSize, alignment, NativeGreen, bodyFont: false, bold: false);
            tmp.textWrappingMode = TextWrappingModes.Normal;
            tmp.overflowMode = TextOverflowModes.Overflow;
            var le = tmp.gameObject.GetComponent<LayoutElement>() ?? tmp.gameObject.AddComponent<LayoutElement>();
            le.minHeight = Mathf.Max(20f, fontSize + 6f);
            le.preferredHeight = -1f; // Allow TMP to expand vertically if wrapped!
            return tmp;
        }

        public static TextMeshProUGUI CreateWrappedText(
            string text,
            Transform parent,
            float fontSize = 16f,
            TextAlignmentOptions alignment = TextAlignmentOptions.TopLeft,
            Color? color = null,
            bool useBodyFont = true,
            bool bold = false)
        {
            var tmp = CreateTextCore(text, parent, fontSize, alignment, color ?? BodyGreen, bodyFont: useBodyFont, bold: bold);
            tmp.textWrappingMode = TextWrappingModes.Normal;
            tmp.overflowMode = TextOverflowModes.Overflow;
            var le = tmp.gameObject.GetComponent<LayoutElement>() ?? tmp.gameObject.AddComponent<LayoutElement>();
            le.minHeight = Mathf.Max(18f, fontSize + 4f);
            le.preferredHeight = -1f;
            le.flexibleWidth = 1f;
            return tmp;
        }

        private static TextMeshProUGUI CreateTextCore(
            string text,
            Transform parent,
            float fontSize,
            TextAlignmentOptions alignment,
            Color color,
            bool bodyFont,
            bool bold)
        {
            var go = new GameObject("Text", typeof(RectTransform), typeof(TextMeshProUGUI));
            go.transform.SetParent(parent, false);
            var tmp = go.GetComponent<TextMeshProUGUI>();
            ApplyNativeFont(tmp, bodyFont: bodyFont, bold: bold);
            tmp.richText = true;
            tmp.parseCtrlCharacters = true;
            tmp.text = text ?? string.Empty;
            tmp.fontSize = fontSize;
            tmp.alignment = alignment;
            tmp.color = color;
            tmp.fontStyle = bold ? FontStyles.Bold : FontStyles.Normal;
            tmp.raycastTarget = false;
            return tmp;
        }

        private static TextMeshProUGUI AddButtonTextChild(Transform parent)
        {
            var textGo = new GameObject("Text", typeof(RectTransform), typeof(TextMeshProUGUI));
            textGo.transform.SetParent(parent, false);
            var rect = textGo.GetComponent<RectTransform>();
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(14f, 2f);
            rect.offsetMax = new Vector2(-14f, -2f);

            var tmp = textGo.GetComponent<TextMeshProUGUI>();
            ApplyNativeFont(tmp, bodyFont: false, bold: false);
            tmp.fontSize = 18f;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = NativeGreen;
            tmp.textWrappingMode = TextWrappingModes.NoWrap;
            tmp.raycastTarget = false;
            return tmp;
        }

        // ── Layout Helpers ──────────────────────────────────────────────

        public static GameObject CreateHorizontalGroup(Transform parent, float spacing = 12, int padding = 0)
        {
            var go = new GameObject("HorizontalGroup", typeof(RectTransform));
            go.transform.SetParent(parent, false);

            var layout = go.AddComponent<HorizontalLayoutGroup>();
            layout.spacing = spacing;
            layout.childControlHeight = true;
            layout.childControlWidth = true;
            layout.childForceExpandHeight = false;
            layout.childForceExpandWidth = false;
            layout.padding = new RectOffset(padding, padding, padding, padding);

            var le = go.AddComponent<LayoutElement>();
            le.flexibleWidth = 1f;

            return go;
        }

        public static GameObject CreateHorizontalRow(Transform parent, float height = 40, float spacing = 10)
        {
            var row = CreateHorizontalGroup(parent, spacing);
            row.name = "Row";

            var le = row.GetComponent<LayoutElement>();
            le.minHeight = height;
            le.preferredHeight = height;
            le.flexibleHeight = 0f;

            var layout = row.GetComponent<HorizontalLayoutGroup>();
            layout.childForceExpandHeight = true;
            layout.childAlignment = TextAnchor.MiddleLeft;

            return row;
        }

        public static void SetLayoutWidth(GameObject go, float minWidth, float preferredWidth, float flexibleWidth = 0f)
        {
            if (go == null) return;
            var le = go.GetComponent<LayoutElement>() ?? go.AddComponent<LayoutElement>();
            le.minWidth = minWidth;
            le.preferredWidth = preferredWidth;
            le.flexibleWidth = flexibleWidth;
        }

        public static void SetFlexible(GameObject go, float width = 1f, float height = 0f)
        {
            if (go == null) return;
            var le = go.GetComponent<LayoutElement>() ?? go.AddComponent<LayoutElement>();
            le.flexibleWidth = width;
            le.flexibleHeight = height;
        }

        public static GameObject CreateSpacer(Transform parent, float height = 12f, float flexibleHeight = 0f)
        {
            var spacer = new GameObject("Spacer", typeof(RectTransform), typeof(LayoutElement));
            spacer.transform.SetParent(parent, false);
            var le = spacer.GetComponent<LayoutElement>();
            le.minHeight = height;
            le.preferredHeight = height;
            le.flexibleHeight = flexibleHeight;
            return spacer;
        }

        public static GameObject CreateHorizontalSpacer(Transform parent, float minWidth = 0f, float flexibleWidth = 1f)
        {
            var spacer = new GameObject("HSpacer", typeof(RectTransform), typeof(LayoutElement));
            spacer.transform.SetParent(parent, false);
            var le = spacer.GetComponent<LayoutElement>();
            le.minWidth = minWidth;
            le.preferredWidth = minWidth;
            le.flexibleWidth = flexibleWidth;
            return spacer;
        }

        public static GameObject CreateDivider(Transform parent, float alpha = 0.25f)
        {
            var divider = new GameObject("Divider", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            divider.transform.SetParent(parent, false);
            var img = divider.GetComponent<Image>();
            img.color = new Color(NativeGreen.r, NativeGreen.g, NativeGreen.b, alpha);
            img.raycastTarget = false;
            var le = divider.GetComponent<LayoutElement>();
            le.minHeight = 1f;
            le.preferredHeight = 1f;
            le.flexibleHeight = 0f;
            return divider;
        }

        // ── ScrollView (properly masked + clean thin scrollbar) ─────────

        public static ScrollRect CreateScrollView(
            Transform parent,
            out Transform contentRoot,
            float spacing = 6f,
            int padH = 6,
            int padV = 6,
            float minHeight = 80f)
        {
            var root = new GameObject("ScrollView", typeof(RectTransform), typeof(ScrollRect), typeof(LayoutElement));
            root.transform.SetParent(parent, false);

            var rootLe = root.GetComponent<LayoutElement>();
            rootLe.minHeight = minHeight;
            rootLe.flexibleWidth = 1f;
            rootLe.flexibleHeight = 1f;

            var viewport = new GameObject("Viewport", typeof(RectTransform), typeof(RectMask2D), typeof(Image));
            viewport.transform.SetParent(root.transform, false);
            var viewImg = viewport.GetComponent<Image>();
            viewImg.color = Color.clear;
            viewImg.raycastTarget = true;
            var viewRect = viewport.GetComponent<RectTransform>();
            viewRect.anchorMin = Vector2.zero;
            viewRect.anchorMax = Vector2.one;
            viewRect.offsetMin = Vector2.zero;
            viewRect.offsetMax = new Vector2(-14f, 0f);

            var content = new GameObject("Content", typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(ContentSizeFitter));
            content.transform.SetParent(viewport.transform, false);
            var contentRect = content.GetComponent<RectTransform>();
            contentRect.anchorMin = new Vector2(0f, 1f);
            contentRect.anchorMax = new Vector2(1f, 1f);
            contentRect.pivot = new Vector2(0.5f, 1f);
            contentRect.offsetMin = Vector2.zero;
            contentRect.offsetMax = Vector2.zero;

            var vlg = content.GetComponent<VerticalLayoutGroup>();
            vlg.spacing = spacing;
            vlg.padding = new RectOffset(padH, padH, padV, padV);
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;

            var csf = content.GetComponent<ContentSizeFitter>();
            csf.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            // Properly constrained thin vertical scrollbar (fixes 100px Handle overflow!)
            var barGo = new GameObject("Scrollbar", typeof(RectTransform), typeof(Image), typeof(Scrollbar));
            barGo.transform.SetParent(root.transform, false);
            barGo.GetComponent<Image>().color = new Color(0.03f, 0.11f, 0.07f, 0.65f);
            var barRect = barGo.GetComponent<RectTransform>();
            barRect.anchorMin = new Vector2(1f, 0f);
            barRect.anchorMax = new Vector2(1f, 1f);
            barRect.pivot = new Vector2(1f, 0.5f);
            barRect.sizeDelta = new Vector2(8f, 0f);
            barRect.anchoredPosition = Vector2.zero;

            var slidingArea = new GameObject("SlidingArea", typeof(RectTransform));
            slidingArea.transform.SetParent(barGo.transform, false);
            var slideRect = slidingArea.GetComponent<RectTransform>();
            slideRect.anchorMin = Vector2.zero;
            slideRect.anchorMax = Vector2.one;
            slideRect.offsetMin = new Vector2(1f, 2f);
            slideRect.offsetMax = new Vector2(-1f, -2f);

            var handle = new GameObject("Handle", typeof(RectTransform), typeof(Image));
            handle.transform.SetParent(slidingArea.transform, false);
            var handleImg = handle.GetComponent<Image>();
            handleImg.color = new Color(0f, 0.85f, 0.34f, 0.85f);
            var handleRect = handle.GetComponent<RectTransform>();
            handleRect.anchorMin = Vector2.zero;
            handleRect.anchorMax = Vector2.one;
            handleRect.offsetMin = Vector2.zero;
            handleRect.offsetMax = Vector2.zero;

            var scrollbar = barGo.GetComponent<Scrollbar>();
            scrollbar.handleRect = handleRect;
            scrollbar.targetGraphic = handleImg;
            scrollbar.direction = Scrollbar.Direction.BottomToTop;

            var scroll = root.GetComponent<ScrollRect>();
            scroll.viewport = viewRect;
            scroll.content = contentRect;
            scroll.horizontal = false;
            scroll.vertical = true;
            scroll.inertia = true;
            scroll.decelerationRate = 0.135f;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 36f;
            scroll.verticalScrollbar = scrollbar;
            scroll.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHide;
            scroll.verticalNormalizedPosition = 1f;

            contentRoot = content.transform;
            return scroll;
        }

        // ── Progress Bar ────────────────────────────────────────────────

        public static GameObject CreateProgressBar(Transform parent, float pct, float height = 22f)
        {
            float clamped = Mathf.Clamp01(pct);
            var outer = new GameObject("ProgressBar", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            outer.transform.SetParent(parent, false);
            outer.GetComponent<Image>().color = new Color(0.015f, 0.045f, 0.030f, 0.92f);
            AddNativeBorder(outer, 0.85f, NativeGreen);

            var le = outer.GetComponent<LayoutElement>();
            le.minHeight = height;
            le.preferredHeight = height;
            le.flexibleHeight = 0f;
            le.flexibleWidth = 1f;

            var track = new GameObject("Track", typeof(RectTransform));
            track.transform.SetParent(outer.transform, false);
            var trackRect = track.GetComponent<RectTransform>();
            trackRect.anchorMin = Vector2.zero;
            trackRect.anchorMax = Vector2.one;
            trackRect.offsetMin = new Vector2(3f, 3f);
            trackRect.offsetMax = new Vector2(-3f, -3f);

            if (clamped > 0.001f)
            {
                var fill = new GameObject("Fill", typeof(RectTransform), typeof(Image));
                fill.transform.SetParent(track.transform, false);
                fill.GetComponent<Image>().color = new Color(0f, 0.90f, 0.36f, 0.85f);
                var fillRect = fill.GetComponent<RectTransform>();
                fillRect.anchorMin = Vector2.zero;
                fillRect.anchorMax = new Vector2(clamped, 1f);
                fillRect.offsetMin = Vector2.zero;
                fillRect.offsetMax = Vector2.zero;
            }

            return outer;
        }

        // ── Panels ──────────────────────────────────────────────────────

        public static GameObject CreateNativePanel(Transform parent, int padding = 24, float spacing = 10)
        {
            var go = new GameObject("NativePanel", typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);

            var bg = go.GetComponent<Image>();
            bg.color = PanelFillColor;
            bg.raycastTarget = true;

            AddNativeBorder(go);

            var layout = go.AddComponent<VerticalLayoutGroup>();
            layout.childControlHeight = true;
            layout.childControlWidth = true;
            layout.childForceExpandHeight = false;
            layout.childForceExpandWidth = true;
            layout.childAlignment = TextAnchor.UpperLeft;
            layout.spacing = spacing;
            layout.padding = new RectOffset(padding, padding, padding, padding);

            var le = go.AddComponent<LayoutElement>();
            le.flexibleWidth = 1f;

            return go;
        }

        public static Color GetPanelFillColor() => PanelFillColor;

        public static void AddNativeBorder(GameObject panel, float alpha = 1f)
        {
            AddNativeBorder(panel, alpha, NativeGreen);
        }

        public static void AddNativeBorder(GameObject panel, float alpha, Color borderColor)
        {
            if (panel == null) return;

            var existing = panel.transform.Find("Outline");
            if (existing != null)
            {
                var exImg = existing.GetComponent<Image>();
                if (exImg != null)
                    exImg.color = new Color(borderColor.r, borderColor.g, borderColor.b, Mathf.Clamp01(alpha));
                return;
            }

            if (_hasPanelStyle && _panelSprite != null)
            {
                var outline = new GameObject("Outline", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
                outline.transform.SetParent(panel.transform, false);
                outline.GetComponent<LayoutElement>().ignoreLayout = true;
                var rect = outline.GetComponent<RectTransform>();
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.offsetMin = Vector2.zero;
                rect.offsetMax = Vector2.zero;
                var img = outline.GetComponent<Image>();
                img.sprite = _panelSprite;
                img.type = _panelImageType;
                img.color = new Color(borderColor.r, borderColor.g, borderColor.b, Mathf.Clamp01(alpha));
                img.raycastTarget = false;
            }
            else
            {
                var outline = panel.AddComponent<Outline>();
                outline.effectColor = new Color(borderColor.r, borderColor.g, borderColor.b, 0.85f * alpha);
                outline.effectDistance = new Vector2(1.5f, -1.5f);
            }
        }

        // ── Input Fields ────────────────────────────────────────────────

        public static TMP_InputField CreateNativeInputField(
            string initialValue,
            Transform parent,
            UnityEngine.Events.UnityAction<string> onValueChanged)
        {
            return CreateNativeInputField(initialValue, parent, onValueChanged, placeholderText: null, onSubmit: null);
        }

        public static TMP_InputField CreateNativeInputField(
            string initialValue,
            Transform parent,
            UnityEngine.Events.UnityAction<string> onValueChanged,
            string placeholderText,
            UnityEngine.Events.UnityAction<string> onSubmit = null,
            float height = 42f)
        {
            var go = new GameObject("InputField", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            go.transform.SetParent(parent, false);

            var image = go.GetComponent<Image>();
            image.color = Color.white;
            image.raycastTarget = true;

            AddNativeBorder(go, 0.80f, NativeGreen);

            var le = go.GetComponent<LayoutElement>();
            le.minHeight = height;
            le.preferredHeight = height;
            le.flexibleHeight = 0f;

            var textArea = new GameObject("TextArea", typeof(RectTransform), typeof(RectMask2D), typeof(LayoutElement));
            textArea.transform.SetParent(go.transform, false);
            textArea.GetComponent<LayoutElement>().ignoreLayout = true;
            var taRect = textArea.GetComponent<RectTransform>();
            taRect.anchorMin = Vector2.zero;
            taRect.anchorMax = Vector2.one;
            taRect.offsetMin = new Vector2(14f, 3f);
            taRect.offsetMax = new Vector2(-14f, -3f);

            var placeholder = CreateTextCore(placeholderText ?? string.Empty, textArea.transform, 17f,
                TextAlignmentOptions.MidlineLeft, new Color(SoftMutedColor.r, SoftMutedColor.g, SoftMutedColor.b, 0.58f),
                bodyFont: true, bold: false);
            placeholder.name = "Placeholder";
            placeholder.textWrappingMode = TextWrappingModes.NoWrap;
            placeholder.overflowMode = TextOverflowModes.Ellipsis;
            Stretch(placeholder.rectTransform);

            var textComponent = CreateTextCore(string.Empty, textArea.transform, 18f,
                TextAlignmentOptions.MidlineLeft, NativeGreen, bodyFont: false, bold: false);
            textComponent.name = "Text";
            textComponent.textWrappingMode = TextWrappingModes.NoWrap;
            textComponent.overflowMode = TextOverflowModes.Overflow;
            Stretch(textComponent.rectTransform);

            var input = go.AddComponent<TMP_InputField>();
            input.colors = new ColorBlock
            {
                normalColor = new Color(0.012f, 0.036f, 0.024f, 0.96f),
                highlightedColor = new Color(0.031f, 0.110f, 0.075f, 0.98f),
                selectedColor = new Color(0.043f, 0.165f, 0.110f, 1f),
                pressedColor = new Color(0.043f, 0.165f, 0.110f, 1f),
                disabledColor = new Color(0.024f, 0.043f, 0.031f, 0.85f),
                colorMultiplier = 1f,
                fadeDuration = 0.08f
            };
            input.targetGraphic = image;
            input.textViewport = taRect;
            input.textComponent = textComponent;
            input.placeholder = placeholder;
            input.customCaretColor = true;
            input.caretColor = NativeGreen;
            input.caretWidth = 2;
            input.caretBlinkRate = 0.85f;
            input.selectionColor = new Color(NativeGreen.r, NativeGreen.g, NativeGreen.b, 0.28f);
            input.richText = false;
            input.lineType = TMP_InputField.LineType.SingleLine;
            input.text = initialValue ?? string.Empty;
            input.ForceLabelUpdate();
            if (onValueChanged != null)
                input.onValueChanged.AddListener(onValueChanged);
            if (onSubmit != null)
                input.onSubmit.AddListener(onSubmit);

            input.onSelect.AddListener(_ => SetPlayerAircraftActive(false));
            input.onDeselect.AddListener(_ => SetPlayerAircraftActive(true));

            return input;
        }

        public static void CreateLabelInputRow(
            string label,
            string initialValue,
            Transform parent,
            UnityEngine.Events.UnityAction<string> onValueChanged,
            float labelWidth = 170f)
        {
            CreateLabelInputRow(label, initialValue, parent, onValueChanged, labelWidth, placeholderText: null, onSubmit: null);
        }

        public static TMP_InputField CreateLabelInputRow(
            string label,
            string initialValue,
            Transform parent,
            UnityEngine.Events.UnityAction<string> onValueChanged,
            float labelWidth,
            string placeholderText,
            UnityEngine.Events.UnityAction<string> onSubmit = null,
            float height = 42f)
        {
            var row = CreateHorizontalRow(parent, height, 12f);
            var lbl = CreateTextCore(label ?? string.Empty, row.transform, 18f,
                TextAlignmentOptions.MidlineLeft, SectionLabelColor, bodyFont: false, bold: false);
            lbl.textWrappingMode = TextWrappingModes.NoWrap;
            lbl.overflowMode = TextOverflowModes.Overflow;
            SetLayoutWidth(lbl.gameObject, labelWidth, labelWidth);

            var input = CreateNativeInputField(initialValue, row.transform, onValueChanged, placeholderText, onSubmit, height);
            SetFlexible(input.gameObject);
            return input;
        }

        private static void Stretch(RectTransform rect)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
        }

        private static void SetPlayerAircraftActive(bool active)
        {
            try
            {
                var player = Falcon.UniversalAircraft.UniAircraft.Player;
                if (player != null) player.gameObject.SetActive(active);
            }
            catch
            {
                // Menu text entry can happen outside flight; no action required.
            }
        }

        // ── Native Stepped Selectors & Toggles (SettingsMenu Style) ─────

        /// <summary>
        /// Authentic Tiny Combat Arena SettingsMenu stepped selector:
        /// Label on left | Value + glowing segment indicator pips + [&lt;] [&gt;] step buttons on right.
        /// </summary>
        public static GameObject CreateSteppedSelectorRow(
            string label,
            IList<string> options,
            int selectedIndex,
            Transform parent,
            Action<int> onSelected,
            float labelWidth = 220f,
            float height = 42f)
        {
            var row = CreateHorizontalRow(parent, height, 12f);
            var lbl = CreateTextCore(label ?? string.Empty, row.transform, 18f,
                TextAlignmentOptions.MidlineLeft, SectionLabelColor, bodyFont: false, bold: false);
            lbl.textWrappingMode = TextWrappingModes.NoWrap;
            lbl.overflowMode = TextOverflowModes.Overflow;
            SetLayoutWidth(lbl.gameObject, labelWidth, labelWidth);

            int count = options?.Count ?? 0;
            int idx = count > 0 ? Mathf.Clamp(selectedIndex, 0, count - 1) : 0;
            string currentText = count > 0 ? options[idx] : "—";

            if (onSelected == null || count <= 1)
            {
                // Clean read-only display for non-host clients
                var readBox = new GameObject("ReadOnlyValue", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
                readBox.transform.SetParent(row.transform, false);
                readBox.GetComponent<Image>().color = SubRowFillColor;
                AddNativeBorder(readBox, 0.30f, RuleColor);
                SetFlexible(readBox, 1f, 0f);
                var valTmp = CreateTextCore(currentText, readBox.transform, 17f,
                    TextAlignmentOptions.MidlineLeft, LightBodyColor, bodyFont: false, bold: false);
                valTmp.rectTransform.anchorMin = Vector2.zero;
                valTmp.rectTransform.anchorMax = Vector2.one;
                valTmp.rectTransform.offsetMin = new Vector2(14f, 0f);
                valTmp.rectTransform.offsetMax = new Vector2(-14f, 0f);
                valTmp.textWrappingMode = TextWrappingModes.NoWrap;
                valTmp.overflowMode = TextOverflowModes.Ellipsis;
                return row;
            }

            var control = new GameObject("SteppedControl", typeof(RectTransform), typeof(Image), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
            control.transform.SetParent(row.transform, false);
            control.GetComponent<Image>().color = SubRowFillColor;
            AddNativeBorder(control, 0.55f, NativeGreen);
            SetFlexible(control, 1f, 0f);

            var cHlg = control.GetComponent<HorizontalLayoutGroup>();
            cHlg.padding = new RectOffset(12, 4, 3, 3);
            cHlg.spacing = 6f;
            cHlg.childAlignment = TextAnchor.MiddleLeft;
            cHlg.childControlWidth = true;
            cHlg.childControlHeight = true;
            cHlg.childForceExpandWidth = false;
            cHlg.childForceExpandHeight = true;

            // Value + segment pips stack
            var valueCol = new GameObject("ValueStack", typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(LayoutElement));
            valueCol.transform.SetParent(control.transform, false);
            SetFlexible(valueCol, 1f, 0f);
            var vVlg = valueCol.GetComponent<VerticalLayoutGroup>();
            vVlg.spacing = 3f;
            vVlg.padding = new RectOffset(0, 6, 2, 2);
            vVlg.childAlignment = TextAnchor.MiddleLeft;
            vVlg.childControlWidth = true;
            vVlg.childControlHeight = true;
            vVlg.childForceExpandWidth = true;
            vVlg.childForceExpandHeight = false;

            var valueText = CreateTextCore(currentText, valueCol.transform, 17f,
                TextAlignmentOptions.MidlineLeft, NativeGreen, bodyFont: false, bold: false);
            valueText.textWrappingMode = TextWrappingModes.NoWrap;
            valueText.overflowMode = TextOverflowModes.Ellipsis;
            valueText.gameObject.AddComponent<LayoutElement>().preferredHeight = 22f;

            // Segment indicator bar (like SettingsMenu!)
            var segRow = CreateHorizontalGroup(valueCol.transform, 4f);
            var segHlg = segRow.GetComponent<HorizontalLayoutGroup>();
            segHlg.childForceExpandWidth = true;
            segHlg.childForceExpandHeight = true;
            var segLe = segRow.GetComponent<LayoutElement>();
            segLe.minHeight = 4f;
            segLe.preferredHeight = 4f;
            segLe.flexibleHeight = 0f;

            int pipCount = Mathf.Min(count, 8);
            var pips = new Image[pipCount];
            for (int i = 0; i < pipCount; i++)
            {
                var pip = new GameObject("Seg", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
                pip.transform.SetParent(segRow.transform, false);
                var pImg = pip.GetComponent<Image>();
                pImg.raycastTarget = false;
                var pLe = pip.GetComponent<LayoutElement>();
                pLe.minHeight = 4f;
                pLe.preferredHeight = 4f;
                pLe.flexibleWidth = 1f;
                pips[i] = pImg;
            }

            void RefreshPips()
            {
                valueText.text = options[idx];
                int activePip = count <= pipCount ? idx : Mathf.Clamp((idx * (pipCount - 1)) / Math.Max(1, count - 1), 0, pipCount - 1);
                for (int i = 0; i < pips.Length; i++)
                    pips[i].color = i == activePip ? NativeGreen : new Color(0.11f, 0.28f, 0.19f, 0.90f);
            }

            RefreshPips();

            var prevBtn = CreateStyledButton("<", control.transform, ButtonStyle.Secondary, height - 8f, fontSize: 18f);
            ConfigureStepArrowButton(prevBtn, "<");
            SetLayoutWidth(prevBtn.gameObject, 36f, 36f);
            var nextBtn = CreateStyledButton(">", control.transform, ButtonStyle.Secondary, height - 8f, fontSize: 18f);
            ConfigureStepArrowButton(nextBtn, ">");
            SetLayoutWidth(nextBtn.gameObject, 36f, 36f);

            prevBtn.onClick.AddListener(() =>
            {
                idx = (idx - 1 + count) % count;
                RefreshPips();
                onSelected(idx);
            });
            nextBtn.onClick.AddListener(() =>
            {
                idx = (idx + 1) % count;
                RefreshPips();
                onSelected(idx);
            });

            return row;
        }

        private static void ConfigureStepArrowButton(Button btn, string symbol)
        {
            if (btn == null) return;
            var tmp = btn.GetComponentInChildren<TextMeshProUGUI>(true);
            if (tmp == null) return;
            tmp.richText = false;
            tmp.parseCtrlCharacters = false;
            tmp.text = symbol;
            tmp.color = NativeGreen;
            tmp.fontSize = 18f;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.overflowMode = TextOverflowModes.Overflow;
            tmp.rectTransform.offsetMin = Vector2.zero;
            tmp.rectTransform.offsetMax = Vector2.zero;
        }

        public static GameObject CreateSteppedToggleRow(
            string label,
            bool isOn,
            Transform parent,
            Action<bool> onChanged,
            float labelWidth = 220f,
            float height = 40f,
            string onLabel = "ENABLED",
            string offLabel = "DISABLED")
        {
            return CreateSteppedSelectorRow(
                label,
                new List<string> { offLabel, onLabel },
                isOn ? 1 : 0,
                parent,
                onChanged != null ? (Action<int>)(idx => onChanged(idx == 1)) : null,
                labelWidth,
                height);
        }

        /// <summary>Clean key/value read-only info row for Client mission summary cards.</summary>
        public static GameObject CreateReadOnlyRow(
            string label,
            string value,
            Transform parent,
            float labelWidth = 220f,
            float height = 34f,
            Color? valueColor = null)
        {
            var row = CreateHorizontalRow(parent, height, 12f);
            var lbl = CreateTextCore(label ?? string.Empty, row.transform, 16f,
                TextAlignmentOptions.MidlineLeft, SectionLabelColor, bodyFont: false, bold: false);
            lbl.textWrappingMode = TextWrappingModes.NoWrap;
            SetLayoutWidth(lbl.gameObject, labelWidth, labelWidth);

            var val = CreateTextCore(value ?? "—", row.transform, 17f,
                TextAlignmentOptions.MidlineLeft, valueColor ?? LightBodyColor, bodyFont: false, bold: false);
            val.textWrappingMode = TextWrappingModes.NoWrap;
            val.overflowMode = TextOverflowModes.Ellipsis;
            SetFlexible(val.gameObject, 1f, 0f);
            return row;
        }

        // ── Native Dialogs & Selectors ──────────────────────────────────

        public static MultiSelectDialog GetNativeDialog()
        {
            if (_cachedDialog != null) return _cachedDialog;

            var qmb = UnityEngine.Object.FindFirstObjectByType<QuickMissionBuilder>(FindObjectsInactive.Include);
            if (qmb != null)
            {
                _cachedDialog = GetPrivateField<MultiSelectDialog>(qmb, "FlexibleSelector");
                if (_cachedDialog != null)
                    return _cachedDialog;
            }

            var all = UnityEngine.Object.FindObjectsByType<MultiSelectDialog>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
            if (all.Length > 0)
                _cachedDialog = all[0];

            return _cachedDialog;
        }

        public static MapSelectorDialog GetNativeMapSelector()
        {
            if (_cachedMapSelector != null) return _cachedMapSelector;

            var qmb = UnityEngine.Object.FindFirstObjectByType<QuickMissionBuilder>(FindObjectsInactive.Include);
            if (qmb != null)
            {
                _cachedMapSelector = GetPrivateField<MapSelectorDialog>(qmb, "MapSelector");
                if (_cachedMapSelector != null)
                    return _cachedMapSelector;
            }

            var all = UnityEngine.Object.FindObjectsByType<MapSelectorDialog>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
            if (all.Length > 0)
                _cachedMapSelector = all[0];

            return _cachedMapSelector;
        }

        public static RearmRefuelDialog GetNativeLoadoutSelector()
        {
            if (_cachedLoadoutSelector != null) return _cachedLoadoutSelector;

            var qmb = UnityEngine.Object.FindFirstObjectByType<QuickMissionBuilder>(FindObjectsInactive.Include);
            if (qmb != null)
            {
                _cachedLoadoutSelector = GetPrivateField<RearmRefuelDialog>(qmb, "LoadoutSelector");
                if (_cachedLoadoutSelector != null)
                    return _cachedLoadoutSelector;
            }

            var all = UnityEngine.Object.FindObjectsByType<RearmRefuelDialog>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
            if (all.Length > 0)
                _cachedLoadoutSelector = all[0];

            return _cachedLoadoutSelector;
        }

        public static void ShowNativeMapSelector(string currentMap, Action<string> onSelected)
        {
            ShowNativeMapSelectorAsync(currentMap, onSelected).Forget();
        }

        public static void ShowNativeLoadoutSelector(
            string aircraft,
            List<string> selectableAircraft,
            string loadout,
            string ammoBelt,
            Action<string, string, string> onSelected,
            Action onClosed = null)
        {
            ShowNativeLoadoutSelectorAsync(
                aircraft, selectableAircraft, loadout, ammoBelt, onSelected, onClosed).Forget();
        }

        private static void PushDialogActive()
        {
            _openDialogCount++;
            if (_openDialogCount == 1)
                NativeDialogActiveChanged?.Invoke(true);
        }

        private static void PopDialogActive()
        {
            if (_openDialogCount > 0)
                _openDialogCount--;
            if (_openDialogCount == 0)
                NativeDialogActiveChanged?.Invoke(false);
        }

        public static void ShowConfirmDialog(
            string title,
            string message,
            string confirmLabel,
            string cancelLabel,
            Action onConfirmed,
            Action onCancelled = null,
            bool destructive = false)
        {
            EnsureEventSystem();
            PushDialogActive();

            GameObject canvasGo = null;
            try
            {
                canvasGo = new GameObject(
                    "TCAMP_ConfirmDialog",
                    typeof(RectTransform),
                    typeof(Canvas),
                    typeof(CanvasScaler),
                    typeof(GraphicRaycaster));
                Stretch(canvasGo.GetComponent<RectTransform>());

                var canvas = canvasGo.GetComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.overrideSorting = true;
                canvas.sortingOrder = 1200;

                var scaler = canvasGo.GetComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920f, 1080f);
                scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
                scaler.matchWidthOrHeight = 0.5f;

                var blocker = new GameObject("Blocker", typeof(RectTransform), typeof(Image));
                blocker.transform.SetParent(canvasGo.transform, false);
                Stretch(blocker.GetComponent<RectTransform>());
                var blockerImage = blocker.GetComponent<Image>();
                blockerImage.color = BackdropColor;
                blockerImage.raycastTarget = true;

                var frame = CreateWindowFrame(
                    blocker.transform,
                    width: 680f,
                    height: 360f,
                    title: title ?? "CONFIRM",
                    includeFooter: true,
                    headerHeight: 54f,
                    footerHeight: 64f,
                    bodyPadH: 26,
                    bodyPadV: 20,
                    bodySpacing: 12f);
                frame.Root.name = "ConfirmPanel";

                if (destructive)
                {
                    frame.TitleText.color = DangerColor;
                    AddNativeBorder(frame.Root, 1f, DangerColor);
                    CreateBadge(frame.HeaderRight, "WARNING", new Color(0.28f, 0.05f, 0.05f, 0.95f), DangerColor, DangerColor);
                }

                var body = CreateWrappedText(
                    message ?? string.Empty,
                    frame.Body,
                    fontSize: 17.5f,
                    alignment: TextAlignmentOptions.TopLeft,
                    color: destructive ? new Color(1f, 0.78f, 0.75f, 1f) : LightBodyColor,
                    useBodyFont: true);
                body.lineSpacing = 6f;

                CreateSpacer(frame.Body, 4f, 1f);

                // Cancel bottom-left (Secondary), Confirm bottom-right (Primary or Danger)
                var cancel = CreateStyledButton(cancelLabel ?? "CANCEL", frame.Footer, ButtonStyle.Secondary, 46f);
                SetLayoutWidth(cancel.gameObject, 190f, 210f);

                CreateHorizontalSpacer(frame.Footer, 12f, 1f);

                var confirm = CreateStyledButton(
                    confirmLabel ?? "CONFIRM",
                    frame.Footer,
                    destructive ? ButtonStyle.Danger : ButtonStyle.Primary,
                    46f,
                    fontSize: 17f);
                SetLayoutWidth(confirm.gameObject, 270f, 300f);

                bool closed = false;
                void Close(bool confirmed)
                {
                    if (closed) return;
                    closed = true;
                    if (canvasGo != null)
                        UnityEngine.Object.Destroy(canvasGo);
                    PopDialogActive();

                    if (confirmed)
                        onConfirmed?.Invoke();
                    else
                        onCancelled?.Invoke();
                }

                confirm.onClick.AddListener(() => Close(true));
                cancel.onClick.AddListener(() => Close(false));

                var keyHandler = canvasGo.AddComponent<ConfirmDialogKeyHandler>();
                keyHandler.OnCancel = () => Close(false);

                if (EventSystem.current != null)
                    EventSystem.current.SetSelectedGameObject(null);
            }
            catch (Exception ex)
            {
                if (canvasGo != null)
                    UnityEngine.Object.Destroy(canvasGo);
                PopDialogActive();
                Log.Error(Tag, $"Confirm dialog error: {ex}");
            }
        }

        private sealed class ConfirmDialogKeyHandler : MonoBehaviour
        {
            public Action OnCancel;
            private void Update()
            {
                if (Input.GetKeyDown(KeyCode.Escape))
                    OnCancel?.Invoke();
            }
        }

        private static async UniTask ShowNativeMapSelectorAsync(string currentMap, Action<string> onSelected)
        {
            var dialog = GetNativeMapSelector();
            if (dialog == null)
            {
                Log.Warning(Tag, "No native MapSelectorDialog available");
                return;
            }

            using (new DialogCanvasScope(dialog.transform))
            {
                try
                {
                    string selected = await dialog.ShowMapSelectDialog(currentMap);
                    if (!string.IsNullOrEmpty(selected))
                        onSelected?.Invoke(selected);
                }
                catch (Exception ex)
                {
                    Log.Error(Tag, $"Map selector error: {ex}");
                }
            }
        }

        private static async UniTask ShowNativeLoadoutSelectorAsync(
            string aircraft,
            List<string> selectableAircraft,
            string loadout,
            string ammoBelt,
            Action<string, string, string> onSelected,
            Action onClosed)
        {
            try { await ShowNativeLoadoutSelectorCore(aircraft, selectableAircraft, loadout, ammoBelt, onSelected); }
            finally { onClosed?.Invoke(); }
        }

        private static async UniTask ShowNativeLoadoutSelectorCore(
            string aircraft,
            List<string> selectableAircraft,
            string loadout,
            string ammoBelt,
            Action<string, string, string> onSelected)
        {
            var dialog = GetNativeLoadoutSelector();
            if (dialog == null)
            {
                Log.Warning(Tag, "No native RearmRefuelDialog available");
                return;
            }

            if (selectableAircraft == null || selectableAircraft.Count == 0)
                selectableAircraft = new List<string> { aircraft };

            aircraft = LoadoutHelper.ResolveAvailableAircraft(aircraft);
            if (!selectableAircraft.Contains(aircraft))
                selectableAircraft = LoadoutHelper.GetAircraftNames();
            if (selectableAircraft == null || selectableAircraft.Count == 0)
                selectableAircraft = new List<string> { aircraft };
            if (string.IsNullOrEmpty(aircraft))
                aircraft = selectableAircraft[0];
            loadout = LoadoutHelper.ResolveLoadoutForAircraft(aircraft, loadout);

            HideNestedLoadoutDialogs(dialog);
            var nestedSelector = GetPrivateField<MultiSelectDialog>(dialog, "MultiSelect");
            var nestedConfirm = GetPrivateField<ModalConfirmDialog>(dialog, "ModalConfirm");

            using (new NestedDialogFrontScope(
                nestedSelector != null ? nestedSelector.transform : null,
                nestedConfirm != null ? nestedConfirm.transform : null))
            using (new DialogCanvasScope(dialog.transform))
            {
                try
                {
                    var result = await dialog.RunLoadoutSelectorMap(
                        aircraft, selectableAircraft, loadout ?? string.Empty, ammoBelt ?? string.Empty);
                    if (result.Action == RearmRefuelDialog.Action.Resume)
                        onSelected?.Invoke(result.Aircraft, result.Loadout, result.AmmoBelt);
                }
                catch (Exception ex)
                {
                    Log.Error(Tag, $"Loadout selector error: {ex}");
                }
            }
        }

        private sealed class NestedDialogFrontScope : IDisposable
        {
            private readonly List<NestedDialogState> _states = new List<NestedDialogState>();

            public NestedDialogFrontScope(params Transform[] dialogs)
            {
                foreach (var dialog in dialogs)
                {
                    if (dialog == null)
                        continue;

                    var state = new NestedDialogState(dialog);
                    _states.Add(state);
                    state.BringToFront();
                }
            }

            public void Dispose()
            {
                for (int i = _states.Count - 1; i >= 0; i--)
                    _states[i].Restore();
            }
        }

        private sealed class NestedDialogState
        {
            private readonly Transform _transform;
            private readonly Transform _parent;
            private readonly int _siblingIndex;
            private readonly Canvas _canvas;
            private readonly bool _hadCanvas;
            private readonly bool _canvasEnabled;
            private readonly bool _overrideSorting;
            private readonly int _sortingOrder;
            private readonly GraphicRaycaster _raycaster;
            private readonly bool _hadRaycaster;

            public NestedDialogState(Transform transform)
            {
                _transform = transform;
                _parent = transform != null ? transform.parent : null;
                _siblingIndex = transform != null ? transform.GetSiblingIndex() : 0;

                if (transform == null) return;

                _canvas = transform.GetComponent<Canvas>();
                _hadCanvas = _canvas != null;
                if (_canvas == null)
                    _canvas = transform.gameObject.AddComponent<Canvas>();

                _canvasEnabled = _canvas.enabled;
                _overrideSorting = _canvas.overrideSorting;
                _sortingOrder = _canvas.sortingOrder;

                _raycaster = transform.GetComponent<GraphicRaycaster>();
                _hadRaycaster = _raycaster != null;
                if (_raycaster == null)
                    _raycaster = transform.gameObject.AddComponent<GraphicRaycaster>();
            }

            public void BringToFront()
            {
                if (_transform == null) return;

                _canvas.enabled = true;
                _canvas.overrideSorting = true;
                _canvas.sortingOrder = 1001;
                _transform.SetAsLastSibling();
            }

            public void Restore()
            {
                if (_transform == null) return;

                if (_parent != null)
                {
                    _transform.SetParent(_parent, false);
                    _transform.SetSiblingIndex(_siblingIndex);
                }

                if (_canvas != null)
                {
                    _canvas.enabled = _canvasEnabled;
                    _canvas.overrideSorting = _overrideSorting;
                    _canvas.sortingOrder = _sortingOrder;
                    if (!_hadCanvas)
                        UnityEngine.Object.Destroy(_canvas);
                }

                if (_raycaster != null && !_hadRaycaster)
                    UnityEngine.Object.Destroy(_raycaster);
            }
        }

        private static void HideNestedLoadoutDialogs(RearmRefuelDialog dialog)
        {
            if (dialog == null) return;

            var nestedSelector = GetPrivateField<MultiSelectDialog>(dialog, "MultiSelect");
            if (nestedSelector != null && nestedSelector.gameObject.activeSelf)
                nestedSelector.gameObject.SetActive(false);

            var nestedConfirm = GetPrivateField<ModalConfirmDialog>(dialog, "ModalConfirm");
            if (nestedConfirm != null && nestedConfirm.gameObject.activeSelf)
                nestedConfirm.gameObject.SetActive(false);
        }

        private static void AddSelectorChevron(Button button, bool interactable)
        {
            if (button == null) return;
            var textChild = button.transform.Find("Text")?.GetComponent<RectTransform>();
            if (textChild != null)
                textChild.offsetMax = new Vector2(-34f, -2f);

            var chevronGo = new GameObject("Chevron", typeof(RectTransform), typeof(TextMeshProUGUI), typeof(LayoutElement));
            chevronGo.transform.SetParent(button.transform, false);
            chevronGo.GetComponent<LayoutElement>().ignoreLayout = true;
            var rect = chevronGo.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(1f, 0f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(1f, 0.5f);
            rect.sizeDelta = new Vector2(28f, 0f);
            rect.anchoredPosition = new Vector2(-6f, 0f);

            var tmp = chevronGo.GetComponent<TextMeshProUGUI>();
            ApplyNativeFont(tmp, bodyFont: false, bold: false);
            tmp.text = "v";
            tmp.fontSize = 15f;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = interactable ? SoftMutedColor : DisabledTextColor;
            tmp.raycastTarget = false;
        }

        public static Button CreateLabeledSelector(
            string label,
            List<string> options,
            int selectedIndex,
            Transform parent,
            Action<int> onSelected,
            float height = 40,
            float labelWidth = 170f)
        {
            var row = CreateHorizontalRow(parent, height, 12f);
            var lbl = CreateTextCore(label ?? string.Empty, row.transform, 18f,
                TextAlignmentOptions.MidlineLeft, SectionLabelColor, bodyFont: false, bold: false);
            lbl.textWrappingMode = TextWrappingModes.NoWrap;
            lbl.overflowMode = TextOverflowModes.Overflow;
            SetLayoutWidth(lbl.gameObject, labelWidth, labelWidth);

            string currentValue = options != null && selectedIndex >= 0 && selectedIndex < options.Count
                ? options[selectedIndex]
                : "";
            bool interactive = onSelected != null;
            var btn = CreateStyledButton(currentValue, row.transform, ButtonStyle.Selector, height, fontSize: 17f,
                alignment: TextAlignmentOptions.MidlineLeft, interactable: interactive);
            AddSelectorChevron(btn, interactive);
            SetFlexible(btn.gameObject);

            if (interactive)
            {
                string popupTitle = (label ?? string.Empty).TrimEnd('>', ':', ' ');
                btn.onClick.AddListener(() =>
                    ShowNativeSelectionAsync(popupTitle, options, currentValue, idx =>
                    {
                        if (idx >= 0 && idx < options.Count)
                        {
                            currentValue = options[idx];
                            SetButtonText(btn, currentValue);
                        }
                        onSelected(idx);
                    }).Forget());
            }

            return btn;
        }

        public static Button CreateLabeledButton(
            string label,
            string value,
            Transform parent,
            Action onClick,
            float height = 40,
            float labelWidth = 170f)
        {
            var row = CreateHorizontalRow(parent, height, 12f);
            var lbl = CreateTextCore(label ?? string.Empty, row.transform, 18f,
                TextAlignmentOptions.MidlineLeft, SectionLabelColor, bodyFont: false, bold: false);
            lbl.textWrappingMode = TextWrappingModes.NoWrap;
            lbl.overflowMode = TextOverflowModes.Overflow;
            SetLayoutWidth(lbl.gameObject, labelWidth, labelWidth);

            bool interactive = onClick != null;
            var btn = CreateStyledButton(value ?? string.Empty, row.transform, ButtonStyle.Selector, height, fontSize: 17f,
                alignment: TextAlignmentOptions.MidlineLeft, interactable: interactive);
            AddSelectorChevron(btn, interactive);
            SetFlexible(btn.gameObject);
            if (interactive)
                btn.onClick.AddListener(() => onClick());
            return btn;
        }

        private static async UniTask ShowNativeSelectionAsync(
            string title,
            List<string> options,
            string currentValue,
            Action<int> onSelected)
        {
            if (options == null || options.Count == 0) return;

            var dialog = GetNativeDialog();
            if (dialog == null)
            {
                Log.Warning(Tag, "No native MultiSelectDialog available");
                return;
            }

            using (new DialogCanvasScope(dialog.transform))
            {
                try
                {
                    string result = await dialog.ShowSelectionDialog(title, (IEnumerable<string>)options, currentValue);
                    int index = options.IndexOf(result);
                    if (index >= 0)
                        onSelected?.Invoke(index);
                }
                catch (Exception ex)
                {
                    Log.Error(Tag, $"Selection dialog error: {ex}");
                }
            }
        }

        private sealed class DialogCanvasScope : IDisposable
        {
            private readonly List<GameObjectState> _gameObjects = new List<GameObjectState>();
            private readonly List<CanvasState> _canvases = new List<CanvasState>();
            private readonly List<CanvasGroupState> _canvasGroups = new List<CanvasGroupState>();

            public DialogCanvasScope(params Transform[] dialogs)
            {
                PushDialogActive();
                EnsureEventSystem();

                foreach (var dialog in dialogs)
                {
                    if (dialog == null)
                        continue;

                    ActivateNativeHierarchy(dialog);
                    RaiseNativeCanvases(dialog);
                    PrepareCanvasGroups(dialog);
                    PrepareSelectableGraphics(dialog);
                }
            }

            public void Dispose()
            {
                foreach (var state in _canvasGroups)
                    state.Restore();

                foreach (var state in _canvases)
                    state.Restore();

                for (int i = _gameObjects.Count - 1; i >= 0; i--)
                    _gameObjects[i].Restore();

                PopDialogActive();
            }

            private void ActivateNativeHierarchy(Transform dialog)
            {
                var current = dialog;
                while (current != null)
                {
                    var go = current.gameObject;
                    if (!HasGameObjectState(go))
                        _gameObjects.Add(new GameObjectState(go));

                    if (!go.activeSelf)
                        go.SetActive(true);

                    current = current.parent;
                }
            }

            private void PrepareCanvasGroups(Transform dialog)
            {
                foreach (var group in dialog.GetComponentsInChildren<CanvasGroup>(true))
                {
                    _canvasGroups.Add(new CanvasGroupState(group));
                    group.interactable = true;
                    group.blocksRaycasts = true;
                    group.ignoreParentGroups = false;
                }
            }

            private static void PrepareSelectableGraphics(Transform dialog)
            {
                foreach (var selectable in dialog.GetComponentsInChildren<Selectable>(true))
                {
                    if (selectable == null) continue;

                    var graphic = selectable.targetGraphic;
                    if (graphic != null)
                        graphic.raycastTarget = true;

                    var image = selectable.GetComponent<Image>();
                    if (image != null)
                        image.raycastTarget = true;
                }
            }

            private void RaiseNativeCanvases(Transform dialog)
            {
                foreach (var canvas in dialog.GetComponentsInParent<Canvas>(true))
                {
                    if (canvas == null || HasCanvasState(canvas))
                        continue;

                    _canvases.Add(new CanvasState(canvas));
                    canvas.enabled = true;
                    canvas.overrideSorting = true;
                    canvas.sortingOrder = 1000;
                }
            }

            private bool HasGameObjectState(GameObject go)
            {
                foreach (var state in _gameObjects)
                {
                    if (state.GameObject == go)
                        return true;
                }

                return false;
            }

            private bool HasCanvasState(Canvas canvas)
            {
                foreach (var state in _canvases)
                {
                    if (state.Canvas == canvas)
                        return true;
                }

                return false;
            }
        }

        private readonly struct GameObjectState
        {
            public readonly GameObject GameObject;
            private readonly bool _activeSelf;

            public GameObjectState(GameObject go)
            {
                GameObject = go;
                _activeSelf = go != null && go.activeSelf;
            }

            public void Restore()
            {
                if (GameObject != null)
                    GameObject.SetActive(_activeSelf);
            }
        }

        private readonly struct CanvasState
        {
            public readonly Canvas Canvas;
            private readonly bool _enabled;
            private readonly bool _overrideSorting;
            private readonly int _sortingOrder;

            public CanvasState(Canvas canvas)
            {
                Canvas = canvas;
                _enabled = canvas != null && canvas.enabled;
                _overrideSorting = canvas != null && canvas.overrideSorting;
                _sortingOrder = canvas != null ? canvas.sortingOrder : 0;
            }

            public void Restore()
            {
                if (Canvas == null) return;
                Canvas.enabled = _enabled;
                Canvas.overrideSorting = _overrideSorting;
                Canvas.sortingOrder = _sortingOrder;
            }
        }

        private readonly struct CanvasGroupState
        {
            private readonly CanvasGroup _group;
            private readonly bool _interactable;
            private readonly bool _blocksRaycasts;
            private readonly bool _ignoreParentGroups;

            public CanvasGroupState(CanvasGroup group)
            {
                _group = group;
                _interactable = group != null && group.interactable;
                _blocksRaycasts = group != null && group.blocksRaycasts;
                _ignoreParentGroups = group != null && group.ignoreParentGroups;
            }

            public void Restore()
            {
                if (_group == null) return;
                _group.interactable = _interactable;
                _group.blocksRaycasts = _blocksRaycasts;
                _group.ignoreParentGroups = _ignoreParentGroups;
            }
        }

        public static void EnsureEventSystem()
        {
            if (EventSystem.current != null)
                return;

            var eventSystemGo = new GameObject("TCAMP_EventSystem", typeof(EventSystem), typeof(StandaloneInputModule));
            UnityEngine.Object.DontDestroyOnLoad(eventSystemGo);
            eventSystemGo.hideFlags = HideFlags.HideAndDontSave;
        }

        // ── Toggles (preserved for API compatibility) ───────────────────

        public static Toggle CreateNativeToggle(bool isOn, Transform parent, float height = 40)
        {
            var button = CreateStyledButton(isOn ? "ON" : "OFF", parent, isOn ? ButtonStyle.Primary : ButtonStyle.Secondary, height);
            var go = button.gameObject;
            var colors = button.colors;
            var img = go.GetComponent<Image>();
            UnityEngine.Object.DestroyImmediate(button);

            var toggle = go.AddComponent<Toggle>();
            toggle.colors = colors;
            toggle.targetGraphic = img;
            toggle.isOn = isOn;

            void UpdateVisual(bool on)
            {
                var tmp = go.GetComponentInChildren<TextMeshProUGUI>(true);
                if (tmp == null) return;
                tmp.text = on ? "ON" : "OFF";
                tmp.color = on ? NativeGreen : SoftMutedColor;
            }

            UpdateVisual(isOn);
            toggle.onValueChanged.AddListener(UpdateVisual);
            return toggle;
        }

        public static Toggle CreateLabeledToggle(
            string label,
            bool isOn,
            Transform parent,
            float height = 40,
            float labelWidth = 170f)
        {
            var row = CreateHorizontalRow(parent, height, 12f);
            var lbl = CreateTextCore(label ?? string.Empty, row.transform, 17f,
                TextAlignmentOptions.MidlineLeft, SectionLabelColor, bodyFont: false, bold: false);
            lbl.textWrappingMode = TextWrappingModes.NoWrap;
            SetLayoutWidth(lbl.gameObject, labelWidth, labelWidth);

            var toggle = CreateNativeToggle(isOn, row.transform, height);
            SetLayoutWidth(toggle.gameObject, 96f, 120f);
            return toggle;
        }
    }
}
