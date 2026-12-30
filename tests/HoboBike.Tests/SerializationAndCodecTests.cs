using System.Collections.Generic;
using HoboBike.Core;
using Xunit;

namespace HoboBike.Tests
{
    public sealed class SerializationAndCodecTests
    {
        [Fact]
        public void WorldSaveSerializer_RoundTripsAllFieldsAndRejectsCorruptInput()
        {
            var save = new BikeWorldSaveData
            {
                WorldKey = "world_praslav_01",
                FreeRoamBikesUnlocked = true,
                NextBikeNetId = 1042,
                SpotRespawnReadyGameTime = new Dictionary<string, float>
                {
                    ["bike_spot_01"] = 124.5f,
                    ["bike_spot_09"] = 148.25f
                },
                Bikes = new List<WorldBikeState>
                {
                    new()
                    {
                        NetId = 1005,
                        SpawnSpotKey = "bike_spot_03",
                        Stats = BikeStatGenerator.Generate(77, BikeQualityTier.Luxury),
                        Durability = 132.5f,
                        LegalStatus = BikeLegalStatus.LaunderedOwned,
                        OwnerPlayerId = "steam_765611980001",
                        OwnerDisplayName = "测试\"车手\"A",
                        AllowTeammates = true,
                        LastRiderPlayerId = "steam_765611980001",
                        LockSeed = 9981,
                        Position = new Vec3(123.45f, 4.5f, -67.89f),
                        YawDegrees = 215.5f,
                        PaintRgba = 0x2D88B8FF,
                        IsLaunderedPaint = true,
                        LastTouchedGameTime = 98.75f
                    }
                }
            };

            string json = BikeSaveSerializer.Serialize(save);
            Assert.True(BikeSaveSerializer.TryDeserialize(json, out var loaded));
            Assert.Equal(save.WorldKey, loaded.WorldKey);
            Assert.True(loaded.FreeRoamBikesUnlocked);
            Assert.Equal(1042u, loaded.NextBikeNetId);
            Assert.Equal(2, loaded.SpotRespawnReadyGameTime.Count);
            Assert.Single(loaded.Bikes);

            var b = loaded.Bikes[0];
            Assert.Equal(1005u, b.NetId);
            Assert.Equal(BikeQualityTier.Luxury, b.Stats.Quality);
            Assert.Equal(BikeLegalStatus.LaunderedOwned, b.LegalStatus);
            Assert.Equal("测试\"车手\"A", b.OwnerDisplayName);
            Assert.True(b.AllowTeammates);
            Assert.Equal(save.Bikes[0].Position, b.Position);
            Assert.Equal(0x2D88B8FFu, b.PaintRgba);
            Assert.True(b.IsLaunderedPaint);

            Assert.False(BikeSaveSerializer.TryDeserialize("", out _));
        }

        [Fact]
        public void PacketCodec_RoundTripsKeyOpcodesAndRejectsInvalidMagic()
        {
            var sampleBike = new WorldBikeState
            {
                NetId = 1010,
                SpawnSpotKey = "spot_05",
                Stats = BikeStatGenerator.Generate(314, BikeQualityTier.Sport),
                Durability = 110f,
                LegalStatus = BikeLegalStatus.LaunderedOwned,
                OwnerPlayerId = "p1",
                OwnerDisplayName = "OwnerOne",
                AllowTeammates = false,
                Position = new Vec3(10.5f, 1.2f, -33.8f),
                YawDegrees = 90f,
                PaintRgba = 0x369464FF
            };

            var packets = new[]
            {
                new BikePacket { Op = BikePacketOp.HandshakeHello, PlayerId = "p1", PlayerName = "Alice", IntValue1 = 100 },
                new BikePacket { Op = BikePacketOp.FullWorldSnapshot, BoolFlag1 = true, SnapshotBikes = new List<WorldBikeState> { sampleBike } },
                new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = sampleBike },
                new BikePacket { Op = BikePacketOp.BikeRemoved, BikeNetId = 1010, SubCode = (byte)BikeRemoveReason.ConfiscatedByPolice, TargetPlayerId = "p2" },
                new BikePacket { Op = BikePacketOp.RiderTransformSync, BikeNetId = 1010, Position = new Vec3(1, 2, 3), FloatValue1 = 45f, FloatValue2 = -4.2f, FloatValue3 = 11.3f, FloatValue4 = 18.5f },
                new BikePacket { Op = BikePacketOp.OwnerTheftAlert, BikeNetId = 1010, TargetPlayerId = "p2", PlayerName = "Bob", Position = new Vec3(10, 0, 20) },
                new BikePacket { Op = BikePacketOp.ReqCallPoliceOnThief, BikeNetId = 1010, PlayerId = "p1", TargetPlayerId = "p2", Position = new Vec3(12, 0, 20) },
                new BikePacket { Op = BikePacketOp.ReqAntonService, BikeNetId = 1010, SecondaryBikeNetId = 1001, PlayerId = "p1", PlayerName = "Alice", SubCode = (byte)AntonServiceKind.Launder, UIntValue1 = 0xD9822BFF },
                new BikePacket { Op = BikePacketOp.PoliceAlertBroadcast, IntValue1 = 77, BikeNetId = 1010, TargetPlayerId = "p2", SubCode = (byte)PoliceBroadcastKind.PlayerArrested, FloatValue1 = 1f, IntValue2 = 900, TextMessage = "被抓" }
            };

            foreach (var p in packets)
            {
                byte[] bytes = BikePacketCodec.Encode(p);
                Assert.True(BikePacketCodec.TryDecode(bytes, bytes.Length, out var decoded));
                Assert.Equal(p.Op, decoded.Op);
                Assert.Equal(p.BikeNetId, decoded.BikeNetId);
            }

            // Bad magic rejected
            Assert.False(BikePacketCodec.TryDecode(new byte[] { 0, 1, 2, 3, 2, 1 }, 6, out _));
        }

        [Fact]
        public void ChunkedWorldSnapshot_FitsUnderEosMtuAndReassemblesOutOfOrder()
        {
            var bikes = new List<WorldBikeState>();
            for (int i = 0; i < 20; i++)
            {
                bikes.Add(new WorldBikeState
                {
                    NetId = (uint)(1000 + i),
                    SpawnSpotKey = $"spot_SberKol_0_{i}",
                    Stats = BikeStatGenerator.Generate(500 + i, (BikeQualityTier)(i % 4)),
                    Durability = 120f + i,
                    LegalStatus = i % 3 == 0 ? BikeLegalStatus.LaunderedOwned : BikeLegalStatus.StreetLocked,
                    OwnerPlayerId = i % 3 == 0 ? "p_76561198012345678" : string.Empty,
                    OwnerDisplayName = i % 3 == 0 ? "中文车手名称" : string.Empty,
                    CustomName = i % 3 == 0 ? $"闪电飞车号_{i}" : string.Empty,
                    Position = new Vec3(-500f + i * 3.5f, -62.5f, 100f - i * 4.2f),
                    YawDegrees = (i * 37f) % 360f,
                    PaintRgba = 0xD9822BFF,
                    SkinIndex = (byte)(i % 4)
                });
            }

            var chunks = BikePacketCodec.BuildChunkedSnapshots(snapshotGenId: 7, freeRoamUnlocked: true, bikes);
            Assert.True(chunks.Count >= 2, $"Expected multiple EOS-safe chunks for 20 bikes, got {chunks.Count}");

            // Every single encoded chunk MUST strictly stay under EOS 1170-byte UniversalNetworkBuffer limit!
            var wireChunks = new List<byte[]>();
            foreach (var c in chunks)
            {
                byte[] wire = BikePacketCodec.Encode(c);
                Assert.True(wire.Length <= BikePacketCodec.MaxSafeChunkBytes,
                    $"Chunk {c.IntValue1}/{c.IntValue2} encoded to {wire.Length}B > {BikePacketCodec.MaxSafeChunkBytes}B!");
                wireChunks.Add(wire);
            }

            // Reassemble in reverse (out-of-order) + verify stale generation is ignored
            var reassembler = new SnapshotReassembler();
            bool completed = false;
            bool outUnlocked = false;
            List<WorldBikeState>? assembled = null;

            for (int i = wireChunks.Count - 1; i >= 0; i--)
            {
                Assert.True(BikePacketCodec.TryDecode(wireChunks[i], wireChunks[i].Length, out var dec));
                bool done = reassembler.TryIngest(dec, out outUnlocked, out var list);
                if (i > 0)
                {
                    Assert.False(done);
                }
                else
                {
                    completed = done;
                    assembled = list;
                }
            }

            Assert.True(completed);
            Assert.True(outUnlocked);
            Assert.NotNull(assembled);
            Assert.Equal(bikes.Count, assembled!.Count);
            for (int i = 0; i < bikes.Count; i++)
            {
                Assert.Equal(bikes[i].NetId, assembled[i].NetId);
                Assert.Equal(bikes[i].CustomName, assembled[i].CustomName);
                Assert.Equal(bikes[i].OwnerPlayerId, assembled[i].OwnerPlayerId);
            }

            // Stale older generation must be rejected
            var stale = BikePacketCodec.BuildChunkedSnapshots(snapshotGenId: 5, freeRoamUnlocked: false, new List<WorldBikeState>());
            Assert.False(reassembler.TryIngest(stale[0], out _, out _));

            // Empty world snapshot still emits 1 valid chunk
            var emptyChunks = BikePacketCodec.BuildChunkedSnapshots(snapshotGenId: 8, freeRoamUnlocked: false, new List<WorldBikeState>());
            Assert.Single(emptyChunks);
            Assert.True(reassembler.TryIngest(emptyChunks[0], out bool emptyUnlocked, out var emptyList));
            Assert.False(emptyUnlocked);
            Assert.Empty(emptyList);
        }

        [Fact]
        public void LegacyEosHexPlayerId_DetectionMatchesOnly32HexIds()
        {
            Assert.True(BikePacketCodec.IsLegacyEosHexPlayerId("00025e76b96e473c9b1ac781f6e454c8"));
            Assert.False(BikePacketCodec.IsLegacyEosHexPlayerId("p_76561198012345678"));
            Assert.False(BikePacketCodec.IsLegacyEosHexPlayerId("local_player"));
            Assert.False(BikePacketCodec.IsLegacyEosHexPlayerId("00025e76b96e473c9b1ac781f6e454c")); // 31 chars
            Assert.False(BikePacketCodec.IsLegacyEosHexPlayerId("00025e76b96e473c9b1ac781f6e454cz")); // non-hex
            Assert.False(BikePacketCodec.IsLegacyEosHexPlayerId(""));
            Assert.False(BikePacketCodec.IsLegacyEosHexPlayerId(null));
        }
    }
}
