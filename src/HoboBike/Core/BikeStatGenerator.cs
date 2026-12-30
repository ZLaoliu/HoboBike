using System;

namespace HoboBike.Core
{
    public static class BikeStatGenerator
    {
        private static readonly uint[] RustyPaints =
        {
            0x6E4C3AFF, // 锈褐
            0x5E5B55FF, // 灰旧
            0x4A554BFF, // 暗苔绿
            0x664038FF  // 暗铁红
        };

        private static readonly uint[] StreetPaints =
        {
            0x2E5C8AFF, // 哑光蓝
            0x2E6E54FF, // 街头绿
            0x8F3434FF, // 砖红
            0x47525EFF  // 钢灰
        };

        private static readonly uint[] SportPaints =
        {
            0xD99B1EFF, // 亮黄
            0xD45A1EFF, // 亮橙
            0x1F4985FF, // 藏青
            0x1D7A72FF  // 竞速青
        };

        private static readonly uint[] LuxuryPaints =
        {
            0x1C1E24FF, // 金属碳黑
            0x9C1C26FF, // 碳纤红
            0xC9A85CFF, // 香槟金
            0xE6E9F0FF  // 珍珠白
        };

        private static readonly uint[] LaunderedPaints =
        {
            0x2D88B8FF, // 清新天蓝
            0x369464FF, // 翡翠绿
            0xD9822BFF, // 琥珀橙
            0x7E57C2FF, // 街头紫
            0xD4B148FF, // 鎏金黄
            0xE2E6ECFF  // 亮银白
        };

        public static BikeQualityTier RollQualityTier(Random rng, bool preferLuxurySpot = false)
        {
            int roll = rng.Next(100);
            if (preferLuxurySpot)
            {
                if (roll < 15) return BikeQualityTier.Rusty;
                if (roll < 40) return BikeQualityTier.Street;
                if (roll < 75) return BikeQualityTier.Sport;
                return BikeQualityTier.Luxury;
            }

            if (roll < 35) return BikeQualityTier.Rusty;
            if (roll < 70) return BikeQualityTier.Street;
            if (roll < 90) return BikeQualityTier.Sport;
            return BikeQualityTier.Luxury;
        }

        /// <summary>
        /// Generates a bicycle with wide, rewarding tier performance separation, elevated buy/sell crowns,
        /// RANDOM lock type (50/50 Intelligence Dial Lock vs Hand-Eye Coordination U-Lock on EVERY tier!),
        /// and lock difficulty (1★..4★) directly driven by the bike's actual rolled performance score!
        /// </summary>
        public static BikeStats Generate(int seed, BikeQualityTier? forcedTier = null, bool preferLuxurySpot = false)
        {
            var rng = new Random(seed);
            var tier = forcedTier ?? RollQualityTier(rng, preferLuxurySpot);

            float speedNorm = NextFloat(rng);
            float accelNorm = NextFloat(rng);
            float staminaNorm = NextFloat(rng);
            float durNorm = NextFloat(rng);

            (float minSpd, float maxSpd,
             float minAcc, float maxAcc,
             float minStm, float maxStm,
             float minDur, float maxDur,
             int minVal, int maxVal,
             BikeModelArchetype model,
             uint[] palette) = tier switch
            {
                BikeQualityTier.Rusty => (
                    1.35f, 1.60f,
                    0.72f, 0.90f,
                    0.65f, 0.80f,
                    55f, 80f,
                    115, 200,
                    BikeModelArchetype.Normal,
                    RustyPaints),
                BikeQualityTier.Street => (
                    1.75f, 2.15f,
                    1.00f, 1.28f,
                    0.88f, 1.08f,
                    90f, 125f,
                    240, 415,
                    BikeModelArchetype.Normal,
                    StreetPaints),
                BikeQualityTier.Sport => (
                    2.35f, 2.85f,
                    1.38f, 1.72f,
                    1.15f, 1.42f,
                    135f, 180f,
                    475, 775,
                    BikeModelArchetype.Luxury,
                    SportPaints),
                _ => (
                    3.05f, 3.65f,
                    1.85f, 2.30f,
                    1.55f, 1.95f,
                    190f, 250f,
                    900, 1450,
                    BikeModelArchetype.Luxury,
                    LuxuryPaints)
            };

            float topSpeed = MathF.Round(Lerp(minSpd, maxSpd, speedNorm), 2);
            float accel = MathF.Round(Lerp(minAcc, maxAcc, accelNorm), 2);
            float staminaEff = MathF.Round(Lerp(minStm, maxStm, staminaNorm), 2);
            float rolledDur = MathF.Round(Lerp(minDur, maxDur, durNorm), 0);

            // Value correlates strongly with the rolled stat quality + slight market variance
            float compositeInTier = (speedNorm * 0.35f) + (accelNorm * 0.25f) + (staminaNorm * 0.20f) + (durNorm * 0.20f);
            float valJitter = (NextFloat(rng) - 0.5f) * 0.12f;
            float valNorm = Math.Clamp(compositeInTier + valJitter, 0f, 1f);
            int value = RoundToNearest5(Lerp(minVal, maxVal, valNorm));
            value = Math.Clamp(value, minVal, maxVal);

            // Global performance score across ALL tiers [0..1] drives lock difficulty directly!
            float gSpeed = Math.Clamp((topSpeed - 1.35f) / (3.65f - 1.35f), 0f, 1f);
            float gAccel = Math.Clamp((accel - 0.72f) / (2.30f - 0.72f), 0f, 1f);
            float gStam = Math.Clamp((staminaEff - 0.65f) / (1.95f - 0.65f), 0f, 1f);
            float gDur = Math.Clamp((rolledDur - 55f) / (250f - 55f), 0f, 1f);
            float globalPerf = gSpeed * 0.38f + gAccel * 0.26f + gStam * 0.18f + gDur * 0.18f;

            // Random lock type (50/50 ChainDial vs HeavyULock on EVERY tier!)
            BikeLockKind lockKind = rng.Next(2) == 0 ? BikeLockKind.ChainDial : BikeLockKind.HeavyULock;

            // Stat-driven difficulty (1★..4★) with organic ±0.10 randomness so high-stat bikes carry harder locks!
            float diffScore = Math.Clamp(globalPerf + (NextFloat(rng) - 0.5f) * 0.20f, 0f, 1f);
            int stars = diffScore < 0.26f ? 1 : (diffScore < 0.52f ? 2 : (diffScore < 0.77f ? 3 : 4));

            uint paint = palette[rng.Next(palette.Length)];

            return new BikeStats
            {
                Quality = tier,
                ModelArchetype = model,
                LockKind = lockKind,
                LockStars = stars,
                TopSpeedMultiplier = topSpeed,
                AccelerationAndClimb = accel,
                StaminaEfficiency = staminaEff,
                MaxDurability = rolledDur,
                AppraisedValue = value,
                DefaultPaintRgba = paint
            };
        }

        public static uint PickLaunderedPaint(uint currentPaintRgba, int seed)
        {
            var rng = new Random(seed);
            int start = rng.Next(LaunderedPaints.Length);
            for (int i = 0; i < LaunderedPaints.Length; i++)
            {
                uint candidate = LaunderedPaints[(start + i) % LaunderedPaints.Length];
                if (candidate != currentPaintRgba)
                    return candidate;
            }
            return LaunderedPaints[0];
        }

        private static float NextFloat(Random rng) => (float)rng.NextDouble();
        private static float Lerp(float a, float b, float t) => a + (b - a) * t;
        private static int RoundToNearest5(float v) => (int)(MathF.Round(v / 5f) * 5f);
    }
}
