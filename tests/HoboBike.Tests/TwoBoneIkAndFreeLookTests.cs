using System;
using System.IO;
using System.Text;
using HoboBike.Core;
using Xunit;

namespace HoboBike.Tests
{
    public sealed class TwoBoneIkAndFreeLookTests
    {
        [Fact]
        public void TwoBoneIk_ExactReachAcross360PedalCycle_ZeroNaNAndCorrectBendSide()
        {
            var hip = new Vec3(-0.10f, 0.94f, -0.26f);
            var kneePole = new Vec3(-0.17f, 0.62f, 0.22f); // knees bend forward (+Z)
            float thigh = 0.44f;
            float shin = 0.43f;

            var crankCenter = new Vec3(-0.11f, 0.28f, -0.07f);
            float crankRadius = 0.17f;

            for (int deg = 0; deg < 360; deg += 15)
            {
                float rad = deg * (MathF.PI / 180f);
                var footTarget = new Vec3(
                    crankCenter.X,
                    crankCenter.Y + MathF.Sin(rad) * crankRadius,
                    crankCenter.Z + MathF.Cos(rad) * crankRadius);

                var sol = TwoBoneIkMath.Solve(hip, footTarget, kneePole, thigh, shin);

                Assert.False(float.IsNaN(sol.MidPos.X) || float.IsNaN(sol.MidPos.Y) || float.IsNaN(sol.MidPos.Z));
                Assert.False(float.IsNaN(sol.EndPos.X) || float.IsNaN(sol.EndPos.Y) || float.IsNaN(sol.EndPos.Z));

                // Bone segment lengths preserved to < 2mm
                Assert.InRange(MathF.Abs(sol.RootPos.DistanceTo(sol.MidPos) - thigh), 0f, 0.002f);
                Assert.InRange(MathF.Abs(sol.MidPos.DistanceTo(sol.EndPos) - shin), 0f, 0.002f);

                // If reachable, EndPos hits footTarget within 2mm
                if (!sol.WasClamped)
                    Assert.InRange(sol.EndPos.DistanceTo(footTarget), 0f, 0.002f);

                // Knee always stays in front of the hip->foot chord (positive Z bend)
                float midZ = (hip.Z + sol.EndPos.Z) * 0.5f;
                Assert.True(sol.MidPos.Z > midZ - 0.02f, $"Knee flipped backward at pedal angle {deg} deg");
            }
        }

        [Fact]
        public void TwoBoneIk_ClampsGracefullyWhenOverstretchedOrCollinearPole()
        {
            var shoulder = new Vec3(-0.18f, 1.35f, -0.15f);
            var farGrip = new Vec3(-0.26f, 1.00f, 1.50f); // way beyond arm length
            var collinearPole = new Vec3(-0.18f, 1.35f, -0.15f); // zero pole vector

            var sol = TwoBoneIkMath.Solve(shoulder, farGrip, collinearPole, 0.30f, 0.28f);
            Assert.True(sol.WasClamped);
            Assert.False(float.IsNaN(sol.MidPos.X) || float.IsNaN(sol.EndPos.Z));
            Assert.InRange(sol.RootPos.DistanceTo(sol.MidPos), 0.298f, 0.302f);
            Assert.InRange(sol.MidPos.DistanceTo(sol.EndPos), 0.278f, 0.282f);
        }

        [Fact]
        public void FreeLookResistance_SmoothlyTightensNearEdge_ZeroResistanceReturning_AndCouplesBikeHeading()
        {
            var fl = new FreeLookResistanceModel();
            fl.Reset(0f, 0f);

            // 1. Inside central comfort zone (|yaw| < 112 deg), resistance scale is 1.0 (zero drag)
            Assert.Equal(1.0f, FreeLookResistanceModel.ComputeResistanceScale(50f, +1f, -142f, 142f, 30f));

            // 2. Pushing outward inside the outer 30 deg buffer strictly decreases sensitivity monotonically
            float s115 = FreeLookResistanceModel.ComputeResistanceScale(115f, +1f, -142f, 142f, 30f);
            float s128 = FreeLookResistanceModel.ComputeResistanceScale(128f, +1f, -142f, 142f, 30f);
            float s139 = FreeLookResistanceModel.ComputeResistanceScale(139f, +1f, -142f, 142f, 30f);
            Assert.True(s115 < 1.0f && s115 > s128 && s128 > s139 && s139 > 0f);

            // 3. Turning BACK INWARD from near the edge has 0 resistance (scale == 1.0)
            Assert.Equal(1.0f, FreeLookResistanceModel.ComputeResistanceScale(139f, -1f, -142f, 142f, 30f));
            Assert.Equal(1.0f, FreeLookResistanceModel.ComputeResistanceScale(-139f, +1f, -142f, 142f, 30f));

            // 4. Even massive mouse sweeps never exceed ±142 deg yaw or [-82, +78] pitch
            for (int i = 0; i < 100; i++)
                fl.ApplyMouseDelta(25f, 20f);
            Assert.InRange(fl.RelativeYawDeg, 130f, 142.001f);
            Assert.InRange(fl.PitchDeg, 70f, 78.001f);

            // Turning back left immediately responds cleanly
            float beforeTurnBack = fl.RelativeYawDeg;
            fl.ApplyMouseDelta(-15f, -10f);
            Assert.Equal(beforeTurnBack - 15f, fl.RelativeYawDeg, precision: 2);

            // 5. Looking straight up stops before flipping behind (-82 deg sky limit)
            for (int i = 0; i < 100; i++)
                fl.ApplyMouseDelta(0f, -20f);
            Assert.InRange(fl.PitchDeg, -82.001f, -75f);

            // 6. A/D steering yaw delta carries the world camera heading automatically
            fl.Reset(initialRelativeYawDeg: -35f, initialPitchDeg: 5f);
            float camBefore = fl.ComputeWorldCameraYaw(bikeHeadingYawDeg: 90f);
            float camAfter = fl.ComputeWorldCameraYaw(bikeHeadingYawDeg: 112f); // bike turned +22 deg right
            Assert.Equal(55f, camBefore, precision: 2);
            Assert.Equal(77f, camAfter, precision: 2);
        }

        [Fact]
        public void Kinematics_FreewheelStopsPedalsWhileWheelsKeepSpinningDuringCoast()
        {
            var cfg = new BikeTuningConfig();
            var stats = BikeStatGenerator.Generate(15, BikeQualityTier.Street);

            // Pedal forward first
            var st = new BikeKinematicsState { SpeedMps = 6.0f, PedalPhaseRadians = 1.0f, WheelSpinRadians = 0.5f };
            var pedalOut = BikeKinematicsModel.Step(
                st, new BikeControlInput { Throttle = 1f }, stats, stats.MaxDurability, 0.3f, 0f, 100f, 0.1f, cfg);
            Assert.True(pedalOut.NextState.IsActivelyPedaling);
            Assert.True(pedalOut.NextState.PedalPhaseRadians > 1.0f);
            Assert.True(pedalOut.NextState.WheelSpinRadians > 0.5f);

            // Release W (coast): pedals freeze (freewheel ratchet), wheels keep rolling!
            var coastStart = pedalOut.NextState;
            var coastOut = BikeKinematicsModel.Step(
                coastStart, new BikeControlInput { Throttle = 0f }, stats, stats.MaxDurability, 0.3f, 0f, 100f, 0.1f, cfg);
            Assert.False(coastOut.NextState.IsActivelyPedaling);
            Assert.Equal(coastStart.PedalPhaseRadians, coastOut.NextState.PedalPhaseRadians);
            Assert.NotEqual(coastStart.WheelSpinRadians, coastOut.NextState.WheelSpinRadians);
        }

        [Fact]
        public void GlbBinaryParser_ParsesMinimalSyntheticGlbAndRealExportedBikesIfPresent()
        {
            // 1. Minimal synthetic valid GLB (1 triangle mesh + 1 node)
            var bin = new MemoryStream();
            using (var bw = new BinaryWriter(bin, Encoding.UTF8, leaveOpen: true))
            {
                // 3 Vec3 positions (36 bytes)
                bw.Write(0f); bw.Write(0f); bw.Write(0f);
                bw.Write(1f); bw.Write(0f); bw.Write(0f);
                bw.Write(0f); bw.Write(1f); bw.Write(0f);
                // 3 ushort indices (6 bytes) + 2 bytes padding
                bw.Write((ushort)0); bw.Write((ushort)1); bw.Write((ushort)2);
                bw.Write((ushort)0);
            }
            byte[] binBytes = bin.ToArray();

            string json =
                "{\"asset\":{\"version\":\"2.0\"},\"scene\":0,\"scenes\":[{\"nodes\":[0]}]," +
                "\"nodes\":[{\"name\":\"TestPivot\",\"mesh\":0,\"translation\":[0.1,0.2,0.3]}]," +
                "\"meshes\":[{\"name\":\"Tri\",\"primitives\":[{\"attributes\":{\"POSITION\":0},\"indices\":1}]}]," +
                "\"accessors\":[" +
                "{\"bufferView\":0,\"componentType\":5126,\"count\":3,\"type\":\"VEC3\"}," +
                "{\"bufferView\":1,\"componentType\":5123,\"count\":3,\"type\":\"SCALAR\"}]," +
                "\"bufferViews\":[" +
                "{\"buffer\":0,\"byteOffset\":0,\"byteLength\":36}," +
                "{\"buffer\":0,\"byteOffset\":36,\"byteLength\":6}]," +
                $"\"buffers\":[{{\"byteLength\":{binBytes.Length}}}]}}";
            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
            int jsonPad = (4 - (jsonBytes.Length % 4)) % 4;
            int totalLen = 12 + 8 + jsonBytes.Length + jsonPad + 8 + binBytes.Length;

            using var glbMs = new MemoryStream(totalLen);
            using (var bw = new BinaryWriter(glbMs, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(0x46546C67u); // "glTF"
                bw.Write(2u);
                bw.Write((uint)totalLen);
                bw.Write((uint)(jsonBytes.Length + jsonPad));
                bw.Write(0x4E4F534Au); // "JSON"
                bw.Write(jsonBytes);
                for (int i = 0; i < jsonPad; i++) bw.Write((byte)0x20);
                bw.Write((uint)binBytes.Length);
                bw.Write(0x004E4942u); // "BIN\0"
                bw.Write(binBytes);
            }

            var parsed = GlbBinaryParser.Parse(glbMs.ToArray());
            Assert.Single(parsed.Nodes);
            Assert.Equal("TestPivot", parsed.Nodes[0].Name);
            Assert.Equal(0.2f, parsed.Nodes[0].Translation.Y, precision: 3);
            Assert.Single(parsed.Meshes);
            Assert.Equal(3, parsed.Meshes[0].Primitives[0].Positions.Length);
            Assert.Equal(3, parsed.Meshes[0].Primitives[0].Indices.Length);

            // 2. Also verify all 4 real exported Blender .glb models if present in workspace!
            string modelsDir = @"e:\00\google\mod\assets_work\exported_models";
            if (Directory.Exists(modelsDir))
            {
                foreach (string fn in new[] { "bike_rusty.glb", "bike_street.glb", "bike_sport.glb", "bike_luxury.glb" })
                {
                    string path = Path.Combine(modelsDir, fn);
                    if (!File.Exists(path)) continue;
                    var sc = GlbBinaryParser.Parse(File.ReadAllBytes(path));
                    Assert.True(sc.Nodes.Count >= 18, $"{fn} missing expected rig nodes");
                    Assert.True(sc.Meshes.Count >= 7, $"{fn} missing articulated meshes");
                    Assert.Contains(sc.Nodes, n => n.Name == "SteeringPivot");
                    Assert.Contains(sc.Nodes, n => n.Name == "CrankPivot");
                    Assert.Contains(sc.Nodes, n => n.Name == "LeftHandGrip");
                    Assert.Contains(sc.Nodes, n => n.Name == "RightHandGrip");
                    Assert.Contains(sc.Nodes, n => n.Name == "LeftFootTarget");
                    Assert.Contains(sc.Nodes, n => n.Name == "RightFootTarget");
                    Assert.Contains(sc.Materials, m => m.Name == "Mat_BikeMain");
                }
            }
        }

        [Fact]
        public void SkinnedRiderAsset_ParsesAllFourRealExtractedPlayableRidersIfPresent()
        {
            string modelsDir = @"e:\00\google\mod\assets_work\exported_models";
            if (!Directory.Exists(modelsDir)) return;

            foreach (string fn in new[] { "rider_common.skm", "rider_dedek.skm", "rider_jack.skm", "rider_luke.skm" })
            {
                string path = Path.Combine(modelsDir, fn);
                if (!File.Exists(path)) continue;
                var skm = SkinnedRiderAsset.Parse(File.ReadAllBytes(path));
                Assert.Equal(58, skm.Nodes.Length);
                Assert.True(skm.VertexCount > 3000, $"{fn} too few vertices");
                Assert.True(skm.Indices.Length > 15000 && skm.Indices.Length % 3 == 0);
                Assert.Contains(skm.Nodes, n => n.Name == "Hips");
                Assert.Contains(skm.Nodes, n => n.Name == "LeftArm");
                Assert.Contains(skm.Nodes, n => n.Name == "RightHand");
                Assert.Contains(skm.Nodes, n => n.Name == "LeftFoot");
                Assert.Contains(skm.Nodes, n => n.Name == "RightFoot");
            }
        }
    }
}
