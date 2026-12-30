using System;

namespace HoboBike.Core
{
    /// <summary>
    /// First-person bicycle free-look model with smooth progressive edge resistance (no abrupt hard-wall feel):
    /// - Horizontal relative yaw: [-142 deg, +142 deg] (can inspect rear-left & rear-right shoulders)
    ///   with a 30 deg progressive resistance buffer near each extreme.
    /// - Vertical pitch: [-82 deg (up to sky, never flips behind), +78 deg (down to chest, legs & pedals)]
    ///   with a 16 deg progressive resistance buffer near each extreme.
    /// - Turning back inward (away from a limit) ALWAYS has 0 resistance (1.0x responsiveness).
    /// - RelativeYawDeg is stored relative to the bicycle's heading so A/D bike yaw delta automatically
    ///   turns the rider's world camera seamlessly with the handlebars.
    /// </summary>
    public sealed class FreeLookResistanceModel
    {
        public const float DefaultMaxYawDeg = 142f;
        public const float DefaultYawResistanceZoneDeg = 30f;

        // Unity Euler X convention: negative pitch looks UP toward sky, positive pitch looks DOWN toward chest/pedals
        public const float DefaultMinPitchUpDeg = -82f;
        public const float DefaultMaxPitchDownDeg = 78f;
        public const float DefaultPitchResistanceZoneDeg = 16f;

        public float MaxYawDeg { get; }
        public float YawResistanceZoneDeg { get; }
        public float MinPitchUpDeg { get; }
        public float MaxPitchDownDeg { get; }
        public float PitchResistanceZoneDeg { get; }

        public float RelativeYawDeg { get; private set; }
        public float PitchDeg { get; private set; }

        public FreeLookResistanceModel(
            float maxYawDeg = DefaultMaxYawDeg,
            float yawResistanceZoneDeg = DefaultYawResistanceZoneDeg,
            float minPitchUpDeg = DefaultMinPitchUpDeg,
            float maxPitchDownDeg = DefaultMaxPitchDownDeg,
            float pitchResistanceZoneDeg = DefaultPitchResistanceZoneDeg)
        {
            MaxYawDeg = MathF.Max(20f, maxYawDeg);
            YawResistanceZoneDeg = Math.Clamp(yawResistanceZoneDeg, 1f, MaxYawDeg * 0.5f);
            MinPitchUpDeg = Math.Clamp(minPitchUpDeg, -89f, -10f);
            MaxPitchDownDeg = Math.Clamp(maxPitchDownDeg, 10f, 89f);
            PitchResistanceZoneDeg = Math.Clamp(pitchResistanceZoneDeg, 1f, 35f);
        }

        public void Reset(float initialRelativeYawDeg = 0f, float initialPitchDeg = 6f)
        {
            RelativeYawDeg = Math.Clamp(initialRelativeYawDeg, -MaxYawDeg, MaxYawDeg);
            PitchDeg = Math.Clamp(initialPitchDeg, MinPitchUpDeg, MaxPitchDownDeg);
        }

        /// <summary>
        /// Applies mouse look deltas (in degrees) with progressive resistance as the view nears limits.
        /// deltaYawDeg > 0 looks right; deltaPitchDeg > 0 looks down toward chest/pedals, < 0 looks up toward sky.
        /// </summary>
        public void ApplyMouseDelta(float deltaYawDeg, float deltaPitchDeg)
        {
            if (!float.IsFinite(deltaYawDeg)) deltaYawDeg = 0f;
            if (!float.IsFinite(deltaPitchDeg)) deltaPitchDeg = 0f;

            RelativeYawDeg = StepWithProgressiveResistance(
                RelativeYawDeg, deltaYawDeg, -MaxYawDeg, MaxYawDeg, YawResistanceZoneDeg);

            PitchDeg = StepWithProgressiveResistance(
                PitchDeg, deltaPitchDeg, MinPitchUpDeg, MaxPitchDownDeg, PitchResistanceZoneDeg);
        }

        /// <summary>
        /// Computes the rider's world-space camera yaw by combining the bicycle's current heading
        /// with the head's relative free-look yaw (so A/D bike turns automatically carry the view).
        /// </summary>
        public float ComputeWorldCameraYaw(float bikeHeadingYawDeg)
        {
            float yaw = (bikeHeadingYawDeg + RelativeYawDeg) % 360f;
            return yaw < 0f ? yaw + 360f : yaw;
        }

        /// <summary>
        /// Evaluates instantaneous resistance multiplier [0..1] for pushing in the direction of deltaSign.
        /// Exposed for unit testing and smooth feel inspection.
        /// </summary>
        public static float ComputeResistanceScale(float current, float deltaSign, float minLimit, float maxLimit, float bufferDeg)
        {
            if (bufferDeg <= 0.001f || MathF.Abs(deltaSign) < 1e-6f)
                return 1f;

            if (deltaSign > 0f)
            {
                float distToMax = maxLimit - current;
                if (distToMax >= bufferDeg) return 1f;
                if (distToMax <= 0f) return 0f;
                float t = distToMax / bufferDeg;
                // Smooth quadratic ramp: 1.0 at buffer entry -> progressively heavier -> 0.0 at limit
                return t * t;
            }
            else
            {
                float distToMin = current - minLimit;
                if (distToMin >= bufferDeg) return 1f;
                if (distToMin <= 0f) return 0f;
                float t = distToMin / bufferDeg;
                return t * t;
            }
        }

        private static float StepWithProgressiveResistance(
            float current,
            float delta,
            float minLimit,
            float maxLimit,
            float bufferDeg)
        {
            if (MathF.Abs(delta) < 1e-6f)
                return Math.Clamp(current, minLimit, maxLimit);

            // Sub-step large rapid mouse flicks so progressive resistance remains smooth and never punches abruptly to the wall
            int steps = Math.Clamp((int)MathF.Ceiling(MathF.Abs(delta) / 2.5f), 1, 32);
            float subDelta = delta / steps;
            float sign = MathF.Sign(subDelta);

            float val = current;
            for (int i = 0; i < steps; i++)
            {
                float scale = ComputeResistanceScale(val, sign, minLimit, maxLimit, bufferDeg);
                val = Math.Clamp(val + subDelta * scale, minLimit, maxLimit);
            }
            return val;
        }
    }
}
