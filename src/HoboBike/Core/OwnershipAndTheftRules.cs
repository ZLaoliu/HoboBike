using System;
using System.Collections.Generic;

namespace HoboBike.Core
{
    public enum RideAccessResult : byte
    {
        AllowedLegal = 0,          // Owner or authorized teammate on laundered bike
        AllowedIllegal = 1,        // Unlaundered stolen bike (anyone can hop on, cops will chase)
        RequiresLockpickStreet = 2,// Fresh street locked bike
        RequiresLockpickOwned = 3, // Another player's laundered bike without permission!
        OccupiedOrBusy = 4         // Currently ridden or being lockpicked by someone else
    }

    public readonly struct UnauthorizedLockpickCheck
    {
        public bool Allowed { get; init; }
        public bool NotifyOwner { get; init; }
        public string OwnerPlayerId { get; init; }
        public string Reason { get; init; }
    }

    /// <summary>
    /// Enforces multiplayer ownership, teammate riding permissions, unauthorized lockpicking alerts,
    /// owner on-site police call against an active thief, and illegal conversion on successful theft.
    /// </summary>
    public static class OwnershipAndTheftRules
    {
        public const float OwnerCallPoliceMaxDistance = 4.5f;

        public static RideAccessResult EvaluateRideAccess(WorldBikeState bike, string playerId)
        {
            if (bike.IsBeingRidden && !string.Equals(bike.CurrentRiderPlayerId, playerId, StringComparison.Ordinal))
                return RideAccessResult.OccupiedOrBusy;

            if (bike.IsBeingLockpicked && !string.Equals(bike.ActiveLockpickerPlayerId, playerId, StringComparison.Ordinal))
                return RideAccessResult.OccupiedOrBusy;

            if (bike.LegalStatus == BikeLegalStatus.StreetLocked)
                return RideAccessResult.RequiresLockpickStreet;

            if (bike.LegalStatus == BikeLegalStatus.StolenIllegal)
                return RideAccessResult.AllowedIllegal;

            // LaunderedOwned
            if (string.Equals(bike.OwnerPlayerId, playerId, StringComparison.Ordinal))
                return RideAccessResult.AllowedLegal;

            if (bike.AllowTeammates)
                return RideAccessResult.AllowedLegal;

            return RideAccessResult.RequiresLockpickOwned;
        }

        public static UnauthorizedLockpickCheck CanStartLockpick(WorldBikeState bike, string playerId)
        {
            if (bike.IsBeingRidden)
                return new UnauthorizedLockpickCheck { Allowed = false, Reason = BikeLocale.LockpickBlockedBeingRidden() };

            if (bike.IsBeingLockpicked && !string.Equals(bike.ActiveLockpickerPlayerId, playerId, StringComparison.Ordinal))
                return new UnauthorizedLockpickCheck { Allowed = false, Reason = BikeLocale.LockpickBlockedByOther() };

            if (bike.LegalStatus == BikeLegalStatus.StreetLocked)
            {
                return new UnauthorizedLockpickCheck
                {
                    Allowed = true,
                    NotifyOwner = false,
                    OwnerPlayerId = string.Empty,
                    Reason = string.Empty
                };
            }

            if (bike.LegalStatus == BikeLegalStatus.LaunderedOwned)
            {
                if (string.Equals(bike.OwnerPlayerId, playerId, StringComparison.Ordinal))
                    return new UnauthorizedLockpickCheck { Allowed = false, Reason = BikeLocale.LockpickBlockedOwnBike() };

                if (bike.AllowTeammates)
                    return new UnauthorizedLockpickCheck { Allowed = false, Reason = BikeLocale.LockpickBlockedAuthorized() };

                return new UnauthorizedLockpickCheck
                {
                    Allowed = true,
                    NotifyOwner = true,
                    OwnerPlayerId = bike.OwnerPlayerId,
                    Reason = string.Empty
                };
            }

            return new UnauthorizedLockpickCheck { Allowed = false, Reason = BikeLocale.LockpickBlockedUnlocked() };
        }

        public static bool CanOwnerCallPoliceOnThief(
            WorldBikeState bike,
            string ownerPlayerId,
            Vec3 ownerPos,
            Vec3 thiefPos,
            float maxDistance = OwnerCallPoliceMaxDistance)
        {
            if (bike == null || !bike.IsLaundered)
                return false;

            if (!string.Equals(bike.OwnerPlayerId, ownerPlayerId, StringComparison.Ordinal))
                return false;

            if (!bike.IsBeingLockpicked || string.Equals(bike.ActiveLockpickerPlayerId, ownerPlayerId, StringComparison.Ordinal))
                return false;

            return ownerPos.HorizontalDistanceTo(thiefPos) <= maxDistance;
        }

        /// <summary>
        /// When a thief completes lockpicking an owner's laundered bike before the owner stops them,
        /// legal registration is stripped and the bike immediately enters StolenIllegal flow.
        /// </summary>
        public static void ApplyLockpickSuccess(
            WorldBikeState bike,
            string thiefPlayerId,
            float currentGameTimeHours)
        {
            bike.ActiveLockpickerPlayerId = string.Empty;
            bike.ActiveLockpickerName = string.Empty;
            bike.OwnerPlayerId = string.Empty;
            bike.OwnerDisplayName = string.Empty;
            bike.AllowTeammates = false;
            bike.LegalStatus = BikeLegalStatus.StolenIllegal;
            bike.LastRiderPlayerId = thiefPlayerId;
            bike.LastTouchedGameTime = currentGameTimeHours;
            bike.PoliceImpoundProgress = 0f;
            bike.InspectingCopNetId = -1;
        }

        public static bool TryToggleTeammatePermission(WorldBikeState bike, string requesterPlayerId, out bool newAllowState)
        {
            if (bike != null && bike.IsLaundered && string.Equals(bike.OwnerPlayerId, requesterPlayerId, StringComparison.Ordinal))
            {
                bike.AllowTeammates = !bike.AllowTeammates;
                newAllowState = bike.AllowTeammates;
                return true;
            }

            newAllowState = bike?.AllowTeammates ?? false;
            return false;
        }

        public static WorldBikeState? FindOwnedLaunderedBike(IReadOnlyList<WorldBikeState> bikes, string ownerPlayerId)
        {
            if (string.IsNullOrEmpty(ownerPlayerId))
                return null;

            for (int i = 0; i < bikes.Count; i++)
            {
                var b = bikes[i];
                if (b.IsLaundered && string.Equals(b.OwnerPlayerId, ownerPlayerId, StringComparison.Ordinal))
                    return b;
            }
            return null;
        }
    }
}
