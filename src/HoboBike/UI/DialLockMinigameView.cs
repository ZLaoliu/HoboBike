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
    /// Pure diegetic Hobo-native Combination Dial Lock UI (1★..4★):
    /// - ZERO police radar badge, ZERO left-hand ring hint list, ZERO bottom text tutorial wall!
    /// - 4 visually distinct Hobo-painted concentric metal rings (forged iron / antique brass / slate steel / copper core)
    ///   with engraved 00..23 scale numbers baked onto the rings — players visually observe coupling & ratios directly!
    /// - 4 horizontal (90°-rotated) brass mechanical probes mounted in a cast-iron side rack along the RIGHT cheek of the padlock;
    ///   probes slide deep left when aligned to a true notch (vs. shallow jitter on decoys). All 4 must seat to unlock!
    /// </summary>
    public sealed class DialLockMinigameView
    {
        private sealed class RingVisual
        {
            public RectTransform WheelPivot = null!;
            public Image RingImage = null!;
            public RectTransform ProbePinRt = null!;
            public Image ProbePinImg = null!;
            public RectTransform ProbeSlotHitRt = null!;
            public Image ProbeSlotHighlight = null!;
            public float ProbeRestX;
            public float ProbeBaseY;
            public float FlashUntil;

            // Dirty-check visual caches to avoid per-frame Canvas rebuilds on idle frames
            public float LastAngleDeg = float.NaN;
            public float LastProbeX = float.NaN;
            public Color LastRingColor = new(-1f, -1f, -1f, -1f);
            public Color LastProbeColor = new(-1f, -1f, -1f, -1f);
            public Color LastSlotColor = new(-1f, -1f, -1f, -1f);
        }

        private readonly GameObject _rootGo;
        private readonly BikeUiTheme.DirectButtonList _buttons = new();
        private readonly RectTransform _exitBtnRt;
        private readonly RectTransform _gritBtnRt;
        private readonly Image _gritBtnBg;
        private readonly TextMeshProUGUI _gritBtnLbl;
        private readonly RectTransform _housingStageRt;
        private readonly RectTransform _wellStageRt;
        private readonly TextMeshProUGUI _titleText;
        private readonly RingVisual[] _rings = new RingVisual[DialLockEngine.FixedRingCount];

        private DialLockEngine? _engine;
        private float _stepRepeatTimer;
        private float _dragStepCooldown;
        private float _mouseDragAccum;
        private bool _abortClicked;
        private bool _gritClicked;
        private int _requiredGrit;
        private int _lastDisplayedGrit = -1;
        private float _nextGritPollTime;
        private float _shackleJoltTimer;
        private float _allAlignedHoldTimer;
        private Vector2 _lastStagePos = new(float.NaN, float.NaN);

        // Enlarged padlock well inside 650x650 dial_housing.png (gives ~380px dial well so Ring 3 numerals stay razor-sharp!)
        private const float HousingSize = 650f;
        private const float WellOffsetY = -114f;
        private const float DialOuterDiam = 380f;
        private const float StageBaseX = -68f;
        private const float StageBaseY = -4f;
        private const float ProbeTravelPx = 23.5f;

        // Concentric normalized radius bands of dial_ring_0..3 (matching build_dial_v2_assets.py 2048px r_in..r_out / 1024!)
        //   Ring 0: 834..998 (0.814..0.975), Ring 1: 660..824 (0.645..0.805),
        //   Ring 2: 488..650 (0.477..0.635), Ring 3: 60..478 (0.000..0.467)
        private static readonly float[] RingInnerFrac = { 0.810f, 0.638f, 0.468f, 0.000f };
        private static readonly float[] RingOuterFrac = { 1.000f, 0.810f, 0.638f, 0.468f };

        public bool IsOpen { get; private set; }
        public DialLockEngine? ActiveEngine => _engine;

        public DialLockMinigameView(BikeUiTheme theme, Transform canvasParent)
        {
            var panel = theme.CreatePanel("HoboBike_DialLockPanel", canvasParent, Color.clear, raycastTarget: false);
            _rootGo = panel.gameObject;
            panel.anchorMin = new Vector2(0.5f, 0.5f);
            panel.anchorMax = new Vector2(0.5f, 0.5f);
            panel.pivot = new Vector2(0.5f, 0.5f);
            panel.sizeDelta = new Vector2(980f, 770f);

            // Top-left hand-painted ink title ribbon
            var titleBar = theme.CreateImage("TitleInkBar", panel, theme.InkButtonSprite ?? theme.WhiteSprite,
                theme.InkButtonSprite != null ? new Color(1f, 1f, 1f, 0.95f) : new Color(0.10f, 0.08f, 0.07f, 0.85f));
            titleBar.rectTransform.anchorMin = new Vector2(0, 1);
            titleBar.rectTransform.anchorMax = new Vector2(0, 1);
            titleBar.rectTransform.pivot = new Vector2(0, 1);
            titleBar.rectTransform.anchoredPosition = new Vector2(12f, -4f);
#if HOBOBIKE_EN
            titleBar.rectTransform.sizeDelta = new Vector2(460f, 52f);

            _titleText = theme.CreateText("Title", titleBar.rectTransform, "Chain Dial Lock ★", 18.5f, BikeUiTheme.Parchment, TextAlignmentOptions.MidlineLeft);
#else
            titleBar.rectTransform.sizeDelta = new Vector2(390f, 52f);

            _titleText = theme.CreateText("Title", titleBar.rectTransform, "链条拨盘锁 ★", 22f, BikeUiTheme.Parchment, TextAlignmentOptions.MidlineLeft);
#endif
            _titleText.fontStyle = FontStyles.Bold;
            BikeUiTheme.StretchFill(_titleText.rectTransform, 26f, 2f, 20f, 2f);

            // Top-right Grit force-unlock button (matching vanilla Hobo Courage bypass!) + Escape exit button
#if HOBOBIKE_EN
            var gritBtn = theme.CreateInkButton("GritUnlockBtn", panel, "Use 2 Willpower [G]", 14.5f,
#else
            var gritBtn = theme.CreateInkButton("GritUnlockBtn", panel, "消耗 2 毅力开锁 [G]", 15f,
#endif
                new Color(1.0f, 0.94f, 0.80f, 0.95f), BikeUiTheme.AccentGold, () => _gritClicked = true, out _gritBtnBg, out _gritBtnLbl);
            _buttons.Register(gritBtn, _gritBtnBg, () => _gritClicked = true);
            _gritBtnRt = gritBtn.GetComponent<RectTransform>();
            _gritBtnRt.anchorMin = new Vector2(1, 1);
            _gritBtnRt.anchorMax = new Vector2(1, 1);
            _gritBtnRt.pivot = new Vector2(1, 1);
            _gritBtnRt.anchoredPosition = new Vector2(-148f, -6f);
#if HOBOBIKE_EN
            _gritBtnRt.sizeDelta = new Vector2(236f, 44f);

            var exitBtn = theme.CreateInkButton("ExitBtn", panel, "Exit [Esc]", 15f,
#else
            _gritBtnRt.sizeDelta = new Vector2(216f, 44f);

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

            // Centered cast-iron padlock casing (shifted slightly left so padlock + right side probe rack balance symmetrically!)
            _housingStageRt = theme.CreatePanel("PadlockStage", panel, Color.clear);
            _housingStageRt.anchorMin = new Vector2(0.5f, 0.5f);
            _housingStageRt.anchorMax = new Vector2(0.5f, 0.5f);
            _housingStageRt.anchoredPosition = new Vector2(StageBaseX, StageBaseY);
            _housingStageRt.sizeDelta = new Vector2(HousingSize, HousingSize);

            if (theme.DialHousingSprite != null)
            {
                var housingImg = theme.CreateImage("PadlockCasing", _housingStageRt, theme.DialHousingSprite, Color.white);
                BikeUiTheme.StretchFill(housingImg.rectTransform);
            }

            // Concentric dial well container aligned PIXEL-EXACT to the dark circular well inside dial_housing.png
            _wellStageRt = theme.CreatePanel("DialWell", _housingStageRt, Color.clear);
            _wellStageRt.anchorMin = new Vector2(0.5f, 0.5f);
            _wellStageRt.anchorMax = new Vector2(0.5f, 0.5f);
            _wellStageRt.anchoredPosition = new Vector2(0f, WellOffsetY);
            _wellStageRt.sizeDelta = new Vector2(DialOuterDiam, DialOuterDiam);

            // 4 visually distinct Hobo-painted nested concentric rings with baked engraved 00..23 scale numbers!
            for (int i = 0; i < DialLockEngine.FixedRingCount; i++)
            {
                var rGo = new GameObject($"DialRing_{i}");
                rGo.transform.SetParent(_wellStageRt, false);
                var rRt = rGo.AddComponent<RectTransform>();
                rRt.anchorMin = new Vector2(0.5f, 0.5f);
                rRt.anchorMax = new Vector2(0.5f, 0.5f);
                rRt.sizeDelta = new Vector2(DialOuterDiam, DialOuterDiam);

                var ringSprite = theme.DialRingSprites[i] ?? theme.DialRingPlanetarySprite ?? theme.ThickRingSprite;
                var ringImg = theme.CreateImage("MetalRing", rRt, ringSprite, Color.white);
                BikeUiTheme.StretchFill(ringImg.rectTransform);

                _rings[i] = new RingVisual
                {
                    WheelPivot = rRt,
                    RingImage = ringImg
                };
            }

            // Right-side cast-iron 4-channel mechanical probe rack hugging the enlarged padlock's 3-o'clock cheek!
            const float rackW = 166f;
            const float rackH = 360f;
            var rackStage = theme.CreatePanel("SideProbeRack", _housingStageRt, Color.clear);
            rackStage.anchorMin = new Vector2(0.5f, 0.5f);
            rackStage.anchorMax = new Vector2(0.5f, 0.5f);
            rackStage.anchoredPosition = new Vector2(306f, WellOffsetY);
            rackStage.sizeDelta = new Vector2(rackW, rackH);

            if (theme.DialProbeRackSprite != null)
            {
                var rackImg = theme.CreateImage("RackPlate", rackStage, theme.DialProbeRackSprite, Color.white);
                BikeUiTheme.StretchFill(rackImg.rectTransform);
            }
            else
            {
                var fb = theme.CreatePanel("RackFallback", rackStage, new Color(0.11f, 0.10f, 0.09f, 0.88f));
                BikeUiTheme.StretchFill(fb);
            }

            // 4 horizontal (90°-rotated, pointing LEFT) brass mechanical probes stacked neatly in slots I..IV!
            // Matching PIL slot centers [66, 128, 190, 252] on 320px scaled by 360/320 = 1.125 -> +105.75, +36, -33.75, -103.5!
            float[] slotYs = { 105.75f, 36f, -33.75f, -103.5f };
            for (int i = 0; i < DialLockEngine.FixedRingCount; i++)
            {
                var rv = _rings[i];

                // Subtle active-selection highlight frame around this probe's horizontal track (zero text clutter!)
                var hl = theme.CreateImage($"SlotHighlight_{i}", rackStage, theme.WhiteSprite, new Color(0.84f, 0.65f, 0.31f, 0f));
                var hlRt = hl.rectTransform;
                hlRt.anchorMin = new Vector2(0.5f, 0.5f);
                hlRt.anchorMax = new Vector2(0.5f, 0.5f);
                hlRt.anchoredPosition = new Vector2(-2f, slotYs[i]);
                hlRt.sizeDelta = new Vector2(99f, 40.5f);
                rv.ProbeSlotHighlight = hl;
                rv.ProbeSlotHitRt = hlRt;

                // Horizontal 90°-rotated brass probe pin pointing LEFT into the lock!
                var probeImg = theme.CreateImage($"SideProbe_{i}", rackStage, theme.DialProbeSprite ?? theme.WhiteSprite, Color.white);
                var pRt = probeImg.rectTransform;
                pRt.anchorMin = new Vector2(0.5f, 0.5f);
                pRt.anchorMax = new Vector2(0.5f, 0.5f);
                pRt.pivot = new Vector2(0.5f, 0.5f);
                // dial_probe_pin points DOWN in texture -> rotate -90 deg Z in Unity points LEFT (-X)!
                pRt.localRotation = Quaternion.Euler(0f, 0f, -90f);
                pRt.sizeDelta = theme.DialProbeSprite != null ? new Vector2(29f, 61f) : new Vector2(14f, 32f);
                rv.ProbeRestX = 12.5f;
                rv.ProbeBaseY = slotYs[i];
                pRt.anchoredPosition = new Vector2(rv.ProbeRestX, rv.ProbeBaseY);

                rv.ProbePinRt = pRt;
                rv.ProbePinImg = probeImg;
            }

            // Single minimal control legend at the very bottom (ZERO verbose hint/status bar!)
            var help = theme.CreateText("Help", panel,
#if HOBOBIKE_EN
                "W/S/Click Ring: Select  ·  A/D or Drag: Turn  ·  All 4 Probes Seated: Auto/Space Pop  ·  G: Willpower  ·  Esc: Exit",
                13.8f, BikeUiTheme.Parchment, TextAlignmentOptions.Center);
#else
                "W/S/点环 切环  ·  A/D 或左键慢拖 转盘  ·  四栓齐落自动/空格开锁  ·  G 耗毅力直开  ·  Esc 退出",
                14.5f, BikeUiTheme.Parchment, TextAlignmentOptions.Center);
#endif
            help.fontStyle = FontStyles.Bold;
            help.rectTransform.anchorMin = new Vector2(0, 0);
            help.rectTransform.anchorMax = new Vector2(1, 0);
            help.rectTransform.anchoredPosition = new Vector2(0f, 18f);
            help.rectTransform.sizeDelta = new Vector2(-16f, 26f);

            _rootGo.SetActive(false);
        }

        public void Open(DialLockEngine engine, string bikeLabel, bool isStealingOwnedBike)
        {
            _engine = engine;
            IsOpen = true;
            _stepRepeatTimer = 0f;
            _dragStepCooldown = 0f;
            _mouseDragAccum = 0f;
            _abortClicked = false;
            _gritClicked = false;
            _requiredGrit = AntonBridge.GetRequiredGritForLockStars(engine.LockStars);
            _lastDisplayedGrit = -1;
            _nextGritPollTime = 0f;
            _shackleJoltTimer = 0f;
            _allAlignedHoldTimer = 0f;
            RefreshGritButton(force: true);

            _lastStagePos = new Vector2(float.NaN, float.NaN);
            for (int i = 0; i < _rings.Length; i++)
            {
                var rv = _rings[i];
                rv.FlashUntil = 0f;
                rv.LastAngleDeg = float.NaN;
                rv.LastProbeX = float.NaN;
                rv.LastRingColor = new Color(-1f, -1f, -1f, -1f);
                rv.LastProbeColor = new Color(-1f, -1f, -1f, -1f);
                rv.LastSlotColor = new Color(-1f, -1f, -1f, -1f);
            }

            string stars = new string('★', engine.LockStars);
            string lockTitle = BikeLocale.LockName(BikeLockKind.ChainDial, engine.LockStars);
            _titleText.text = $"{lockTitle} {stars} · {bikeLabel}";
            _titleText.color = isStealingOwnedBike ? BikeUiTheme.AccentRed : BikeUiTheme.Parchment;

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

        public int TickAndHandleInput(float dt, BikeAudioSynth audio, float nearestThreatDist, string threatLabel)
        {
            if (!IsOpen || _engine == null)
                return 0;

            _buttons.Update(true);

            if (_abortClicked || KeyDown(KeyCode.Escape) || KeyDown(KeyCode.Q) || Input.GetMouseButtonDown(1))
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
                _shackleJoltTimer = 0.25f;
            }

            _engine.Tick(dt);
            if (_dragStepCooldown > 0f) _dragStepCooldown -= dt;
            if (_shackleJoltTimer > 0f) _shackleJoltTimer = Mathf.Max(0f, _shackleJoltTimer - dt);

            if (KeyDown(KeyCode.W) || KeyDown(KeyCode.UpArrow))
            {
                _engine.StepRingSelection(-1);
                _mouseDragAccum = 0f;
            }
            else if (KeyDown(KeyCode.S) || KeyDown(KeyCode.DownArrow))
            {
                _engine.StepRingSelection(+1);
                _mouseDragAccum = 0f;
            }

            for (int n = 0; n < DialLockEngine.FixedRingCount; n++)
            {
                if (KeyDown(KeyCode.Alpha1 + n))
                {
                    _engine.SelectRing(n);
                    _mouseDragAccum = 0f;
                }
            }

            float scroll = Input.mouseScrollDelta.y;
            if (Mathf.Abs(scroll) > 0.1f)
            {
                _engine.StepRingSelection(scroll > 0f ? -1 : +1);
                _mouseDragAccum = 0f;
            }

            bool overTopButtons = RectTransformUtility.RectangleContainsScreenPoint(_exitBtnRt, Input.mousePosition, null) ||
                                  RectTransformUtility.RectangleContainsScreenPoint(_gritBtnRt, Input.mousePosition, null);

            if (Input.GetMouseButtonDown(0) && !overTopButtons)
            {
                _mouseDragAccum = 0f;

                // Click directly on any of the 4 right-side probe slots OR radially on any of the 4 dial rings to select!
                if (!TrySelectRingFromProbeSlots(Input.mousePosition))
                    TrySelectRingFromDialClick(Input.mousePosition);
            }

            int stepDelta = 0;
            if (KeyDown(KeyCode.A) || KeyDown(KeyCode.LeftArrow))
            {
                stepDelta = -1;
                _stepRepeatTimer = 0.28f;
            }
            else if (KeyDown(KeyCode.D) || KeyDown(KeyCode.RightArrow))
            {
                stepDelta = +1;
                _stepRepeatTimer = 0.28f;
            }
            else if (KeyHeld(KeyCode.A) || KeyHeld(KeyCode.LeftArrow))
            {
                _stepRepeatTimer -= dt;
                if (_stepRepeatTimer <= 0f) { stepDelta = -1; _stepRepeatTimer = 0.13f; }
            }
            else if (KeyHeld(KeyCode.D) || KeyHeld(KeyCode.RightArrow))
            {
                _stepRepeatTimer -= dt;
                if (_stepRepeatTimer <= 0f) { stepDelta = +1; _stepRepeatTimer = 0.13f; }
            }

            if (Input.GetMouseButton(0) && !overTopButtons && stepDelta == 0 && _dragStepCooldown <= 0f)
            {
                float mx = Input.GetAxis("Mouse X");
                if (Mathf.Abs(mx) > 0.02f)
                {
                    _mouseDragAccum += mx;
                    const float calmThreshold = 5.2f;
                    if (_mouseDragAccum >= calmThreshold)
                    {
                        stepDelta = +1;
                        _mouseDragAccum = 0f;
                        _dragStepCooldown = 0.09f;
                    }
                    else if (_mouseDragAccum <= -calmThreshold)
                    {
                        stepDelta = -1;
                        _mouseDragAccum = 0f;
                        _dragStepCooldown = 0.09f;
                    }
                }
            }

            if (stepDelta != 0)
            {
                var fb = _engine.RotateActiveRing(stepDelta);
                PlayFeedback(fb, audio);
                _allAlignedHoldTimer = 0f;
            }

            // Auto-pop shackle cleanly 0.40s after all 4 probes seat simultaneously (or immediately on Space / Enter / E!)
            bool manualPop = KeyDown(KeyCode.Space) || KeyDown(KeyCode.Return) || KeyDown(KeyCode.KeypadEnter) || KeyDown(KeyCode.E);
            if (_engine.AreAllFourAligned())
            {
                _allAlignedHoldTimer += dt;
                if (manualPop || _allAlignedHoldTimer >= 0.40f)
                {
                    if (_engine.TryEngageActiveRing() == DialClickTone.UnlockedAll)
                    {
                        audio.PlayUnlockSuccess();
                        Close();
                        return +1;
                    }
                }
            }
            else
            {
                _allAlignedHoldTimer = 0f;
                if (manualPop)
                {
                    var engage = _engine.TryEngageActiveRing();
                    if (engage == DialClickTone.JamReset)
                    {
                        audio.PlayDialJam();
                        _shackleJoltTimer = 0.35f;
                    }
                }
            }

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

        private bool TrySelectRingFromProbeSlots(Vector2 screenPos)
        {
            if (_engine == null) return false;
            for (int i = 0; i < _rings.Length; i++)
            {
                if (RectTransformUtility.RectangleContainsScreenPoint(_rings[i].ProbeSlotHitRt, screenPos, null))
                {
                    _engine.SelectRing(i);
                    return true;
                }
            }
            return false;
        }

        private void TrySelectRingFromDialClick(Vector2 screenPos)
        {
            if (_engine == null) return;
            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(_wellStageRt, screenPos, null, out var localPt))
                return;
            float rNorm = localPt.magnitude / (DialOuterDiam * 0.5f);
            if (rNorm > 1.05f) return;

            for (int i = 0; i < DialLockEngine.FixedRingCount; i++)
            {
                if (rNorm >= RingInnerFrac[i] && rNorm <= RingOuterFrac[i])
                {
                    _engine.SelectRing(i);
                    return;
                }
            }
        }

        private void PlayFeedback(DialStepFeedback fb, BikeAudioSynth audio)
        {
            float now = Time.unscaledTime;
            for (int i = 0; i < DialLockEngine.FixedRingCount; i++)
            {
                if (i != fb.ActiveRing && ((fb.MovedRingMask & (1 << i)) != 0))
                    _rings[i].FlashUntil = now + 0.24f;
            }

            switch (fb.Tone)
            {
                case DialClickTone.PairReadyDoubleSnap:
                case DialClickTone.CrispDoubleClick:
                    audio.PlayDialDoubleClick();
                    break;
                case DialClickTone.DecoyShallowBounce:
                    audio.PlayPinFalseClick();
                    break;
                case DialClickTone.DampedDrag:
                    audio.PlayDialDamped();
                    break;
                case DialClickTone.SoftTick:
                    audio.PlayDialTick();
                    break;
            }
        }

        private void RefreshVisuals()
        {
            if (_engine == null) return;

            float now = Time.unscaledTime;
            float joltX = _shackleJoltTimer > 0f ? Mathf.Sin(now * 95f) * (_shackleJoltTimer / 0.35f) * 7f : 0f;
            float joltY = _shackleJoltTimer > 0f ? Mathf.Abs(Mathf.Sin(now * 60f)) * (_shackleJoltTimer / 0.35f) * 4f : 0f;
            var stagePos = new Vector2(StageBaseX + joltX, StageBaseY + joltY);
            if (float.IsNaN(_lastStagePos.x) || (_lastStagePos - stagePos).sqrMagnitude > 0.0004f)
            {
                _lastStagePos = stagePos;
                _housingStageRt.anchoredPosition = stagePos;
            }

            float tremble = _engine.CurrentTrembleIntensity;
            float shift = tremble > 0.05f ? Mathf.Sin(now * 72f) * tremble * 3.0f : 0f;
            bool allAligned = _engine.AreAllFourAligned();

            for (int i = 0; i < DialLockEngine.FixedRingCount; i++)
            {
                var rv = _rings[i];
                bool isActive = i == _engine.ActiveRingIndex;
                bool isCoupledFlash = now < rv.FlashUntil;
                bool isAtTrueNotch = _engine.IsAtNotch(i);
                bool onDecoy = _engine.IsAtDecoy(i);

                // Rotate clockwise by `-pos * 15 deg` so engraved tick `pos` lands UPRIGHT at 3 o'clock!
                float angleDeg = -(_engine.GetRingPosition(i) * (360f / DialLockEngine.TicksPerRing));
                if (isActive) angleDeg += shift;
                if (float.IsNaN(rv.LastAngleDeg) || Mathf.Abs(angleDeg - rv.LastAngleDeg) > 0.005f)
                {
                    rv.LastAngleDeg = angleDeg;
                    rv.WheelPivot.localRotation = Quaternion.Euler(0f, 0f, angleDeg);
                }

                // Horizontal side brass probe slides LEFT into the lock when aligned to a true notch!
                float drop = _engine.GetProbeDrop(i);
                float decoyJitter = onDecoy ? Mathf.Sin(now * 58f) * 2.4f : 0f;
                float probeX = rv.ProbeRestX - drop * ProbeTravelPx + decoyJitter;
                if (float.IsNaN(rv.LastProbeX) || Mathf.Abs(probeX - rv.LastProbeX) > 0.02f)
                {
                    rv.LastProbeX = probeX;
                    rv.ProbePinRt.anchoredPosition = new Vector2(probeX, rv.ProbeBaseY);
                }

                // Subtle earthy metallic highlights (preserving the 4 distinct painted ring metals!)
                Color ringCol;
                Color probeCol;
                if (allAligned)
                {
                    ringCol = new Color(0.92f, 1.0f, 0.84f, 1f);
                    probeCol = new Color(0.76f, 0.98f, 0.70f, 1f);
                }
                else if (isActive)
                {
                    ringCol = _shackleJoltTimer > 0f
                        ? new Color(1.0f, 0.62f, 0.56f, 1f)
                        : new Color(1.0f, 0.97f, 0.88f, 1f);
                    probeCol = isAtTrueNotch
                        ? new Color(0.84f, 1.0f, 0.72f, 1f)
                        : (onDecoy ? new Color(1.0f, 0.76f, 0.52f, 1f) : new Color(1.0f, 0.96f, 0.82f, 1f));
                }
                else if (isCoupledFlash)
                {
                    ringCol = new Color(0.96f, 0.92f, 0.82f, 1f);
                    probeCol = isAtTrueNotch ? new Color(0.84f, 1.0f, 0.72f, 1f) : Color.white;
                }
                else
                {
                    ringCol = new Color(0.76f, 0.74f, 0.71f, 1f);
                    probeCol = isAtTrueNotch
                        ? new Color(0.82f, 0.98f, 0.70f, 1f)
                        : new Color(0.82f, 0.80f, 0.76f, 0.95f);
                }

                if (rv.LastRingColor != ringCol)
                {
                    rv.LastRingColor = ringCol;
                    rv.RingImage.color = ringCol;
                }
                if (rv.LastProbeColor != probeCol)
                {
                    rv.LastProbeColor = probeCol;
                    rv.ProbePinImg.color = probeCol;
                }

                // Subtle antique-brass selection sheen behind active probe slot
                Color slotCol = isActive
                    ? new Color(0.84f, 0.65f, 0.31f, 0.24f)
                    : (isCoupledFlash ? new Color(0.75f, 0.62f, 0.42f, 0.12f) : Color.clear);
                if (rv.LastSlotColor != slotCol)
                {
                    rv.LastSlotColor = slotCol;
                    rv.ProbeSlotHighlight.color = slotCol;
                }
            }
        }
    }
}
