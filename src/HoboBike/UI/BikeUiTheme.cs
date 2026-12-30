using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using TMPro;
using UI;
using UnityEngine;
using UnityEngine.UI;

namespace HoboBike.UI
{
    /// <summary>
    /// Hobo: Tough Life native-aligned UI theme, palette, and runtime painted-PNG sprite loader.
    /// Palette matches vanilla weathered parchment, charred sepia, oxidized antique brass,
    /// dried crimson, weathered moss green, and forged blackened steel (zero neon AI-slop!).
    /// </summary>
    public sealed class BikeUiTheme
    {
        // Authentic Hobo: Tough Life desaturated gritty palette
        public static readonly Color PanelBg = new(0.09f, 0.08f, 0.07f, 0.94f);
        public static readonly Color CardBg = new(0.14f, 0.12f, 0.10f, 0.92f);
        public static readonly Color BorderSubtle = new(0.68f, 0.59f, 0.46f, 0.30f);

        public static readonly Color Parchment = new(0.93f, 0.89f, 0.82f, 1f);
        public static readonly Color InkDark = new(0.13f, 0.10f, 0.08f, 1f);
        public static readonly Color InkSecondary = new(0.30f, 0.24f, 0.19f, 1f);

        public static readonly Color AccentGold = new(0.84f, 0.65f, 0.31f, 1f);     // Tarnished antique brass
        public static readonly Color AccentCyan = new(0.49f, 0.68f, 0.70f, 1f);     // Oxidized patina steel-teal
        public static readonly Color AccentGreen = new(0.47f, 0.68f, 0.38f, 1f);    // Weathered moss green
        public static readonly Color AccentOrange = new(0.80f, 0.49f, 0.22f, 1f);   // Rusted ochre amber
        public static readonly Color AccentRed = new(0.78f, 0.25f, 0.20f, 1f);      // Dried crimson (matches vanilla HP bar)
        public static readonly Color TextPrimary = Parchment;
        public static readonly Color TextMuted = new(0.66f, 0.61f, 0.55f, 0.95f);

        public TMP_FontAsset? GameFont { get; private set; }
        public Sprite WhiteSprite { get; }
        public Sprite CircleSprite { get; }
        public Sprite RingSprite { get; }
        public Sprite ThickRingSprite { get; }

        // Bespoke Hobo-style painted PNG sprites loaded from BepInEx/plugins/HoboBike/ui/
        public Sprite? DialHousingSprite { get; private set; }
        public Sprite? DialRingRustySprite { get; private set; }
        public Sprite? DialRingPlanetarySprite { get; private set; }
        public Sprite?[] DialRingSprites { get; } = new Sprite?[4];
        public Sprite? DialProbeSprite { get; private set; }
        public Sprite? DialProbeRackSprite { get; private set; }
        public Sprite? ULockHousingSprite { get; private set; }
        public Sprite? ULockPinSprite { get; private set; }
        public Sprite? ULockPickHookSprite { get; private set; }
        public Sprite? ULockTensionFrameSprite { get; private set; }
        public Sprite? ParchmentPanelSprite { get; private set; }
        public Sprite? InkButtonSprite { get; private set; }

        private readonly Dictionary<string, Sprite?> _loadedSprites = new(StringComparer.OrdinalIgnoreCase);
        private string _uiDir = string.Empty;

        public BikeUiTheme()
        {
            WhiteSprite = CreateSolidSprite(4, 4);
            CircleSprite = CreateCircleSprite(64, filled: true, thickness: 0f);
            RingSprite = CreateCircleSprite(128, filled: false, thickness: 8f);
            ThickRingSprite = CreateCircleSprite(192, filled: false, thickness: 22f);

            LoadPaintedUiSprites();
        }

        private void LoadPaintedUiSprites()
        {
            _uiDir = ResolveUiDir();
            if (string.IsNullOrEmpty(_uiDir))
            {
                BikePlugin.LogSource.LogWarning("[UI] Custom 'ui' asset folder not found; using clean procedural fallback sprites.");
                return;
            }

            DialHousingSprite = LoadUiSprite("dial_housing.png");
            DialRingRustySprite = LoadUiSprite("dial_ring_rusty.png");
            DialRingPlanetarySprite = LoadUiSprite("dial_ring_planetary.png");
            for (int i = 0; i < 4; i++)
                DialRingSprites[i] = LoadUiSprite($"dial_ring_{i}.png");
            DialProbeSprite = LoadUiSprite("dial_probe_pin.png");
            DialProbeRackSprite = LoadUiSprite("dial_probe_rack.png");
            ULockHousingSprite = LoadUiSprite("ulock_housing.png");
            ULockPinSprite = LoadUiSprite("ulock_pin_brass.png");
            ULockPickHookSprite = LoadUiSprite("ulock_pick_hook.png");
            ULockTensionFrameSprite = LoadUiSprite("ulock_tension_frame.png");
            ParchmentPanelSprite = LoadUiSprite("hobo_parchment_panel.png");
            InkButtonSprite = LoadUiSprite("hobo_ink_button.png");

            int ok = 0;
            foreach (var kv in _loadedSprites)
                if (kv.Value != null) ok++;
            BikePlugin.LogSource.LogInfo($"[UI] Loaded {ok}/{_loadedSprites.Count} Hobo-native painted UI sprite(s) from '{_uiDir}'.");
        }

        public Sprite? LoadUiSprite(string fileName)
        {
            if (_loadedSprites.TryGetValue(fileName, out var cached))
                return cached;

            Sprite? result = null;
            try
            {
                if (!string.IsNullOrEmpty(_uiDir))
                {
                    string path = Path.Combine(_uiDir, fileName);
                    if (File.Exists(path))
                    {
                        byte[] bytes = File.ReadAllBytes(path);
                        var ilBytes = new Il2CppStructArray<byte>(bytes.Length);
                        bytes.AsSpan().CopyTo(ilBytes.AsSpan());

                        bool useMipMaps = fileName.StartsWith("dial_ring_", StringComparison.OrdinalIgnoreCase);
                        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, useMipMaps);
                        if (ImageConversion.LoadImage(tex, ilBytes, false))
                        {
                            tex.wrapMode = TextureWrapMode.Clamp;
                            tex.filterMode = useMipMaps ? FilterMode.Trilinear : FilterMode.Bilinear;
                            if (useMipMaps)
                            {
                                tex.mipMapBias = -0.35f;
                                tex.anisoLevel = 4;
                            }
                            UnityEngine.Object.DontDestroyOnLoad(tex);
                            result = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), 100f);
                            UnityEngine.Object.DontDestroyOnLoad(result);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[UI] Failed loading sprite '{fileName}': {ex.Message}");
            }

            _loadedSprites[fileName] = result;
            return result;
        }

        private static string ResolveUiDir()
        {
            try
            {
                string dllDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty;
                string cand = Path.Combine(dllDir, "ui");
                if (Directory.Exists(cand)) return cand;
            }
            catch { }

            string fb = Path.Combine(BepInEx.Paths.PluginPath, "HoboBike", "ui");
            return Directory.Exists(fb) ? fb : string.Empty;
        }

        public bool EnsureGameFont()
        {
            if (GameFont != null)
                return true;

            try
            {
                var hudMgr = HUDManager.Instance;
                var hud = hudMgr != null ? hudMgr.HudMainManager : null;
                if (hud != null)
                {
                    if (hud.cashText != null && hud.cashText.font != null) { GameFont = hud.cashText.font; return true; }
                    if (hud.temperatureText != null && hud.temperatureText.font != null) { GameFont = hud.temperatureText.font; return true; }
                }

                var uiMgr = UIManager.Instance;
                var guiMgr = uiMgr != null ? uiMgr.GUIManager : null;
                var guiMap = guiMgr != null ? guiMgr.GUIMap : null;
                if (guiMap != null && guiMap.TmpNameQuest != null && guiMap.TmpNameQuest.font != null)
                {
                    GameFont = guiMap.TmpNameQuest.font;
                    return true;
                }
                if (TMP_Settings.defaultFontAsset != null) { GameFont = TMP_Settings.defaultFontAsset; return true; }
            }
            catch { }

            return false;
        }

        public GameObject CreateOverlayCanvas(string name, int sortingOrder)
        {
            var go = new GameObject(name);
            UnityEngine.Object.DontDestroyOnLoad(go);

            var canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = sortingOrder;

            var scaler = go.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;

            go.AddComponent<GraphicRaycaster>();
            return go;
        }

        public RectTransform CreatePanel(string name, Transform parent, Color color, bool raycastTarget = false)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            var img = go.AddComponent<Image>();
            img.sprite = WhiteSprite;
            img.color = color;
            img.raycastTarget = raycastTarget;
            return rt;
        }

        public Image CreateImage(string name, Transform parent, Sprite sprite, Color color, bool raycastTarget = false)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.AddComponent<RectTransform>();
            var img = go.AddComponent<Image>();
            img.sprite = sprite;
            img.color = color;
            img.raycastTarget = raycastTarget;
            return img;
        }

        public TextMeshProUGUI CreateText(
            string name,
            Transform parent,
            string text,
            float fontSize,
            Color color,
            TextAlignmentOptions alignment = TextAlignmentOptions.MidlineLeft,
            bool wordWrap = false,
            bool addOutlineShadow = true)
        {
            EnsureGameFont();
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.AddComponent<RectTransform>();

            var tmp = go.AddComponent<TextMeshProUGUI>();
            if (GameFont != null) tmp.font = GameFont;
            tmp.text = text;
            tmp.fontSize = fontSize;
            tmp.color = color;
            tmp.alignment = alignment;
            tmp.enableWordWrapping = wordWrap;
            tmp.overflowMode = TextOverflowModes.Ellipsis;
            tmp.raycastTarget = false;
            if (addOutlineShadow)
                ApplyTextLegibility(tmp);
            return tmp;
        }

        public static void ApplyTextLegibility(TextMeshProUGUI tmp)
        {
            // Intentionally no-op: legacy UGUI Outline/Shadow (BaseMeshEffect) do not outline TMP_Text
            // and needlessly spam SetVerticesDirty() on enable/resize. Hobo's shared SDF GameFont material
            // already renders crisp text while keeping all TMP graphics batched on one shared material.
            _ = tmp;
        }

        public Button CreateInkButton(
            string name,
            Transform parent,
            string label,
            float fontSize,
            Color tintColor,
            Color textColor,
            Action onClick,
            out Image bgImage,
            out TextMeshProUGUI labelTmp)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            bgImage = go.AddComponent<Image>();
            bgImage.sprite = InkButtonSprite ?? WhiteSprite;
            bgImage.color = InkButtonSprite != null ? tintColor : new Color(0.11f, 0.09f, 0.08f, 0.88f);
            bgImage.raycastTarget = true;

            var btn = go.AddComponent<Button>();
            btn.targetGraphic = bgImage;

            labelTmp = CreateText("Label", rt, label, fontSize, textColor, TextAlignmentOptions.Center);
            labelTmp.fontStyle = FontStyles.Bold;
            StretchFill(labelTmp.rectTransform, 14f, 2f, 14f, 2f);
            return btn;
        }

        public Button CreateButton(
            string name,
            Transform parent,
            string label,
            float fontSize,
            Color bgColor,
            Color textColor,
            Action onClick,
            out Image bgImage,
            out TextMeshProUGUI labelTmp)
        {
            var rt = CreatePanel(name, parent, bgColor, raycastTarget: true);
            bgImage = rt.GetComponent<Image>();

            var btn = rt.gameObject.AddComponent<Button>();
            btn.targetGraphic = bgImage;
            var colors = btn.colors;
            colors.normalColor = Color.white;
            colors.highlightedColor = new Color(1.16f, 1.16f, 1.16f, 1f);
            colors.pressedColor = new Color(0.84f, 0.84f, 0.84f, 1f);
            btn.colors = colors;

            labelTmp = CreateText("Label", rt, label, fontSize, textColor, TextAlignmentOptions.Center);
            StretchFill(labelTmp.rectTransform, 6f, 2f, 6f, 2f);
            return btn;
        }

        /// <summary>
        /// Immune-to-EventSystem-blocking pointer hover & click dispatcher using RectTransformUtility.
        /// Guarantees every button works even when vanilla MouseController.mouseBarier intercepts UGUI raycasts!
        /// </summary>
        public sealed class DirectButtonList
        {
            private sealed class Entry
            {
                public RectTransform Rect = null!;
                public Image Bg = null!;
                public Button Btn = null!;
                public Action OnClick = null!;
                public Color BaseColor;
                public bool HasBaseColor;
                public bool WasHovered;
            }

            private readonly List<Entry> _entries = new();
            private float _lastClickTime = -1f;
            private bool _anyWasHovered;

            public void Register(Button btn, Image bg, Action onClick)
            {
                var rt = btn.GetComponent<RectTransform>();
                _entries.Add(new Entry
                {
                    Rect = rt,
                    Bg = bg,
                    Btn = btn,
                    OnClick = onClick,
                    BaseColor = bg.color,
                    HasBaseColor = true
                });
            }

            private static Color ComputeHoverColor(Color baseCol) => new(
                Mathf.Min(1f, baseCol.r * 1.24f + 0.06f),
                Mathf.Min(1f, baseCol.g * 1.22f + 0.05f),
                Mathf.Min(1f, baseCol.b * 1.18f + 0.03f),
                baseCol.a);

            public void SetBaseColor(Image bg, Color color)
            {
                for (int i = 0; i < _entries.Count; i++)
                {
                    var e = _entries[i];
                    if (e.Bg == bg)
                    {
                        if (e.HasBaseColor && e.BaseColor == color)
                            return;
                        e.BaseColor = color;
                        e.HasBaseColor = true;
                        bg.color = e.WasHovered ? ComputeHoverColor(color) : color;
                        return;
                    }
                }
                if (bg.color != color)
                    bg.color = color;
            }

            public void Update(bool panelVisible)
            {
                if (!panelVisible)
                {
                    if (!_anyWasHovered)
                        return;

                    for (int i = 0; i < _entries.Count; i++)
                    {
                        var e = _entries[i];
                        if (e.WasHovered && e.Bg != null && e.HasBaseColor)
                            e.Bg.color = e.BaseColor;
                        e.WasHovered = false;
                    }
                    _anyWasHovered = false;
                    return;
                }

                Vector2 mousePos = Input.mousePosition;
                bool mouseDown = Input.GetMouseButtonDown(0);
                bool canClick = mouseDown && (Time.unscaledTime - _lastClickTime >= 0.10f);
                bool anyHovered = false;

                for (int i = _entries.Count - 1; i >= 0; i--)
                {
                    var e = _entries[i];
                    if (e.Rect == null || e.Bg == null || !e.Rect.gameObject.activeInHierarchy)
                        continue;

                    bool interactable = e.Btn == null || e.Btn.interactable;
                    bool hovered = interactable && RectTransformUtility.RectangleContainsScreenPoint(e.Rect, mousePos, null);

                    if (hovered)
                    {
                        anyHovered = true;
                        if (!e.WasHovered)
                        {
                            if (!e.HasBaseColor)
                            {
                                e.BaseColor = e.Bg.color;
                                e.HasBaseColor = true;
                            }
                            e.Bg.color = ComputeHoverColor(e.BaseColor);
                            e.WasHovered = true;
                        }

                        if (canClick)
                        {
                            _lastClickTime = Time.unscaledTime;
                            canClick = false;
                            try { e.OnClick(); }
                            catch (Exception ex) { BikePlugin.LogSource.LogWarning($"[UI] Button click error: {ex.Message}"); }
                        }
                    }
                    else if (e.WasHovered)
                    {
                        if (e.HasBaseColor) e.Bg.color = e.BaseColor;
                        e.WasHovered = false;
                    }
                }

                _anyWasHovered = anyHovered;
            }
        }

        public void AddBorder(RectTransform parent, Color color, float thickness = 1.5f)
        {
            Edge("T", parent, new Vector2(0, 1), new Vector2(1, 1), new Vector2(0, -thickness), Vector2.zero, color);
            Edge("B", parent, new Vector2(0, 0), new Vector2(1, 0), Vector2.zero, new Vector2(0, thickness), color);
            Edge("L", parent, new Vector2(0, 0), new Vector2(0, 1), Vector2.zero, new Vector2(thickness, 0), color);
            Edge("R", parent, new Vector2(1, 0), new Vector2(1, 1), new Vector2(-thickness, 0), Vector2.zero, color);
        }

        public static void StretchFill(RectTransform rt, float l = 0f, float b = 0f, float r = 0f, float t = 0f)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(l, b);
            rt.offsetMax = new Vector2(-r, -t);
        }

        private void Edge(string n, RectTransform parent, Vector2 aMin, Vector2 aMax, Vector2 oMin, Vector2 oMax, Color color)
        {
            var rt = CreatePanel($"Border_{n}", parent, color, raycastTarget: false);
            rt.anchorMin = aMin;
            rt.anchorMax = aMax;
            rt.offsetMin = oMin;
            rt.offsetMax = oMax;
        }

        private static Sprite CreateSolidSprite(int w, int h)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            var px = new Color[w * h];
            for (int i = 0; i < px.Length; i++) px[i] = Color.white;
            tex.SetPixels(px);
            tex.Apply(false, false);
            UnityEngine.Object.DontDestroyOnLoad(tex);
            var sprite = Sprite.Create(tex, new Rect(0, 0, w, h), new Vector2(0.5f, 0.5f), 100f);
            UnityEngine.Object.DontDestroyOnLoad(sprite);
            return sprite;
        }

        private static Sprite CreateCircleSprite(int size, bool filled, float thickness)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var px = new Color[size * size];
            float half = (size - 1) * 0.5f;
            float outer = half - 1.5f;
            float inner = filled ? 0f : Mathf.Max(0f, outer - thickness);

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = x - half;
                    float dy = y - half;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = filled
                        ? Mathf.Clamp01(outer - dist + 1.2f)
                        : Mathf.Min(Mathf.Clamp01(outer - dist + 1.2f), Mathf.Clamp01(dist - inner + 1.2f));
                    px[y * size + x] = new Color(1f, 1f, 1f, a);
                }
            }

            tex.SetPixels(px);
            tex.Apply(false, false);
            UnityEngine.Object.DontDestroyOnLoad(tex);
            var sprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f);
            UnityEngine.Object.DontDestroyOnLoad(sprite);
            return sprite;
        }
    }
}
