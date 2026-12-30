using System;
using System.Collections.Generic;

namespace HoboBike.Core
{
    public enum PoliceEnforcementState : byte
    {
        Patrol = 0,
        InspectingParkedBike = 1,
        ChasingPlayer = 2
    }

    public readonly struct ArrestPenaltyResult
    {
        public int FineDue { get; init; }
        public int CashDeducted { get; init; }
        public int UnpaidShortfall { get; init; }
        public float ExtraPrisonSeconds { get; init; }
        public float MoralePenalty { get; init; }
        public string SummaryText { get; init; }
    }

    public readonly struct ImpoundStepResult
    {
        public float Progress { get; init; }
        public bool CompletedNow { get; init; }
    }

    /// <summary>
    /// Pure rule engine for police sight, parked illegal bike 5-second impound,
    /// nearby offender follow-up arrest, fine/prison shortfall math, and idle old bike confiscation.
    /// </summary>
    public static class PoliceEnforcementRules
    {
        public static bool CanPoliceSeeTarget(
            Vec3 copPos,
            Vec3 copForward,
            Vec3 targetPos,
            float maxDistance,
            float halfFovDegrees,
            bool hasUnobstructedLineOfSight)
        {
            if (!hasUnobstructedLineOfSight)
                return false;

            float dist = copPos.HorizontalDistanceTo(targetPos);
            if (dist > maxDistance)
                return false;

            // Within close proximity (<= 6.0m), peripheral awareness triggers regardless of facing
            if (dist <= 6.0f)
                return true;

            Vec3 toTarget = new Vec3(targetPos.X - copPos.X, 0f, targetPos.Z - copPos.Z).Normalized();
            Vec3 fwd = new Vec3(copForward.X, 0f, copForward.Z).Normalized();
            if (fwd.SqrMagnitude < 1e-4f)
                return true;

            float cosHalfFov = MathF.Cos(halfFovDegrees * (MathF.PI / 180f));
            return Vec3.Dot(fwd, toTarget) >= cosHalfFov;
        }

        public static bool IsBikeSubjectToPoliceEnforcement(WorldBikeState bike)
        {
            return bike != null && bike.LegalStatus == BikeLegalStatus.StolenIllegal;
        }

        public static ImpoundStepResult TickParkedImpound(WorldBikeState bike, float dt, float impoundDurationSec)
        {
            if (bike == null || !IsBikeSubjectToPoliceEnforcement(bike) || bike.IsBeingRidden)
                return new ImpoundStepResult { Progress = 0f, CompletedNow = false };

            float duration = MathF.Max(0.5f, impoundDurationSec);
            float next = Math.Clamp(bike.PoliceImpoundProgress + (dt / duration), 0f, 1f);
            bike.PoliceImpoundProgress = next;
            return new ImpoundStepResult
            {
                Progress = next,
                CompletedNow = next >= 1f
            };
        }

        /// <summary>
        /// After police finish confiscating a parked illegal bike:
        /// - If the offending player is nearby (<= ImpoundNearbyArrestRadius AND in sight or same street line), chase & arrest!
        /// - If the player is NOT nearby, confiscate bike ONLY.
        /// </summary>
        public static bool ShouldArrestAfterParkedImpound(
            Vec3 bikePos,
            Vec3 offenderPos,
            bool offenderVisibleToCop,
            float nearbyRadius)
        {
            float dist = bikePos.HorizontalDistanceTo(offenderPos);
            if (dist > nearbyRadius)
                return false;

            // Very close (<= 6m) counts as caught red-handed even around a pillar; 6..14m requires line of sight
            return dist <= 6.0f || offenderVisibleToCop;
        }

        /// <summary>
        /// Computes cash fine (default 60% of bike appraised value) plus extra prison duration & morale hit
        /// whenever the player lacks enough Crowns to pay the full fine.
        /// </summary>
        public static ArrestPenaltyResult EvaluateArrestPenalty(
            int bikeAppraisedValue,
            int playerCurrentCash,
            BikeTuningConfig cfg,
            bool bikeConfiscated = true)
        {
            int safeValue = Math.Max(0, bikeAppraisedValue);
            int safeCash = Math.Max(0, playerCurrentCash);
            int fineDue = Math.Max(15, (int)MathF.Round(safeValue * cfg.FineValueRatio));

            int deducted = Math.Min(safeCash, fineDue);
            int shortfall = Math.Max(0, fineDue - deducted);

            float extraPrisonSec = 0f;
            float moralePenalty = 0f;
            if (shortfall > 0)
            {
                float chunks = shortfall / MathF.Max(5f, cfg.ShortfallCrownsPer15SecExtraPrison);
                extraPrisonSec = MathF.Min(cfg.MaxExtraPrisonSeconds, MathF.Ceiling(chunks) * 15f);
                moralePenalty = Math.Clamp(10f + (shortfall / 25f) * 2.5f, 10f, 25f);
            }

            string summary = BikeLocale.ArrestPenaltySummary(
                bikeConfiscated, fineDue, deducted, shortfall, extraPrisonSec, moralePenalty);

            return new ArrestPenaltyResult
            {
                FineDue = fineDue,
                CashDeducted = deducted,
                UnpaidShortfall = shortfall,
                ExtraPrisonSeconds = extraPrisonSec,
                MoralePenalty = moralePenalty,
                SummaryText = summary
            };
        }

        /// <summary>
        /// Hardcore rule: apart from each player's most recently used bike (and laundered bikes),
        /// older idle unlaundered bikes left unattended for longer than AbandonedBikeTimeoutHours
        /// are confiscated by police sweep when no player is standing right beside them.
        /// </summary>
        public static List<uint> FindAbandonedBikesToConfiscate(
            IReadOnlyList<WorldBikeState> bikes,
            float currentGameTimeHours,
            float timeoutGameHours,
            Func<Vec3, bool> isAnyPlayerNearPosition)
        {
            var mostRecentByPlayer = new Dictionary<string, (uint NetId, float Time)>(StringComparer.Ordinal);
            for (int i = 0; i < bikes.Count; i++)
            {
                var b = bikes[i];
                if (b.LegalStatus != BikeLegalStatus.StolenIllegal)
                    continue;
                if (string.IsNullOrEmpty(b.LastRiderPlayerId))
                    continue;

                if (!mostRecentByPlayer.TryGetValue(b.LastRiderPlayerId, out var best) || b.LastTouchedGameTime > best.Time)
                {
                    mostRecentByPlayer[b.LastRiderPlayerId] = (b.NetId, b.LastTouchedGameTime);
                }
            }

            var toRemove = new List<uint>();
            for (int i = 0; i < bikes.Count; i++)
            {
                var b = bikes[i];
                if (b.LegalStatus != BikeLegalStatus.StolenIllegal)
                    continue;
                if (b.IsBeingRidden || b.IsBeingLockpicked)
                    continue;

                bool isPlayersPrimaryRecent = !string.IsNullOrEmpty(b.LastRiderPlayerId) &&
                                              mostRecentByPlayer.TryGetValue(b.LastRiderPlayerId, out var latest) &&
                                              latest.NetId == b.NetId;

                float idleHours = currentGameTimeHours - b.LastTouchedGameTime;
                if (idleHours < 0f)
                    continue;

                // Older secondary bikes get swept after timeoutGameHours; even a solitary unlaundered bike left untouched for 3x timeout gets swept
                float threshold = isPlayersPrimaryRecent ? timeoutGameHours * 3.0f : timeoutGameHours;
                if (idleHours >= threshold && !isAnyPlayerNearPosition(b.Position))
                {
                    toRemove.Add(b.NetId);
                }
            }

            return toRemove;
        }
    }
}
