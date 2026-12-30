using System.Collections.Generic;
using HoboBike.Core;
using Xunit;

namespace HoboBike.Tests
{
    public sealed class PoliceOwnershipAntonTests
    {
        [Fact]
        public void PolicePenalty_FullCashVsInsufficientCashExtraPrisonAndMorale()
        {
            var cfg = new BikeTuningConfig();

            // Appraised 250 cr -> 60% fine = 150 cr; player has 225 cr -> pays full, 0 extra prison
            var full = PoliceEnforcementRules.EvaluateArrestPenalty(250, 225, cfg);
            Assert.Equal(150, full.FineDue);
            Assert.Equal(150, full.CashDeducted);
            Assert.Equal(0, full.UnpaidShortfall);
            Assert.Equal(0f, full.ExtraPrisonSeconds);
            Assert.Equal(0f, full.MoralePenalty);

            // Player only has 40 cr -> 110 shortfall => ceil(110/25)*15 = 75s extra prison + morale penalty
            var broke = PoliceEnforcementRules.EvaluateArrestPenalty(250, 40, cfg);
            Assert.Equal(150, broke.FineDue);
            Assert.Equal(40, broke.CashDeducted);
            Assert.Equal(110, broke.UnpaidShortfall);
            Assert.Equal(75f, broke.ExtraPrisonSeconds);
            Assert.InRange(broke.MoralePenalty, 10f, 25f);
        }

        [Fact]
        public void PoliceImpound_5SecTimerAndNearbyVsAwayArrestDecision()
        {
            var bike = new WorldBikeState
            {
                NetId = 101,
                LegalStatus = BikeLegalStatus.StolenIllegal,
                Position = new Vec3(10, 0, 10)
            };

            var mid = PoliceEnforcementRules.TickParkedImpound(bike, 2.5f, 5.0f);
            Assert.False(mid.CompletedNow);
            Assert.InRange(mid.Progress, 0.49f, 0.51f);

            var done = PoliceEnforcementRules.TickParkedImpound(bike, 2.6f, 5.0f);
            Assert.True(done.CompletedNow);

            // Player nearby & visible => arrest after impound
            Assert.True(PoliceEnforcementRules.ShouldArrestAfterParkedImpound(bike.Position, new Vec3(20, 0, 10), offenderVisibleToCop: true, nearbyRadius: 14f));
            // Player far away => confiscate bike only
            Assert.False(PoliceEnforcementRules.ShouldArrestAfterParkedImpound(bike.Position, new Vec3(40, 0, 10), offenderVisibleToCop: true, nearbyRadius: 14f));
            // Player hiding behind building at 10m out of sight => confiscate bike only
            Assert.False(PoliceEnforcementRules.ShouldArrestAfterParkedImpound(bike.Position, new Vec3(20, 0, 10), offenderVisibleToCop: false, nearbyRadius: 14f));
        }

        [Fact]
        public void AbandonedBikeSweep_RemovesOlderIdleIllegalBikesWhileKeepingRecentPrimaryAndLaundered()
        {
            var bikes = new List<WorldBikeState>
            {
                new() { NetId = 1, LegalStatus = BikeLegalStatus.StolenIllegal, LastRiderPlayerId = "p1", LastTouchedGameTime = 10f, Position = new Vec3(0, 0, 0) }, // older abandoned (8h idle)
                new() { NetId = 2, LegalStatus = BikeLegalStatus.StolenIllegal, LastRiderPlayerId = "p1", LastTouchedGameTime = 15f, Position = new Vec3(50, 0, 0) }, // most recent (3h idle)
                new() { NetId = 3, LegalStatus = BikeLegalStatus.LaunderedOwned, OwnerPlayerId = "p1", LastRiderPlayerId = "p1", LastTouchedGameTime = 1f, Position = new Vec3(100, 0, 0) } // laundered never swept
            };

            var swept = PoliceEnforcementRules.FindAbandonedBikesToConfiscate(bikes, currentGameTimeHours: 18f, timeoutGameHours: 6f, _ => false);
            Assert.Single(swept);
            Assert.Equal(1u, swept[0]);
        }

        [Fact]
        public void MultiplayerOwnership_UnauthorizedLockpickAlert_OwnerCallPolice_AndTheftFlipToIllegal()
        {
            var bike = new WorldBikeState
            {
                NetId = 200,
                Stats = BikeStatGenerator.Generate(55, BikeQualityTier.Luxury),
                LegalStatus = BikeLegalStatus.LaunderedOwned,
                OwnerPlayerId = "ownerA",
                OwnerDisplayName = "Alice",
                AllowTeammates = false,
                Position = new Vec3(5, 0, 5)
            };

            // Owner can ride legally; teammate B must lockpick when AllowTeammates == false
            Assert.Equal(RideAccessResult.AllowedLegal, OwnershipAndTheftRules.EvaluateRideAccess(bike, "ownerA"));
            Assert.Equal(RideAccessResult.RequiresLockpickOwned, OwnershipAndTheftRules.EvaluateRideAccess(bike, "playerB"));

            // Owner toggles permission -> teammate B can now ride legally
            Assert.True(OwnershipAndTheftRules.TryToggleTeammatePermission(bike, "ownerA", out bool allow));
            Assert.True(allow);
            Assert.Equal(RideAccessResult.AllowedLegal, OwnershipAndTheftRules.EvaluateRideAccess(bike, "playerB"));

            // Toggle off again -> unauthorized lockpick notifies ownerA!
            OwnershipAndTheftRules.TryToggleTeammatePermission(bike, "ownerA", out _);
            var check = OwnershipAndTheftRules.CanStartLockpick(bike, "playerB");
            Assert.True(check.Allowed);
            Assert.True(check.NotifyOwner);
            Assert.Equal("ownerA", check.OwnerPlayerId);

            // Simulate active lockpicking -> ownerA rushes within 3m -> can call police!
            bike.ActiveLockpickerPlayerId = "playerB";
            Assert.True(OwnershipAndTheftRules.CanOwnerCallPoliceOnThief(bike, "ownerA", new Vec3(7, 0, 5), new Vec3(5, 0, 5)));
            Assert.False(OwnershipAndTheftRules.CanOwnerCallPoliceOnThief(bike, "ownerA", new Vec3(25, 0, 5), new Vec3(5, 0, 5)));

            // If playerB finishes lockpicking first -> ownership stripped, flips to StolenIllegal!
            OwnershipAndTheftRules.ApplyLockpickSuccess(bike, "playerB", currentGameTimeHours: 42f);
            Assert.Equal(BikeLegalStatus.StolenIllegal, bike.LegalStatus);
            Assert.Equal(string.Empty, bike.OwnerPlayerId);
            Assert.Equal("playerB", bike.LastRiderPlayerId);
            Assert.True(PoliceEnforcementRules.IsBikeSubjectToPoliceEnforcement(bike));
        }

        [Fact]
        public void AntonServices_TieredReputation_TradeInDiscount_AndFenceSell()
        {
            var cfg = new BikeTuningConfig();
            var stolenLuxury = new WorldBikeState
            {
                NetId = 301,
                Stats = BikeStatGenerator.Generate(88, BikeQualityTier.Luxury),
                Durability = 100f,
                LegalStatus = BikeLegalStatus.StolenIllegal
            };
            var oldLaundered = new WorldBikeState
            {
                NetId = 300,
                Stats = BikeStatGenerator.Generate(12, BikeQualityTier.Street),
                Durability = 90f,
                LegalStatus = BikeLegalStatus.LaunderedOwned,
                OwnerPlayerId = "p1"
            };

            // Rep too low for Luxury (now requires lowered 55 trust!)
            var lowRep = AntonServiceCalculator.EvaluateLaunder(stolenLuxury, oldLaundered, antonReputation: 40, playerCash: 8000, cfg);
            Assert.False(lowRep.CanExecute);
            Assert.Equal(55, lowRep.RequiredReputation);

            // Sufficient rep & cash with trade-in credit
            var ok = AntonServiceCalculator.EvaluateLaunder(stolenLuxury, oldLaundered, antonReputation: 60, playerCash: 8000, cfg);
            Assert.True(ok.CanExecute);
            Assert.True(ok.IsTradeIn);
            Assert.Equal(300u, ok.TradeInOldBikeNetId);
            Assert.True(ok.TradeInDiscount > 0);
            Assert.Equal(ok.BaseCost - ok.TradeInDiscount, ok.FinalCost);

            // Fence sell (1/4 rebalanced valuation + 42% fence payout!)
            var fence = AntonServiceCalculator.EvaluateFenceSell(stolenLuxury, hasActiveAntonBikeQuest: true, cfg);
            Assert.True(fence.CanSell);
            Assert.True(fence.CanTurnInActiveQuest);
            Assert.True(fence.PayoutCrowns >= 350);
        }
    }
}
