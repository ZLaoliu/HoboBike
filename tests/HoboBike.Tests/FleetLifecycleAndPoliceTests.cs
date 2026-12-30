using System.Collections.Generic;
using HoboBike.Core;
using Xunit;

namespace HoboBike.Tests
{
    public sealed class FleetLifecycleAndPoliceTests
    {
        private static WorldBikeState MakeOwnedBike(
            uint netId,
            string ownerId,
            float launderedAt,
            float lastTouched,
            bool storedWithAnton = false,
            BikeQualityTier tier = BikeQualityTier.Street,
            string customName = "",
            string currentRider = "")
        {
            var stats = BikeStatGenerator.Generate((int)netId * 13 + 7, forcedTier: tier);
            return new WorldBikeState
            {
                NetId = netId,
                Stats = stats,
                Durability = stats.MaxDurability,
                LegalStatus = BikeLegalStatus.LaunderedOwned,
                OwnerPlayerId = ownerId,
                OwnerDisplayName = "Owner",
                LaunderedAtGameTime = launderedAt,
                LastTouchedGameTime = lastTouched,
                IsStoredWithAnton = storedWithAnton,
                CustomName = customName,
                CurrentRiderPlayerId = currentRider,
                SkinIndex = 3,
                IsLaunderedPaint = true,
                Position = new Vec3(netId, 0f, 0f)
            };
        }

        private static WorldBikeState MakeWildBike(
            uint netId,
            Vec3 pos,
            float spawnedAt,
            string activeLockpicker = "")
        {
            var stats = BikeStatGenerator.Generate((int)netId * 19 + 3, forcedTier: BikeQualityTier.Street);
            return new WorldBikeState
            {
                NetId = netId,
                SpawnSpotKey = $"spot_{netId}",
                Stats = stats,
                Durability = stats.MaxDurability,
                LegalStatus = BikeLegalStatus.StreetLocked,
                SpawnedAtGameTime = spawnedAt,
                LastTouchedGameTime = spawnedAt,
                Position = pos,
                ActiveLockpickerPlayerId = activeLockpicker
            };
        }

        [Fact]
        public void FleetCap_AllStreetBikes_EvictsOldestLaunderedAndPreservesNewest4()
        {
            var bikes = new List<WorldBikeState>
            {
                MakeOwnedBike(1003, "p1", launderedAt: 30f, lastTouched: 45f),
                MakeOwnedBike(1001, "p1", launderedAt: 10f, lastTouched: 48f), // oldest -> evicted
                MakeOwnedBike(1005, "p1", launderedAt: 50f, lastTouched: 50f),
                MakeOwnedBike(1002, "p1", launderedAt: 20f, lastTouched: 40f),
                MakeOwnedBike(1004, "p1", launderedAt: 40f, lastTouched: 49f),
                MakeOwnedBike(2001, "p2", launderedAt: 1f, lastTouched: 1f)    // other owner -> untouched
            };

            var evicted = FleetLifecycleRules.FindOwnedBikesExceedingCap(bikes, "p1", maxOwned: 4);
            Assert.Single(evicted);
            Assert.Equal(1001u, evicted[0].NetId);

            // At cap (4 bikes), nothing is evicted
            bikes.RemoveAll(b => b.NetId == 1001u);
            Assert.Empty(FleetLifecycleRules.FindOwnedBikesExceedingCap(bikes, "p1", maxOwned: 4));
        }

        [Fact]
        public void FleetCap_ProtectsAntonStoredBikesWhenOlderStreetBikeExists_AndFallsBackWhenAllOlderAreStored()
        {
            // Case A: 3 stored with Anton (t=10,20,30) + 1 old street (t=40) + 1 newly laundered (t=50)
            // -> Must steal the old street bike (t=40), protecting Anton's locked garage & the newly laundered bike!
            var mixedFleet = new List<WorldBikeState>
            {
                MakeOwnedBike(101, "p1", launderedAt: 10f, lastTouched: 10f, storedWithAnton: true),
                MakeOwnedBike(102, "p1", launderedAt: 20f, lastTouched: 20f, storedWithAnton: true),
                MakeOwnedBike(103, "p1", launderedAt: 30f, lastTouched: 30f, storedWithAnton: true),
                MakeOwnedBike(104, "p1", launderedAt: 40f, lastTouched: 40f, storedWithAnton: false),
                MakeOwnedBike(105, "p1", launderedAt: 50f, lastTouched: 50f, storedWithAnton: false)
            };

            var evictedMixed = FleetLifecycleRules.FindOwnedBikesExceedingCap(mixedFleet, "p1", maxOwned: 4);
            Assert.Single(evictedMixed);
            Assert.Equal(104u, evictedMixed[0].NetId);
            Assert.False(evictedMixed[0].IsStoredWithAnton);

            // Case B: ALL 4 older bikes are stored (t=10,20,30,40) + 1 newly laundered (t=50)
            // -> Must evict oldest stored (t=10), NOT the brand-new bike just laundered (t=50)!
            var allOlderStored = new List<WorldBikeState>
            {
                MakeOwnedBike(201, "p1", launderedAt: 10f, lastTouched: 10f, storedWithAnton: true),
                MakeOwnedBike(202, "p1", launderedAt: 20f, lastTouched: 20f, storedWithAnton: true),
                MakeOwnedBike(203, "p1", launderedAt: 30f, lastTouched: 30f, storedWithAnton: true),
                MakeOwnedBike(204, "p1", launderedAt: 40f, lastTouched: 40f, storedWithAnton: true),
                MakeOwnedBike(205, "p1", launderedAt: 50f, lastTouched: 50f, storedWithAnton: false)
            };

            var evictedStoredFallback = FleetLifecycleRules.FindOwnedBikesExceedingCap(allOlderStored, "p1", maxOwned: 4);
            Assert.Single(evictedStoredFallback);
            Assert.Equal(201u, evictedStoredFallback[0].NetId);
        }

        [Fact]
        public void FleetCap_NeverEvictsCurrentlyRiddenBike_AndTieBreaksByNetIdAscending()
        {
            var bikes = new List<WorldBikeState>
            {
                MakeOwnedBike(1010, "p1", launderedAt: 10f, lastTouched: 10f, currentRider: "p1"), // ridden -> protected
                MakeOwnedBike(1025, "p1", launderedAt: 20f, lastTouched: 20f),
                MakeOwnedBike(1020, "p1", launderedAt: 20f, lastTouched: 20f), // equal time, smaller NetId -> evicted
                MakeOwnedBike(1030, "p1", launderedAt: 30f, lastTouched: 30f),
                MakeOwnedBike(1040, "p1", launderedAt: 40f, lastTouched: 40f)
            };

            var evicted = FleetLifecycleRules.FindOwnedBikesExceedingCap(bikes, "p1", maxOwned: 4);
            Assert.Single(evicted);
            Assert.Equal(1020u, evicted[0].NetId);
        }

        [Fact]
        public void LongUnusedLaunderedBikes_StealsIdleStreetBikes_ProtectsAntonStoredAndRiddenAndLegacyZero()
        {
            var idleStreet = MakeOwnedBike(1, "p1", launderedAt: 5f, lastTouched: 10f, storedWithAnton: false);
            var recentStreet = MakeOwnedBike(2, "p1", launderedAt: 5f, lastTouched: 40f, storedWithAnton: false);
            var storedAncient = MakeOwnedBike(3, "p1", launderedAt: 1f, lastTouched: 1f, storedWithAnton: true);
            var riddenAncient = MakeOwnedBike(4, "p1", launderedAt: 1f, lastTouched: 1f, storedWithAnton: false, currentRider: "p1");
            var legacyZero = MakeOwnedBike(5, "p1", launderedAt: 0f, lastTouched: 0f, storedWithAnton: false);

            var all = new List<WorldBikeState> { idleStreet, recentStreet, storedAncient, riddenAncient, legacyZero };

            // At hour 60 (limit 48h):
            // - idleStreet: 60 - 10 = 50h >= 48h -> STOLEN
            // - recentStreet: 60 - 40 = 20h < 48h -> SAFE
            // - storedAncient: IsStoredWithAnton == true -> IMMUNE
            // - riddenAncient: IsBeingRidden == true -> IMMUNE
            // - legacyZero: LastTouched == 0 -> safely initialized to 60f, NOT stolen yet!
            var stolen = FleetLifecycleRules.FindLongUnusedLaunderedBikes(all, currentGameHours: 60f, unusedLimitHours: 48f);
            Assert.Single(stolen);
            Assert.Equal(1u, stolen[0].NetId);
            Assert.Equal(60f, legacyZero.LastTouchedGameTime);

            // 48h later (hour 108): legacyZero is now unused for 48h -> stolen! storedAncient still immune!
            all.Remove(idleStreet);
            var stolenLater = FleetLifecycleRules.FindLongUnusedLaunderedBikes(all, currentGameHours: 108f, unusedLimitHours: 48f);
            Assert.Equal(2, stolenLater.Count);
            Assert.Contains(stolenLater, b => b.NetId == 2u);
            Assert.Contains(stolenLater, b => b.NetId == 5u);
            Assert.DoesNotContain(stolenLater, b => b.NetId == 3u);
            Assert.DoesNotContain(stolenLater, b => b.NetId == 4u);
        }

        [Fact]
        public void WildBikes_PrunesBloated19BikeSaveTo12_RespectingPlayerDistanceAndActiveLockpick()
        {
            var cfg = new BikeTuningConfig(); // MaxActiveStreetBikes=12, WildBikeRotationHours=12, WildBikeDespawnMinPlayerDist=35
            var playerPos = new List<Vec3> { new Vec3(0f, 0f, 0f) };
            var bikes = new List<WorldBikeState>();

            // 19 wild bikes spawned recently (t = 50..68, current = 69 -> none rotated by age yet, only excess cap pruning!)
            // #1 is right next to player (10m away) -> MUST NOT despawn
            // #2 is being lockpicked (80m away) -> MUST NOT despawn
            // #3..#19 are far (100m away) -> oldest 7 eligible (#3..#9) must be pruned so count drops 19 -> 12!
            bikes.Add(MakeWildBike(1, new Vec3(10f, 0f, 0f), spawnedAt: 50f));
            bikes.Add(MakeWildBike(2, new Vec3(80f, 0f, 0f), spawnedAt: 51f, activeLockpicker: "p1"));
            for (uint i = 3; i <= 19; i++)
            {
                bikes.Add(MakeWildBike(i, new Vec3(100f + i, 0f, 0f), spawnedAt: 50f + i));
            }

            var toDespawn = FleetLifecycleRules.FindWildBikesToRotateOrPrune(bikes, playerPos, currentGameHours: 69f, cfg);
            Assert.Equal(7, toDespawn.Count);
            Assert.DoesNotContain(toDespawn, b => b.NetId == 1u);
            Assert.DoesNotContain(toDespawn, b => b.NetId == 2u);
            for (uint expected = 3; expected <= 9; expected++)
                Assert.Contains(toDespawn, b => b.NetId == expected);
        }

        [Fact]
        public void WildBikes_NaturalRotationAfter12Hours_RespectsPlayerDistanceAndIgnoresStolenOrLaundered()
        {
            var cfg = new BikeTuningConfig();
            var players = new List<Vec3> { new Vec3(0f, 0f, 0f) };

            var staleFar = MakeWildBike(10, new Vec3(60f, 0f, 0f), spawnedAt: 10f);        // 25 - 10 = 15h >= 12h, far -> ROTATE
            var staleNear = MakeWildBike(11, new Vec3(20f, 0f, 0f), spawnedAt: 10f);       // < 35m -> SAFE
            var staleLockedByPlayer = MakeWildBike(12, new Vec3(65f, 0f, 0f), spawnedAt: 10f, activeLockpicker: "p1"); // picking -> SAFE
            var freshFar = MakeWildBike(13, new Vec3(70f, 0f, 0f), spawnedAt: 20f);        // 5h < 12h -> SAFE
            var stolenFar = MakeWildBike(14, new Vec3(80f, 0f, 0f), spawnedAt: 1f);
            stolenFar.LegalStatus = BikeLegalStatus.StolenIllegal;
            var ownedFar = MakeOwnedBike(15, "p1", launderedAt: 1f, lastTouched: 1f);
            ownedFar.Position = new Vec3(90f, 0f, 0f);

            var all = new List<WorldBikeState> { staleFar, staleNear, staleLockedByPlayer, freshFar, stolenFar, ownedFar };

            var rotated = FleetLifecycleRules.FindWildBikesToRotateOrPrune(all, players, currentGameHours: 25f, cfg);
            Assert.Single(rotated);
            Assert.Equal(10u, rotated[0].NetId);
        }

        [Fact]
        public void PersistenceAndCodec_RoundTripsCustomNameCustodyAndTimestamps_AndMigratesLegacyJson()
        {
            var storedLuxury = MakeOwnedBike(1057, "steam_1", launderedAt: 33.5f, lastTouched: 44.25f, storedWithAnton: true, tier: BikeQualityTier.Luxury, customName: "老伙计 \"黑闪电\"");
            storedLuxury.SkinIndex = 3;
            storedLuxury.Durability = 188.5f;

            var wildBike = MakeWildBike(1088, new Vec3(12f, 1.5f, -40f), spawnedAt: 52.75f);
            wildBike.SkinIndex = 2;

            Assert.Equal("老伙计 \"黑闪电\"", storedLuxury.GetDisplayName());
#if HOBOBIKE_EN
            Assert.Equal("Street Bike #1088", wildBike.GetDisplayName());
#else
            Assert.Equal("街头自行车 #1088", wildBike.GetDisplayName());
#endif
            Assert.Equal("我的爱车", WorldBikeState.SanitizeCustomName("  我的爱车\r\n\t  "));
            Assert.Equal("1234567890123456", WorldBikeState.SanitizeCustomName("12345678901234567890", maxLength: 16));

            var save = new BikeWorldSaveData
            {
                WorldKey = "world_fleet_test",
                FreeRoamBikesUnlocked = true,
                NextBikeNetId = 1200,
                Bikes = new List<WorldBikeState> { storedLuxury, wildBike }
            };

            string json = BikeSaveSerializer.Serialize(save);
            Assert.True(BikeSaveSerializer.TryDeserialize(json, out var loaded));
            Assert.Equal(2, loaded.Bikes.Count);

            var loadedStored = loaded.Bikes[0];
            Assert.Equal("老伙计 \"黑闪电\"", loadedStored.CustomName);
            Assert.True(loadedStored.IsStoredWithAnton);
            Assert.Equal(33.5f, loadedStored.LaunderedAtGameTime, precision: 2);
            Assert.Equal(44.25f, loadedStored.LastTouchedGameTime, precision: 2);
            Assert.Equal((byte)3, loadedStored.SkinIndex);
            Assert.Equal(188.5f, loadedStored.Durability, precision: 2);
            Assert.Equal(storedLuxury.Stats.AppraisedValue, loadedStored.Stats.AppraisedValue);

            var loadedWild = loaded.Bikes[1];
            Assert.Equal(string.Empty, loadedWild.CustomName);
            Assert.False(loadedWild.IsStoredWithAnton);
            Assert.Equal(52.75f, loadedWild.SpawnedAtGameTime, precision: 2);
            Assert.Equal((byte)2, loadedWild.SkinIndex);

            // Binary packet codec round-trip preserves CustomName, IsStoredWithAnton, LaunderedAtGameTime, SpawnedAtGameTime
            byte[] wire = BikePacketCodec.Encode(new BikePacket { Op = BikePacketOp.BikeUpsert, SingleBike = storedLuxury });
            Assert.True(BikePacketCodec.TryDecode(wire, wire.Length, out var decodedPkt));
            Assert.NotNull(decodedPkt.SingleBike);
            Assert.Equal("老伙计 \"黑闪电\"", decodedPkt.SingleBike!.CustomName);
            Assert.True(decodedPkt.SingleBike.IsStoredWithAnton);
            Assert.Equal(33.5f, decodedPkt.SingleBike.LaunderedAtGameTime, precision: 2);

            // Legacy JSON (pre-upgrade save WITHOUT customName/storedAnton/launderedAt/spawnedAt) loads seamlessly!
            string legacyJson =
                "{\n" +
                "  \"formatVersion\": 1,\n" +
                "  \"worldKey\": \"legacy_save\",\n" +
                "  \"freeRoamBikesUnlocked\": true,\n" +
                "  \"nextBikeNetId\": 1020,\n" +
                "  \"spotCooldowns\": [\n" +
                "  ],\n" +
                "  \"bikes\": [\n" +
                "    {\"netId\":1001,\"spot\":\"\",\"quality\":2,\"model\":1,\"lockKind\":0,\"lockStars\":3,\"topSpeed\":2.6,\"accel\":1.5,\"staminaEff\":1.3,\"maxDur\":150,\"value\":2400,\"defPaint\":3649641983,\"dur\":140,\"legal\":2,\"ownerId\":\"p1\",\"ownerName\":\"Bob\",\"allowTeam\":false,\"lastRider\":\"p1\",\"lockSeed\":11,\"px\":1,\"py\":2,\"pz\":3,\"yaw\":90,\"paint\":763934975,\"skin\":3,\"launderPaint\":true,\"touched\":22.5},\n" +
                "    {\"netId\":1002,\"spot\":\"spot_1\",\"quality\":1,\"model\":0,\"lockKind\":1,\"lockStars\":2,\"topSpeed\":1.9,\"accel\":1.1,\"staminaEff\":0.95,\"maxDur\":100,\"value\":1200,\"defPaint\":777816831,\"dur\":100,\"legal\":0,\"ownerId\":\"\",\"ownerName\":\"\",\"allowTeam\":false,\"lastRider\":\"\",\"lockSeed\":22,\"px\":50,\"py\":0,\"pz\":50,\"yaw\":0,\"paint\":777816831,\"skin\":1,\"launderPaint\":false,\"touched\":18.0}\n" +
                "  ]\n" +
                "}\n";

            Assert.True(BikeSaveSerializer.TryDeserialize(legacyJson, out var migrated));
            Assert.Equal(2, migrated.Bikes.Count);

            var legacyOwned = migrated.Bikes[0];
            Assert.Equal(string.Empty, legacyOwned.CustomName);
            Assert.False(legacyOwned.IsStoredWithAnton);
            Assert.Equal(22.5f, legacyOwned.LaunderedAtGameTime, precision: 2); // falls back cleanly to LastTouchedGameTime
#if HOBOBIKE_EN
            Assert.Equal("Sport Bike #1001", legacyOwned.GetDisplayName());
#else
            Assert.Equal("运动自行车 #1001", legacyOwned.GetDisplayName());
#endif

            var legacyWild = migrated.Bikes[1];
            Assert.False(legacyWild.IsStoredWithAnton);
            Assert.Equal(18.0f, legacyWild.SpawnedAtGameTime, precision: 2); // falls back cleanly to LastTouchedGameTime
        }

        [Fact]
        public void AntonCustodyFeeAndOwnedSellPrice_ScaleByTierTrustAndDurability()
        {
            var cfg = new BikeTuningConfig();
            var rusty = BikeStatGenerator.Generate(10, BikeQualityTier.Rusty);
            var street = BikeStatGenerator.Generate(20, BikeQualityTier.Street);
            var sport = BikeStatGenerator.Generate(30, BikeQualityTier.Sport);
            var luxury = BikeStatGenerator.Generate(40, BikeQualityTier.Luxury);

            int feeRusty0 = AntonServiceCalculator.CalculateCustodyFee(rusty, antonReputation: 0);
            int feeStreet0 = AntonServiceCalculator.CalculateCustodyFee(street, antonReputation: 0);
            int feeSport0 = AntonServiceCalculator.CalculateCustodyFee(sport, antonReputation: 0);
            int feeLuxury0 = AntonServiceCalculator.CalculateCustodyFee(luxury, antonReputation: 0);

            Assert.InRange(feeRusty0, 15, 25);
            Assert.InRange(feeStreet0, 30, 45);
            Assert.InRange(feeSport0, 55, 80);
            Assert.InRange(feeLuxury0, 90, 120);
            Assert.True(feeRusty0 < feeStreet0 && feeStreet0 < feeSport0 && feeSport0 < feeLuxury0);

            // Higher Anton trust gives modest discount while clamping >= 15 cr
            int feeLuxuryHighRep = AntonServiceCalculator.CalculateCustodyFee(luxury, antonReputation: 100);
            Assert.True(feeLuxuryHighRep < feeLuxury0);
            Assert.True(AntonServiceCalculator.CalculateCustodyFee(rusty, antonReputation: 100) >= 15);
            Assert.Equal(15, AntonServiceCalculator.CalculateCustodyFee(null, antonReputation: 100));

            // Owned laundered bike sells for more than hot stolen bike (58%..65% vs 42%) and scales with durability
            var stolenBike = new WorldBikeState
            {
                NetId = 500,
                Stats = sport,
                Durability = sport.MaxDurability,
                LegalStatus = BikeLegalStatus.StolenIllegal
            };
            var ownedFull = MakeOwnedBike(501, "p1", launderedAt: 10f, lastTouched: 10f, tier: BikeQualityTier.Sport);
            ownedFull.Stats = sport;
            ownedFull.Durability = sport.MaxDurability;

            var ownedDamaged = MakeOwnedBike(502, "p1", launderedAt: 10f, lastTouched: 10f, tier: BikeQualityTier.Sport);
            ownedDamaged.Stats = sport;
            ownedDamaged.Durability = sport.MaxDurability * 0.25f;

            int hotFence = AntonServiceCalculator.CalculateFenceSellPrice(stolenBike, cfg);
            int ownedPriceRep0 = AntonServiceCalculator.CalculateOwnedSellPrice(ownedFull, antonReputation: 0);
            int ownedPriceRep100 = AntonServiceCalculator.CalculateOwnedSellPrice(ownedFull, antonReputation: 100);
            int ownedDamagedPrice = AntonServiceCalculator.CalculateOwnedSellPrice(ownedDamaged, antonReputation: 50);

            Assert.True(ownedPriceRep0 > hotFence);
            Assert.True(ownedPriceRep100 > ownedPriceRep0);
            Assert.True(ownedDamagedPrice < ownedPriceRep100);
            Assert.Equal(0, AntonServiceCalculator.CalculateOwnedSellPrice(stolenBike, antonReputation: 50));
            Assert.Equal(0, AntonServiceCalculator.CalculateFenceSellPrice(ownedFull, cfg));
        }

        [Fact]
        public void PoliceRedHandedLockpickWitnessSight_DetectsFrontFovAndClosePeripheral_BlockedByWallOrDistance()
        {
            var cfg = new BikeTuningConfig();
            var copPos = new Vec3(0f, 0f, 0f);
            var copFwd = new Vec3(0f, 0f, 1f);

            // Picking a lock 15m in front of cop with clear LOS -> caught red-handed!
            Assert.True(PoliceEnforcementRules.CanPoliceSeeTarget(
                copPos, copFwd, new Vec3(2f, 0f, 15f), cfg.PoliceRideDetectRadius, cfg.PoliceHalfFovDeg, hasUnobstructedLineOfSight: true));

            // Picking a lock 15m in front but behind a solid wall -> safe!
            Assert.False(PoliceEnforcementRules.CanPoliceSeeTarget(
                copPos, copFwd, new Vec3(2f, 0f, 15f), cfg.PoliceRideDetectRadius, cfg.PoliceHalfFovDeg, hasUnobstructedLineOfSight: false));

            // Picking a lock 4m directly behind cop's back with clear LOS -> peripheral awareness triggers!
            Assert.True(PoliceEnforcementRules.CanPoliceSeeTarget(
                copPos, copFwd, new Vec3(0f, 0f, -4f), cfg.PoliceRideDetectRadius, cfg.PoliceHalfFovDeg, hasUnobstructedLineOfSight: true));

            // Picking a lock 15m behind cop's back -> outside FOV!
            Assert.False(PoliceEnforcementRules.CanPoliceSeeTarget(
                copPos, copFwd, new Vec3(0f, 0f, -15f), cfg.PoliceRideDetectRadius, cfg.PoliceHalfFovDeg, hasUnobstructedLineOfSight: true));

            // Picking a lock 30m away in front -> outside 22m detection radius!
            Assert.False(PoliceEnforcementRules.CanPoliceSeeTarget(
                copPos, copFwd, new Vec3(0f, 0f, 30f), cfg.PoliceRideDetectRadius, cfg.PoliceHalfFovDeg, hasUnobstructedLineOfSight: true));
        }

        [Fact]
        public void ArrestPenalty_DifferentiatesConfiscatedVsAttemptedTheft_AndCodecRoundTripsArrestPackets()
        {
            var cfg = new BikeTuningConfig();

            // Caught riding illegal bike -> confiscated + 60% fine + extra prison time when cash is short
            var confiscatedShort = PoliceEnforcementRules.EvaluateArrestPenalty(250, playerCurrentCash: 50, cfg, bikeConfiscated: true);
            Assert.Equal(150, confiscatedShort.FineDue);
            Assert.Equal(50, confiscatedShort.CashDeducted);
            Assert.Equal(100, confiscatedShort.UnpaidShortfall);
            Assert.Equal(60f, confiscatedShort.ExtraPrisonSeconds);
#if HOBOBIKE_EN
            Assert.StartsWith("Illegal bicycle confiscated!", confiscatedShort.SummaryText);
#else
            Assert.StartsWith("非法自行车已被没收！", confiscatedShort.SummaryText);
#endif

            // Caught mid-lockpick on untouched street bike -> NOT confiscated, still fined & extended if short on cash
            var attemptedPaid = PoliceEnforcementRules.EvaluateArrestPenalty(250, playerCurrentCash: 250, cfg, bikeConfiscated: false);
            Assert.Equal(150, attemptedPaid.FineDue);
            Assert.Equal(150, attemptedPaid.CashDeducted);
            Assert.Equal(0, attemptedPaid.UnpaidShortfall);
            Assert.Equal(0f, attemptedPaid.ExtraPrisonSeconds);
#if HOBOBIKE_EN
            Assert.StartsWith("Arrested for bike theft!", attemptedPaid.SummaryText);
#else
            Assert.StartsWith("偷车被捕！", attemptedPaid.SummaryText);
#endif

            // Codec round-trip for NotifyBikeArrestCommitted & ConfrontationStarted
            byte[] commitWire = BikePacketCodec.Encode(new BikePacket
            {
                Op = BikePacketOp.NotifyBikeArrestCommitted,
                BikeNetId = 1099,
                PlayerId = "steam_777"
            });
            Assert.True(BikePacketCodec.TryDecode(commitWire, commitWire.Length, out var commitDec));
            Assert.Equal(BikePacketOp.NotifyBikeArrestCommitted, commitDec.Op);
            Assert.Equal(1099u, commitDec.BikeNetId);
            Assert.Equal("steam_777", commitDec.PlayerId);

            byte[] confWire = BikePacketCodec.Encode(new BikePacket
            {
                Op = BikePacketOp.PoliceAlertBroadcast,
                IntValue1 = 42,
                BikeNetId = 1099,
                TargetPlayerId = "steam_777",
                SubCode = (byte)PoliceBroadcastKind.ConfrontationStarted,
                FloatValue1 = 0f,
                IntValue2 = 2400,
                TextMessage = "巡警追上并拦住了你！"
            });
            Assert.True(BikePacketCodec.TryDecode(confWire, confWire.Length, out var confDec));
            Assert.Equal((byte)PoliceBroadcastKind.ConfrontationStarted, confDec.SubCode);
            Assert.Equal(2400, confDec.IntValue2);
            Assert.Equal("巡警追上并拦住了你！", confDec.TextMessage);
        }
    }
}
