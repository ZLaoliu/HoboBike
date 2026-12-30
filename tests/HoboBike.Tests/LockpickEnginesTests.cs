using System;
using HoboBike.Core;
using Xunit;

namespace HoboBike.Tests
{
    public sealed class LockpickEnginesTests
    {
        [Fact]
        public void DialLock_All4Tiers_AreMathematicallyInvertibleAndAlwaysSolvableAcross200Seeds()
        {
            bool sawNonAdjacent2StarPair = false;
            bool saw3RingTriad = false;
            bool saw4RingCrossCoupled = false;

            for (int stars = 1; stars <= 4; stars++)
            {
                for (int seed = 100; seed < 150; seed++)
                {
                    var eng = new DialLockEngine(lockStars: stars, seed: seed * 17 + stars * 131);
                    Assert.Equal(4, eng.RingCount);
                    Assert.False(eng.IsUnlocked);

                    // Mathematical solvability proof: |det(M)| == 1 (unimodular over Z_24 -> ALWAYS solvable from ANY state!)
                    int det = eng.ComputeCouplingDeterminant();
                    Assert.Equal(1, Math.Abs(det));

                    // Verify coupling richness across random permutations
                    if (stars == 2 && (eng.GetCouplingDelta(0, 2) != 0 || eng.GetCouplingDelta(0, 3) != 0))
                        sawNonAdjacent2StarPair = true;
                    if (stars == 3)
                    {
                        for (int r = 0; r < 4; r++)
                        {
                            int affected = 0;
                            for (int c = 0; c < 4; c++) if (eng.GetCouplingDelta(r, c) != 0) affected++;
                            if (affected >= 3) saw3RingTriad = true;
                        }
                    }
                    if (stars == 4)
                    {
                        int multi = 0;
                        for (int r = 0; r < 4; r++)
                        {
                            int affected = 0;
                            for (int c = 0; c < 4; c++) if (eng.GetCouplingDelta(r, c) != 0) affected++;
                            if (affected >= 2) multi++;
                        }
                        if (multi == 4) saw4RingCrossCoupled = true;
                    }

                    // Solve using exact closed-form modular solution and confirm all 4 probes seat simultaneously!
                    int[] turns = eng.ComputeExactSolutionMod24();
                    Assert.Equal(4, turns.Length);
                    for (int r = 0; r < 4; r++)
                    {
                        eng.SelectRing(r);
                        for (int step = 0; step < turns[r]; step++)
                            eng.RotateActiveRing(+1);
                    }

                    Assert.True(eng.AreAllFourAligned());
                    for (int r = 0; r < 4; r++)
                        Assert.Equal(1.0f, eng.GetProbeDrop(r));

                    Assert.Equal(DialClickTone.UnlockedAll, eng.TryEngageActiveRing());
                    Assert.True(eng.IsUnlocked);
                }
            }

            Assert.True(sawNonAdjacent2StarPair);
            Assert.True(saw3RingTriad);
            Assert.True(saw4RingCrossCoupled);
        }

        [Fact]
        public void DialLock_PrematureEngageRattlesWithoutWipingAlignment()
        {
            var eng = new DialLockEngine(lockStars: 1, seed: 2026);
            int p0Before = eng.GetRingPosition(0);
            int p1Before = eng.GetRingPosition(1);

            Assert.Equal(DialClickTone.JamReset, eng.TryEngageActiveRing());
            Assert.True(eng.JamCooldownRemaining > 0.3f);
            Assert.Equal(1, eng.MistakeCount);
            // Non-destructive jam preserves player's carefully deduced ring positions!
            Assert.Equal(p0Before, eng.GetRingPosition(0));
            Assert.Equal(p1Before, eng.GetRingPosition(1));
        }

        [Fact]
        public void ULock_VariablePerPinShearHeights_MovingGreenZone_ReleaseLockAndDirectUnlock()
        {
            for (int stars = 1; stars <= 4; stars++)
            {
                var eng = new ULockPinEngine(lockStars: stars, seed: 4000 + stars * 97, lockpickingSkillLevel: 4, stealingSkillLevel: 4);
                int expectedPins = stars == 1 ? 4 : (stars == 4 ? 6 : 5);
                Assert.Equal(expectedPins, eng.PinCount);

                // Verify individual per-pin golden shear heights genuinely differ across chambers
                float minH = 1f, maxH = 0f;
                for (int i = 0; i < eng.PinCount; i++)
                {
                    float th = eng.GetPin(i).TargetShearHeight;
                    minH = MathF.Min(minH, th);
                    maxH = MathF.Max(maxH, th);
                }
                Assert.True(maxH - minH > 0.20f);

                // Track that the green tension band actually drifts over time
                float initialBandMin = eng.TensionBandMin;
                bool sawBandMove = false;

                int guard = 0;
                while (!eng.IsUnlocked && guard++ < 3000)
                {
                    int bIdx = eng.GetCurrentBindingPinIndex();
                    eng.SelectPin(bIdx);
                    var pin = eng.GetPin(bIdx);

                    float targetT = pin.State == ULockPinState.FalseSet
                        ? (eng.CounterRotationMin + eng.CounterRotationMax) * 0.5f
                        : (eng.TensionBandMin + eng.TensionBandMax) * 0.5f;
                    float tIn = eng.Tension < targetT - 0.015f ? 1f : (eng.Tension > targetT + 0.015f ? -1f : 0f);

                    bool tensionOk = pin.State == ULockPinState.FalseSet
                        ? (eng.Tension >= eng.CounterRotationMin && eng.Tension <= eng.CounterRotationMax)
                        : (eng.Tension >= eng.TensionBandMin && eng.Tension <= eng.TensionBandMax);

                    // Hold until pin enters its individual golden shear window, then release to lock!
                    bool lift = tensionOk && !pin.IsInShearWindow;
                    var evt = eng.Tick(0.03f, tIn, lift);
                    if (MathF.Abs(eng.TensionBandMin - initialBandMin) > 0.015f)
                        sawBandMove = true;
                    Assert.NotEqual(ULockEventKind.PickBrokenLoudSnap, evt);
                }

                Assert.True(eng.IsUnlocked);
                Assert.True(sawBandMove);
                Assert.Equal(expectedPins, eng.SetPinCount);
            }
        }

        [Fact]
        public void ULock_ReleaseTooLowOrPushTooHigh_FailsToLockPin()
        {
            var eng = new ULockPinEngine(lockStars: 3, seed: 7777, lockpickingSkillLevel: 2, stealingSkillLevel: 2);
            int bIdx = eng.GetCurrentBindingPinIndex();
            eng.SelectPin(bIdx);
            var pin = eng.GetPin(bIdx);

            // 1. Lift partially BELOW golden line then release -> PinLockFailedTooLow!
            bool sawTooLow = false;
            for (int i = 0; i < 60; i++)
            {
                float targetT = (eng.TensionBandMin + eng.TensionBandMax) * 0.5f;
                float tIn = eng.Tension < targetT - 0.015f ? 1f : (eng.Tension > targetT + 0.015f ? -1f : 0f);
                bool ready = eng.Tension >= eng.TensionBandMin && eng.Tension <= eng.TensionBandMax;
                bool lift = ready && pin.Height < MathF.Min(0.22f, pin.TargetShearHeight - pin.ShearTolerance - 0.05f);
                var evt = eng.Tick(0.03f, tIn, lift);
                if (evt == ULockEventKind.PinLockFailedTooLow) { sawTooLow = true; break; }
            }
            Assert.True(sawTooLow);
            Assert.NotEqual(ULockPinState.Set, pin.State);

            // 2. Hold lift PAST golden line -> Overset jam recoil!
            bool sawOverset = false;
            for (int i = 0; i < 220; i++)
            {
                float targetT = (eng.TensionBandMin + eng.TensionBandMax) * 0.5f;
                float tIn = eng.Tension < targetT - 0.015f ? 1f : (eng.Tension > targetT + 0.015f ? -1f : 0f);
                var evt = eng.Tick(0.03f, tIn, liftingPin: eng.Tension >= eng.TensionBandMin);
                if (evt == ULockEventKind.PinOversetJammed) { sawOverset = true; break; }
            }
            Assert.True(sawOverset);
            Assert.True(eng.HasAnyOversetPin);
            Assert.True(eng.CylinderRecoilKick > 0.5f);
        }

        [Fact]
        public void ULock_HarderTuning_HasFasterGreenDriftSlowerLiftAndFragilePick()
        {
            var eng = new ULockPinEngine(lockStars: 4, seed: 9191, lockpickingSkillLevel: 0, stealingSkillLevel: 0);
            int bIdx = eng.GetCurrentBindingPinIndex();
            eng.SelectPin(bIdx);
            var pin = eng.GetPin(bIdx);

            // Verify rapid green tension band drift over 1.2s
            float minSeen = eng.TensionBandMin, maxSeen = eng.TensionBandMin;
            for (int i = 0; i < 40; i++)
            {
                eng.Tick(0.03f, 0f, false);
                minSeen = MathF.Min(minSeen, eng.TensionBandMin);
                maxSeen = MathF.Max(maxSeen, eng.TensionBandMin);
            }
            Assert.True(maxSeen - minSeen > 0.08f, $"Expected lively green band drift, got {maxSeen - minSeen:F3}");

            // Verify forcing binding pin under over-tension breaks the bobby pin quickly (< 1.2s)
            bool broke = false;
            for (int i = 0; i < 65; i++)
            {
                var evt = eng.Tick(0.03f, +1f, liftingPin: true);
                if (evt == ULockEventKind.PickBrokenLoudSnap) { broke = true; break; }
            }
            Assert.True(broke);
            Assert.Equal(1, eng.PicksBrokenCount);
        }

        [Fact]
        public void BikeStatGenerator_RollsBothLockKindsRandomlyAndCorrelatesDifficultyWithStats()
        {
            int dialOnLuxury = 0, uLockOnLuxury = 0, dialOnRusty = 0, uLockOnRusty = 0;
            double avgRustyStars = 0, avgLuxuryStars = 0;
            const int n = 120;

            for (int s = 1; s <= n; s++)
            {
                var rusty = BikeStatGenerator.Generate(s * 31, BikeQualityTier.Rusty);
                var luxury = BikeStatGenerator.Generate(s * 37, BikeQualityTier.Luxury);

                if (rusty.LockKind == BikeLockKind.ChainDial) dialOnRusty++; else uLockOnRusty++;
                if (luxury.LockKind == BikeLockKind.ChainDial) dialOnLuxury++; else uLockOnLuxury++;
                avgRustyStars += rusty.LockStars;
                avgLuxuryStars += luxury.LockStars;

                // Wide performance & rebalanced 1/4 economy separation
                Assert.True(luxury.TopSpeedMultiplier >= rusty.TopSpeedMultiplier + 1.4f);
                Assert.True(luxury.AppraisedValue >= 900);
                Assert.True(rusty.AppraisedValue >= 115);
            }

            Assert.True(dialOnRusty > 25 && uLockOnRusty > 25);
            Assert.True(dialOnLuxury > 25 && uLockOnLuxury > 25);
            Assert.True(avgLuxuryStars / n > (avgRustyStars / n) + 1.8);
        }
    }
}
