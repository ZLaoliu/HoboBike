using System;
using HoboBike.Core;
using Xunit;

namespace HoboBike.Tests
{
    public sealed class BikeStatAndKinematicsTests
    {
        [Theory]
        [InlineData(BikeQualityTier.Rusty, BikeModelArchetype.Normal, 115, 200, 1.35f, 1.60f, 55f)]
        [InlineData(BikeQualityTier.Street, BikeModelArchetype.Normal, 240, 415, 1.75f, 2.15f, 90f)]
        [InlineData(BikeQualityTier.Sport, BikeModelArchetype.Luxury, 475, 775, 2.35f, 2.85f, 135f)]
        [InlineData(BikeQualityTier.Luxury, BikeModelArchetype.Luxury, 900, 1450, 3.05f, 3.65f, 190f)]
        public void StatGenerator_ProducesValidBoundsPerTier(
            BikeQualityTier tier,
            BikeModelArchetype expectedModel,
            int minVal,
            int maxVal,
            float minSpeed,
            float maxSpeed,
            float minDur)
        {
            for (int seed = 1; seed <= 40; seed++)
            {
                var s = BikeStatGenerator.Generate(seed * 97, forcedTier: tier);
                Assert.Equal(tier, s.Quality);
                Assert.InRange(s.LockStars, 1, 4);
                Assert.True(s.LockKind == BikeLockKind.ChainDial || s.LockKind == BikeLockKind.HeavyULock);
                Assert.Equal(expectedModel, s.ModelArchetype);
                Assert.InRange(s.AppraisedValue, minVal, maxVal);
                Assert.InRange(s.TopSpeedMultiplier, minSpeed, maxSpeed);
                Assert.True(s.MaxDurability >= minDur);
                Assert.False(string.IsNullOrWhiteSpace(s.AppearanceSummary));
                Assert.False(string.IsNullOrWhiteSpace(s.EstimatedValueBand));
            }
        }

        [Fact]
        public void LaunderedPaint_DiffersFromCurrentPaint()
        {
            var s = BikeStatGenerator.Generate(42, BikeQualityTier.Street);
            uint repainted = BikeStatGenerator.PickLaunderedPaint(s.DefaultPaintRgba, 123);
            Assert.NotEqual(s.DefaultPaintRgba, repainted);
        }

        [Fact]
        public void Kinematics_SprintFasterAndDrainsMoreStaminaThanCruise()
        {
            var cfg = new BikeTuningConfig();
            var stats = BikeStatGenerator.Generate(11, BikeQualityTier.Sport);

            var cruiseState = new BikeKinematicsState();
            float cruiseStamina = 0f;
            for (int i = 0; i < 120; i++)
            {
                var step = BikeKinematicsModel.Step(
                    cruiseState,
                    new BikeControlInput { Throttle = 1f },
                    stats,
                    stats.MaxDurability,
                    carryWeightRatio: 0.4f,
                    slopeDegrees: 0f,
                    currentStamina: 100f,
                    dt: 0.05f,
                    cfg);
                cruiseState = step.NextState;
                cruiseStamina += step.StaminaConsumed;
            }

            var sprintState = new BikeKinematicsState();
            float sprintStamina = 0f;
            for (int i = 0; i < 120; i++)
            {
                var step = BikeKinematicsModel.Step(
                    sprintState,
                    new BikeControlInput { Throttle = 1f, Sprint = true },
                    stats,
                    stats.MaxDurability,
                    carryWeightRatio: 0.4f,
                    slopeDegrees: 0f,
                    currentStamina: 100f,
                    dt: 0.05f,
                    cfg);
                sprintState = step.NextState;
                sprintStamina += step.StaminaConsumed;
            }

            Assert.True(sprintState.SpeedMps > cruiseState.SpeedMps * 1.25f);
            Assert.True(sprintStamina > cruiseStamina * 4.0f);
        }

        [Fact]
        public void Kinematics_BrokenChainClampsToLimpSpeed_AndDownhillAcceleratesCoast()
        {
            var cfg = new BikeTuningConfig();
            var stats = BikeStatGenerator.Generate(7, BikeQualityTier.Luxury);

            // Broken durability => limp speed
            var limpState = new BikeKinematicsState();
            for (int i = 0; i < 80; i++)
            {
                var step = BikeKinematicsModel.Step(
                    limpState,
                    new BikeControlInput { Throttle = 1f, Sprint = true },
                    stats,
                    durability: 0f,
                    carryWeightRatio: 0.2f,
                    slopeDegrees: 0f,
                    currentStamina: 100f,
                    dt: 0.05f,
                    cfg);
                limpState = step.NextState;
                Assert.True(step.IsLimpBrokenChain);
                Assert.False(step.NextState.IsSprintingActive);
            }
            Assert.True(limpState.SpeedMps <= BikeKinematicsModel.LimpBrokenSpeedMps + 0.05f);

            // Downhill coasting accelerates with zero throttle
            var downhill = new BikeKinematicsState { SpeedMps = 3.0f };
            var coastOut = BikeKinematicsModel.Step(
                downhill,
                new BikeControlInput { Throttle = 0f },
                stats,
                stats.MaxDurability,
                carryWeightRatio: 0.3f,
                slopeDegrees: -12f,
                currentStamina: 100f,
                dt: 0.25f,
                cfg);
            Assert.True(coastOut.NextState.SpeedMps > 3.2f);
            Assert.Equal(0f, coastOut.StaminaConsumed);
        }

        [Fact]
        public void CrashEvaluator_DistinguishesMinorScrapeAndHighSpeedKnockOff()
        {
            Assert.False(BikeKinematicsModel.EvaluateCrash(3.0f).IsCrash);

            var light = BikeKinematicsModel.EvaluateCrash(6.0f);
            Assert.True(light.IsCrash);
            Assert.False(light.TriggerKnockOff);
            Assert.InRange(light.DurabilityLoss, 3f, 8f);

            var heavy = BikeKinematicsModel.EvaluateCrash(12.0f);
            Assert.True(heavy.IsCrash);
            Assert.True(heavy.TriggerKnockOff);
            Assert.InRange(heavy.DurabilityLoss, 12f, 25f);
            Assert.True(heavy.HealthDamage > 0f);
            Assert.True(heavy.MoraleLoss > 0f);
        }

        [Fact]
        public void Kinematics_HasGentleStartupAccel_AndAirbornePreservesFlightMomentum()
        {
            var cfg = new BikeTuningConfig();
            var street = BikeStatGenerator.Generate(55, BikeQualityTier.Street);

            // 1.0s from standstill should launch gently (< 2.6 m/s) instead of instant motorcycle burst
            var st = new BikeKinematicsState();
            for (int i = 0; i < 20; i++)
            {
                st = BikeKinematicsModel.Step(st, new BikeControlInput { Throttle = 1f }, street, street.MaxDurability, 0.3f, 0f, 100f, 0.05f, cfg).NextState;
            }
            Assert.InRange(st.SpeedMps, 0.9f, 2.6f);

            // Airborne flight: preserves momentum without mid-air throttle accel or braking, and damps mid-air yaw
            var launch = new BikeKinematicsState { SpeedMps = 8.0f, YawDegrees = 0f };
            var airStep = BikeKinematicsModel.Step(launch, new BikeControlInput { Throttle = 1f, Brake = true, Steer = 1f }, street, street.MaxDurability, 0.3f, 0f, 100f, 0.25f, cfg, isAirborne: true);
            Assert.InRange(airStep.NextState.SpeedMps, 7.6f, 8.01f);
            Assert.Equal(0f, airStep.StaminaConsumed);
            Assert.False(airStep.NextState.IsActivelyPedaling);
        }

        [Fact]
        public void SkinnedRiderAsset_ParsesV2DualBodyAndHeadMeshes()
        {
            string modelsDir = System.IO.Path.GetFullPath(
                System.IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "assets_work", "exported_models"));
            if (!System.IO.Directory.Exists(modelsDir))
                return;

            foreach (string fn in new[] { "rider_common.skm", "rider_dedek.skm", "rider_jack.skm", "rider_luke.skm" })
            {
                string path = System.IO.Path.Combine(modelsDir, fn);
                Assert.True(System.IO.File.Exists(path), $"Missing {path}");
                var asset = SkinnedRiderAsset.Parse(System.IO.File.ReadAllBytes(path));
                Assert.True(asset.Nodes.Length >= 50, $"{fn} nodes={asset.Nodes.Length}");
                Assert.True(asset.VertexCount > 3000, $"{fn} bodyVerts={asset.VertexCount}");
                Assert.True(asset.Indices.Length > 10000, $"{fn} bodyIdx={asset.Indices.Length}");
                Assert.True(asset.HasHeadMesh, $"{fn} missing SKM v2 head mesh");
                Assert.True(asset.HeadVertexCount > 5000, $"{fn} headVerts={asset.HeadVertexCount}");
                Assert.True(asset.HeadIndices.Length > 30000, $"{fn} headIdx={asset.HeadIndices.Length}");
            }
        }
    }
}
