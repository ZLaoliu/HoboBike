using System;
using HoboBike.Core;
using HoboBike.GameBridge;
using Rewired;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace HoboBike.UI
{
    /// <summary>
    /// Pure diegetic Hobo-native Pin-Tumbler U-Lock UI (1★..4★):
    /// - ZERO police radar badge, ZERO red overset banner, ZERO stress bar, ZERO verbose hint text, ZERO Stage-2 sidebar!
    /// - Each pin chamber has its OWN etched antique-brass golden shear line at a unique height:
    ///   hold LMB/Space to lift while tracking the slowly & irregularly moving green tension zone, release ON the golden line to lock!
    /// - Releasing below OR pushing above the golden line fails with crisp physical recoil, squashed spring animation, and metallic crunch/rattle!
    /// - Hairpin stress is communicated authentically via escalating metallic creaking sound + trembling lockpick hook!
    /// </summary>
    public sealed class ULockMinigameView
    {
        private sealed class PinVisual
        {
            public GameObject SlotGo = null!;
            public RectTransform SlotRt = null!;
            public RectTransform PinBody = null!;
            public Image PinImg = null!;
            public RectTransform ShearBarRt = null!;
            public Image ShearBarImg = null!;
            public TextMeshProUGUI IndexText = null!;

            // Dirty-check visual caches to prevent idle per-frame Canvas rebuilds
            public Vector2 LastPinPos = new(float.NaN, float.NaN);
            public bool LastOversetScale;
            public bool HasScaleInit;
            public Color LastPinColor = new(-1f, -1f, -1f, -1f);
            public Color LastShearColor = new(-1f, -1f, -1f, -1f);
            public Color LastIndexColor = new(-1f, -1f, -1f, -1f);
        }

        private readonly GameObject _rootGo;
        private readonly BikeUiTheme.DirectButtonList _buttons = new();
        private readonly RectTransform _exitBtnRt;
        private readonly RectTransform _gritBtnRt;
        private readonly Image _gritBtnBg;
        private readonly TextMeshProUGUI _gritBtnLbl;
        private readonly TextMeshProUGUI _titleText;
        private readonly TextMeshProUGUI _pinsCountText;

        private readonly RectTransform _cylinderContainer;
        private readonly RectTransform _pickNeedle;
        private readonly PinVisual[] _pinVisuals = new PinVisual[6];

        private readonly RectTransform _tensionPointer;
        private readonly RectTransform _sweetBandZone;
        private readonly RectTransform _counterRotZone;
        private readonly RectTransform _overloadZone;

        private ULockPinEngine? _engine;
        private int _availableBobbyPins;
        private bool _abortClicked;
        private bool _gritClicked;
        private int _requiredGrit;
        private int _lastDisplayedGrit = -1;
        private float _nextGritPollTime;
        private float _strainCreakCooldown;

        // Dirty-check caches for cylinder, pick needle & tension gauge
        private Vector2 _lastCylPos = new(float.NaN, float.NaN);
        private float _lastCylRotZ = float.NaN;
        private Vector2 _lastPickPos = new(float.NaN, float.NaN);
        private float _lastPickRotZ = float.NaN;
        private float _lastSweetMin = float.NaN;
        private float _lastSweetMax = float.NaN;
        private float _lastCounterMin = float.NaN;
        private float _lastCounterMax = float.NaN;
        private float _lastTensionY = float.NaN;

        // Exact geometry of ulock_housing.png rendered at 620x413:
        // Interior cavity: X=[86..534] (w=448), bottomY=86, height=184.
        private const float HousingW = 620f;
        private const float HousingH = 413f;
        private const float CavityBottomY = 86f;
        private const float PinSpriteH = 110f;
        private const float PinBrassTopOffset = 64f; // Top seam of solid brass pin inside 110px pin+spring sprite
        private const float PinTravelPx = 72f;       // Height 0..1.0 maps to +0..+72px

        // Exact geometry of sleek centered ulock_tension_frame.png rendered at 144x400:
        // Recessed black channel: centerX=72, w=62, bottomY=42, h=304.
        private const float GaugeW = 144f;
        private const float GaugeH = 400f;
        private const float SlotCenterX = 72f;
        private const float SlotW = 62f;
        private const float SlotBottomY = 42f;
        private const float SlotH = 304f;

        public bool IsOpen { get; private set; }
        public ULockPinEngine? ActiveEngine => _engine;

        public ULockMinigameView(BikeUiTheme theme, Transform canvasParent)
        {
            var panel = theme.CreatePanel("HoboBike_ULockPanel", canvasParent, Color.clear, raycastTarget: false);
            _rootGo = panel.gameObject;
            panel.anchorMin = new Vector2(0.5f, 0.5f);
            panel.anchorMax = new Vector2(0.5f, 0.5f);
            panel.pivot = new Vector2(0.5f, 0.5f);
#if HOBOBIKE_EN
            panel.sizeDelta = new Vector2(880f, 560f);
#else
            panel.sizeDelta = new Vector2(820f, 560f);
#endif

            // Top-left hand-painted ink title ribbon
            var titleBar = theme.CreateImage("TitleInkBar", panel, theme.InkButtonSprite ?? theme.WhiteSprite,
                theme.InkButtonSprite != null ? new Color(1f, 1f, 1f, 0.95f) : new Color(0.10f, 0.08f, 0.07f, 0.85f));
            titleBar.rectTransform.anchorMin = new Vector2(0, 1);
            titleBar.rectTransform.anchorMax = new Vector2(0, 1);
            titleBar.rectTransform.pivot = new Vector2(0, 1);
            titleBar.rectTransform.anchoredPosition = new Vector2(12f, -4f);
#if HOBOBIKE_EN
            titleBar.rectTransform.sizeDelta = new Vector2(390f, 52f);

            _titleText = theme.CreateText("Title", titleBar.rectTransform, "Heavy U-Lock ★★★", 18.5f, BikeUiTheme.Parchment, TextAlignmentOptions.MidlineLeft);
#else
            titleBar.rectTransform.sizeDelta = new Vector2(390f, 52f);

            _titleText = theme.CreateText("Title", titleBar.rectTransform, "U型弹子锁 ★★★", 22f, BikeUiTheme.Parchment, TextAlignmentOptions.MidlineLeft);
#endif
            _titleText.fontStyle = FontStyles.Bold;
            BikeUiTheme.StretchFill(_titleText.rectTransform, 26f, 2f, 18f, 2f);

#if HOBOBIKE_EN
            _pinsCountText = theme.CreateText("BobbyPins", panel, "Picks x0", 16f, BikeUiTheme.AccentGold, TextAlignmentOptions.Center);
#else
            _pinsCountText = theme.CreateText("BobbyPins", panel, "发夹 x0", 17f, BikeUiTheme.AccentGold, TextAlignmentOptions.Center);
#endif
            _pinsCountText.fontStyle = FontStyles.Bold;
            _pinsCountText.rectTransform.anchorMin = new Vector2(0, 1);
            _pinsCountText.rectTransform.anchorMax = new Vector2(0, 1);
            _pinsCountText.rectTransform.pivot = new Vector2(0, 0.5f);
#if HOBOBIKE_EN
            _pinsCountText.rectTransform.anchoredPosition = new Vector2(404f, -30f);
            _pinsCountText.rectTransform.sizeDelta = new Vector2(104f, 28f);

            // Top-right Grit force-unlock button (matching vanilla Hobo Courage bypass!) + Escape exit button
            var gritBtn = theme.CreateInkButton("GritUnlockBtn", panel, "Use 2 Willpower [G]", 14.5f,
#else
            _pinsCountText.rectTransform.anchoredPosition = new Vector2(394f, -30f);
            _pinsCountText.rectTransform.sizeDelta = new Vector2(90f, 28f);

            // Top-right Grit force-unlock button (matching vanilla Hobo Courage bypass!) + Escape exit button
            var gritBtn = theme.CreateInkButton("GritUnlockBtn", panel, "耗 2 毅力开锁 [G]", 15f,
#endif
                new Color(1.0f, 0.94f, 0.80f, 0.95f), BikeUiTheme.AccentGold, () => _gritClicked = true, out _gritBtnBg, out _gritBtnLbl);
            _buttons.Register(gritBtn, _gritBtnBg, () => _gritClicked = true);
            _gritBtnRt = gritBtn.GetComponent<RectTransform>();
            _gritBtnRt.anchorMin = new Vector2(1, 1);
            _gritBtnRt.anchorMax = new Vector2(1, 1);
            _gritBtnRt.pivot = new Vector2(1, 1);
            _gritBtnRt.anchoredPosition = new Vector2(-146f, -6f);
#if HOBOBIKE_EN
            _gritBtnRt.sizeDelta = new Vector2(216f, 44f);

            var exitBtn = theme.CreateInkButton("ExitBtn", panel, "Exit [Esc]", 15f,
#else
            _gritBtnRt.sizeDelta = new Vector2(198f, 44f);

            var exitBtn = theme.CreateInkButton("ExitBtn", panel, "Esc 退出", 15.5f,
#endif
                new Color(1.0f, 0.84f, 0.80f, 0.95f), BikeUiTheme.Parchment, () => _abortClicked = true, out var exitBg, out _);
            _buttons.Register(exitBtn, exitBg, () => _abortClicked = true);
            _exitBtnRt = exitBtn.GetComponent<RectTransform>();
            _exitBtnRt.anchorMin = new Vector2(1, 1);
            _exitBtnRt.anchorMax = new Vector2(1, 1);
            _exitBtnRt.pivot = new Vector2(1, 1);
            _exitBtnRt.anchoredPosition = new Vector2(-12f, -6f);
            _exitBtnRt.sizeDelta = new Vector2(126f, 44f);

            // 1. Cutaway blackened-steel U-lock housing stage
            _cylinderContainer = theme.CreatePanel("CylinderStage", panel, Color.clear);
            _cylinderContainer.anchorMin = new Vector2(0, 0.5f);
            _cylinderContainer.anchorMax = new Vector2(0, 0.5f);
            _cylinderContainer.pivot = new Vector2(0, 0.5f);
            _cylinderContainer.anchoredPosition = new Vector2(16f, 4f);
            _cylinderContainer.sizeDelta = new Vector2(HousingW, HousingH);

            if (theme.ULockHousingSprite != null)
            {
                var housingImg = theme.CreateImage("ULockCasing", _cylinderContainer, theme.ULockHousingSprite, Color.white);
                BikeUiTheme.StretchFill(housingImg.rectTransform);
            }
            else
            {
                var fallbackBg = theme.CreatePanel("FallbackBg", _cylinderContainer, new Color(0.11f, 0.10f, 0.09f, 0.86f));
                BikeUiTheme.StretchFill(fallbackBg);
            }

            // 4..6 real machined brass pins with INDIVIDUAL per-pin golden shear lines!
            for (int i = 0; i < 6; i++)
            {
                var slot = theme.CreatePanel($"PinChamber_{i}", _cylinderContainer, new Color(0.04f, 0.04f, 0.04f, 0.30f));
                slot.anchorMin = new Vector2(0, 0);
                slot.anchorMax = new Vector2(0, 0);
                slot.pivot = new Vector2(0.5f, 0);
                slot.anchoredPosition = new Vector2(130f + i * 72f, CavityBottomY);
                slot.sizeDelta = new Vector2(54f, 184f);

                // Per-pin golden shear line mark inside this chamber!
                var shearImg = theme.CreateImage("ShearMark", slot, theme.WhiteSprite, new Color(0.88f, 0.69f, 0.30f, 0.90f));
                var shearRt = shearImg.rectTransform;
                shearRt.anchorMin = new Vector2(0.5f, 0);
                shearRt.anchorMax = new Vector2(0.5f, 0);
                shearRt.pivot = new Vector2(0.5f, 0.5f);
                shearRt.sizeDelta = new Vector2(54f, 4f);
                shearRt.anchoredPosition = new Vector2(0f, 118f);

                var pinImg = theme.CreateImage("Pin", slot, theme.ULockPinSprite ?? theme.WhiteSprite, Color.white);
                var pinBody = pinImg.rectTransform;
                pinBody.anchorMin = new Vector2(0.5f, 0);
                pinBody.anchorMax = new Vector2(0.5f, 0);
                pinBody.pivot = new Vector2(0.5f, 0);
                pinBody.anchoredPosition = new Vector2(0f, 4f);
                pinBody.sizeDelta = theme.ULockPinSprite != null ? new Vector2(44f, PinSpriteH) : new Vector2(28f, 74f);

                var idxTxt = theme.CreateText("Idx", slot, $"{i + 1}", 15f, BikeUiTheme.Parchment, TextAlignmentOptions.Center);
                idxTxt.fontStyle = FontStyles.Bold;
                idxTxt.rectTransform.anchorMin = new Vector2(0.5f, 0);
                idxTxt.rectTransform.anchorMax = new Vector2(0.5f, 0);
                idxTxt.rectTransform.anchoredPosition = new Vector2(0f, -24f);
                idxTxt.rectTransform.sizeDelta = new Vector2(36f, 22f);

                _pinVisuals[i] = new PinVisual
                {
                    SlotGo = slot.gameObject,
                    SlotRt = slot,
                    PinBody = pinBody,
                    PinImg = pinImg,
                    ShearBarRt = shearRt,
                    ShearBarImg = shearImg,
                    IndexText = idxTxt
                };
            }

            // Real forged-steel lockpick hook whose tip tracks the active pin & visibly trembles under stress!
            var hookImg = theme.CreateImage("PickHook", _cylinderContainer, theme.ULockPickHookSprite ?? theme.WhiteSprite, Color.white);
            _pickNeedle = hookImg.rectTransform;
            _pickNeedle.anchorMin = new Vector2(0, 0);
            _pickNeedle.anchorMax = new Vector2(0, 0);
            _pickNeedle.pivot = new Vector2(0.94f, 0.5f);
            _pickNeedle.anchoredPosition = new Vector2(130f, CavityBottomY - 8f);
            _pickNeedle.sizeDelta = theme.ULockPickHookSprite != null ? new Vector2(270f, 68f) : new Vector2(38f, 10f);

            // 2. Right-side sleek centered cast-iron torsion gauge frame (with irregularly moving green sweet zone!)
            var gaugeBox = theme.CreatePanel("TensionGaugeBox", panel, Color.clear);
            gaugeBox.anchorMin = new Vector2(1, 0.5f);
            gaugeBox.anchorMax = new Vector2(1, 0.5f);
            gaugeBox.pivot = new Vector2(1, 0.5f);
            gaugeBox.anchoredPosition = new Vector2(-24f, 4f);
            gaugeBox.sizeDelta = new Vector2(GaugeW, GaugeH);

            if (theme.ULockTensionFrameSprite != null)
            {
                var frameImg = theme.CreateImage("GaugeSteelFrame", gaugeBox, theme.ULockTensionFrameSprite, Color.white);
                BikeUiTheme.StretchFill(frameImg.rectTransform);
            }
            else
            {
                var fb = theme.CreatePanel("GaugeFallback", gaugeBox, new Color(0.11f, 0.10f, 0.09f, 0.85f));
                BikeUiTheme.StretchFill(fb);
            }

#if HOBOBIKE_EN
            var gTitle = theme.CreateText("GTitle", gaugeBox, "Torque", 14.5f, BikeUiTheme.Parchment, TextAlignmentOptions.Center);
#else
            var gTitle = theme.CreateText("GTitle", gaugeBox, "扭力", 15f, BikeUiTheme.Parchment, TextAlignmentOptions.Center);
#endif
            gTitle.fontStyle = FontStyles.Bold;
            gTitle.rectTransform.anchorMin = new Vector2(0, 1);
            gTitle.rectTransform.anchorMax = new Vector2(1, 1);
            gTitle.rectTransform.anchoredPosition = new Vector2(0f, -24f);
            gTitle.rectTransform.sizeDelta = new Vector2(0f, 22f);

            var track = theme.CreatePanel("TensionTrack", gaugeBox, new Color(0.03f, 0.03f, 0.03f, 0.30f));
            track.anchorMin = new Vector2(0, 0);
            track.anchorMax = new Vector2(0, 0);
            track.pivot = new Vector2(0.5f, 0);
            track.anchoredPosition = new Vector2(SlotCenterX, SlotBottomY);
            track.sizeDelta = new Vector2(SlotW, SlotH);

            _counterRotZone = theme.CreatePanel("CounterRotBand", track, new Color(0.45f, 0.67f, 0.70f, 0.68f));
            _sweetBandZone = theme.CreatePanel("SweetBand", track, new Color(0.46f, 0.68f, 0.36f, 0.76f));
            _overloadZone = theme.CreatePanel("OverloadBand", track, new Color(0.76f, 0.24f, 0.19f, 0.80f));

            _tensionPointer = theme.CreatePanel("TensionPointer", track, BikeUiTheme.Parchment);
            _tensionPointer.anchorMin = new Vector2(0.5f, 0);
            _tensionPointer.anchorMax = new Vector2(0.5f, 0);
            _tensionPointer.pivot = new Vector2(0.5f, 0.5f);
            _tensionPointer.sizeDelta = new Vector2(SlotW + 16f, 6f);

            // Single minimal control legend at the very bottom (ZERO stress bar, ZERO feedback text clutter!)
            var help = theme.CreateText("Help", panel,
#if HOBOBIKE_EN
                "RMB/W: Tension (S: Ease)  ·  A/D/1-6: Select Pin  ·  Hold LMB/Space: Lift to Gold Line  ·  G: Willpower  ·  Esc: Exit",
                13.5f, BikeUiTheme.Parchment, TextAlignmentOptions.Center);
#else
                "右键/W 加扭力(S卸压)  ·  A/D/滚轮/1-6 选弹子  ·  按住左键/空格 抬至金线松手  ·  G 耗毅力直开  ·  Esc 退出",
                14.5f, BikeUiTheme.Parchment, TextAlignmentOptions.Center);
#endif
            help.fontStyle = FontStyles.Bold;
            help.rectTransform.anchorMin = new Vector2(0, 0);
            help.rectTransform.anchorMax = new Vector2(1, 0);
            help.rectTransform.anchoredPosition = new Vector2(0f, 22f);
            help.rectTransform.sizeDelta = new Vector2(-16f, 26f);

            _rootGo.SetActive(false);
        }

        public void Open(ULockPinEngine engine, string bikeLabel, int availableBobbyPins, bool isStealingOwnedBike)
        {
            _engine = engine;
            _availableBobbyPins = availableBobbyPins;
            _abortClicked = false;
            _gritClicked = false;
            _requiredGrit = AntonBridge.GetRequiredGritForLockStars(engine.LockStars);
            _lastDisplayedGrit = -1;
            _nextGritPollTime = 0f;
            _strainCreakCooldown = 0f;
            IsOpen = true;
            RefreshGritButton(force: true);

            string stars = new string('★', engine.LockStars);
            string lockTitle = BikeLocale.LockName(BikeLockKind.HeavyULock, engine.LockStars);
            _titleText.text = $"{lockTitle} {stars} · {bikeLabel}";
            _titleText.color = isStealingOwnedBike ? BikeUiTheme.AccentRed : BikeUiTheme.Parchment;
#if HOBOBIKE_EN
            _pinsCountText.text = $"Picks x{availableBobbyPins}";
#else
            _pinsCountText.text = $"发夹 x{availableBobbyPins}";
#endif

            // Center 4, 5, or 6 pin chambers cleanly inside the 440px-wide steel cutaway (x: 90..530, center=310)
            float spacing = engine.PinCount switch
            {
                4 => 98f,
                5 => 82f,
                _ => 69f
            };
            float startX = 310f - (engine.PinCount - 1) * spacing * 0.5f;
            _lastCylPos = new Vector2(float.NaN, float.NaN);
            _lastCylRotZ = float.NaN;
            _lastPickPos = new Vector2(float.NaN, float.NaN);
            _lastPickRotZ = float.NaN;
            _lastSweetMin = float.NaN;
            _lastSweetMax = float.NaN;
            _lastCounterMin = float.NaN;
            _lastCounterMax = float.NaN;
            _lastTensionY = float.NaN;

            for (int i = 0; i < 6; i++)
            {
                var pv = _pinVisuals[i];
                pv.LastPinPos = new Vector2(float.NaN, float.NaN);
                pv.HasScaleInit = false;
                pv.LastPinColor = new Color(-1f, -1f, -1f, -1f);
                pv.LastShearColor = new Color(-1f, -1f, -1f, -1f);
                pv.LastIndexColor = new Color(-1f, -1f, -1f, -1f);

                bool active = i < engine.PinCount;
                pv.SlotGo.SetActive(active);
                if (active)
                {
                    pv.SlotRt.anchoredPosition = new Vector2(startX + i * spacing, CavityBottomY);
                    var pin = engine.GetPin(i);
                    // Position this pin's individual golden shear bar EXACTLY where its brass top seam meets TargetShearHeight!
                    float shearY = 4f + PinBrassTopOffset + pin.TargetShearHeight * PinTravelPx;
                    pv.ShearBarRt.anchoredPosition = new Vector2(0f, shearY);
                }
            }

            SetVerticalBand(_overloadZone, engine.OverloadThreshold, 1.0f);
            SetVerticalBand(_sweetBandZone, engine.TensionBandMin, engine.TensionBandMax);
            _lastSweetMin = engine.TensionBandMin;
            _lastSweetMax = engine.TensionBandMax;
            SetVerticalBand(_counterRotZone, engine.CounterRotationMin, engine.CounterRotationMax);
            _lastCounterMin = engine.CounterRotationMin;
            _lastCounterMax = engine.CounterRotationMax;

            _rootGo.SetActive(true);
            RefreshVisuals();
        }

        public void Close()
        {
            IsOpen = false;
            _engine = null;
            _abortClicked = false;
            _buttons.Update(false);
            _rootGo.SetActive(false);
        }

        public int TickAndHandleInput(
            float dt,
            BikeAudioSynth audio,
            float nearestThreatDist,
            string threatLabel,
            Action onPickBrokenLoudSnap)
        {
            if (!IsOpen || _engine == null)
                return 0;

            _buttons.Update(true);

            if (_abortClicked || KeyDown(KeyCode.Escape) || KeyDown(KeyCode.Q) || KeyDown(KeyCode.Tab))
            {
                Close();
                return -1;
            }

            RefreshGritButton(force: false);
            if (_gritClicked || KeyDown(KeyCode.G))
            {
                _gritClicked = false;
                if (AntonBridge.TrySpendPlayerGrit(_requiredGrit))
                {
                    audio.PlayUnlockSuccess();
                    Close();
                    return +1;
                }
                audio.PlayDialJam();
            }

            bool pointerOverTopBtn = RectTransformUtility.RectangleContainsScreenPoint(_exitBtnRt, Input.mousePosition, null) ||
                                     RectTransformUtility.RectangleContainsScreenPoint(_gritBtnRt, Input.mousePosition, null);

            if (KeyDown(KeyCode.A) || KeyDown(KeyCode.LeftArrow))
                _engine.MovePick(-1);
            else if (KeyDown(KeyCode.D) || KeyDown(KeyCode.RightArrow))
                _engine.MovePick(+1);

            float scroll = Input.mouseScrollDelta.y;
            if (Mathf.Abs(scroll) > 0.1f)
                _engine.MovePick(scroll > 0f ? +1 : -1);

            for (int n = 0; n < _engine.PinCount; n++)
            {
                if (KeyDown(KeyCode.Alpha1 + n))
                    _engine.SelectPin(n);
            }

            if (Input.GetMouseButtonDown(0) && !pointerOverTopBtn)
            {
                for (int i = 0; i < _engine.PinCount; i++)
                {
                    if (RectTransformUtility.RectangleContainsScreenPoint(_pinVisuals[i].SlotRt, Input.mousePosition, null))
                    {
                        _engine.SelectPin(i);
                        break;
                    }
                }
            }

            float tensionInput = 0f;
            if (Input.GetMouseButton(1) || KeyHeld(KeyCode.W) || KeyHeld(KeyCode.UpArrow))
                tensionInput = +1f;
            else if (KeyHeld(KeyCode.S) || KeyHeld(KeyCode.DownArrow))
                tensionInput = -1f;

            bool lifting = (!pointerOverTopBtn && Input.GetMouseButton(0)) || KeyHeld(KeyCode.Space);
            var evt = _engine.Tick(dt, tensionInput, lifting);

            // Authentic Hobo-style diegetic stress audio: escalating rapid metallic creaking as bobby pin nears snapping!
            if (_engine.PickStress > 0.22f)
            {
                _strainCreakCooldown -= dt;
                if (_strainCreakCooldown <= 0f)
                {
                    audio.PlayPickStrainCreak(_engine.PickStress);
                    // Cadence accelerates dramatically from 0.28s down to 0.045s right before snapping!
                    float t = Mathf.Clamp01((_engine.PickStress - 0.22f) / 0.78f);
                    _strainCreakCooldown = Mathf.Lerp(0.28f, 0.045f, t * t);
                }
            }
            else
            {
                _strainCreakCooldown = 0f;
            }

            int result = HandleEvent(evt, audio, onPickBrokenLoudSnap);
            if (result != 0)
                return result;

            RefreshVisuals();
            return 0;
        }

        private void RefreshGritButton(bool force)
        {
            if (!force && Time.unscaledTime < _nextGritPollTime)
                return;
            _nextGritPollTime = Time.unscaledTime + 0.25f;

            int curGrit = AntonBridge.GetPlayerGrit();
            if (!force && curGrit == _lastDisplayedGrit)
                return;
            _lastDisplayedGrit = curGrit;

            bool enough = curGrit >= _requiredGrit;
#if HOBOBIKE_EN
            _gritBtnLbl.text = enough
                ? $"Use {_requiredGrit} Willpower [G]"
                : $"Willpower ({curGrit}/{_requiredGrit})";
#else
            _gritBtnLbl.text = enough
                ? $"耗 {_requiredGrit} 毅力开锁 [G]"
                : $"毅力不足 ({curGrit}/{_requiredGrit})";
#endif
            _gritBtnLbl.color = enough ? BikeUiTheme.AccentGold : BikeUiTheme.TextMuted;
            _buttons.SetBaseColor(_gritBtnBg, enough
                ? new Color(1.0f, 0.94f, 0.80f, 0.96f)
                : new Color(0.68f, 0.65f, 0.62f, 0.72f));
        }

        private static bool KeyDown(KeyCode key)
        {
            if (Input.GetKeyDown(key)) return true;
            try { return ReInput.controllers?.Keyboard?.GetKeyDown(key) == true; }
            catch { return false; }
        }

        private static bool KeyHeld(KeyCode key)
        {
            if (Input.GetKey(key)) return true;
            try { return ReInput.controllers?.Keyboard?.GetKey(key) == true; }
            catch { return false; }
        }

        private int HandleEvent(ULockEventKind evt, BikeAudioSynth audio, Action onPickBrokenLoudSnap)
        {
            if (_engine == null) return 0;

            switch (evt)
            {
                case ULockEventKind.PinFeltSpringy:
                    audio.PlayDialTick();
                    break;
                case ULockEventKind.PinFeltBinding:
                    audio.PlayDialDamped();
                    break;
                case ULockEventKind.PinEnteredSweetReleaseZone:
                    audio.PlayDialDoubleClick();
                    break;
                case ULockEventKind.PinOversetJammed:
                case ULockEventKind.PinLockFailedTooHigh:
                    audio.PlayOversetCrunch();
                    break;
                case ULockEventKind.PinLockFailedTooLow:
                case ULockEventKind.PinsDroppedLowTension:
                    audio.PlayPinDropRattle();
                    break;
                case ULockEventKind.OversetPinRecovered:
                    audio.PlayPinDropRattle();
                    break;
                case ULockEventKind.FalseClickSerrated:
                    audio.PlayPinFalseClick();
                    break;
                case ULockEventKind.EnteredFalseSetSpool:
                case ULockEventKind.CounterRotationFeedback:
                    audio.PlayPinSpoolFeedback();
                    break;
                case ULockEventKind.PinSetSuccess:
                    audio.PlayPinSetClick();
                    break;
                case ULockEventKind.PickBrokenLoudSnap:
                    audio.PlayPickBreakSnap();
                    onPickBrokenLoudSnap();
                    if (!IsOpen || _engine == null)
                        return -1;
                    _availableBobbyPins = Mathf.Max(0, _availableBobbyPins - 1);
#if HOBOBIKE_EN
                    _pinsCountText.text = $"Picks x{_availableBobbyPins}";
#else
                    _pinsCountText.text = $"发夹 x{_availableBobbyPins}";
#endif
                    if (_availableBobbyPins <= 0)
                    {
                        Close();
                        return -2;
                    }
                    break;
                case ULockEventKind.UnlockedAll:
                    audio.PlayUnlockSuccess();
                    Close();
                    return +1;
            }

            return 0;
        }

        private void RefreshVisuals()
        {
            if (_engine == null) return;

            float now = Time.unscaledTime;
            float recoil = _engine.CylinderRecoilKick;
            float kickX = recoil > 0.01f ? Mathf.Sin(now * 92f) * recoil * 7.5f : 0f;
            float kickY = recoil > 0.01f ? Mathf.Cos(now * 78f) * recoil * 4.0f : 0f;
            float kickRot = recoil > 0.01f ? Mathf.Sin(now * 86f) * recoil * 2.2f : 0f;

            var cylPos = new Vector2(16f + kickX, 4f + kickY);
            if (float.IsNaN(_lastCylPos.x) || (_lastCylPos - cylPos).sqrMagnitude > 0.0004f)
            {
                _lastCylPos = cylPos;
                _cylinderContainer.anchoredPosition = cylPos;
            }

            float cylRotZ = -Mathf.Clamp(_engine.CoreRotationDeg * 0.14f, -2.5f, 6.5f) + kickRot;
            if (float.IsNaN(_lastCylRotZ) || Mathf.Abs(cylRotZ - _lastCylRotZ) > 0.005f)
            {
                _lastCylRotZ = cylRotZ;
                _cylinderContainer.localRotation = Quaternion.Euler(0f, 0f, cylRotZ);
            }

            for (int i = 0; i < _engine.PinCount; i++)
            {
                var p = _engine.GetPin(i);
                var pv = _pinVisuals[i];
                bool selected = i == _engine.SelectedPinIndex;
                bool inSweet = p.State != ULockPinState.Set && p.State != ULockPinState.Overset && p.IsInShearWindow;

                float yOffset = 4f + p.Height * PinTravelPx;
                float shakeX = p.State == ULockPinState.Overset
                    ? Mathf.Sin(now * 105f) * 3.4f
                    : (inSweet ? Mathf.Sin(now * 68f) * 1.8f : 0f);
                var pinPos = new Vector2(shakeX, yOffset);
                if (float.IsNaN(pv.LastPinPos.x) || (pv.LastPinPos - pinPos).sqrMagnitude > 0.0004f)
                {
                    pv.LastPinPos = pinPos;
                    pv.PinBody.anchoredPosition = pinPos;
                }

                // Diegetic physical spring compression when pushed too high (Overset)!
                bool overset = p.State == ULockPinState.Overset;
                if (!pv.HasScaleInit || pv.LastOversetScale != overset)
                {
                    pv.HasScaleInit = true;
                    pv.LastOversetScale = overset;
                    pv.PinBody.localScale = overset ? new Vector3(1.07f, 0.80f, 1f) : Vector3.one;
                }

                Color pinCol;
                Color shearCol;
                if (overset)
                {
                    pinCol = new Color(1.0f, 0.44f, 0.38f, 1f);
                    shearCol = new Color(0.86f, 0.30f, 0.24f, 0.95f);
                }
                else if (p.State == ULockPinState.Set)
                {
                    pinCol = new Color(0.76f, 0.96f, 0.70f, 1f);
                    shearCol = new Color(0.54f, 0.82f, 0.44f, 0.92f);
                }
                else if (inSweet)
                {
                    pinCol = new Color(1.0f, 0.96f, 0.66f, 1f);
                    shearCol = new Color(1.0f, 0.88f, 0.38f, 1.0f);
                }
                else if (p.State == ULockPinState.FalseSet)
                {
                    pinCol = new Color(0.74f, 0.94f, 0.96f, 1f);
                    shearCol = new Color(0.88f, 0.69f, 0.30f, 0.82f);
                }
                else if (selected)
                {
                    pinCol = new Color(1.0f, 0.94f, 0.80f, 1f);
                    shearCol = new Color(0.92f, 0.74f, 0.34f, 0.92f);
                }
                else
                {
                    pinCol = new Color(0.76f, 0.72f, 0.66f, 0.95f);
                    shearCol = new Color(0.76f, 0.60f, 0.28f, 0.65f);
                }

                if (pv.LastPinColor != pinCol)
                {
                    pv.LastPinColor = pinCol;
                    pv.PinImg.color = pinCol;
                }
                if (pv.LastShearColor != shearCol)
                {
                    pv.LastShearColor = shearCol;
                    pv.ShearBarImg.color = shearCol;
                }

                Color idxCol = overset
                    ? BikeUiTheme.AccentRed
                    : (selected ? BikeUiTheme.AccentGold : BikeUiTheme.TextMuted);
                if (pv.LastIndexColor != idxCol)
                {
                    pv.LastIndexColor = idxCol;
                    pv.IndexText.color = idxCol;
                }
            }

            // Forged-steel lockpick hook tracks active pin & shudders progressively as stress approaches breaking!
            var selSlotRt = _pinVisuals[_engine.SelectedPinIndex].SlotRt;
            float selHeight = Mathf.Min(1.02f, _engine.GetPin(_engine.SelectedPinIndex).Height);
            float stress = _engine.PickStress;
            float stressSq = stress * stress;
            float hookShakeX = stress > 0.15f ? Mathf.Sin(now * 115f) * stressSq * 6.5f : 0f;
            float hookShakeY = stress > 0.15f ? Mathf.Cos(now * 130f) * stressSq * 4.5f : 0f;
            float hookFlexDeg = stress > 0.15f ? Mathf.Sin(now * 90f) * stressSq * 5.0f : 0f;

            var pickPos = new Vector2(
                selSlotRt.anchoredPosition.x + hookShakeX,
                CavityBottomY - 12f + selHeight * 44f + hookShakeY);
            if (float.IsNaN(_lastPickPos.x) || (_lastPickPos - pickPos).sqrMagnitude > 0.0004f)
            {
                _lastPickPos = pickPos;
                _pickNeedle.anchoredPosition = pickPos;
            }
            if (float.IsNaN(_lastPickRotZ) || Mathf.Abs(hookFlexDeg - _lastPickRotZ) > 0.005f)
            {
                _lastPickRotZ = hookFlexDeg;
                _pickNeedle.localRotation = Quaternion.Euler(0f, 0f, hookFlexDeg);
            }

            // Live irregularly moving moss-green sweet zone & counter-rotation zone!
            float sMin = _engine.TensionBandMin;
            float sMax = _engine.TensionBandMax;
            if (float.IsNaN(_lastSweetMin) || Mathf.Abs(sMin - _lastSweetMin) > 0.0005f || Mathf.Abs(sMax - _lastSweetMax) > 0.0005f)
            {
                _lastSweetMin = sMin;
                _lastSweetMax = sMax;
                SetVerticalBand(_sweetBandZone, sMin, sMax);
            }

            bool wantCounter = _engine.IsInFalseSet;
            if (_counterRotZone.gameObject.activeSelf != wantCounter)
                _counterRotZone.gameObject.SetActive(wantCounter);
            if (wantCounter)
            {
                float cMin = _engine.CounterRotationMin;
                float cMax = _engine.CounterRotationMax;
                if (float.IsNaN(_lastCounterMin) || Mathf.Abs(cMin - _lastCounterMin) > 0.0005f || Mathf.Abs(cMax - _lastCounterMax) > 0.0005f)
                {
                    _lastCounterMin = cMin;
                    _lastCounterMax = cMax;
                    SetVerticalBand(_counterRotZone, cMin, cMax);
                }
            }

            float tensionY = _engine.Tension * SlotH;
            if (float.IsNaN(_lastTensionY) || Mathf.Abs(tensionY - _lastTensionY) > 0.05f)
            {
                _lastTensionY = tensionY;
                _tensionPointer.anchoredPosition = new Vector2(0f, tensionY);
            }
        }

        private static void SetVerticalBand(RectTransform rt, float minNorm, float maxNorm)
        {
            rt.anchorMin = new Vector2(0f, Mathf.Clamp01(minNorm));
            rt.anchorMax = new Vector2(1f, Mathf.Clamp01(maxNorm));
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
        }
    }
}
