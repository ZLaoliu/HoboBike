using System;

namespace HoboBike.Core
{
    public readonly struct BikeControlInput
    {
        public float Throttle { get; init; } // -1..+1 (W/S)
        public float Steer { get; init; }    // -1..+1 (A/D)
        public bool Sprint { get; init; }    // Shift
        public bool Brake { get; init; }     // Space
    }

    public readonly struct BikeKinematicsState
    {
        public float SpeedMps { get; init; }
        public float YawDegrees { get; init; }
        public float SteerAngleDegrees { get; init; }
        public float LeanRollDegrees { get; init; }
        public float PitchDiveDegrees { get; init; }
        public float PedalPhaseRadians { get; init; }
        public float WheelSpinRadians { get; init; }
        public bool IsActivelyPedaling { get; init; }
        public bool IsSprintingActive { get; init; }
    }

    public readonly struct BikeStepOutput
    {
        public BikeKinematicsState NextState { get; init; }
        public float StaminaConsumed { get; init; }
        public float ForwardDisplacement { get; init; }
        public float YawDeltaDegrees { get; init; }
        public bool IsLimpBrokenChain { get; init; }
    }

    public readonly struct BikeCrashResult
    {
        public bool IsCrash { get; init; }
        public float DurabilityLoss { get; init; }
        public bool TriggerKnockOff { get; init; }
        public float HealthDamage { get; init; }
        public float MoraleLoss { get; init; }
    }

    /// <summary>
    /// Grounded light-hardcore bicycle kinematics:
    /// - Cruising consumes very little stamina (scaled by StaminaEfficiency)
    /// - Shift sprint gives +35% burst speed at elevated stamina drain (auto-drops if stamina depleted)
    /// - Uphill slopes slow climb & cost slightly more effort; downhill coasts faster naturally
    /// - Carry weight > 70% gently slows acceleration (-10% to -25%)
    /// - Broken chain (durability <= 0) limits bike to slow limp/push speed (~2.2 m/s)
    /// </summary>
    public static class BikeKinematicsModel
    {
        public const float LimpBrokenSpeedMps = 2.2f;
        public const float ReverseMaxSpeedMps = 1.8f;
        // 0.33m standard 26-28" wheel radius * 1.30 world scale (matches GlbModelLoader.BikeWorldScale 1:1)
        public const float WheelRadiusMeters = 0.429f;

        public static BikeStepOutput Step(
            BikeKinematicsState state,
            BikeControlInput input,
            BikeStats stats,
            float durability,
            float carryWeightRatio,
            float slopeDegrees,
            float currentStamina,
            float dt,
            BikeTuningConfig cfg,
            bool isAirborne = false)
        {
            if (dt <= 0f)
            {
                return new BikeStepOutput
                {
                    NextState = state,
                    StaminaConsumed = 0f,
                    ForwardDisplacement = 0f,
                    IsLimpBrokenChain = durability <= 0.01f
                };
            }

            bool isBroken = durability <= 0.01f;
            float baseTopSpeed = cfg.BaseWalkSpeedMps * stats.TopSpeedMultiplier * cfg.GlobalSpeedScale;
            bool wantsForward = input.Throttle > 0.05f;
            bool canSprint = !isBroken && input.Sprint && wantsForward && !input.Brake && currentStamina > 1.0f;

            float maxSpeed = isBroken
                ? LimpBrokenSpeedMps
                : (canSprint ? baseTopSpeed * cfg.SprintBoostMultiplier : baseTopSpeed);

            // Carry weight > 70% gently lowers acceleration (-10% to -25%)
            float weightFactor = 1.0f;
            if (carryWeightRatio > 0.70f)
            {
                float over = Math.Clamp((carryWeightRatio - 0.70f) / 0.45f, 0f, 1f);
                weightFactor = 1.0f - (0.10f + over * 0.15f);
            }

            // Slope physics: positive slopeDegrees = uphill, negative = downhill
            float clampedSlope = Math.Clamp(slopeDegrees, -30f, 30f);
            float slopeRad = clampedSlope * (MathF.PI / 180f);
            float slopeAccel = -MathF.Sin(slopeRad) * 9.2f; // natural downhill coast, uphill resistance

            // Uphill also trims attainable top speed slightly (stronger AccelerationAndClimb resists steep slopes better)
            if (clampedSlope > 2f)
            {
                float climbPenalty = Math.Clamp((clampedSlope - 2f) / 28f, 0f, 0.48f) / MathF.Max(0.75f, stats.AccelerationAndClimb);
                maxSpeed *= Math.Clamp(1f - climbPenalty, 0.48f, 1f);
            }

            float speed = state.SpeedMps;
            // Realistic bicycle startup & gentle progressive pedal acceleration:
            // pushing off from standstill starts heavy (0.52x) and ramps smoothly to full torque by 3.5 m/s!
            float startupFactor = 0.52f + 0.48f * Math.Clamp(MathF.Abs(speed) / 3.5f, 0f, 1f);
            float driveAccel = 2.35f * stats.AccelerationAndClimb * weightFactor * startupFactor;
            if (canSprint) driveAccel *= 1.35f;
            if (isBroken) driveAccel *= 0.42f;

            if (isAirborne)
            {
                // Airborne jump flight: preserve takeoff horizontal momentum with minimal air drag!
                float airDrag = 0.08f + 0.012f * speed * MathF.Abs(speed);
                if (MathF.Abs(speed) <= airDrag * dt)
                    speed = 0f;
                else
                    speed -= MathF.Sign(speed) * airDrag * dt;
            }
            else if (input.Brake)
            {
                float brakeDecel = 14.5f;
                if (MathF.Abs(speed) <= brakeDecel * dt)
                    speed = 0f;
                else
                    speed -= MathF.Sign(speed) * brakeDecel * dt;
            }
            else if (wantsForward)
            {
                float downhillBonusCap = clampedSlope < -3f ? MathF.Min(4.0f, -clampedSlope * 0.18f) : 0f;
                float effectiveCap = maxSpeed + downhillBonusCap;
                if (speed <= effectiveCap)
                {
                    speed = MathF.Min(effectiveCap, speed + (driveAccel * input.Throttle + slopeAccel) * dt);
                }
                else
                {
                    speed = MathF.Max(effectiveCap, speed - 3.5f * dt);
                }
            }
            else if (input.Throttle < -0.05f)
            {
                if (speed > 0.3f)
                {
                    // Gentle rear brake when pressing S while rolling forward
                    speed = MathF.Max(0f, speed - 8.5f * dt);
                }
                else
                {
                    // Back-foot push reverse
                    speed = MathF.Max(-ReverseMaxSpeedMps, speed + input.Throttle * 2.2f * dt);
                }
            }
            else
            {
                // Coasting: realistic low bicycle rolling resistance + aerodynamic drag + slope gravity.
                // Real parked/stopped bikes have static bearing+tire friction (~3.5 deg grade) so flat streets NEVER creep!
                float drag = 0.42f + 0.032f * speed * MathF.Abs(speed);
                float effectiveSlopeAccel = (MathF.Abs(speed) < 0.12f && MathF.Abs(clampedSlope) < 3.5f) ? 0f : slopeAccel;
                float netAccel = effectiveSlopeAccel - MathF.Sign(speed) * drag;
                if (MathF.Abs(speed) < 0.08f && MathF.Abs(effectiveSlopeAccel) < 0.56f)
                {
                    speed = 0f;
                }
                else
                {
                    float nextSpeed = speed + netAccel * dt;
                    if (MathF.Sign(nextSpeed) != MathF.Sign(speed) && MathF.Abs(effectiveSlopeAccel) < 0.56f)
                        speed = 0f;
                    else
                        speed = Math.Clamp(nextSpeed, -ReverseMaxSpeedMps, baseTopSpeed * 1.45f);
                }
            }

            // Steering: responsive at low speed, smooth & stable at high speed; severely damped mid-air!
            float speedAbs = MathF.Abs(speed);
            float maxSteerDeg = Math.Clamp(34f - speedAbs * 1.05f, 11f, 34f);
            float targetSteer = Math.Clamp(input.Steer, -1f, 1f) * maxSteerDeg;
            float steerAngle = Lerp(state.SteerAngleDegrees, targetSteer, Math.Clamp(dt * 11f, 0f, 1f));

            float yawDelta = 0f;
            if (speedAbs > 0.15f)
            {
                float dirSign = speed >= 0f ? 1f : -1f;
                float turnRateDegPerSec = (steerAngle / 34f) * (105f + MathF.Min(speedAbs, 14f) * 3.8f);
                float speedScale = Math.Clamp(speedAbs / 1.8f, 0.25f, 1f);
                float airSteerScale = isAirborne ? 0.15f : 1.0f;
                yawDelta = turnRateDegPerSec * speedScale * airSteerScale * dirSign * dt;
            }
            float yaw = WrapAngle360(state.YawDegrees + yawDelta);

            // Subtle visual corner lean (±3.5 deg max to avoid first-person motion sickness) and brake dive pitch
            float targetLean = Math.Clamp(-(steerAngle / 34f) * Math.Clamp(speedAbs / 8f, 0f, 1f) * 3.5f, -3.5f, 3.5f);
            float leanRoll = Lerp(state.LeanRollDegrees, targetLean, Math.Clamp(dt * 8f, 0f, 1f));

            float targetPitch = (!isAirborne && input.Brake && speed > 2.5f) ? Math.Clamp(speed * 0.45f, 0f, 4.0f) : 0f;
            float pitchDive = Lerp(state.PitchDiveDegrees, targetPitch, Math.Clamp(dt * 10f, 0f, 1f));

            // Physical wheel spin omega = v / R (wheels continue free-spinning smoothly in mid-air!)
            float wheelSpin = (state.WheelSpinRadians + (speed * dt / WheelRadiusMeters)) % (MathF.PI * 2f);
            if (wheelSpin < 0f) wheelSpin += MathF.PI * 2f;

            // Pedal crank phase advances ONLY while actively pedaling forward on the ground!
            float pedalPhase = state.PedalPhaseRadians;
            bool isActivelyPedaling = !isAirborne && wantsForward && !input.Brake && speed > 0.15f;
            if (isActivelyPedaling)
            {
                float speedCadence = Math.Clamp(speed * 0.85f, 3.8f, canSprint ? 11.2f : 8.2f);
                pedalPhase = (pedalPhase + speedCadence * dt) % (MathF.PI * 2f);
            }

            // Stamina consumption (only while actively pedaling forward on the ground)
            float staminaConsumed = 0f;
            if (!isAirborne && wantsForward && !input.Brake && !isBroken)
            {
                float eff = MathF.Max(0.55f, stats.StaminaEfficiency);
                float uphillStaminaBoost = clampedSlope > 3f ? 1f + (clampedSlope - 3f) * 0.025f : 1f;
                if (canSprint)
                {
                    staminaConsumed = cfg.BaseRunStaminaPerSec * cfg.SprintStaminaMultiplier * uphillStaminaBoost * (1f / MathF.Sqrt(eff)) * dt;
                }
                else
                {
                    staminaConsumed = cfg.BaseRunStaminaPerSec * cfg.CruiseStaminaFraction * uphillStaminaBoost * (1f / eff) * dt;
                }
            }

            return new BikeStepOutput
            {
                NextState = new BikeKinematicsState
                {
                    SpeedMps = speed,
                    YawDegrees = yaw,
                    SteerAngleDegrees = steerAngle,
                    LeanRollDegrees = leanRoll,
                    PitchDiveDegrees = pitchDive,
                    PedalPhaseRadians = pedalPhase,
                    WheelSpinRadians = wheelSpin,
                    IsActivelyPedaling = isActivelyPedaling,
                    IsSprintingActive = canSprint
                },
                StaminaConsumed = staminaConsumed,
                ForwardDisplacement = speed * dt,
                YawDeltaDegrees = yawDelta,
                IsLimpBrokenChain = isBroken
            };
        }

        public static BikeCrashResult EvaluateCrash(float impactSpeedMps)
        {
            if (impactSpeedMps < 4.5f)
                return default;

            if (impactSpeedMps < 8.5f)
            {
                // Light scrape / low-speed bump: durability chip, rider stays on bike
                float t = (impactSpeedMps - 4.5f) / 4.0f;
                return new BikeCrashResult
                {
                    IsCrash = true,
                    DurabilityLoss = MathF.Round(3f + t * 5f, 1),
                    TriggerKnockOff = false,
                    HealthDamage = 0f,
                    MoraleLoss = 0f
                };
            }

            // High-speed frontal crash: heavy durability damage + knock-off + stun + minor injury
            float sev = Math.Clamp((impactSpeedMps - 8.5f) / 7.0f, 0f, 1f);
            return new BikeCrashResult
            {
                IsCrash = true,
                DurabilityLoss = MathF.Round(12f + sev * 13f, 1),
                TriggerKnockOff = true,
                HealthDamage = MathF.Round(6f + sev * 12f, 1),
                MoraleLoss = MathF.Round(4f + sev * 8f, 1)
            };
        }

        private static float Lerp(float a, float b, float t) => a + (b - a) * t;
        private static float WrapAngle360(float deg) => ((deg % 360f) + 360f) % 360f;
    }
}
