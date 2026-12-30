using System;

namespace HoboBike.Core
{
    public enum ULockPinKind : byte
    {
        Standard = 0,
        Spool = 1,
        Serrated = 2
    }

    public enum ULockPinState : byte
    {
        Resting = 0,
        FalseSet = 1,
        Set = 2,
        Overset = 3
    }

    public enum ULockEventKind : byte
    {
        None = 0,
        PinFeltSpringy = 1,
        PinFeltBinding = 2,
        FalseClickSerrated = 3,
        EnteredFalseSetSpool = 4,
        CounterRotationFeedback = 5,
        PinSetSuccess = 6,
        PinsDroppedLowTension = 7,
        PickBrokenLoudSnap = 8,
        UnlockedAll = 9,
        PinEnteredSweetReleaseZone = 10,
        PinOversetJammed = 11,
        OversetPinRecovered = 12,
        PinLockFailedTooLow = 13,
        PinLockFailedTooHigh = 14
    }

    public sealed class ULockPin
    {
        public int Index { get; init; }
        public ULockPinKind Kind { get; init; }
        public float TargetShearHeight { get; init; } = 0.72f; // Individual per-pin golden shear mark [0.36..0.88]!
        public float ShearTolerance { get; init; } = 0.075f;
        public float Height { get; set; } // 0..1.05
        public ULockPinState State { get; set; } = ULockPinState.Resting;
        public float SpoolCatchHeight { get; init; } = 0.34f;
        public float[] SerrationHeights { get; init; } = Array.Empty<float>();
        public int NextSerrationIndex { get; set; }
        public bool WasInSweetZone { get; set; }
        public float OversetRecoveryTimer { get; set; }

        public bool IsInShearWindow =>
            Height >= (TargetShearHeight - ShearTolerance) &&
            Height <= (TargetShearHeight + ShearTolerance);
    }

    /// <summary>
    /// Hand-eye coordination Heavy Pin-Tumbler U-Lock engine supporting ALL 4 difficulty stars (1★..4★):
    /// - Single clean stage (NO confusing Stage-2 sidebar!): lock every pin onto its INDIVIDUAL golden shear line!
    /// - Hold LMB/Space while keeping tension inside the slowly & irregularly drifting green sweet band -> pin rises.
    /// - Release LMB/Space -> immediate lock check:
    ///   * Inside that pin's golden shear window -> Pin locks cleanly!
    ///   * Below golden line -> Lock fails (pin slips back down with metallic rattle).
    ///   * Above golden line (or pushed way past it while holding!) -> Diegetic Overset crunch, cylinder recoil,
    ///     squashed spring & stress spike (zero ugly red text banner!).
    /// - 1★: 4 Standard pins, generous window & slow drift.
    /// - 2★: 5 pins (1 Spool), mild irregular drift.
    /// - 3★: 5 pins (1~2 Spool + 1 Serrated), tighter window & steady irregular drift.
    /// - 4★: 6 pins (2 Spool + 2 Serrated), precision window & livelier irregular drift.
    /// </summary>
    public sealed class ULockPinEngine
    {
        private readonly ULockPin[] _pins;
        private readonly int[] _bindingOrder;
        private readonly Random _rng;

        // Organic irregular sweet-band drift state
        private readonly float _sweetHalfWidth;
        private readonly float _sweetCenterMin;
        private readonly float _sweetCenterMax;
        private readonly float _sweetDriftSpeed;
        private readonly float _oscPhase1;
        private readonly float _oscPhase2;
        private float _sweetCenter;
        private float _sweetTargetCenter;
        private float _nextDriftRetargetTimer;

        public int PinCount => _pins.Length;
        public int LockStars { get; }
        public int SelectedPinIndex { get; private set; }

        public float Tension { get; private set; } // 0..1
        public float TensionBandMin { get; private set; }
        public float TensionBandMax { get; private set; }
        public float CounterRotationMin { get; private set; }
        public float CounterRotationMax { get; private set; }
        public float DropTensionThreshold { get; }
        public float OverloadThreshold { get; }

        public float PickStress { get; private set; } // 0..1 -> breaks pick at 1.0 (audio creak + hook shake, NO bar!)
        public float CoreRotationDeg { get; private set; }
        public float CylinderRecoilKick { get; private set; } // 0..1 brief visual recoil on overset/fail!
        public float CounterRotationPulse { get; private set; }
        public bool IsInFalseSet { get; private set; }
        public bool HasAnyOversetPin { get; private set; }
        public bool IsUnlocked { get; private set; }
        public int PicksBrokenCount { get; private set; }
        public float ElapsedSeconds { get; private set; }
        public float NoisePulseIntensity { get; private set; }

        private float _lowTensionTimer;
        private float _feedbackCooldown;
        private bool _wasLiftingLastTick;
        private bool _wasBindingWhenLiftStarted;

        public ULockPinEngine(int lockStars, int seed, int lockpickingSkillLevel = 0, int stealingSkillLevel = 0)
        {
            LockStars = Math.Clamp(lockStars, 1, 4);
            int pinCount = LockStars switch
            {
                1 => 4,
                2 => 5,
                3 => 5,
                _ => 6
            };
            _rng = new Random(seed ^ 0x7713B49);

            int skillTotal = Math.Clamp(lockpickingSkillLevel, 0, 10) + Math.Clamp(stealingSkillLevel, 0, 10);
            float skillWidthBonus = skillTotal * 0.0055f;
            float skillShearBonus = skillTotal * 0.0012f;

            DropTensionThreshold = 0.15f;
            OverloadThreshold = LockStars switch
            {
                1 => 0.88f,
                2 => 0.85f,
                3 => 0.82f,
                _ => 0.80f
            };

            float baseWidth = LockStars switch
            {
                1 => 0.24f,
                2 => 0.19f,
                3 => 0.15f,
                _ => 0.12f
            };
            _sweetHalfWidth = Math.Clamp((baseWidth + skillWidthBonus) * 0.5f, 0.060f, 0.155f);
            _sweetCenterMin = MathF.Max(DropTensionThreshold + 0.05f + _sweetHalfWidth, 0.32f);
            _sweetCenterMax = MathF.Min(OverloadThreshold - 0.04f - _sweetHalfWidth, 0.74f);
            if (_sweetCenterMax < _sweetCenterMin)
                _sweetCenterMax = _sweetCenterMin;

            // Livelier irregular green sweet-band drift speeds so tracking tension is a true challenge!
            _sweetDriftSpeed = LockStars switch
            {
                1 => 0.13f,
                2 => 0.20f,
                3 => 0.29f,
                _ => 0.38f
            };
            _oscPhase1 = (float)_rng.NextDouble() * MathF.PI * 2f;
            _oscPhase2 = (float)_rng.NextDouble() * MathF.PI * 2f;
            _sweetCenter = (_sweetCenterMin + _sweetCenterMax) * 0.5f;
            _sweetTargetCenter = PickNextSweetCenter();
            _nextDriftRetargetTimer = 0.70f + (float)_rng.NextDouble() * 0.85f;
            SyncTensionBands();

            float shearTol = (LockStars switch
            {
                1 => 0.082f,
                2 => 0.068f,
                3 => 0.056f,
                _ => 0.046f
            }) + skillShearBonus;

            var kinds = new ULockPinKind[pinCount];
            int spoolCount = LockStars switch
            {
                1 => 0,
                2 => 1,
                3 => _rng.Next(1, 3),
                _ => 2
            };
            int serratedCount = LockStars switch
            {
                3 => 1,
                4 => 2,
                _ => 0
            };

            int cursor = 0;
            for (int i = 0; i < spoolCount && cursor < pinCount; i++)
                kinds[cursor++] = ULockPinKind.Spool;
            for (int i = 0; i < serratedCount && cursor < pinCount; i++)
                kinds[cursor++] = ULockPinKind.Serrated;

            for (int i = pinCount - 1; i > 0; i--)
            {
                int j = _rng.Next(i + 1);
                (kinds[i], kinds[j]) = (kinds[j], kinds[i]);
            }

            // Generate visibly distinct per-pin golden shear heights spread across [0.36..0.86]
            var heights = new float[pinCount];
            for (int i = 0; i < pinCount; i++)
            {
                float band = 0.36f + ((i + 0.5f) / pinCount) * 0.48f;
                float jitter = ((float)_rng.NextDouble() - 0.5f) * 0.08f;
                heights[i] = Math.Clamp(MathF.Round(band + jitter, 2), 0.34f, 0.86f);
            }
            for (int i = pinCount - 1; i > 0; i--)
            {
                int j = _rng.Next(i + 1);
                (heights[i], heights[j]) = (heights[j], heights[i]);
            }

            _pins = new ULockPin[pinCount];
            _bindingOrder = new int[pinCount];
            for (int i = 0; i < pinCount; i++)
            {
                _bindingOrder[i] = i;
                float tgt = heights[i];
                float spoolCatch = Math.Clamp(tgt * 0.56f, 0.20f, tgt - shearTol - 0.08f);
                float[] serrations = kinds[i] == ULockPinKind.Serrated
                    ? new[] { Math.Clamp(tgt * 0.42f, 0.16f, tgt - 0.14f), Math.Clamp(tgt * 0.72f, 0.24f, tgt - shearTol - 0.05f) }
                    : Array.Empty<float>();

                _pins[i] = new ULockPin
                {
                    Index = i,
                    Kind = kinds[i],
                    TargetShearHeight = tgt,
                    ShearTolerance = shearTol,
                    SpoolCatchHeight = spoolCatch,
                    SerrationHeights = serrations
                };
            }

            for (int i = pinCount - 1; i > 0; i--)
            {
                int j = _rng.Next(i + 1);
                (_bindingOrder[i], _bindingOrder[j]) = (_bindingOrder[j], _bindingOrder[i]);
            }

            int stdIdx = Array.FindIndex(_bindingOrder, idx => _pins[idx].Kind == ULockPinKind.Standard);
            if (stdIdx > 0)
                (_bindingOrder[0], _bindingOrder[stdIdx]) = (_bindingOrder[stdIdx], _bindingOrder[0]);
        }

        private float PickNextSweetCenter()
        {
            float span = _sweetCenterMax - _sweetCenterMin;
            if (span <= 0.001f)
                return _sweetCenterMin;
            float best = _sweetCenterMin + (float)_rng.NextDouble() * span;
            if (MathF.Abs(best - _sweetCenter) < span * 0.45f)
            {
                // Pick toward the opposite half of the gauge so the green zone sweeps continuously instead of stalling!
                bool goUpper = _sweetCenter < (_sweetCenterMin + _sweetCenterMax) * 0.5f;
                best = goUpper
                    ? (_sweetCenterMin + span * (0.65f + (float)_rng.NextDouble() * 0.35f))
                    : (_sweetCenterMin + span * ((float)_rng.NextDouble() * 0.35f));
            }
            return Math.Clamp(best, _sweetCenterMin, _sweetCenterMax);
        }

        private void UpdateMovingSweetBand(float dt)
        {
            _nextDriftRetargetTimer -= dt;
            float diff = _sweetTargetCenter - _sweetCenter;
            if (MathF.Abs(diff) < 0.008f && _nextDriftRetargetTimer > 0.12f)
                _nextDriftRetargetTimer = 0.08f + (float)_rng.NextDouble() * 0.10f;

            if (_nextDriftRetargetTimer <= 0f)
            {
                _sweetTargetCenter = PickNextSweetCenter();
                _nextDriftRetargetTimer = 0.70f + (float)_rng.NextDouble() * 0.85f;
                diff = _sweetTargetCenter - _sweetCenter;
            }

            float maxStep = _sweetDriftSpeed * dt;
            _sweetCenter += Math.Clamp(diff, -maxStep, maxStep);

            float wave = (MathF.Sin(ElapsedSeconds * 1.65f + _oscPhase1) * 0.026f +
                          MathF.Sin(ElapsedSeconds * 3.45f + _oscPhase2) * 0.016f) * (0.65f + LockStars * 0.25f);
            float effectiveCenter = Math.Clamp(_sweetCenter + wave, _sweetCenterMin, _sweetCenterMax);

            TensionBandMin = Math.Clamp(effectiveCenter - _sweetHalfWidth, DropTensionThreshold + 0.04f, OverloadThreshold - 0.12f);
            TensionBandMax = Math.Clamp(effectiveCenter + _sweetHalfWidth, TensionBandMin + 0.09f, OverloadThreshold - 0.02f);
            CounterRotationMin = DropTensionThreshold + 0.02f;
            CounterRotationMax = MathF.Max(CounterRotationMin + 0.11f, TensionBandMin + 0.04f);
        }

        private void SyncTensionBands()
        {
            TensionBandMin = Math.Clamp(_sweetCenter - _sweetHalfWidth, DropTensionThreshold + 0.04f, OverloadThreshold - 0.14f);
            TensionBandMax = Math.Clamp(_sweetCenter + _sweetHalfWidth, TensionBandMin + 0.10f, OverloadThreshold - 0.02f);
            CounterRotationMin = DropTensionThreshold + 0.02f;
            CounterRotationMax = MathF.Max(CounterRotationMin + 0.12f, TensionBandMin + 0.05f);
        }

        public ULockPin GetPin(int index) => _pins[index];

        public int GetCurrentBindingPinIndex()
        {
            for (int i = 0; i < _bindingOrder.Length; i++)
            {
                int pinIdx = _bindingOrder[i];
                if (_pins[pinIdx].State != ULockPinState.Set)
                    return pinIdx;
            }
            return -1;
        }

        public int SetPinCount
        {
            get
            {
                int c = 0;
                for (int i = 0; i < _pins.Length; i++)
                    if (_pins[i].State == ULockPinState.Set) c++;
                return c;
            }
        }

        public void SelectPin(int index)
        {
            if (IsUnlocked) return;
            int clamped = Math.Clamp(index, 0, _pins.Length - 1);
            if (clamped == SelectedPinIndex) return;
            SelectedPinIndex = clamped;
            _wasLiftingLastTick = false;
            _wasBindingWhenLiftStarted = false;
        }

        public void MovePick(int delta) => SelectPin(SelectedPinIndex + delta);

        public ULockEventKind Tick(float dt, float tensionInput, bool liftingPin)
        {
            if (dt <= 0f || IsUnlocked)
                return ULockEventKind.None;

            ElapsedSeconds += dt;
            UpdateMovingSweetBand(dt);

            if (_feedbackCooldown > 0f) _feedbackCooldown = MathF.Max(0f, _feedbackCooldown - dt);
            if (CounterRotationPulse > 0f) CounterRotationPulse = MathF.Max(0f, CounterRotationPulse - dt * 2.5f);
            if (NoisePulseIntensity > 0f) NoisePulseIntensity = MathF.Max(0f, NoisePulseIntensity - dt * 1.4f);
            if (CylinderRecoilKick > 0f) CylinderRecoilKick = MathF.Max(0f, CylinderRecoilKick - dt * 3.8f);

            // 1. Update torsion wrench tension (snappier response to track the faster moving green zone!)
            float tensionRate = tensionInput > 0.05f ? 0.78f : (tensionInput < -0.05f ? -0.92f : -0.44f);
            Tension = Math.Clamp(Tension + tensionRate * dt, 0f, 1f);

            // 2. Elevated overload stress buildup & slower passive recovery (bobby pins wear & snap much more easily!)
            if (Tension > OverloadThreshold)
            {
                float overRatio = (Tension - OverloadThreshold) / MathF.Max(0.05f, 1f - OverloadThreshold);
                PickStress += (1.15f + overRatio * 2.40f) * dt;
            }
            else if (!liftingPin)
            {
                PickStress = MathF.Max(0f, PickStress - 0.18f * dt);
            }

            // 3. Overset pin recovery (drops automatically after brief recoil OR immediately when easing tension!)
            ULockEventKind evt = ULockEventKind.None;
            if (HasAnyOversetPin)
            {
                if (Tension < DropTensionThreshold)
                {
                    RecoverAllOversetPins();
                    evt = ULockEventKind.OversetPinRecovered;
                    _lowTensionTimer = 0f;
                }
                else
                {
                    bool anyDroppedNow = false;
                    for (int i = 0; i < _pins.Length; i++)
                    {
                        var p = _pins[i];
                        if (p.State == ULockPinState.Overset && !(liftingPin && i == SelectedPinIndex))
                        {
                            p.OversetRecoveryTimer -= dt;
                            if (p.OversetRecoveryTimer <= 0f)
                            {
                                p.State = ULockPinState.Resting;
                                p.Height = 0f;
                                p.NextSerrationIndex = 0;
                                p.WasInSweetZone = false;
                                anyDroppedNow = true;
                            }
                        }
                    }
                    if (anyDroppedNow)
                    {
                        HasAnyOversetPin = AnyPinOverset();
                        IsInFalseSet = AnyPinInFalseSet();
                        if (evt == ULockEventKind.None) evt = ULockEventKind.OversetPinRecovered;
                    }
                }
            }
            else if (Tension < DropTensionThreshold)
            {
                if (SetPinCount > 0)
                {
                    _lowTensionTimer += dt;
                    if (_lowTensionTimer >= 0.45f)
                    {
                        _lowTensionTimer = 0f;
                        DropMostRecentSetPin();
                        evt = ULockEventKind.PinsDroppedLowTension;
                    }
                }
            }
            else
            {
                _lowTensionTimer = 0f;
            }

            // 4. RELEASE-TO-LOCK CHECK!
            //    When player releases LMB/Space after lifting the binding pin:
            //    - Inside golden shear window + valid tension => PIN LOCKED!
            //    - Above golden line => FAIL TOO HIGH (heavy crunch + recoil + stress + drops!)
            //    - Below golden line => FAIL TOO LOW (slip rattle + light stress + drops!)
            int activeBinding = GetCurrentBindingPinIndex();
            var sel = _pins[SelectedPinIndex];

            if (_wasLiftingLastTick && !liftingPin && _wasBindingWhenLiftStarted &&
                SelectedPinIndex == activeBinding &&
                sel.State != ULockPinState.Set && sel.State != ULockPinState.Overset)
            {
                bool validTension = sel.State == ULockPinState.FalseSet
                    ? (Tension >= CounterRotationMin && Tension <= CounterRotationMax + 0.06f)
                    : (Tension >= TensionBandMin && Tension <= TensionBandMax);

                if (validTension && sel.IsInShearWindow)
                {
                    _wasLiftingLastTick = false;
                    _wasBindingWhenLiftStarted = false;
                    return CompletePinSet(sel);
                }

                // Missed lock attempt on release! (either above OR below the golden shear line!)
                if (sel.Height > sel.TargetShearHeight + sel.ShearTolerance)
                {
                    evt = TriggerOversetFail(sel);
                }
                else if (sel.Height >= 0.14f && sel.State != ULockPinState.FalseSet)
                {
                    PickStress += 0.18f;
                    sel.Height = 0f;
                    sel.NextSerrationIndex = 0;
                    sel.WasInSweetZone = false;
                    CylinderRecoilKick = MathF.Max(CylinderRecoilKick, 0.35f);
                    evt = ULockEventKind.PinLockFailedTooLow;
                }
            }

            // 5. Gravity fallback for non-set, non-overset, non-lifted pins
            for (int i = 0; i < _pins.Length; i++)
            {
                var p = _pins[i];
                if (p.State == ULockPinState.Set || p.State == ULockPinState.Overset)
                    continue;
                if (liftingPin && i == SelectedPinIndex)
                    continue;

                float restTarget = p.State == ULockPinState.FalseSet ? p.SpoolCatchHeight : 0f;
                if (p.Height > restTarget)
                    p.Height = MathF.Max(restTarget, p.Height - 1.55f * dt);
                p.WasInSweetZone = false;
            }

            // 6. Handle lifting selected pin
            if (liftingPin && sel.State != ULockPinState.Set)
            {
                if (!_wasLiftingLastTick)
                    _wasBindingWhenLiftStarted = (SelectedPinIndex == activeBinding);

                if (sel.State == ULockPinState.Overset || HasAnyOversetPin)
                {
                    // Holding against a jammed overset pin rapidly spikes pick stress & shudders cylinder!
                    PickStress += 1.90f * dt;
                    CylinderRecoilKick = MathF.Max(CylinderRecoilKick, 0.55f);
                    if (_feedbackCooldown <= 0f)
                    {
                        _feedbackCooldown = 0.28f;
                        if (evt == ULockEventKind.None) evt = ULockEventKind.PinOversetJammed;
                    }
                }
                else if (SelectedPinIndex != activeBinding)
                {
                    // Non-binding pin feels springy (probing without penalty)
                    sel.Height = MathF.Min(0.38f, sel.Height + 1.10f * dt);
                    if (_feedbackCooldown <= 0f)
                    {
                        _feedbackCooldown = 0.28f;
                        if (evt == ULockEventKind.None) evt = ULockEventKind.PinFeltSpringy;
                    }
                }
                else
                {
                    evt = ProcessBindingPinLift(sel, dt, evt);
                }
            }
            else if (!liftingPin)
            {
                _wasBindingWhenLiftStarted = false;
            }

            _wasLiftingLastTick = liftingPin;

            // 7. Check pick breakage
            if (PickStress >= 1.0f)
            {
                TriggerPickBreak();
                return ULockEventKind.PickBrokenLoudSnap;
            }

            // 8. Core visual twist
            float targetCore = IsUnlocked
                ? 42f
                : (IsInFalseSet ? 11.5f + SetPinCount * 1.4f : SetPinCount * 1.8f);
            if (CounterRotationPulse > 0.05f)
                targetCore -= CounterRotationPulse * 5.5f;
            CoreRotationDeg += (targetCore - CoreRotationDeg) * Math.Clamp(dt * 12f, 0f, 1f);

            return evt;
        }

        private ULockEventKind ProcessBindingPinLift(ULockPin pin, float dt, ULockEventKind currentEvt)
        {
            float oversetCeiling = MathF.Min(1.04f, pin.TargetShearHeight + pin.ShearTolerance + 0.085f);

            // Spool FalseSet counter-rotation
            if (pin.State == ULockPinState.FalseSet)
            {
                if (Tension > CounterRotationMax)
                {
                    PickStress += (LockStars >= 3 ? 2.20f : 1.80f) * dt;
                    CounterRotationPulse = 0.35f;
                    return currentEvt == ULockEventKind.None ? ULockEventKind.PinFeltBinding : currentEvt;
                }

                if (Tension >= CounterRotationMin)
                {
                    CounterRotationPulse = 1.0f;
                    PickStress = MathF.Max(0f, PickStress - 0.08f * dt);
                    pin.Height = MathF.Min(1.06f, pin.Height + 0.25f * dt);

                    if (pin.Height >= oversetCeiling)
                        return TriggerOversetFail(pin);

                    if (pin.IsInShearWindow && !pin.WasInSweetZone)
                    {
                        pin.WasInSweetZone = true;
                        return ULockEventKind.PinEnteredSweetReleaseZone;
                    }

                    if (_feedbackCooldown <= 0f)
                    {
                        _feedbackCooldown = 0.22f;
                        return ULockEventKind.CounterRotationFeedback;
                    }
                    return currentEvt;
                }

                pin.Height = MathF.Min(pin.SpoolCatchHeight + 0.05f, pin.Height + 0.24f * dt);
                return currentEvt;
            }

            if (Tension < TensionBandMin)
            {
                // Forcing the binding pin while below the green tension band still strains the hairpin!
                if (Tension > DropTensionThreshold)
                    PickStress += 0.55f * dt;
                pin.Height = MathF.Min(0.75f, pin.Height + 0.52f * dt);
                if (_feedbackCooldown <= 0f)
                {
                    _feedbackCooldown = 0.30f;
                    return ULockEventKind.PinFeltSpringy;
                }
                return currentEvt;
            }

            if (Tension > TensionBandMax)
            {
                PickStress += 1.85f * dt;
                return currentEvt == ULockEventKind.None ? ULockEventKind.PinFeltBinding : currentEvt;
            }

            PickStress = MathF.Max(0f, PickStress - 0.08f * dt);
            float prevHeight = pin.Height;
            // Slower pin rise forces sustained hand-eye tracking against the faster drifting green tension zone!
            float liftSpeed = pin.Kind == ULockPinKind.Serrated
                ? 0.22f
                : (LockStars switch { 1 => 0.35f, 2 => 0.31f, 3 => 0.27f, _ => 0.24f });
            pin.Height = MathF.Min(1.06f, pin.Height + liftSpeed * dt);

            // Spool FalseSet catch
            if (pin.Kind == ULockPinKind.Spool && prevHeight < pin.SpoolCatchHeight && pin.Height >= pin.SpoolCatchHeight)
            {
                pin.Height = pin.SpoolCatchHeight;
                pin.State = ULockPinState.FalseSet;
                IsInFalseSet = true;
                return ULockEventKind.EnteredFalseSetSpool;
            }

            // Serrated fake click
            if (pin.Kind == ULockPinKind.Serrated && pin.NextSerrationIndex < pin.SerrationHeights.Length)
            {
                float sHeight = pin.SerrationHeights[pin.NextSerrationIndex];
                if (prevHeight < sHeight && pin.Height >= sHeight)
                {
                    pin.NextSerrationIndex++;
                    return ULockEventKind.FalseClickSerrated;
                }
            }

            // Pushing past golden shear window + margin while holding triggers unmistakable Overset crunch & recoil!
            if (pin.Height >= oversetCeiling)
                return TriggerOversetFail(pin);

            if (pin.IsInShearWindow && !pin.WasInSweetZone)
            {
                pin.WasInSweetZone = true;
                return ULockEventKind.PinEnteredSweetReleaseZone;
            }

            if (_feedbackCooldown <= 0f)
            {
                _feedbackCooldown = 0.25f;
                return ULockEventKind.PinFeltBinding;
            }
            return currentEvt;
        }

        private ULockEventKind TriggerOversetFail(ULockPin pin)
        {
            pin.State = ULockPinState.Overset;
            pin.Height = MathF.Min(1.04f, MathF.Max(pin.Height, pin.TargetShearHeight + pin.ShearTolerance + 0.08f));
            pin.WasInSweetZone = false;
            pin.OversetRecoveryTimer = 0.55f;
            HasAnyOversetPin = true;
            CylinderRecoilKick = 1.0f;
            PickStress += 0.34f;
            return ULockEventKind.PinOversetJammed;
        }

        private void RecoverAllOversetPins()
        {
            for (int i = 0; i < _pins.Length; i++)
            {
                if (_pins[i].State == ULockPinState.Overset)
                {
                    _pins[i].State = ULockPinState.Resting;
                    _pins[i].Height = 0f;
                    _pins[i].NextSerrationIndex = 0;
                    _pins[i].WasInSweetZone = false;
                    _pins[i].OversetRecoveryTimer = 0f;
                }
            }
            HasAnyOversetPin = false;
            IsInFalseSet = AnyPinInFalseSet();
        }

        private ULockEventKind CompletePinSet(ULockPin pin)
        {
            pin.Height = pin.TargetShearHeight;
            pin.State = ULockPinState.Set;
            pin.WasInSweetZone = false;
            IsInFalseSet = AnyPinInFalseSet();

            if (SetPinCount >= _pins.Length)
            {
                IsUnlocked = true;
                CoreRotationDeg = 42f;
                return ULockEventKind.UnlockedAll;
            }

            return ULockEventKind.PinSetSuccess;
        }

        private void DropMostRecentSetPin()
        {
            for (int i = _bindingOrder.Length - 1; i >= 0; i--)
            {
                var p = _pins[_bindingOrder[i]];
                if (p.State != ULockPinState.Resting)
                {
                    p.State = ULockPinState.Resting;
                    p.Height = 0f;
                    p.NextSerrationIndex = 0;
                    p.WasInSweetZone = false;
                    IsInFalseSet = AnyPinInFalseSet();
                    HasAnyOversetPin = AnyPinOverset();
                    return;
                }
            }
        }

        private void TriggerPickBreak()
        {
            PicksBrokenCount++;
            PickStress = 0f;
            Tension = 0f;
            NoisePulseIntensity = 1.0f;
            CylinderRecoilKick = 1.0f;
            int dropLimit = LockStars >= 4 ? _pins.Length : 2;
            int dropped = 0;
            for (int i = _bindingOrder.Length - 1; i >= 0 && dropped < dropLimit; i--)
            {
                var p = _pins[_bindingOrder[i]];
                if (p.State != ULockPinState.Resting || p.Height > 0.1f)
                {
                    p.State = ULockPinState.Resting;
                    p.Height = 0f;
                    p.NextSerrationIndex = 0;
                    p.WasInSweetZone = false;
                    dropped++;
                }
            }
            IsInFalseSet = AnyPinInFalseSet();
            HasAnyOversetPin = AnyPinOverset();
        }

        private bool AnyPinInFalseSet()
        {
            for (int i = 0; i < _pins.Length; i++)
                if (_pins[i].State == ULockPinState.FalseSet) return true;
            return false;
        }

        private bool AnyPinOverset()
        {
            for (int i = 0; i < _pins.Length; i++)
                if (_pins[i].State == ULockPinState.Overset) return true;
            return false;
        }
    }
}
