using System;

namespace HoboBike.Core
{
    public readonly struct LaunderOfferEvaluation
    {
        public bool IsEligibleBike { get; init; }
        public int RequiredReputation { get; init; }
        public int CurrentReputation { get; init; }
        public int BaseCost { get; init; }
        public int TradeInDiscount { get; init; }
        public int FinalCost { get; init; }
        public bool IsTradeIn { get; init; }
        public uint TradeInOldBikeNetId { get; init; }
        public bool CanExecute { get; init; }
        public string BlockReason { get; init; }
    }

    public readonly struct RepairOfferEvaluation
    {
        public bool NeedsRepair { get; init; }
        public int Cost { get; init; }
        public bool CanExecute { get; init; }
        public string StatusText { get; init; }
    }

    public readonly struct FenceSellEvaluation
    {
        public bool CanSell { get; init; }
        public int PayoutCrowns { get; init; }
        public bool CanTurnInActiveQuest { get; init; }
    }

    public static class AntonServiceCalculator
    {
        public static LaunderOfferEvaluation EvaluateLaunder(
            WorldBikeState? targetBike,
            WorldBikeState? existingOwnedLaunderedBike,
            int antonReputation,
            int playerCash,
            BikeTuningConfig cfg)
        {
            if (targetBike == null || targetBike.LegalStatus != BikeLegalStatus.StolenIllegal)
            {
                return new LaunderOfferEvaluation
                {
                    IsEligibleBike = false,
                    CanExecute = false,
                    BlockReason = BikeLocale.LaunderNeedBikeNearby()
                };
            }

            int reqRep = cfg.GetLaunderRequiredReputation(targetBike.Stats.Quality);
            float feeRatio = cfg.GetLaunderFeeRatio(targetBike.Stats.Quality);
            int baseCost = Math.Max(15, RoundTo5(targetBike.Stats.AppraisedValue * feeRatio));

            int discount = 0;
            bool isTradeIn = false;
            uint oldBikeId = 0;

            if (existingOwnedLaunderedBike != null && existingOwnedLaunderedBike.NetId != targetBike.NetId)
            {
                isTradeIn = true;
                oldBikeId = existingOwnedLaunderedBike.NetId;
                float oldWorth = existingOwnedLaunderedBike.Stats.AppraisedValue * (0.25f + 0.35f * existingOwnedLaunderedBike.DurabilityRatio);
                int maxDiscount = RoundTo5(baseCost * cfg.TradeInMaxDiscountFraction);
                discount = Math.Clamp(RoundTo5(oldWorth), 0, maxDiscount);
            }

            int finalCost = Math.Max(10, baseCost - discount);

            if (antonReputation < reqRep)
            {
                return new LaunderOfferEvaluation
                {
                    IsEligibleBike = true,
                    RequiredReputation = reqRep,
                    CurrentReputation = antonReputation,
                    BaseCost = baseCost,
                    TradeInDiscount = discount,
                    FinalCost = finalCost,
                    IsTradeIn = isTradeIn,
                    TradeInOldBikeNetId = oldBikeId,
                    CanExecute = false,
                    BlockReason = BikeLocale.LaunderTrustTooLow(reqRep, antonReputation)
                };
            }

            if (playerCash < finalCost)
            {
                return new LaunderOfferEvaluation
                {
                    IsEligibleBike = true,
                    RequiredReputation = reqRep,
                    CurrentReputation = antonReputation,
                    BaseCost = baseCost,
                    TradeInDiscount = discount,
                    FinalCost = finalCost,
                    IsTradeIn = isTradeIn,
                    TradeInOldBikeNetId = oldBikeId,
                    CanExecute = false,
                    BlockReason = BikeLocale.LaunderCashTooLow(finalCost, playerCash)
                };
            }

            return new LaunderOfferEvaluation
            {
                IsEligibleBike = true,
                RequiredReputation = reqRep,
                CurrentReputation = antonReputation,
                BaseCost = baseCost,
                TradeInDiscount = discount,
                FinalCost = finalCost,
                IsTradeIn = isTradeIn,
                TradeInOldBikeNetId = oldBikeId,
                CanExecute = true,
                BlockReason = string.Empty
            };
        }

        public static RepairOfferEvaluation EvaluateRepair(WorldBikeState? bike, int playerCash)
        {
            if (bike == null)
            {
                return new RepairOfferEvaluation { NeedsRepair = false, CanExecute = false, StatusText = BikeLocale.RepairNoBikeNearby() };
            }

            float missing = MathF.Max(0f, bike.Stats.MaxDurability - bike.Durability);
            if (missing < 1.5f)
            {
                return new RepairOfferEvaluation { NeedsRepair = false, Cost = 0, CanExecute = false, StatusText = BikeLocale.RepairNotNeeded() };
            }

            float missingRatio = Math.Clamp(missing / MathF.Max(1f, bike.Stats.MaxDurability), 0f, 1f);
            int cost = Math.Max(5, RoundTo5(bike.Stats.AppraisedValue * 0.14f * missingRatio));
            bool canAfford = playerCash >= cost;

            return new RepairOfferEvaluation
            {
                NeedsRepair = true,
                Cost = cost,
                CanExecute = canAfford,
                StatusText = BikeLocale.RepairStatusText(canAfford, cost)
            };
        }

        public static FenceSellEvaluation EvaluateFenceSell(WorldBikeState? bike, bool hasActiveAntonBikeQuest, BikeTuningConfig cfg)
        {
            if (bike == null || bike.LegalStatus != BikeLegalStatus.StolenIllegal)
                return default;

            int payout = CalculateFenceSellPrice(bike, cfg);
            return new FenceSellEvaluation
            {
                CanSell = payout > 0,
                PayoutCrowns = payout,
                CanTurnInActiveQuest = hasActiveAntonBikeQuest
            };
        }

        /// <summary>
        /// Calculates hot stolen bicycle fence payout (StolenIllegal only; default 42% of appraised value).
        /// </summary>
        public static int CalculateFenceSellPrice(WorldBikeState? bike, BikeTuningConfig cfg)
        {
            if (bike == null || bike.Stats == null || bike.LegalStatus != BikeLegalStatus.StolenIllegal)
                return 0;

            float ratio = cfg != null ? cfg.FenceSellValueRatio : 0.42f;
            return Math.Max(10, RoundTo5(bike.Stats.AppraisedValue * ratio));
        }

        /// <summary>
        /// Calculates legal resale payout when selling an owned laundered bicycle back to Anton.
        /// Laundered bikes command 58%..65% of appraised value (scaled gently by Anton reputation)
        /// adjusted by remaining durability (0.72x at 0% durability up to 1.00x at 100% durability).
        /// </summary>
        public static int CalculateOwnedSellPrice(WorldBikeState? bike, int antonReputation)
        {
            if (bike == null || bike.Stats == null || !bike.IsLaundered)
                return 0;

            int rep = Math.Clamp(antonReputation, 0, 100);
            float legalRatio = 0.58f + rep * 0.0007f; // 58% at rep 0 -> 65% at rep 100
            float durFactor = 0.72f + 0.28f * bike.DurabilityRatio;
            return Math.Max(15, RoundTo5(bike.Stats.AppraisedValue * legalRatio * durFactor));
        }

        /// <summary>
        /// Calculates one-time Anton custody storage fee in Crowns scaled by bike tier &amp; appraised value,
        /// with a modest trust discount (up to 15% at 100 Anton trust), clamped &gt;= 15 cr.
        /// Approximate bands: Rusty ~15-20 cr, Street ~30-40 cr, Sport ~55-75 cr, Luxury ~90-115 cr.
        /// </summary>
        public static int CalculateCustodyFee(BikeStats? stats, int antonReputation)
        {
            if (stats == null)
                return 15;

            int val = Math.Max(0, stats.AppraisedValue);
            float baseFee = stats.Quality switch
            {
                BikeQualityTier.Rusty => 14f + val * 0.032f,
                BikeQualityTier.Street => 23f + val * 0.042f,
                BikeQualityTier.Sport => 39f + val * 0.046f,
                BikeQualityTier.Luxury => 64f + val * 0.034f,
                _ => 23f + val * 0.040f
            };

            int rep = Math.Clamp(antonReputation, 0, 100);
            float trustFactor = 1.0f - rep * 0.0015f; // 1.00 at rep 0 -> 0.85 at rep 100
            return Math.Max(15, RoundTo5(baseFee * trustFactor));
        }

        private static int RoundTo5(float value) => (int)(MathF.Round(value / 5f) * 5f);
    }
}
