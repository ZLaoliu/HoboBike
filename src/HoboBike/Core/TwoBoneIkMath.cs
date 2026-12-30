using System;

namespace HoboBike.Core
{
    public readonly struct TwoBoneIkResult
    {
        public Vec3 RootPos { get; init; }
        public Vec3 MidPos { get; init; }
        public Vec3 EndPos { get; init; }
        public bool WasClamped { get; init; }
    }

    /// <summary>
    /// Pure 3D analytical 2-bone IK solver using Law of Cosines + pole vector plane projection.
    /// Zero Unity dependency, deterministic, NaN-free across all 360 deg pedal cycles and steering angles.
    /// </summary>
    public static class TwoBoneIkMath
    {
        public static TwoBoneIkResult Solve(
            Vec3 rootPos,
            Vec3 targetPos,
            Vec3 polePos,
            float upperLen,
            float lowerLen,
            float maxStretchRatio = 0.996f)
        {
            upperLen = MathF.Max(0.01f, upperLen);
            lowerLen = MathF.Max(0.01f, lowerLen);
            float maxReach = (upperLen + lowerLen) * Math.Clamp(maxStretchRatio, 0.85f, 0.9995f);
            float minReach = MathF.Max(0.02f, MathF.Abs(upperLen - lowerLen) + 0.015f);

            Vec3 toTarget = targetPos - rootPos;
            float rawDist = toTarget.Magnitude;

            Vec3 dir;
            if (rawDist < 1e-5f)
            {
                dir = new Vec3(0f, -1f, 0f);
                rawDist = minReach;
            }
            else
            {
                dir = new Vec3(toTarget.X / rawDist, toTarget.Y / rawDist, toTarget.Z / rawDist);
            }

            bool clamped = rawDist > maxReach || rawDist < minReach;
            float dist = Math.Clamp(rawDist, minReach, maxReach);
            Vec3 endPos = rootPos + dir * dist;

            // Project pole direction onto plane perpendicular to root->target axis
            Vec3 toPole = polePos - rootPos;
            float poleAlongDir = Vec3.Dot(toPole, dir);
            Vec3 bendVec = toPole - dir * poleAlongDir;
            float bendMag = bendVec.Magnitude;

            Vec3 bendDir;
            if (bendMag < 1e-4f)
            {
                // Fallback perpendicular axis when pole is collinear with root->target
                Vec3 fallbackRef = MathF.Abs(dir.Y) < 0.9f ? new Vec3(0f, 1f, 0f) : new Vec3(1f, 0f, 0f);
                bendDir = Cross(dir, fallbackRef).Normalized();
            }
            else
            {
                bendDir = new Vec3(bendVec.X / bendMag, bendVec.Y / bendMag, bendVec.Z / bendMag);
            }

            // Law of Cosines: upperLen^2 + dist^2 - 2 * upperLen * dist * cos(alpha) = lowerLen^2
            float cosAlpha = (upperLen * upperLen + dist * dist - lowerLen * lowerLen) / (2f * upperLen * dist);
            cosAlpha = Math.Clamp(cosAlpha, -1f, 1f);
            float sinAlpha = MathF.Sqrt(MathF.Max(0f, 1f - cosAlpha * cosAlpha));

            float along = upperLen * cosAlpha;
            float perp = upperLen * sinAlpha;
            Vec3 midPos = rootPos + dir * along + bendDir * perp;

            return new TwoBoneIkResult
            {
                RootPos = rootPos,
                MidPos = midPos,
                EndPos = endPos,
                WasClamped = clamped
            };
        }

        /// <summary>
        /// Natural cyclist ankle pitch oscillation during pedaling (heel drops slightly at top of stroke,
        /// toes point gently down through bottom dead center).
        /// </summary>
        public static float ComputePedalAnklePitchDegrees(float pedalPhaseRadians)
        {
            return -6f + MathF.Sin(pedalPhaseRadians - 0.6f) * 11f;
        }

        public static Vec3 Cross(Vec3 a, Vec3 b) => new(
            a.Y * b.Z - a.Z * b.Y,
            a.Z * b.X - a.X * b.Z,
            a.X * b.Y - a.Y * b.X);
    }
}
